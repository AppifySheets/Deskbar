using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE STOP GUARD (spec 2026-12-05-memory-investigator-design.md, section 4, `memory stop <pid>` and "Approved stops").
//
// This decides which processes on the user's real machine Deskbar may end for the memory investigator, so it is pure and
// takes everything as values: the process list, the command lines, the board, the clock and the recent stops. The App layer
// only calls Check and, when it says yes, ends the tree.
//
// Two kinds of refusal, in this order, and the order is the words the session reads:
//
//   HARD RULES, which nothing lifts, not even `--approved`:
//     no such process, Deskbar itself, a Claude Code process, a system process, a window anywhere in the tree.
//   TWO THE USER MAY LIFT, by answering a question that names the pid (Approved reads that answer from the thread):
//     no Claude session started it, it came back after a stop.
//
// The window rule looks at the WHOLE tree, not only the process: a windowless host can sit over a grandchild that owns a
// window the user is looking at, and ending the host takes the window with it. The user closes their own apps.

/// <summary>A stop Deskbar made: which program, under which Claude session, when. Kept for <see cref="MemoryStops.CameBackWithin"/>.</summary>
public sealed record StopRecord(string SessionId, string ProgramName, DateTimeOffset At);

/// <summary>What a passing check hands the App layer: the process, its whole tree (parents first), the tree's private bytes and the owning session if any.</summary>
public sealed record StopPlan(int ProcessId, IReadOnlyList<int> Tree, long Bytes, Maybe<ClaudeOwner> Owner);

public static class MemoryStops
{
    /// <summary>A program stopped under a session and started again by that session within this long "came back": ending it frees nothing, so the user is asked.</summary>
    public static readonly TimeSpan CameBackWithin = TimeSpan.FromMinutes(30);

    // Windows' own and the user's shell. Names without ".exe", compared case-insensitively. Ending any of these signs the
    // user out, blanks the screen or blue-screens the machine.
    static readonly IReadOnlySet<string> SystemNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression", "smss", "csrss", "wininit", "winlogon", "services", "lsass",
        "svchost", "dwm", "fontdrvhost", "explorer", "spoolsv", "MsMpEng", "sihost", "ctfmon", "taskhostw", "RuntimeBroker",
        "conhost", "audiodg", "SearchIndexer", "StartMenuExperienceHost", "ShellExperienceHost", "WmiPrvSE", "LogonUI",
    };

    static string Bare(string name) => name.Replace(".exe", "", StringComparison.OrdinalIgnoreCase);

    static bool Is(ProcessSample process, string name) => Bare(process.Name).Equals(name, StringComparison.OrdinalIgnoreCase);

    // Session ids meet in two lengths (the pty host names only 8 characters), so either may be the prefix of the other.
    static bool SameSession(string a, string b) =>
        a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);

    public static Result<StopPlan> Check(
        int processId, IReadOnlyDictionary<int, ProcessSample> byPid, Func<int, Maybe<string>> commandLineOf, TaskBoard board,
        int ownProcessId, bool approved, IReadOnlyList<StopRecord> recent, DateTimeOffset now)
    {
        if (!byPid.TryGetValue(processId, out var process)) return Result.Failure<StopPlan>($"no process {processId}");

        var name = Bare(process.Name);
        var tree = ProcessOwners.Tree(processId, byPid);
        var owner = ProcessOwners.Of(processId, byPid, commandLineOf, board);

        // Hard rules first: whatever `approved` says, these hold.
        if (processId == ownProcessId || Is(process, "Deskbar")) return Result.Failure<StopPlan>("that is Deskbar itself");
        if (Is(process, "claude"))
            return Result.Failure<StopPlan>("that is a Claude Code process: closing a session is task close --stop-claude, the user's choice");
        if (SystemNames.Contains(name) || processId <= 4) return Result.Failure<StopPlan>($"{name} is a system process");
        if (tree.Any(pid => byPid.TryGetValue(pid, out var member) && member.OwnsVisibleWindow))
            return Result.Failure<StopPlan>($"{name} (or a process under it) has a window: the user closes their own apps");

        // The two the user may lift. With approval neither is asked.
        if (!approved)
        {
            if (owner.HasNoValue) return Result.Failure<StopPlan>($"no Claude session started {name}: ask the user, then use --approved");

            var cameBack = recent
                .Where(r => Bare(r.ProgramName).Equals(name, StringComparison.OrdinalIgnoreCase)
                    && SameSession(r.SessionId, owner.Value.SessionId)
                    && now - r.At <= CameBackWithin)
                .OrderByDescending(r => r.At).FirstOrDefault();
            if (cameBack is not null)
                return Result.Failure<StopPlan>($"{name} came back after a stop at {cameBack.At.ToLocalTime():HH:mm}: ask the user, then use --approved");
        }

        var bytes = tree.Sum(pid => byPid.TryGetValue(pid, out var member) ? member.PrivateBytes : 0);
        return new StopPlan(processId, tree, bytes, owner);
    }

    /// <summary>
    /// True when the investigation task's latest question by Claude names the pid as a whole word and the user wrote a later
    /// entry. Only the latest asking entry counts, so an old question that named the pid cannot approve a new stop, and a
    /// reply written before the question is no answer.
    /// </summary>
    public static bool Approved(TaskItem investigation, int processId)
    {
        var latestAsk = investigation.Comments.Where(c => c.Asks && c.SessionId.HasValue && !c.ByDeskbar).OrderBy(c => c.At).LastOrDefault();
        return latestAsk is not null
            && Regex.IsMatch(latestAsk.Markdown, $@"\b{processId}\b")
            && investigation.Comments.Any(c => c.SessionId.HasNoValue && c.At > latestAsk.At);
    }
}
