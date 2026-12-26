using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Tasks;
using Microsoft.Win32.SafeHandles;
using static Deskbar.Windows.Monitoring.NativeMethods;

namespace Deskbar.Windows.Monitoring;

// THE THIN OS ADAPTER BEHIND THE MEMORY INVESTIGATOR (spec 2026-12-05-memory-investigator-design.md, sections 2 and 4).
// It reads and stops; every decision about what MAY be stopped lives in Core (MemorySnapshot, MemoryStop) and is tested
// there with fakes, which is why this file has no unit tests of its own.
//
// NEVER WMI. Win32_Process cost 656 ms per process on Petre's machine (see ProcessTree), and a sample touches several
// hundred processes. Names, private bytes, parents and start times come from ONE read of Windows' process list
// (SystemProcessList), which answers for processes of other accounts too; command lines from ProcessCommandLine.
//
// WINDOW OWNERS come from ONE EnumWindows pass (visible top-level windows, their owning pids), not one call per process:
// a process that owns a visible window is a program Petre is using, and MemoryStop never stops it. The EnumWindows
// P/Invokes are the shared ones in NativeMethods, none of which takes a string, so CharSet does not arise.
public sealed class ProcessMemory : IProcessMemory
{
    // PROCESS_TERMINATE to end it, PROCESS_QUERY_LIMITED_INFORMATION to read its start time off the SAME handle.
    const uint PROCESS_TERMINATE = 0x0001;
    const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    const int ERROR_ACCESS_DENIED = 5;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetProcessTimes(SafeProcessHandle process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    public IReadOnlyList<ProcessSample> Sample()
    {
        var windowOwners = VisibleWindowOwners();
        var rows = SystemProcessList.Read();
        var startedAt = rows.ToDictionary(row => row.ProcessId, row => row.Started);

        // A parent counts only when it is still there AND no younger than its child: Windows keeps the pid of a parent that
        // exited, and a later process may have been given that number (the rule ProcessTree.Of has).
        int ParentOf(SystemProcessList.Row row) =>
            startedAt.TryGetValue(row.ParentProcessId, out var parent) && parent <= row.Started ? row.ParentProcessId : 0;

        return rows
            .Select(row => new ProcessSample(row.ProcessId, row.Name, ParentOf(row), row.PrivateBytes, row.Started, windowOwners.Contains(row.ProcessId)) { WindowsSession = row.SessionId })
            .ToArray();
    }

    public Maybe<MemoryReading> Reading() => SystemMemory.Read();

    // The second read needs fewer rights, so it answers for a process of the user's that runs as administrator.
    public Maybe<string> CommandLineOf(int processId) =>
        processId > 0 && (ProcessCommandLine.TryRead((uint)processId) ?? ProcessCommandLine.TryReadLimited((uint)processId)) is { } line
            ? line
            : Maybe<string>.None;

    // Asks Windows for the very handle EndOne needs and closes it unused. Only a plain "access denied" is a block: any other
    // failure means the process has gone, which the stop itself reports. Which kind of block it is comes from the sign-in
    // session: Windows runs services in session 0, and each person signed in has a session of their own. The sample carries
    // it, because ProcessIdToSessionId is refused for exactly the processes this is about (measured 2026-12-25).
    public Maybe<EndBlock> EndBlockOf(ProcessSample process)
    {
        using var handle = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)process.ProcessId);
        if (!handle.IsInvalid || Marshal.GetLastWin32Error() != ERROR_ACCESS_DENIED) return Maybe<EndBlock>.None;
        return process.WindowsSession == OwnSession ? EndBlock.MoreRights
            : process.WindowsSession == 0 ? EndBlock.Service
            : EndBlock.OtherSignIn;
    }

    static readonly int OwnSession = ProcessIdToSessionId((uint)Environment.ProcessId, out var session) ? (int)session : 0;

    // <claude home>\sessions\<pid>.json, the home being CLAUDE_CONFIG_DIR when set, as Claude Code reads it. Claude rewrites
    // the file on every change of status, so it is opened without locking Claude out; a read that fails is no answer.
    public Maybe<string> SessionFileOf(int processId)
    {
        var home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
        var path = Path.Combine(home, "sessions", $"{processId}.json");
        try
        {
            if (!File.Exists(path)) return Maybe<string>.None;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Maybe<string>.None; }
    }

    // ENDS EXACTLY THE PROCESSES THAT WERE JUDGED, and nothing else. Process.Kill(entireProcessTree: true) is not used: it
    // re-derives the descendants at kill time, so a child started after the snapshot (a claude, a window the user is
    // using) would die without ever passing MemoryStops.Check. Two guards instead:
    //
    //   1. Just before the first kill, a fresh enumeration is walked from the root through the parent links. Any live
    //      descendant that is not in `judged` (matched by pid AND start time) refuses the whole stop, and the session
    //      reruns `memory processes` so the new process is judged too.
    //   2. Each member is ended through ONE handle: opened, its start time read from that handle, compared with the
    //      sample's, and TerminateProcess called on the same handle. A pid reused between the check and the kill cannot
    //      be ended, because the handle names the process that was opened, not the pid.
    //
    // Root first, so it stops spawning while the rest are ended. A member that is already gone, or whose start time
    // differs, is skipped and named. The reply says what was stopped and what was skipped; some of each is "stopped partly".
    public Result<string> Stop(IReadOnlyList<ProcessSample> judged, int processId)
    {
        if (judged.All(m => m.ProcessId != processId)) return Result.Failure<string>($"process {processId} is not in the tree that was judged");
        var unread = judged.Where(m => m.Started is null).ToArray();
        if (unread.Length > 0)
            return Result.Failure<string>($"no start time was read for {string.Join(", ", unread.Select(m => m.ProcessId))}, so it cannot be stopped safely");

        // ONE fresh sample serves both guards below. A judged member (matched by pid AND start time, so a reused pid is not
        // counted) that owns a visible window NOW opened it after MemoryStops.Check passed, which refuses any tree with a
        // window; ending it would close a window the user is looking at, so the whole stop is refused, killing nothing.
        var fresh = Sample();
        var windowed = fresh
            .Where(live => live.OwnsVisibleWindow && judged.Any(m => m.ProcessId == live.ProcessId && m.Started == live.Started))
            .ToArray();
        if (windowed.Length > 0)
            return Result.Failure<string>($"{string.Join(", ", windowed.Select(p => $"{p.Name} {p.ProcessId}"))} opened a window since the check; the user closes their own apps");

        var unjudged = LiveDescendants(processId, fresh)
            .Where(live => !judged.Any(m => m.ProcessId == live.ProcessId && m.Started == live.Started))
            .ToArray();
        if (unjudged.Length > 0)
            return Result.Failure<string>($"{unjudged.Length} started under it since the check; run memory processes again");

        var outcomes = judged.OrderByDescending(m => m.ProcessId == processId).Select(EndOne).ToArray();
        var stopped = outcomes.Where(o => o.Skipped is null).Select(o => $"{o.Process.Name} {o.Process.ProcessId}").ToArray();
        var skipped = outcomes.Where(o => o.Skipped is not null).Select(o => $"{o.Process.Name} {o.Process.ProcessId} ({o.Skipped})").ToArray();

        if (stopped.Length == 0) return Result.Failure<string>($"nothing was stopped; skipped {string.Join(", ", skipped)}");
        return skipped.Length == 0
            ? Result.Success($"stopped {string.Join(", ", stopped)}")
            : Result.Success($"stopped partly: stopped {string.Join(", ", stopped)}; skipped {string.Join(", ", skipped)}");
    }

    // Everything alive under the root in a fresh sample, whose parent links already leave out a parent whose pid was reused.
    static IReadOnlyList<ProcessSample> LiveDescendants(int rootId, IReadOnlyList<ProcessSample> all)
    {
        var childrenOf = all.Where(p => p.ParentProcessId != 0).ToLookup(p => p.ParentProcessId);
        var found = new List<ProcessSample>();
        var seen = new HashSet<int> { rootId };
        var queue = new Queue<int>([rootId]);
        while (queue.Count > 0)
            childrenOf[queue.Dequeue()].Where(child => seen.Add(child.ProcessId)).ToList()
                .ForEach(child => { found.Add(child); queue.Enqueue(child.ProcessId); });
        return found;
    }

    // Skipped is null when the process was ended, otherwise why not. Never throws.
    static (ProcessSample Process, string? Skipped) EndOne(ProcessSample member)
    {
        using var handle = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)member.ProcessId);
        if (handle.IsInvalid) return (member, "already gone or not openable");
        if (!GetProcessTimes(handle, out var created, out _, out _, out _)) return (member, "start time unreadable");
        if (DateTimeOffset.FromFileTime(created) != member.Started) return (member, "pid reused by another process");
        return TerminateProcess(handle, 1) ? (member, null) : (member, $"terminate failed, error {Marshal.GetLastWin32Error()}");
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
