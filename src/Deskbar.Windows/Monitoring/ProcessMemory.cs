using System.Diagnostics;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Tasks;
using static Deskbar.Windows.Monitoring.NativeMethods;

namespace Deskbar.Windows.Monitoring;

// THE THIN OS ADAPTER BEHIND THE MEMORY INVESTIGATOR (spec 2026-12-05-memory-investigator-design.md, sections 2 and 4).
// It reads and stops; every decision about what MAY be stopped lives in Core (MemorySnapshot, MemoryStop) and is tested
// there with fakes, which is why this file has no unit tests of its own.
//
// NEVER WMI. Win32_Process cost 656 ms per process on Petre's machine (see ProcessTree), and a sample touches several
// hundred processes. Names and private bytes come from System.Diagnostics.Process, parent and start time from
// ProcessTree.Of (NtQueryInformationProcess and GetProcessTimes, which also drops a parent whose pid was reused), command
// lines from ProcessTree.CommandLineOf (a PEB read).
//
// WINDOW OWNERS come from ONE EnumWindows pass (visible top-level windows, their owning pids), not one call per process:
// a process that owns a visible window is a program Petre is using, and MemoryStop never stops it. The P/Invokes are the
// shared ones in NativeMethods, none of which takes a string, so CharSet does not arise.
public sealed class ProcessMemory : IProcessMemory
{
    readonly ProcessTree _tree = new();

    public IReadOnlyList<ProcessSample> Sample()
    {
        var windowOwners = VisibleWindowOwners();
        return Process.GetProcesses()
            .Select(process => SampleOf(process, windowOwners))
            .ToArray();
    }

    public Maybe<string> CommandLineOf(int processId) => _tree.CommandLineOf(processId);

    public Result Stop(IReadOnlyList<int> tree, int processId, DateTimeOffset? expectedStart)
    {
        if (!tree.Contains(processId)) return Result.Failure($"process {processId} is not in the tree that was judged");

        // The start time is read again NOW, not trusted from the snapshot: between the snapshot and this call the process
        // may have exited and its pid been handed to an unrelated one. A different start time means exactly that. A
        // process that cannot be read at all is also refused (gone, or one we may not open).
        var now = _tree.Of(processId);
        if (now.HasNoValue) return Result.Failure($"process {processId} is gone or cannot be read");
        if (now.Value.Started != expectedStart)
            return Result.Failure($"process {processId} started at {now.Value.Started:O}, not {expectedStart:O}: its pid was reused");

        try
        {
            // The whole tree in one call: the root is the process MemoryStop judged, and every descendant was judged with it.
            using var process = Process.GetProcessById(processId);
            process.Kill(entireProcessTree: true);
            return Result.Success();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException or AggregateException)
        {
            // Exited in between, or access denied: an expected failure, reported to the session, never thrown.
            return Result.Failure($"could not stop process {processId}: {ex.Message}");
        }
    }

    ProcessSample SampleOf(Process process, ISet<int> windowOwners)
    {
        using (process)
        {
            var facts = _tree.Of(process.Id);
            return new ProcessSample(
                process.Id,
                process.ProcessName,
                facts.HasValue ? facts.Value.ParentProcessId : 0,
                PrivateBytesOf(process),
                facts.HasValue ? facts.Value.Started : null,
                windowOwners.Contains(process.Id));
        }
    }

    // PrivateMemorySize64 throws for a process that exited or is protected; 0 then, which sorts it last.
    static long PrivateBytesOf(Process process)
    {
        try { return process.PrivateMemorySize64; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { return 0; }
    }

    // The pids owning at least one visible top-level window, from a single EnumWindows pass.
    static ISet<int> VisibleWindowOwners()
    {
        var owners = new HashSet<int>();
        EnumWindows((hwnd, _) =>
        {
            if (IsWindowVisible(hwnd) && GetWindowThreadProcessId(hwnd, out var pid) != 0) owners.Add((int)pid);
            return true;
        }, 0);
        return owners;
    }
}
