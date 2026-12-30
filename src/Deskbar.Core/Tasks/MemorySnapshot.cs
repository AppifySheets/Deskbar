using System.Globalization;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Rehydration;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tasks;

// THE MEMORY SNAPSHOT (spec 2026-12-05-memory-investigator-design.md, section 2): what the memory investigator is told
// before its session starts, built by code from a process list so the session's first `task show` already has the facts.
//
// Pure, like UsageInvestigation next door: the process list, the command lines, the board and the stop guard all arrive as
// values or delegates, so every rule here is testable without a process on the machine. Reading the processes (private
// bytes, parents, command lines) lives in the App layer and runs off the UI thread, once per trip.
//
// WHY THE OWNER WALK IS NOT LaunchedBy.BackgroundSession. That walk stops at shells (NotLaunchers), and what holds the
// memory is rarely a direct child of claude. Measured 2026-12-05, the 6.8 GB holder sat here:
//
//   claude (daemon pty host) <- claude --resume <path>.jsonl <- serena.exe <- python.exe <- python.exe <- cmd.exe <- dotnet.exe
//
// so an MCP server's whole tree runs under interpreters and shells, and the owner walk has to go through all of them. It
// reads the command line only of processes named claude, which keeps it to one command-line read per claude process per snapshot (ProcessTree.CommandLineOf, a PEB read, memoized in Build).

/// <summary>One process as the snapshot sees it. Name is as System.Diagnostics.Process gives it, usually without ".exe".</summary>
public sealed record ProcessSample(int ProcessId, string Name, int ParentProcessId, long PrivateBytes, DateTimeOffset? Started, bool OwnsVisibleWindow)
{
    /// <summary>The Windows sign-in session it runs in: 0 for services, one of its own for each person signed in. Not a Claude session.</summary>
    public int WindowsSession { get; init; }
}

/// <summary>The Claude session a process runs under: the claude process that named it, the session id and its Deskbar task, if Deskbar knows it.</summary>
public sealed record ClaudeOwner(int ClaudeProcessId, string SessionId, Maybe<TaskItem> Task);

public static class ProcessOwners
{
    // Long enough for the measured chain (seven hops from dotnet.exe to the claude that names the session) with room for
    // deeper MCP wrappers; short enough that a miss is bounded.
    const int MaxHops = 16;

    // A claude command line to the session it runs, or None. Tried in order, the first that answers wins:
    //   1. the pty host's id, `--bg-pty-host \\.\pipe\cc-daemon-...-pty-4ca42453` (8 characters, LaunchedBy.PtyHostSession);
    //   2. `--session-id <id>` (a new session, the full id);
    //   3. `--resume <path>.jsonl` (the file name is the id) or a bare `--resume <id>`.
    // The line is split into arguments first (ClaudeSessionProcess.Arguments), so a prompt that quotes someone's
    // `--resume <id>` is one argument and is never read as the flag.
    public static Maybe<string> SessionIdIn(string claudeCommandLine) =>
        LaunchedBy.PtyHostSession(claudeCommandLine).Or(() => FlagValue(claudeCommandLine));

    static Maybe<string> FlagValue(string commandLine)
    {
        var args = ClaudeSessionProcess.Arguments(commandLine);
        Maybe<string> After(string flag) => args.Zip(args.Skip(1))
            .TryFirst(pair => pair.First == flag && pair.Second.Trim().Length > 0)
            .Map(pair => pair.Second.Trim());

        return After("--session-id").Or(() => After("--resume").Map(IdOfResumeValue));
    }

    // `C:\...\4ca42453-....jsonl` -> the file name without its extension; a bare id stays as it is. Lower case, as session
    // ids are written everywhere else.
    static string IdOfResumeValue(string value) =>
        value.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
            ? Path.GetFileNameWithoutExtension(value.Replace('/', '\\').Split('\\')[^1]).ToLowerInvariant()
            : value.ToLowerInvariant();

    static bool IsClaude(ProcessSample process) =>
        process.Name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Equals("claude", StringComparison.OrdinalIgnoreCase);

