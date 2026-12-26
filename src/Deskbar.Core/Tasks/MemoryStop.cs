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
//     no such process, Deskbar, a Claude Code process, a system process, a window anywhere in the tree,
//     a member whose start time could not be read, a member Windows does not let Deskbar end.
//   TWO THE USER MAY LIFT, by answering a question that names the pid (Approved reads that answer from the thread):
//     no Claude session started it, it came back after a stop.
//
// The window rule looks at the WHOLE tree, not only the process: a windowless host can sit over a grandchild that owns a
// window the user is looking at, and ending the host takes the window with it. The user closes their own apps.

/// <summary>A stop Deskbar made: which program, under which Claude session, when. Kept for <see cref="MemoryStops.CameBackWithin"/>.</summary>
public sealed record StopRecord(string SessionId, string ProgramName, DateTimeOffset At);

/// <summary>What a passing check hands the App layer: the process, its whole tree (parents first), the tree's private bytes and the owning session if any.</summary>
public sealed record StopPlan(int ProcessId, IReadOnlyList<int> Tree, long Bytes, Maybe<ClaudeOwner> Owner);

/// <summary>Why Windows does not let Deskbar end a process: it runs with the services, for another person signed in, or with more rights.</summary>
public enum EndBlock { Service, OtherSignIn, MoreRights }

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

    // Why a member cannot be ended and what the user can do instead (Deskbar-reports #197, #198: a bare refusal left the
    // investigator with nothing to tell them). A virtual machine's memory is held by a process named vmmem or vmmemWSL, which
    // even an administrator cannot end: only shutting the machine down frees it.
    static string BlockedWords(ProcessSample process, EndBlock block) =>
        $"{Bare(process.Name)} (pid {process.ProcessId}) " + (Bare(process.Name).StartsWith("vmmem", StringComparison.OrdinalIgnoreCase)
            ? "is the memory of a virtual machine (WSL, Docker or Hyper-V), which Deskbar cannot end: the user frees it by shutting that machine down (wsl --shutdown for WSL)"
            : block switch
            {
                EndBlock.Service => "runs as a Windows service or in the background under another account, so Deskbar has no right to end it: an administrator can stop it in services.msc, or in Task Manager run as administrator",
                EndBlock.OtherSignIn => "belongs to someone else signed in on this PC, so Deskbar has no right to end it: they can close it, or an administrator can end it in Task Manager",
                _ => "runs as administrator or under another account, so Deskbar has no right to end it: the user can end it in Task Manager run as administrator",
            });

    static bool Is(ProcessSample process, string name) => Bare(process.Name).Equals(name, StringComparison.OrdinalIgnoreCase);

    // Session ids meet in two lengths (the pty host names only 8 characters), so either may be the prefix of the other.
    static bool SameSession(string a, string b) =>
        a.StartsWith(b, StringComparison.OrdinalIgnoreCase) || b.StartsWith(a, StringComparison.OrdinalIgnoreCase);

    public static Result<StopPlan> Check(
        int processId, IReadOnlyDictionary<int, ProcessSample> byPid, Func<int, Maybe<string>> commandLineOf, TaskBoard board,
        int ownProcessId, bool approved, IReadOnlyList<StopRecord> recent, DateTimeOffset now,
        Func<ProcessSample, Maybe<ClaudeSessionFile>>? sessionFileOf = null, Func<ProcessSample, Maybe<EndBlock>>? endBlockOf = null)
    {
        if (!byPid.TryGetValue(processId, out var process)) return Result.Failure<StopPlan>($"no process {processId}");

        var name = Bare(process.Name);
        var tree = ProcessOwners.Tree(processId, byPid);
        var owner = ProcessOwners.Of(processId, byPid, commandLineOf, board, sessionFileOf);

        // Hard rules first: whatever `approved` says, these hold.
        // Deskbar and claude are checked over the WHOLE tree, like the window: the plan ends every member, so a windowless
        // shell or extension host that merely sits above a claude (or a Deskbar started from a session's shell) must be
        // refused as firmly as the claude itself. The reply names the member found.
        var members = tree.Select(pid => byPid.TryGetValue(pid, out var member) ? member : null).OfType<ProcessSample>().ToArray();
        bool IsDeskbar(ProcessSample p) => p.ProcessId == ownProcessId || Bare(p.Name).StartsWith("Deskbar", StringComparison.OrdinalIgnoreCase);
        // StartsWith, not equality: the installed copy runs as "Deskbar-2.6.169-win-x64", named after its version.

        // "Deskbar itself" is the app running this check. Any other process of that name is a second copy or, far more often,
        // the `deskbar ctl claude-hold` client every live session keeps under it: refused too (ending it cuts the session off
        // from Deskbar), but never called the app.
        string DeskbarWords(ProcessSample p) => p.ProcessId == ownProcessId ? "Deskbar itself" : "a Deskbar process";

        if (IsDeskbar(process)) return Result.Failure<StopPlan>($"that is {DeskbarWords(process)}");
        // claude before a Deskbar further down: because of that client, asking about Deskbar first gave every live session,
        // its pty host and the shared daemon the reason "has Deskbar itself under it" (Deskbar-reports #208).
        if (members.FirstOrDefault(p => Is(p, "claude")) is { } claude)
            return Result.Failure<StopPlan>(claude.ProcessId == processId
                ? "that is a Claude Code process: closing a session is task close --stop-claude, the user's choice"
                : $"{name} has a Claude Code process under it: closing a session is task close --stop-claude, the user's choice");
        // The app's own process first, so a tree holding both the app and a client names the app.
        if (members.Where(IsDeskbar).OrderByDescending(p => p.ProcessId == ownProcessId).FirstOrDefault() is { } deskbar)
            return Result.Failure<StopPlan>($"{name} has {DeskbarWords(deskbar)} under it");
        if (SystemNames.Contains(name) || processId <= 4) return Result.Failure<StopPlan>($"{name} is a system process");
        if (members.Any(member => member.OwnsVisibleWindow))
            return Result.Failure<StopPlan>($"{name} (or a process under it) has a window: the user closes their own apps");

        // A member whose start time could not be read cannot be stopped: the adapter ends each process only after matching
        // its start time against this snapshot (a reused pid must never be ended), and with none to match it always refuses.
        // Refusing here, as a hard rule, keeps the snapshot from labelling as "needs approval" something no approval can stop.
        if (members.FirstOrDefault(p => p.Started is null) is { } unread)
            return Result.Failure<StopPlan>($"{Bare(unread.Name)} (pid {unread.ProcessId}) has no readable start time, so it cannot be stopped safely");

        // Nor can one Windows does not let Deskbar end, whatever the user answers here: say why, and how they can do it.
        // Asked member by member and only now, because each answer opens the process.
        var blocked = members
            .Select(member => (Member: member, Block: endBlockOf?.Invoke(member) ?? Maybe<EndBlock>.None))
            .FirstOrDefault(x => x.Block.HasValue);
        if (blocked.Block.HasValue) return Result.Failure<StopPlan>(BlockedWords(blocked.Member, blocked.Block.Value));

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
    /// True when the latest question on the investigation task, whoever asked, is the investigator's own (a comment by
    /// <paramref name="investigatorSessionId"/>), names the pid as a whole word, and the USER wrote a later comment. Settled
    /// or not does not matter: the wake guidance has a session run `task answered` once a reply settles its question, and an
    /// investigator that answers first and stops second must still be approved. Taking the latest asking comment of any
    /// author means a later ask by Deskbar or the manager supersedes the investigator's, so an answer to that one is no
    /// approval. The user's comment has no session id and is not marked FromClaude (`task comment` run inside a session is
    /// stored with no session id too, and without that mark the investigator could approve its own stop), or it is a reply
    /// the manager relayed (<see cref="IsUsersReply"/>).
    /// </summary>
    public static bool Approved(TaskItem investigation, int processId, string investigatorSessionId)
    {
        var latestAsk = investigation.Comments.Where(c => c.Asks).OrderBy(c => c.At).LastOrDefault();
        return latestAsk is not null
            && latestAsk.BySession
            && SameSession(latestAsk.SessionId.Value, investigatorSessionId)
            && Regex.IsMatch(latestAsk.Markdown, $@"\b{processId}\b")
            && investigation.Comments.Any(c => c.At > latestAsk.At && IsUsersReply(c));
    }

    // The user's reply: a comment with no session id that is not marked FromClaude (the investigator's own `task comment` is
    // marked, whatever flags it types: ControlArguments.WithCaller and RemoteControl's by-id comment arm), or one the MANAGER
    // relayed for him (ManagerSession.RelaysUser: "The user says: ..."), since the user answers on the phone through the
    // manager and asked for exactly that road. A plain manager comment, one that does not open with the relay marker, is the
    // manager's own words and counts for nothing. The investigator cannot write as the manager: that author is the manager
    // folder's alone (RemoteControl.Tasks).
    // Internal: RunningChanges.RepliedSinceDeploy (task b6c34eb5) counts the user's words after a deploy by the same rule.
    internal static bool IsUsersReply(TaskComment comment) =>
        (comment.SessionId.HasNoValue && !comment.FromClaude) || (comment.ByManager && ManagerSession.RelaysUser(comment.Markdown));
}
