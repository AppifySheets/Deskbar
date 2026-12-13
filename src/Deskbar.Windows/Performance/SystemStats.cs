using System.Reactive.Linq;
using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;

namespace Deskbar.Windows.Performance;

// THE MACHINE'S LOAD, for the bar's stats line (Petre: "let's show system stats, cpu, memory, disk, gpu below,
// above the music player", then "b" from three mockups: a sparkline each, "and clicking opens task manager").
//
// Percentages are 0..100 and read the way Task Manager's Performance tab reads them, so the bar and the tab
// it opens agree:
//   CPU     \Processor Information(_Total)\% Processor Time: the share of time the logical processors were not
//           idle, which is what Task Manager shows since Windows 11 24H2's May 2025 update (KB5058411). Before it,
//           Task Manager's Processes and Performance tabs read % Processor Utility, and so did the bar. Utility
//           scales busy time by the clock against the base frequency, so on a boosting CPU it reads far above the
//           time share: on the i9-14900K this runs on, 72% against Task Manager's 43% (typeperf, 2026-12-12).
//           That was Deskbar task 1ebbfdac, "deskbar cpu and task manager cpu readings seem to diverge". The old
//           figure is still in Task Manager as the hidden "CPU Utility" column on its Details tab. Falls back to
//           \Processor(_Total), the same time share, on a Windows without Processor Information.
//   Memory  in use over installed, from GlobalMemoryStatusEx.
//   Disk    ACTIVE TIME, 100 minus % Idle Time, of the busiest physical disk. Task Manager shows one graph per
//           disk; the bar has room for one, and the busiest is the one that explains a slow machine. A disk whose
//           idle counter claims it was never idle is checked against its % Disk Time: see
//           StatsMath.BusiestDisk. DiskName is the disk the number came from ("0 C:"), for the tooltip.
//   GPU     Task Manager's reading: each engine's utilisation summed over the processes using it, and the
//           busiest engine of the busiest GPU. None on a machine without the GPU counters.
// The system drive's free space rides along for the tooltip, as the one disk number that is not a rate.
public sealed record SystemSample(
    double Cpu,
    double Memory,
    ulong MemoryUsed,
    ulong MemoryTotal,
    double Disk,
    Maybe<double> Gpu,
    long SystemDriveFree,
    long SystemDriveSize,
    string DiskName = "");

// What the bar needs: an interface, so the tests hand it a fake and never depend on the load of whoever runs them.
public interface ISystemStats
{
    // One sample a second, raised on a pool thread, so a UI subscriber marshals it itself.
    IObservable<SystemSample> Samples { get; }
}

// Also the Windows host's ILoadReadings (Core), the readings the server's load report is made from (server-first placement
// PR 2, HostLoadReporter): the same samples, narrowed to what a Linux host can give too. No steal time on Windows.
public sealed class SystemStats : ISystemStats, Deskbar.Core.Remote.ILoadReadings, IDisposable
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    readonly Lock gate = new();
    readonly Maybe<Pdh> pdh;
    readonly Maybe<nint> cpu, disk, diskTime, gpu;
    bool disposed;

    public SystemStats()
    {
        pdh = Pdh.Open().AsMaybe();
        cpu = pdh.Bind(p => p.Add(@"\Processor Information(_Total)\% Processor Time")
            .Or(() => p.Add(@"\Processor(_Total)\% Processor Time")));
        disk = pdh.Bind(p => p.Add(@"\PhysicalDisk(*)\% Idle Time"));
        // The disk's own evidence of work, read in the same collection as its idle time, so a disk whose idle
        // counter is stuck at 0 can be told from one that is really busy (StatsMath.BusiestDisk).
        diskTime = pdh.Bind(p => p.Add(@"\PhysicalDisk(*)\% Disk Time"));
        gpu = pdh.Bind(p => p.Add(@"\GPU Engine(*)\Utilization Percentage"));
        // The first collection, so the first tick's rates have something to be the difference from.
        pdh.Tap(p => p.Collect());

        // Interval serialises its ticks, so Read never runs twice at once; Publish and RefCount share one
        // timer between subscribers and stop it when the last one leaves.
        Samples = Observable.Interval(Interval)
            .Select(_ => Read())
            .Where(sample => sample.HasValue)
            .Select(sample => sample.Value)
            .Publish()
            .RefCount();
    }

    public IObservable<SystemSample> Samples { get; }

    public IObservable<Deskbar.Core.Remote.LoadReading> Readings =>
        Samples.Select(s => new Deskbar.Core.Remote.LoadReading(s.Cpu, (long)s.MemoryUsed, (long)s.MemoryTotal, s.Disk, null));

    Maybe<SystemSample> Read()
    {
        lock (gate)
        {
            if (disposed || pdh.HasNoValue || !pdh.Value.Collect()) return Maybe<SystemSample>.None;
            var (used, total) = Memory();
            var (free, size) = SystemDrive();
            var (diskName, diskActive) = StatsMath.BusiestDisk(
                disk.Map(Pdh.Values).GetValueOrDefault([]),
                diskTime.Map(Pdh.Values).GetValueOrDefault([]));
            return new SystemSample(
                Cpu: StatsMath.Percent(cpu.Bind(Pdh.Value).GetValueOrDefault()),
                Memory: total == 0 ? 0 : StatsMath.Percent(100.0 * used / total),
                MemoryUsed: used,
                MemoryTotal: total,
                Disk: diskActive,
                Gpu: gpu.Map(Pdh.Values).Bind(StatsMath.BusiestGpuEngine),
                SystemDriveFree: free,
                SystemDriveSize: size,
                DiskName: diskName);
        }
    }

    static (ulong Used, ulong Total) Memory()
    {
        var status = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref status) ? (status.ullTotalPhys - status.ullAvailPhys, status.ullTotalPhys) : (0, 0);
    }

    static (long Free, long Size) SystemDrive()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\");
            return (drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (IOException)
        {
            return (0, 0);
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            pdh.Tap(p => p.Dispose());
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);
}