    // The Claude session the process runs under: the process itself (when it is a claude), then its parents up to 16 hops,
    // through any process, the first claude that names a session: on its command line, or, when that names none (a session
    // opened in VS Code or typed as plain `claude`), in its session file (ClaudeSessionFile, which proves the file is about
    // this very process). A chain that loops or leaves the list ends the walk.
    //
    // A HEADLESS claude known only by its file (`claude -p`, run by a session's script) does not end the walk: what it holds
    // belongs to the session that ran it, with that session's task. It is the owner only when no session is above it.
    //
    // `sessionFileOf` is left out by SessionMemory, which counts hosted sessions only: those always have the id on the line.
    public static Maybe<ClaudeOwner> Of(int processId, IReadOnlyDictionary<int, ProcessSample> byPid, Func<int, Maybe<string>> commandLineOf, TaskBoard board,
        Func<ProcessSample, Maybe<ClaudeSessionFile>>? sessionFileOf = null)
    {
        var helper = Maybe<ClaudeOwner>.None;
        var seen = new HashSet<int>();
        var at = processId;
        for (var hop = 0; hop <= MaxHops; hop++)
        {
            if (!seen.Add(at) || !byPid.TryGetValue(at, out var process)) return helper;

            var session = IsClaude(process) ? commandLineOf(at).Bind(SessionIdIn) : Maybe<string>.None;
            if (session.HasValue) return new ClaudeOwner(at, session.Value, TaskOf(session.Value, board));

            var file = IsClaude(process) && sessionFileOf is not null ? sessionFileOf(process) : Maybe<ClaudeSessionFile>.None;
            if (file.HasValue)
            {
                var named = new ClaudeOwner(at, file.Value.SessionId, TaskOf(file.Value.SessionId, board));
                if (!file.Value.Headless) return named;
                if (helper.HasNoValue) helper = named;
            }

            at = process.ParentProcessId;
        }
        return helper;
    }

    // The board's task with a session whose id equals the found id or starts with it (the pty host gives only 8 characters).
    static Maybe<TaskItem> TaskOf(string sessionId, TaskBoard board) =>
        board.Tasks.TryFirst(t => t.Sessions.Any(s => s.Id.Equals(sessionId, StringComparison.OrdinalIgnoreCase)
            || s.Id.StartsWith(sessionId, StringComparison.OrdinalIgnoreCase)));

    // The nearest claude at or above a process, whatever it is known to run: what says whose memory it is when Of finds no
    // session. The same bounded walk as Of.
    internal static Maybe<ProcessSample> NearestClaude(int processId, IReadOnlyDictionary<int, ProcessSample> byPid)
    {
        var at = processId;
        for (var hop = 0; hop <= MaxHops && byPid.TryGetValue(at, out var process); hop++)
        {
            if (IsClaude(process)) return process;
            at = process.ParentProcessId;
        }
        return Maybe<ProcessSample>.None;
    }

    // The process and every descendant, parents before children. Built from the parent links, with a seen set so a loop
    // in the (pid-reuse-prone) list cannot run forever.
    public static IReadOnlyList<int> Tree(int processId, IReadOnlyDictionary<int, ProcessSample> byPid)
    {
        var children = byPid.Values.ToLookup(p => p.ParentProcessId, p => p.ProcessId);
        var seen = new HashSet<int> { processId };
        var order = new List<int> { processId };
        for (var i = 0; i < order.Count; i++)
            children[order[i]].Where(seen.Add).ToList().ForEach(order.Add);
        return order;
    }
}

/// <summary>
/// One program in the snapshot's first table: every process of that name, what they hold in private memory, and how many of
/// them started in the last <see cref="MemorySnapshots.NewWithin"/> with what those hold and which programs started them.
/// </summary>
// WHY THE "NEW" HALF (Deskbar-reports #167, task d28cf5cf). A trip's snapshot listed claude.exe x145 at 26.6 GB and
// Deskbar x56; `memory processes` a minute later, the same code over a fresh sample, listed claude.exe x32 and Deskbar x9.
// Nothing in the table could say whether those 113 claude processes were a burst of short-lived ones (which is what a trip,
// fired at the worst moment, tends to catch) or a fault in the count. Splitting out the young processes, with the programs
// that started them, answers that from the snapshot itself next time, and names who to look at for the burst.
public sealed record ProgramGroup(string Name, int Count, long Bytes, int New, long NewBytes, string NewStartedBy);

/// <summary>One of the top processes: the sample, its (cut) command line, its owner and whether `memory stop` would accept it.</summary>
public sealed record SnapshotRow(ProcessSample Process, string CommandLine, Maybe<ClaudeOwner> Owner, Result Stoppable);

/// <summary>
/// Running claude processes no session could be named for, of one Windows sign-in session: how many, and the private memory
/// of them and what runs under them. Readable is whether their command lines could be read.
/// </summary>
// WHY (Deskbar-reports #214). On a PC two people are signed in to, one person's Deskbar listed only its investigator's own
// session while 60 claude processes ran: they were the other person's. Windows gives an account neither the command line nor
// the session files of another account's processes, so their sessions can never have rows, and a table that said nothing
// read as "the others are not running".
public sealed record UnnamedClaudes(int WindowsSession, bool Readable, int Count, long Bytes);

