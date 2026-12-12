using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// THE SERVER'S LOAD REPORT, the parts that are plain arithmetic (docs/superpowers/specs/2026-12-12-server-first-placement-
// design.md, "Host info and the load report (PR 2)"). The sender (HostLoadReporter in Deskbar.Hosting) collects readings
// and counts Claude's processes; what those turn into on the wire is decided here, where a unit test can reach it on any
// OS. Nothing here reads the machine.

// One reading of a host's load, what both a Windows host (PDH and GlobalMemoryStatusEx, Deskbar.Windows' SystemStats) and a
// Linux host (/proc) can give. Cpu and Disk are percents (0..100); Disk is the active time of the busiest disk. Memory in
// bytes. Steal is the CPU steal percent where the OS reports one (a VPS on Linux), else null.
public sealed record LoadReading(double Cpu, long MemoryUsed, long MemoryTotal, double Disk, double? Steal);

// Where a host's readings come from: one a second, raised on whatever thread the source uses (a subscriber that touches UI
// hops off itself). The Windows app hands in SystemStats; the Linux host (step 5) will hand in its /proc reader.
public interface ILoadReadings
{
    IObservable<LoadReading> Readings { get; }
}

// One `claude` process as the reader found it: its command line (null when it could not be read) and its private memory.
public sealed record ClaudeProcess(string? CommandLine, long PrivateBytes);

// How many Claude sessions a host runs and what all of Claude's processes there hold in private memory.
public sealed record ClaudeTally(int Sessions, long Memory)
{
    public static readonly ClaudeTally None = new(0, 0);
}

public static class ClaudeProcesses
{
    // NOT EVERY `claude` PROCESS IS A SESSION. Measured on Petre's PC on 2026-12-13 with about thirty sessions running: one
    // `claude daemon run` (the background supervisor), one `claude --bg-pty-host <pipe>` per background session (about 110
    // MB each, the terminal the session runs in), and the sessions themselves (`--session-id ...`, `--resume ...`, 300 to
    // 550 MB each). Counting processes would have reported about sixty sessions. The helpers and the short-lived commands
    // Deskbar itself runs (`claude agents` every poll, `claude attach` from Open Claude, `claude stop`, `claude --version`,
    // one-shot `-p` runs) are not sessions; everything else is. A process
    // whose command line could not be read counts as a session: overcounting can only make a server refuse a start it could
    // have taken, which the client retries, where undercounting would let the cap be passed.
    static readonly IReadOnlySet<string> NotSessions = new HashSet<string>(StringComparer.Ordinal)
    {
        "daemon", "agents", "attach", "stop", "mcp", "update", "doctor", "config", "install", "plugin", "--version", "-v", "--help",
        "-h",
    };

    // A one-shot run (`claude -p "..."`, a script's or a hook's) answers and exits; it is not a session anyone works in.
    static readonly IReadOnlySet<string> OneShot = new HashSet<string>(StringComparer.Ordinal) { "-p", "--print" };

    // A quoted token or a run of non-space characters: enough to find the arguments after the executable, quoted or not.
    static readonly Regex Token = new("\"[^\"]*\"|\\S+", RegexOptions.Compiled);

    /// <summary>Whether a `claude` process with this command line is a session (see NotSessions above).</summary>
    public static bool IsSession(string? commandLine)
    {
        if (commandLine is null) return true;
        var args = Token.Matches(commandLine).Select(m => m.Value.Trim('"')).Skip(1).ToList();
        return !args.Contains("--bg-pty-host") && !args.Any(OneShot.Contains) && !(args.Count > 0 && NotSessions.Contains(args[0]));
    }

    /// <summary>
    /// The sessions among the processes, and the private memory of ALL of them: a session's terminal host and the daemon are
    /// part of what running sessions costs the machine, so the memory counts them where the session count does not.
    /// </summary>
    public static ClaudeTally Tally(IEnumerable<ClaudeProcess> processes) =>
        processes.Aggregate(ClaudeTally.None, (tally, p) =>
            new ClaudeTally(tally.Sessions + (IsSession(p.CommandLine) ? 1 : 0), tally.Memory + Math.Max(0, p.PrivateBytes)));
}

public static class HostLoadReport
{
    /// <summary>
    /// The report from the readings since the last one: CPU, disk and steal averaged over them (the spec's "averaged over its
    /// busy window": a single second would make a 15 s report jump with every spike), memory from the newest reading (bytes
    /// in use now is what a placement decision wants). None with no reading at all, so a host whose counters do not work
    /// sends nothing rather than a report of zeros, and the client keeps showing it as not reporting.
    /// </summary>
    public static Maybe<HostLoad> Of(IReadOnlyList<LoadReading> readings, ClaudeTally claude, int working, int cap, Maybe<string> busy,
        DateTimeOffset at)
    {
        if (readings.Count == 0) return Maybe<HostLoad>.None;
        var newest = readings[^1];
        var steals = readings.Where(r => r.Steal.HasValue).Select(r => r.Steal!.Value).ToList();
        return new HostLoad(
            Cpu: Percent(readings.Average(r => r.Cpu)),
            MemoryUsed: Math.Max(0, newest.MemoryUsed),
            MemoryTotal: Math.Max(0, newest.MemoryTotal),
            Disk: Percent(readings.Average(r => r.Disk)),
            Steal: steals.Count == 0 ? null : Percent(steals.Average()),
            ClaudeSessions: claude.Sessions,
            ClaudeMemory: claude.Memory,
            Cap: cap,
            Busy: busy.GetValueOrDefault(),
            At: at) { ClaudeWorking = Math.Max(0, working) };
    }

    // A percent the wire can carry: finite, 0..100, one decimal (the client shows whole numbers; the decimal keeps an
    // average honest without sending fifteen digits of noise).
    static double Percent(double value) => Math.Round(Math.Clamp(double.IsFinite(value) ? value : 0, 0, 100), 1);
}
