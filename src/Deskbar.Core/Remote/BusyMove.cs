using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// A PAUSED SESSION MOVES TO A MACHINE WITH ROOM (Deskbar task 06a12c6c). Petre, 2026-12-14: "sessions should be allowed to
// move back and forth between pcs if their resource availability changes", and his pick of the three ways offered: "move
// paused sessions automatically".
//
// What was there: a NEW start goes to whichever machine has room (SessionPlacement), and "Restart on" moves a session by
// hand (SessionMove, the App's SessionMover). A session that already ran stayed where it was: when its machine got busy the
// busy hold (BusyPause) asked it to finish its step and wait, and it waited for that machine to calm down even while the
// other machine sat idle.
//
// What this adds: a task whose session WAITS OUT A BUSY MACHINE (its line is BusyPause.Line, or BusyPause.ReapLine for a
// command Claude Code stopped for low memory) is moved to a machine placement would pick for a new start right now, and
// resumed there with a message telling it to carry on. Both ways: this PC to a server, a server to another server or to
// this PC. The rules, each one enforced by the code named:
//   * ONLY A SESSION THAT IS WAITING. The line is written only after the paused turn ENDED (BusyPause's Mark), so a move
//     never cuts a turn off; SessionMover's own "in a turn" refusal stays as the last guard. (Waiting, here.)
//   * ONLY AN UNPINNED TASK. A task pinned with `--on`, or a repo with a run-on word, was put on its machine by someone on
//     purpose (HostedStarts.RoomFor checks the wanted place is auto). An automatic move does NOT pin the task where it went
//     (a "Restart on" by hand does), so its later sessions are still placed afresh.
//   * NEVER WITH HIS TERMINAL OPEN on the task, nor inside a keep-warm round (ClaudeSessions.WaitingOutBusy).
//   * NEVER OVER WORK STILL RUNNING: a session on this PC with a background command, a Monitor or a subagent of its own keeps
//     its place, because the move ends its process (ClaudeSessions.RunsInBackground, Deskbar-reports #173).
//   * NOT TO A MACHINE THAT CANNOT BUILD THE REPOSITORY: one without the credentials its NuGet.Config reads from the
//     environment (BuildNeeds, SessionMover.CannotBuild, the same report). Refused quietly, as unpushed work is.
//   * THE TARGET is placement's own answer for an auto start (SessionPlacement.Place, not clicked), with the machine the
//     session is on skipped: a server with room, most free memory first, or this PC when it is under its overflow line and
//     would launch at once. Placement's "wait" means nowhere has room, and the session keeps waiting where it is. (TargetOf.)
//   * NO PING-PONG. One automatic move under way at a time, and a task tried at most once per Cooldown, whether the move
//     went or was refused (SessionMover.DueBusyMoves). A session with work not on origin is refused by the move's own
//     check, quietly (the thread is not told every Cooldown), and waits out the busy machine as before.
//
// A WAKE WAITING FOR A SLOT MOVES TOO (Deskbar task b34d2279, 2026-12-20). Petre's screenshot showed ten tasks under
// "Waiting for a slot" with the note "when there's plenty of resources, including on the remote". A new start already
// overflowed to a server with room, and a session waiting out a busy machine moved (above), but a WAKE of a session that
// already ran here (a merge's news, a carry-on, a stall ask) waited for one of this PC's slots under the cap on running
// sessions, however idle the server was: CommentWaker holds it, and nothing asked placement. Now a task whose wake waits
// for a free slot (TaskService.WaitsForSlot, ClaudeSessions.WaitingForSlot) moves the same way, by the same rules, with
// Why.Slot instead of Why.Busy for the words. Only from THIS PC (a hosted session's wake never waits for this PC's cap,
// CommentWaker.StartsTurn), never one the usage holds (a server spends the same account, so moving it frees nothing), and
// never one he held by hand.
//
// A PURE CLASS: the App's SessionMover asks it, HostedStarts.RoomFor feeds it placement's answer.
public static class BusyMove
{
    /// <summary>
    /// Why an automatic move happens: the session waits out a busy machine (BusyPause), or its wake waits for a free slot
    /// under this PC's cap on running sessions (Deskbar task b34d2279). Only the words differ.
    /// </summary>
    public enum Why
    {
        Busy,
        Slot,
    }

    /// <summary>How long after an automatic move of a task (made or refused) the next one may be tried.</summary>
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(30);

    /// <summary>How often the waiting sessions are looked at.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether a task's status line says its session waits out a busy machine after its turn ended: BusyPause's Line (the
    /// soft pause) or ReapLine (a command Claude Code stopped for low memory). Never CarryOnLine: that session was told to
    /// go on already.
    /// </summary>
    public static bool Waiting(string statusLine) =>
        statusLine.StartsWith(BusyPause.Line, StringComparison.Ordinal)
        || statusLine.StartsWith(BusyPause.ReapLine, StringComparison.Ordinal);