// The arithmetic on raw counter readings, apart from PDH so it can be tested with made-up instances.
internal static class StatsMath
{
    public static double Percent(double value) => Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100);

    // Active time of the busiest physical disk, and that disk's instance name ("0 C:"), from each disk's
    // % Idle Time. "_Total" is the AVERAGE over disks, which would show a saturated second disk as half busy, so
    // it is left out. No disks at all reads ("", 0).
    //
    // A DEAD IDLE COUNTER (Deskbar task 76016893, "disk at 0 or 100?"): a laptop's bar showed DISK 100% while
    // Task Manager said 0%. Active time is 100 minus idle, so a disk whose idle counter nothing updates (some
    // virtual disks and storage drivers leave it at 0, PDH then sees no idle time pass) reads as fully busy for
    // ever. The laptop could not be measured, so the rule only touches a reading that claims the disk was NEVER
    // idle in the second, and checks that claim against the same disk's % Disk Time, a separate field of the
    // driver's statistics: the time its requests were outstanding, summed over requests, so overlapping requests
    // can take it past 100. A disk that really was busy for the whole second had at least one request
    // outstanding all through it, so its % Disk Time is at least 100 and the reading stays 100. A disk that did
    // no work reads 0 there, and one with a few background writes reads a few percent, which is then what the
    // bar shows: no flicker between 0 and 100 as those writes come and go. Below "never idle" the idle reading
    // is left alone, because there % Disk Time measures something else and was seen lower than it on a healthy
    // disk (C: 1.6% active against 0.9% disk time, 2026-12-02). A disk the disk-time list does not have keeps
    // its idle reading: no evidence against it is not evidence.
    public static (string Name, double Active) BusiestDisk(
        IReadOnlyList<(string Instance, double Value)> idle,
        IReadOnlyList<(string Instance, double Value)> diskTime)
    {
        var timeOf = diskTime.GroupBy(d => d.Instance).ToDictionary(g => g.Key, g => g.First().Value);
        var disks = idle.Where(d => d.Instance != "_Total")
            .Select(d => (Name: d.Instance, Active: Percent(100 - d.Value)))
            .Select(d => (d.Name,
                          Active: d.Active >= 100 && timeOf.TryGetValue(d.Name, out var time)
                              ? Percent(time)
                              : d.Active))
            .ToList();
        // Stable, so a tie keeps the first disk listed.
        return disks.Count == 0 ? ("", 0) : disks.OrderByDescending(d => d.Active).First();
    }

    // Task Manager's GPU percentage. Instances read
    // "pid_1234_luid_0x00000000_0x0000D1B5_phys_0_eng_3_engtype_3D": one per process per engine. An engine's
    // load is the sum over the processes using it; the GPU's is its busiest engine; and with two GPUs, the
    // busier one. None when there are no instances at all, so the bar can say "no GPU" rather than "0%".
    public static Maybe<double> BusiestGpuEngine(IReadOnlyList<(string Instance, double Value)> engines) =>
        engines.Count == 0
            ? Maybe<double>.None
            : engines.GroupBy(e => EngineOf(e.Instance))
                .Select(engine => Percent(engine.Sum(e => e.Value)))
                .Max();

    // The part of an instance name that names the engine, from "luid_" up to "_engtype": the adapter, the
    // physical GPU on it and the engine's index. The process id before it is what the sum folds away.
    internal static string EngineOf(string instance)
    {
        var start = instance.IndexOf("luid_", StringComparison.Ordinal);
        var end = instance.IndexOf("_engtype", StringComparison.Ordinal);
        return start >= 0 && end > start ? instance[start..end] : instance;
    }
}
