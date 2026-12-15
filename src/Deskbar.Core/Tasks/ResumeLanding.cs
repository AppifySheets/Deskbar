using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A RESUME THAT NEVER BECOMES A TURN (Deskbar task 9a55bc0f, 2026-12-14).
//
// WHAT HAPPENED. Seven background sessions stopped at the weekly reserve around 19:03Z. At 21:25Z the reserve was over and
// the keeper resumed each with a message (`claude --bg --resume <transcript> ... -- "<message>"`). The resume returned at
// once, so Deskbar wrote "Resumed with the message sent to it." on each task. But in between, the Claude account had been
// switched (started as one account, now signed in to another), and an interactive resume of such a session opens Claude
// Code's own picker before it reads its prompt:
//
//     This session belongs to another account
//     Started as    a@example.com
//     Logged in as  b@example.com (Org)
//     ❯ Exit Claude Code / Change login / Copy to ... and continue / Continue, and don't ask again ...
//
// Only SessionStart fired; no UserPromptSubmit, no turn. `claude agents --json` listed each as status "waiting",
// waitingFor "dialog open", which Deskbar rightly never stops (a dialog may be a question the user is answering), so the
// four wakes after it (a stalled ask, a manager comment, a relay, a deploy notice) all went into an inbox nobody read.
// Nothing reached the bar for an hour, until a person looked at the screens. (`--allow-account-switch` skips the picker
// only with --print, which a background session is not.)
//
// WHAT THIS DOES. A resume that carried a prompt is expected to land: its UserPromptSubmit hook comes within seconds.
// ClaudeSessions.Landing.cs remembers each such resume; once Wait has passed with no turn started since, and the list
// shows the session still there but not working (waiting on a dialog, or idle), it reads the session's screen
// (`claude logs <short id>`) and puts one line on the task naming what the screen waits on, so the user sees why their
// task stalled and what to answer. Said once per resume.
//
// THE SAME FOR A MESSAGE HANDED TO A LIVE WAITER (Deskbar task 02a17107, Deskbar-reports #116). On the same night, at
// 22:11Z, the red-main watch nudges for four tasks went into the inboxes of four LIVE, idle sessions on the server
// IT-PC094. Each session's waiter handed its message over and Claude Code queued it (the transcript's queue-operation
// enqueue), but each sat on the same account picker, so no turn began until another session answered the pickers 26
// minutes later. No resume was involved, so the watch above never looked. Now a hand-over of Deskbar's own message to an
// idle session's live waiter (CommentWaker's Inbox road; for a hosted session, the server's answer that it went into the
// inbox, HostedActSender) is watched the same way, and the line says it was a hand-over (LandingRoad.Handover). On this
// PC the user's own comments keep their own watch (CommentWaker's AwaitPickup), which restarts a background session, and
// the restart's resume is then watched here; a hosted session has no such watch, so every message to it is watched here.
// A hosted session's screen is read on its server (HostedActKind.Screen). The resume line itself stays: the resume DID start; the new line
// says it did not get as far as the message.
public static class ResumeLanding
{
    /// <summary>
    /// How long a resume with a prompt may take to start its turn before Deskbar looks at its screen. A resume's
    /// UserPromptSubmit came within 1 to 3 seconds of the launch in the trace of 2026-12-14 (the keep-warm resume at
    /// 23:53:42 prompted at 23:53:43); two minutes leaves room for a compaction on resume or a slow machine.
    /// </summary>
    public static readonly TimeSpan Wait = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Whether a turn started, or ended, after the resume was issued, in any of the task's sessions: `turns` holds each
    /// session's latest UserPromptSubmit and Stop hook times. Any session, because a resume often brings the conversation
    /// up as a copy under a new id (ClaudeSessions.NoteCopy), whose hooks are recorded under the copy's id. A Stop counts
    /// too: a prompt hook can be lost (a held control pipe) while the turn's Stop still arrives. Compared with the time the
    /// resume was ISSUED: its prompt hook can arrive before the resume's own answer does.
    /// </summary>
    public static bool Landed(DateTimeOffset issuedAt, IEnumerable<DateTimeOffset> turns) =>
        turns.Any(at => at >= issuedAt);

    /// <summary>Whether a resume not landed yet has waited long enough to be looked at, as of when the list was read.</summary>
    public static bool Due(DateTimeOffset issuedAt, DateTimeOffset readAt) => readAt - issuedAt >= Wait;

    /// <summary>
    /// The row to look at when the list says the resume is stuck rather than late, from the rows of the task's sessions:
    /// none of them working, and one running a process but not working (waiting on a dialog first, else idle). None when
    /// any row works (its turn runs; the hook was lost), or no row has a process (ended or process-less rows, which the
    /// keeper's own rules see to, and on which `claude logs` would show nothing current).
    /// </summary>
    public static Maybe<ClaudeAgent> Stuck(IReadOnlyCollection<ClaudeAgent> taskRows) =>
        taskRows.Any(agent => agent.Busy)
            ? Maybe<ClaudeAgent>.None
            : taskRows.Where(agent => agent.HasProcess).OrderByDescending(agent => agent.Waiting).TryFirst();

    /// <summary>The headline Claude Code shows when a session was started under another account.</summary>
    public const string OtherAccount = "This session belongs to another account";