    /// <summary>Whether a task tried at <paramref name="lastTried"/> may be tried again at <paramref name="now"/>.</summary>
    public static bool Due(Maybe<DateTimeOffset> lastTried, DateTimeOffset now) =>
        lastTried.Map(at => now - at >= Cooldown).GetValueOrDefault(true);

    /// <summary>
    /// The servers placement must not pick for a session on <paramref name="from"/>: the server it runs on, for good (it is
    /// the busy one), and those in <paramref name="cannotBuild"/>, which lack what its repository's packages need (BuildNeeds),
    /// so another server with room is picked instead of the same one again.
    /// </summary>
    public static IReadOnlyDictionary<Guid, DateTimeOffset> Skipping(Maybe<Guid> from, IEnumerable<Guid>? cannotBuild = null) =>
        (cannotBuild ?? []).Concat(from.Match(id => new[] { id }, () => [])).Distinct().ToDictionary(id => id, _ => DateTimeOffset.MaxValue);

    /// <summary>
    /// How long a server found unable to build a task's repository is left out for that task. Then it is asked again: its
    /// person may have set the variables since.
    /// </summary>
    public static readonly TimeSpan CannotBuildFor = TimeSpan.FromHours(2);

    /// <summary>
    /// Where a session on <paramref name="from"/> (none: this PC) goes, from placement's answer for an auto start: a server
    /// that takes a moved session (LinkFeatures.SessionMove) and is not the one it runs on, or this PC for a session on a
    /// server. None when placement says wait, or names the machine the session is on already.
    /// </summary>
    public static Maybe<MoveTarget> TargetOf(Placed placed, Maybe<Guid> from, IReadOnlyList<ServerLink> servers) =>
        placed switch
        {
            Placed.Server(var id, _) when !(from.HasValue && from.Value == id) =>
                servers.TryFirst(s => s.Id == id && s.Offers(LinkFeatures.SessionMove))
                    .Map(s => new MoveTarget(SessionPlacement.NameOf(s), s.Id, SessionMove.PinFor(s, servers))),
            Placed.Here when from.HasValue => SessionMove.HereTarget,
            _ => Maybe<MoveTarget>.None,
        };

    /// <summary>The line the task carries while its session moves (BusyPause no longer reads it as waiting).</summary>
    public static string MovingLine(string to) => $"Moving to {to}, which has room";

    /// <summary>The line the task carries once its session was handed to the target.</summary>
    public static string MovedLine(string to) => $"Moved to {to}, which had room";

    /// <summary>How the resume message names the move (SessionMove.ResumeMessage's <c>how</c>).</summary>
    public static string How(string from, string to, Why why = Why.Busy) =>
        why == Why.Slot
            ? $"by itself: a message for you was waiting for a free session slot on {from}, and {to} has room, so you do not need to wait any more"
            : $"by itself: you were waiting for {from} to calm down, and {to} has room, so you do not need to wait any more";

    // A MOVED SESSION GOES BACK WHEN THE NEW MACHINE CANNOT DO THE WORK (Deskbar-reports #173; Petre, 2026-12-21: "let's have it
    // move it back if there's a problem"). BuildNeeds stops the moves Deskbar can tell will fail, but not a missing tool, an
    // expired login or a network the server is not on: only the session meets those. A session STARTED on a server reads how to
    // come back (ClaudeStart.OnServerLine); one moved there by itself did not, so in the report it filed a problem and split
    // off a subtask instead. The command is a session's own `task restart`, which pins the task to where it goes, so the
    // next automatic move does not take it away again.
    /// <summary>
    /// What a session Deskbar moved to a server by itself is told about going back. <paramref name="back"/>: the server it
    /// came from, none for the PC that keeps the task list.
    /// </summary>
    public static string GoBackLine(Guid taskId, string to, Maybe<string> back) =>
        $"If {to} turns out unable to do this work (packages do not restore, a tool, a login or a network is missing), do not work " +
        $"around it and do not park the task: commit and push what you have, run deskbar task restart {taskId} " +
        $"--on {back.Match(name => $"\"{name}\"", () => SessionHosting.Here)} --after-turn, and end your turn. Deskbar moves this " +
        "conversation back to where it came from, and the task stays there.";

    /// <summary>The thread line once the session was handed to the target.</summary>
    public static string MovedNote(string session, string from, string to, Why why = Why.Busy) =>
        (why == Why.Slot
            ? $"Every session slot on {from} was taken and {to} has room, so Deskbar moved session {session} there with its conversation, and it carries on. "
            : $"{from} was busy and {to} has room, so Deskbar moved session {session} there with its conversation, and it carries on. ") +
        "The task is not pinned to it: its later sessions start wherever there is room.";
}