/// <summary>The snapshot (see the file header). Groups are per program, Top per process, Sessions per Claude session.</summary>
public sealed record MemorySnapshot(
    DateTimeOffset At,
    double MemoryPercent,
    double TotalGb,
    double AverageForTrip,
    IReadOnlyList<ProgramGroup> Groups,
    IReadOnlyList<SnapshotRow> Top,
    IReadOnlyList<(ClaudeOwner Owner, long Bytes)> Sessions)
{
    /// <summary>The PC's memory beyond the percentage: available, commit charge, Windows' low-memory signals (SystemMemory.cs).</summary>
    public MemoryState State { get; init; } = MemoryState.Unknown;

    /// <summary>The claude processes missing from Sessions because nothing named their session (UnnamedClaudes).</summary>
    public IReadOnlyList<UnnamedClaudes> Unnamed { get; init; } = [];

    const double GiB = 1024d * 1024 * 1024;

    static string Gb(long bytes) => (bytes / GiB).ToString("0.0", CultureInfo.InvariantCulture) + " GB";

    // Megabytes, for ProcessLook's rows: under one process most of what runs is far below 0.1 GB.
    internal static string Mb(long bytes) => bytes >= GiB ? Gb(bytes) : (bytes / (1024d * 1024)).ToString("0", CultureInfo.InvariantCulture) + " MB";

    // A command line as a table cell; an empty one could not be read.
    internal static string CommandLineCell(string commandLine) => commandLine.Length > 0 ? Cell(commandLine) : "(not readable)";

    // The stop guard's verdict as a table cell.
    internal static string Stop(Result stoppable) => stoppable.IsSuccess ? "stoppable" : "not stoppable: " + Cell(stoppable.Error);

    // "3h 12m", "5d", "12m"; "?" when the start is unknown.
    internal static string Age(DateTimeOffset at, DateTimeOffset? started) =>
        started is not { } s ? "?" : (at - s) switch
        {
            var d when d.TotalDays >= 1 => $"{(int)d.TotalDays}d",
            var d when d.TotalHours >= 1 => $"{(int)d.TotalHours}h {d.Minutes}m",
            var d => $"{Math.Max(0, (int)d.TotalMinutes)}m",
        };

    // Table cells must stay on one line and cannot hold a pipe.
    internal static string Cell(string text) => text.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

    internal static string OwnerText(Maybe<ClaudeOwner> owner) =>
        owner.HasNoValue ? "no Claude session" : OwnerText(owner.Value);

    static string OwnerText(ClaudeOwner owner) =>
        owner.Task.HasValue
            ? $"task {owner.Task.Value.Id.ToString("N")[..8]} \"{owner.Task.Value.Title}\""
            : $"session {owner.SessionId}";

    // "113 new, 20.1 GB, by Deskbar.exe x80, claude.exe x33"; "none" when every process is older (or its start unread).
    static string NewText(ProgramGroup group) =>
        group.New == 0 ? "none" : $"{group.New} new, {Gb(group.NewBytes)}, by {group.NewStartedBy}";

    // Why these claude processes have no row, and who can say more. The sign-in session's number is the ID `quser` lists.
    static string UnnamedText(UnnamedClaudes unnamed) =>
        $"Not in the table: {unnamed.Count} claude.exe in Windows sign-in session {unnamed.WindowsSession}, {Gb(unnamed.Bytes)} with everything under them. "
        + (unnamed.Readable
            ? "Neither their command lines nor Claude Code's session files name a session."
            : "Deskbar could not read their command lines, which Windows keeps from other accounts, so it cannot tell which sessions they run. "
              + "One session is often two or more of them. If another person is signed in there, only they can see and close them.");

    static string Program(string name) => name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name : name + ".exe";

    /// <summary>The snapshot as the Markdown Deskbar writes on the task: a heading line and three small tables.</summary>
    public string Markdown(TimeZoneInfo zone)
    {
        var text = new StringBuilder();
        var local = TimeZoneInfo.ConvertTime(At, zone);
        // Down to the second: with minutes only, two readings within a minute carried one heading over different figures, and the
        // later one read as the earlier (Deskbar-reports #199).
        text.AppendLine(string.Create(CultureInfo.InvariantCulture,
            $"**Memory snapshot {local:yyyy-MM-dd HH:mm:ss}:** {MemoryPercent:0}% in use of {TotalGb:0.0} GB, two-minute average {AverageForTrip:0}%."));
        text.AppendLine();
        // One paragraph each, so Markdown does not run them together.
        State.Lines(At, zone).ToList().ForEach(line => text.AppendLine(line).AppendLine());
        // Private memory is what a process has committed, in RAM or paged out, so the tables can add up to more than the
        // percentage in use, and processes that exit can free a lot of it without that percentage moving (report #167).
        text.AppendLine("Private memory counts committed memory, paged out or not, so it need not match the percentage in use. "
            + $"New: started in the last {(int)MemorySnapshots.NewWithin.TotalMinutes} minutes, a burst a later look may no longer see.");
        text.AppendLine();

        text.AppendLine("| Program | Count | Private memory | New, and what started them |");
        text.AppendLine("|---|---|---|---|");
        Groups.ToList().ForEach(g => text.AppendLine($"| {Cell(g.Name)} | {g.Count} | {Gb(g.Bytes)} | {Cell(NewText(g))} |"));
        text.AppendLine();

        text.AppendLine("| Pid | Name | Private | Age | Owner | Stop | Command line |");
        text.AppendLine("|---|---|---|---|---|---|---|");
        Top.ToList().ForEach(r => text.AppendLine(
            $"| {r.Process.ProcessId} | {Cell(r.Process.Name)} | {Gb(r.Process.PrivateBytes)} | {Age(At, r.Process.Started)} | {Cell(OwnerText(r.Owner))} | "
            + $"{Stop(r.Stoppable)} | {CommandLineCell(r.CommandLine)} |"));
        text.AppendLine();

        text.AppendLine("| Claude session | Everything under it |");
        text.AppendLine("|---|---|");
        Sessions.ToList().ForEach(s => text.AppendLine($"| {Cell(OwnerText(s.Owner))} | {Gb(s.Bytes)} |"));
        Unnamed.ToList().ForEach(u => text.AppendLine().AppendLine(UnnamedText(u)));
        return text.ToString();
    }

    /// <summary>One line for a status line or a log: "memory 96%, 2.5 GB available, free page list 12 MB, commit charge 80.1 GB of 90.0 GB (89%), python.exe x16 27.3 GB, dotnet.exe x9 4.1 GB, Code.exe x31 3.0 GB".</summary>
    public string Short() =>
        string.Join(", ", Groups.Take(3).Select(g => $"{Program(g.Name)} x{g.Count}{(g.New > 0 ? $" ({g.New} new)" : "")} {Gb(g.Bytes)}")
            .Prepend(string.Create(CultureInfo.InvariantCulture, $"memory {MemoryPercent:0}%{State.Now.Map(now => $", {now.Text()}").GetValueOrDefault("")}")));
}