    // CSI sequences (colours, cursor moves, erase-line), OSC sequences (titles, links) and the lone escapes left over.
    static readonly Regex Escapes = new(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(\x07|\x1B\\)|\x1B[@-_]", RegexOptions.CultureInvariant);

    /// <summary>`claude logs` output with its escape sequences taken out, lines and blanks as they were (ScreenDialog).</summary>
    public static string StripEscapes(string screen) => Escapes.Replace(screen, "");

    /// <summary>
    /// `claude logs` output as plain lines: the screen's rows as the terminal shows them (ScreenText, Deskbar task b3d41bb0:
    /// a full-width row runs into the next one with no line break), trailing blanks trimmed, empty rows dropped.
    /// </summary>
    public static IReadOnlyList<string> PlainLines(string screen) =>
        ScreenText.Rows(screen).Where(line => line.Trim().Length > 0).ToList();

    /// <summary>
    /// What the screen waits on, from the last lines of `claude logs`: the account picker by its headline, any other
    /// Claude Code picker by its footer ("enter to confirm"), or nothing recognised (the plain prompt included). Other
    /// pickers are not quoted: Claude Code indents every line of a dialog alike, so its headline cannot be told from its
    /// options reliably, and a wrong quote would mislead more than none.
    /// </summary>
    public static ScreenWait ScreenQuestion(string screen)
    {
        var lines = PlainLines(screen);
        var tail = lines.Skip(Math.Max(0, lines.Count - 25)).ToList();
        return tail.Any(line => line.Contains(OtherAccount, StringComparison.Ordinal)) ? ScreenWait.OtherAccount
            : tail.Any(line => line.Contains("enter to confirm", StringComparison.OrdinalIgnoreCase)) ? ScreenWait.Picker
            : ScreenWait.Unknown;
    }

    /// <summary>The task's thread line for a resume that did not land, by what its screen shows.</summary>
    public static string Note(ScreenWait wait) => Note(wait, LandingRoad.Resume, Maybe<string>.None);

    /// <summary>
    /// The task's thread line for a message that did not land, by the road it took (a resume, or a hand-over to the live
    /// session's waiter) and what its screen shows. <paramref name="machine"/>: the server a hosted session runs on, none
    /// for a session of this PC; the line then says to open it there.
    /// </summary>
    public static string Note(ScreenWait wait, LandingRoad road, Maybe<string> machine)
    {
        var what = road == LandingRoad.Resume
            ? "The resume has not started a turn"
            : "Deskbar's message reached the session, but it has not started a turn";
        var open = machine.TryGetValue(out var server) ? $"Open the session on {server}" : "Open the session (Open Claude)";
        return wait switch
        {
            ScreenWait.OtherAccount => $"{what}: Claude Code is asking which account to use, because this session was started under another Claude account than the one signed in now. {open} and pick Continue (or \"don't ask again\"); the message goes in once that is answered.",
            ScreenWait.Picker => $"{what}: Claude Code is waiting on a question on its screen. {open} and answer it; the message goes in once that is answered.",
            _ => $"{what} after {Wait.TotalMinutes:0} minutes, so the message has not reached the session yet. {open} to see what it is waiting on.",
        };
    }

    // HOSTED SESSIONS (Deskbar task 02a17107). A hosted session's screen is on the server, so the client asks it to read it
    // (HostedActKind.Screen) and the server answers with RoadOf in the act's Road. A road this build does not know (a
    // newer server's) reads as Unknown, which still says the general line.

    /// <summary>A screen's wait as the server writes it in the Screen act's answer.</summary>
    public static string RoadOf(ScreenWait wait) => wait switch
    {
        ScreenWait.OtherAccount => "other-account",
        ScreenWait.Picker => "picker",
        _ => "unknown",
    };

    /// <summary>The screen's wait from the Screen act's answer (RoadOf); anything else is Unknown.</summary>
    public static ScreenWait FromRoad(string road) => road switch
    {
        "other-account" => ScreenWait.OtherAccount,
        "picker" => ScreenWait.Picker,
        _ => ScreenWait.Unknown,
    };

    /// <summary>
    /// Whether a hosted session counts as stuck by its server's latest rows: listed running and not busy. The rows carry no
    /// "waiting on a dialog" (the server's list does, but the row only says Busy), so idle and on a dialog read alike here;
    /// the screen read then tells them apart. A session waiting at its START has its own line already
    /// (HostedStarts.WaitingLine, HostedBook.WaitingProblem), so it is left out.
    /// </summary>
    public static bool HostedStuck(bool running, bool busy, bool waitsAtStart) => running && !busy && !waitsAtStart;
}

/// <summary>How a message that is expected to start a turn reached its session (ResumeLanding.Note).</summary>
public enum LandingRoad
{
    /// <summary>A resume with the message as its prompt (task 9a55bc0f).</summary>
    Resume,
    /// <summary>Into the inbox of a live, idle session, whose waiter hands it over (task 02a17107).</summary>
    Handover,
}

/// <summary>What a stuck resume's screen shows (ResumeLanding.ScreenQuestion).</summary>
public enum ScreenWait
{
    /// <summary>No picker recognised, or the screen could not be read.</summary>
    Unknown,
    /// <summary>A Claude Code picker other than the account one.</summary>
    Picker,
    /// <summary>"This session belongs to another account".</summary>
    OtherAccount,
}