public static class MemorySnapshots
{
    const int TopGroups = 8, TopRows = 12, CommandLineLimit = 160, TopStarters = 3;

    /// <summary>
    /// How young a process must be to count as new in its program's row. Two minutes, the trip's own averaging window: a
    /// process younger than that may be part of what tripped it, and is the kind a look a minute later no longer finds.
    /// </summary>
    public static readonly TimeSpan NewWithin = TimeSpan.FromMinutes(2);

    // Groups by program, rows by private bytes, sessions by what is under each. `stoppable` is Task 3's guard without
    // approval, so every row says whether `memory stop` would accept it and the session does not have to guess.
    public static MemorySnapshot Build(
        IReadOnlyList<ProcessSample> processes, Func<int, Maybe<string>> readCommandLine, TaskBoard board,
        double memoryPercent, double totalGb, double average, DateTimeOffset at, Func<int, Result> stoppable,
        Func<ProcessSample, Maybe<ClaudeSessionFile>>? sessionFileOf = null, MemoryState? state = null)
    {
        // Every owner walk passes through the same claude ancestors, so a read per walk would fetch one command line hundreds
        // of times. Memoized per pid: one read per process per snapshot.
        var cache = new Dictionary<int, Maybe<string>>();
        Maybe<string> commandLineOf(int pid) => cache.TryGetValue(pid, out var cached) ? cached : cache[pid] = readCommandLine(pid);

        var byPid = processes.GroupBy(p => p.ProcessId).ToDictionary(g => g.Key, g => g.First());
        Maybe<ClaudeOwner> OwnerOf(ProcessSample p) => ProcessOwners.Of(p.ProcessId, byPid, commandLineOf, board, sessionFileOf);

        // "python" and "python.exe" are one program; shown with ".exe" as Windows people write it. Each row also counts its new
        // processes (see ProgramGroup) and names the programs that started them, from the parent links in the same sample.
        var groups = processes
            .GroupBy(p => ProgramOf(p.Name), StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var young = g.Where(p => p.Started is { } started && at - started <= NewWithin).ToArray();
                return new ProgramGroup(g.Key, g.Count(), g.Sum(p => p.PrivateBytes), young.Length, young.Sum(p => p.PrivateBytes),
                    StartedBy(young, byPid));
            })
            .OrderByDescending(g => g.Bytes).Take(TopGroups).ToArray();

        var top = processes.OrderByDescending(p => p.PrivateBytes).Take(TopRows)
            .Select(p => new SnapshotRow(p, Cut(commandLineOf(p.ProcessId).GetValueOrDefault("")), OwnerOf(p), stoppable(p.ProcessId)))
            .ToArray();

        // The pty host and the session under it name the same session, the host by its first 8 characters and the session
        // by its full id, so they are one key (the first 8 characters) and the full-id owner is the one shown. Every live
        // session gets its row: a table cut to the largest five read as "the others are not running" (reports #186, #187).
        var owned = processes.Select(p => (Process: p, p.PrivateBytes, Owner: OwnerOf(p))).ToArray();
        var sessions = owned
            .Where(x => x.Owner.HasValue)
            .GroupBy(x => x.Owner.Value.SessionId.ToLowerInvariant()[..Math.Min(8, x.Owner.Value.SessionId.Length)])
            .Select(g => (Owner: g.Select(x => x.Owner.Value).MaxBy(o => o.SessionId.Length)!, Bytes: g.Sum(x => x.PrivateBytes)))
            .OrderByDescending(s => s.Bytes).ToArray();

        // What no session owns but a claude is above: that claude's session is running, it only could not be named. Claude
        // Code's own processes that hold no session (the daemon, a `claude agents` poll) are left out where the command line
        // tells. A claude with an owner is never counted, even when the hop limit ended the walk of something far below it.
        var unnamed = owned
            .Where(x => x.Owner.HasNoValue)
            .Select(x => (x.Process, Claude: ProcessOwners.NearestClaude(x.Process.ProcessId, byPid)))
            .Where(x => x.Claude.HasValue && OwnerOf(x.Claude.Value).HasNoValue)
            .Select(x => (x.Process, Claude: x.Claude.Value, Line: commandLineOf(x.Claude.Value.ProcessId)))
            .Where(x => x.Line.Map(ClaudeProcesses.IsSession).GetValueOrDefault(true))
            .GroupBy(x => (x.Claude.WindowsSession, Readable: x.Line.HasValue))
            .Select(g => new UnnamedClaudes(g.Key.WindowsSession, g.Key.Readable,
                g.Select(x => x.Claude.ProcessId).Distinct().Count(), g.Sum(x => x.Process.PrivateBytes)))
            .OrderByDescending(u => u.Bytes).ToArray();

        return new MemorySnapshot(at, memoryPercent, totalGb, average, groups, top, sessions) { State = state ?? MemoryState.Unknown, Unnamed = unnamed };
    }

    static string ProgramOf(string name) => name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase) + ".exe";

    // The programs that started these processes, most first, at most three: "Deskbar.exe x80, claude.exe x33". A parent that
    // is not in the sample (it exited, or its pid could not be read) is "an ended process", which itself says the starter
    // was short-lived too.
    static string StartedBy(IReadOnlyList<ProcessSample> young, IReadOnlyDictionary<int, ProcessSample> byPid)
    {
        var starters = young
            .GroupBy(p => p.ParentProcessId != 0 && byPid.TryGetValue(p.ParentProcessId, out var parent) && StartedFirst(parent, p)
                    ? ProgramOf(parent.Name) : "an ended process",
                StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Count: g.Count()))
            .OrderByDescending(s => s.Count).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var named = starters.Take(TopStarters).Select(s => $"{s.Name} x{s.Count}");
        return string.Join(", ", starters.Length > TopStarters ? named.Append($"{starters.Length - TopStarters} more") : named);
    }

    // A parent that started AFTER its child is a later process that got the exited parent's pid, which happens most in the
    // very bursts this column is for; such a parent did not start the child. Unknown start times are given the benefit.
    static bool StartedFirst(ProcessSample parent, ProcessSample child) =>
        parent.Started is not { } p || child.Started is not { } c || p <= c;

    static string Cut(string commandLine) => commandLine.Length <= CommandLineLimit ? commandLine : commandLine[..CommandLineLimit];
}
