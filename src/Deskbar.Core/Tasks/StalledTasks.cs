using System.Collections.Immutable;

namespace Deskbar.Core.Tasks;

// STALLED CLAUDE TASKS COME BACK TO PETRE. Spec: docs/superpowers/specs/2026-11-23-stalled-claude-tasks-design.md.
//
// WHY. Ruling 57 took Claude's tasks off the bar: the bar lists only tasks assigned to Petre, and a session's task is
// Claude's while it works. It came back only when the session ran `task ask` or `task done`, and sessions often stop
// without either. On 2026-11-23, 13 of the 14 open Claude tasks had a session sitting idle at the prompt, most with a
// status line that already said the next move was his ("PR #442 green, ready to merge"), and none was on the bar.
// Petre: "i want the tasks that haven't had any progress from claude and are still open to reappear for me to act upon".
//
// THE SIGNAL is Claude Code's own list of sessions (`claude agents --json`), which ClaudeSessions already reads every
// 15 seconds: every row, VS Code tabs included, says busy or idle. The caller passes two sets: every session listed
// BUSY, which keeps a task with Claude and restarts its clock, and the busy sessions listed long enough for busy to mean
// it (WORKING, see BusyGrace), which alone take a task back. Two sets because the grace guards only the take-back: right
// after a Deskbar restart every session is inside it, and a busy one must still not be handed back (final review,
// Important 1). A session missing from the list is simply not busy, so a task whose session has gone counts as quiet.
//
// THE RULE, per open task that is In progress and has sessions (Petre's own notes are never touched):
//   * working (any of its sessions is in the set): LastBusy becomes now.
//   * quiet since = the later of LastBusy and the task's UpdatedAt, so a status line or a comment counts as progress.
//     A task with no LastBusy (the first poll after Deskbar started) is measured from UpdatedAt alone, so a restart does
//     not hold back a task that has been quiet for an hour. A task seen busy is measured from then, so a session that
//     worked for an hour without touching its task is not handed back the moment it goes idle.
//   * Claude's, not working, quiet for After or longer, and not asked yet: its session is ASKED first (Nudge, below).
//   * asked, and nothing on the task has changed since (no status line, comment, ask or done; LastWord), no session
//     working on it, and Answer has passed since the ask: handed back (TaskBoard.HandBack).
//   * handed back, still Petre's, and working again: taken back (TaskBoard.TakeBack).
//   * handed back, still Petre's, and its latest session waiting its turn (turnHeld: the keeper itself will resume it,
//     or it waits for the reserve's carry-on): taken back too, UpdatedAt unchanged, to wait its turn (task 5c939199).
// Everything else is left alone, and a step that changes nothing returns the SAME board, so the caller saves nothing.
//
// ASK THE SESSION BEFORE HANDING BACK (task 8710ac09). Petre, 2026-11-26: "i think what it should do is notify the session
// and if the session is still not responding, then ask the task to wait on me ... otherwise, it's just a session that's
// waiting for something else, not me necessarily". A quiet task used to come to him after 15 minutes on the assumption
// that its session was waiting on HIM, when it was as often waiting on CI, a background job or another session. So a
// quiet task's session is asked first (TaskService.StalledNudges, delivered on a comment's roads by the app's
// CommentWaker, SessionBriefing.StalledNudge): ask the user if the next move is theirs, say what it waits on in the
// status line if it is something else, `task done` once its merged change is deployed (SessionBriefing's order). Any change to the task after the ask is
// the answer, and the 15-minute clock starts again from it. Only a session that says nothing within Answer is taken to be
// waiting on Petre. Waking up and stopping without a word is not an answer: busy after the ask holds the hand-back off
// while it lasts, and does not cancel it. A session that cannot be reached at all is handed back at once
// (TaskService.NudgeUndelivered).
//
// A WENT-QUIET TASK WHOSE SESSION WAITS ITS TURN IS CLAUDE'S AGAIN (task 5c939199, 2026-11-30). Every claude process was
// killed at 23:15 the night before; after two Deskbar restarts in the morning, 19 of the 24 tasks under "Went quiet" had
// no live session, and the keeper had every one of them queued to resume while the usage pace let one session run. Petre:
// "they probably went quiet because their sessions were killed", "deskbar can attach a session to a went quiet session
// when it's the turn of that session", "so that not all tasks have sessions attached". The keeper already resumes a
// handed-back task's session in its turn (SessionKeeper.Plan does not look at the assignee), and the rule above takes the
// task back once that session works. What was wrong is where the task waited meanwhile: with Petre, under Went quiet, as
// if he had to do something. So a handed-back task whose latest session waits its turn (turnHeld: the keeper's own
// queue or the resume it has in flight, the keeper's restart after a usage limit, or the reserve's carry-on) is taken
// back at once: it is Claude's, it waits in the Claude tab ("Waiting for a slot" while Deskbar's own "Waits to resume"
// line stands, else Idle), and the keeper resumes it in turn. Its UpdatedAt stays, so its place in the keeper's queue
// stays too, and no session is resumed sooner than before. turnHeld is narrower than limitHeld on purpose (review of
// the branch): a click's wake (Open Claude, Compact) is Petre opening the session, and the settle window after a restart
// covers sessions that come back by themselves or that the keeper never steps, so neither takes a task away from him.
// If it goes quiet again after its resume, it is asked as any task is.
//
// THIS IS A PURE FUNCTION: the clocks (LastBusy, Nudged, Heard) come in, "now" comes in, the next clocks go out.
// TaskService keeps them in memory between polls; nothing about them is written to disk, because UpdatedAt already stands
// in for the quiet clock after a restart, and a restart that forgets an ask only means the session is asked again.
public static class StalledTasks
{
    /// <summary>How long a Claude task may sit with no session working on it before it is handed back to Petre.</summary>
    public static readonly TimeSpan After = TimeSpan.FromMinutes(15);

    /// <summary>
    /// How long a session must have been listed before its busy counts: a session just resumed reports busy for up to
    /// 30 seconds while idle (measured, ClaudeAgents), and that must not take a task back.
    /// </summary>
    public static readonly TimeSpan BusyGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a session has to answer Deskbar's ask (see the header) before its quiet task is handed back to Petre. A
    /// woken session is busy within seconds and answers in one short turn; five minutes leaves room for a resume.
    /// </summary>
    public static readonly TimeSpan Answer = TimeSpan.FromMinutes(5);

    /// <param name="busy">Every session the list shows busy now. Keeps a task with Claude and restarts its clock.</param>
    /// <param name="working">The busy sessions listed for at least <see cref="BusyGrace"/>. Only these take a task back.</param>
    /// <param name="nudged">When each quiet task's session was asked (the previous step's <see cref="StalledStep.Nudged"/>).</param>
    /// <param name="heard">
    /// When a session last set each task's status line, even to the line it already had (TaskService.SetStatusLine): the
    /// same line again changes nothing on the board, yet it is a session answering the ask with "still waiting on CI".
    /// </param>
    /// <param name="following">
    /// The tasks whose merge Deskbar's repository watch is following (RepoWatchState.Following, Deskbar task c8e6967d,
    /// spec docs/superpowers/specs/2026-11-27-repo-watcher-design.md). Such a task is quiet ON PURPOSE: its session was told
    /// not to wait on the merge commit's runs in a loop, and Deskbar nudges it when they finish. Asking it whether it waits
    /// on Petre, or handing it back after the ask, would be noise; it is excluded from both. Only in memory: after a restart
    /// the follow is gone and so is this exception, and the ask reaches the session within 15 minutes.
    /// </param>
    /// <param name="limitHeld">
    /// The sessions stopped on a usage limit whose reset (plus SessionKeeper.LimitMargin) is still ahead (ClaudeSessions,
    /// A4 of the limit-resume fix). A task whose LATEST session is one of them is waiting for the limit, which its status
    /// line already says (ClaudeSessions.NoteLimits): it is neither asked nor handed back, an ask already standing for it
    /// is dropped, and its quiet clock is held at now, so it gets a fresh StalledTasks.After once the limit lifts and the
    /// keeper has woken it. Measured on 2026-11-28: the ask went to limit-stopped sessions every 15 minutes all through
    /// the limit, each refused resume wrote two lines on the task, and those lines restarted the clock for the next ask.
    /// </param>
    /// <param name="turnHeld">
    /// The sessions whose resume the keeper itself will make in turn, or that wait for the reserve's carry-on (task
    /// 5c939199, ClaudeSessions.KeeperOwedSessions with turnOnly). A handed-back task whose latest session is one of them
    /// goes back to Claude to wait its turn (StalledStep.WaitsItsTurn). Held like limitHeld too.
    /// </param>
    /// <param name="holdAsks">
    /// The cap on running task sessions is reached (ClaudeSessions.AtCap; C3 of the limit-resume fix). No ask is sent and,
    /// unless handBackAtCap says otherwise, no task is handed back this poll: an ask now could only wait in a dead
    /// session's inbox, nobody would answer it, and the task would come to the user five minutes later for no reason of
    /// its own. Asks already standing keep standing, and the next poll under the cap decides as usual.
    /// </param>
    /// <param name="handBackAtCap">
    /// The usage pace, not the plain setting, holds the slots (UsagePace, step 3 of
    /// docs/superpowers/specs/2026-11-29-usage-pacing-design.md, section 4), which can last hours. Then, with holdAsks, a
    /// task quiet for After is handed straight back to Petre instead of waiting unseen for a slot (it costs nothing), and
    /// an ask already standing is handed back after its Answer as usual.
    /// </param>
    public static StalledStep Step(TaskBoard board, IReadOnlySet<string> busy, IReadOnlySet<string> working,
        ImmutableDictionary<Guid, DateTimeOffset> lastBusy, DateTimeOffset now,
        ImmutableDictionary<Guid, DateTimeOffset>? nudged = null, IReadOnlyDictionary<Guid, DateTimeOffset>? heard = null,
        IReadOnlySet<Guid>? following = null, IReadOnlySet<string>? limitHeld = null, bool holdAsks = false, bool handBackAtCap = false,
        IReadOnlySet<string>? turnHeld = null)
    {
        var turn = turnHeld ?? new HashSet<string>();
        // A session waiting its turn (turnHeld, task 5c939199) is held too: the app's limitHeld always holds it already, and
        // a caller passing turnHeld alone must not see the task it takes back asked in the next poll.
        var held = (limitHeld ?? new HashSet<string>()).Union(turn).ToHashSet();
        // Quiet on purpose, so neither asked nor handed back: a task whose merge the repository watch follows, and one whose
        // deploy Deskbar checks itself with a live recipe (Deskbar task 30a1e404, DeployRecipe.cs): its session handed the
        // check over and stopped, and asking it whether it waits on the user would wake it for nothing. Read from the
        // board, so a recipe that matches or is dropped puts the task back under the usual rule at once.
        var followed = (following ?? new HashSet<Guid>())
            .Union(board.Tasks.Where(t => t.IsOpen && t.HasLiveRecipe).Select(t => t.Id))
            .ToHashSet();
        var said = heard ?? ImmutableDictionary<Guid, DateTimeOffset>.Empty;
        var watched = board.Tasks.Where(t => t is { IsOpen: true, Status: TaskStatus.InProgress, IsClaudes: true }).ToArray();
        // The tasks waiting for the usage limit (see limitHeld): their latest session is held by it.
        var waitingForLimit = watched
            .Where(t => t.Sessions.Count > 0 && held.Contains(t.Sessions.MaxBy(s => s.Joined)!.Id))
            .Select(t => t.Id).ToHashSet();
        var asked = (nudged ?? ImmutableDictionary<Guid, DateTimeOffset>.Empty).RemoveRange(waitingForLimit);
        // Only LIVE entries count: a session that moved to another task (Join, Create) leaves an ended entry with the same
        // id on the old one, and its work there is not work on the old task (final review, Important 2). A task waiting for
        // the limit counts as worked for the clock: nothing is late while the limit holds.
        var worked = watched.Where(t => t.Sessions.Any(s => s.IsLive && busy.Contains(s.Id)) || waitingForLimit.Contains(t.Id)).Select(t => t.Id).ToHashSet();
        var settled = watched.Where(t => t.Sessions.Any(s => s.IsLive && working.Contains(s.Id))).Select(t => t.Id).ToHashSet();
        // The clock after this poll: now for a task being worked on, what it had for the rest, and nothing for a task no
        // longer watched (closed, done, waiting on Petre or gone).
        var clock = watched
            .Select(t => worked.Contains(t.Id) ? KeyValuePair.Create(t.Id, now)
                : lastBusy.TryGetValue(t.Id, out var at) ? KeyValuePair.Create(t.Id, at)
                : (KeyValuePair<Guid, DateTimeOffset>?)null)
            .OfType<KeyValuePair<Guid, DateTimeOffset>>()
            .ToImmutableDictionary();

        // The last time anything was heard about the task: a change on the board, or its status line set again unchanged.
        DateTimeOffset LastWord(TaskItem t) =>
            said.TryGetValue(t.Id, out var at) && at > t.UpdatedAt ? at : t.UpdatedAt;

        DateTimeOffset QuietSince(TaskItem t) =>
            clock.TryGetValue(t.Id, out var at) && at > LastWord(t) ? at : LastWord(t);

        var claudes = watched.Where(t => t.Assignee.IsClaude).ToArray();
        // An ask still waiting for its answer: the task is still Claude's, and nothing was heard about it since the ask.
        // Busy alone does not answer it (see the header), so the session's own turn after the ask keeps it standing.
        var standing = claudes
            .Where(t => asked.TryGetValue(t.Id, out var at) && LastWord(t) <= at)
            .ToImmutableDictionary(t => t.Id, t => asked[t.Id]);

        // The quiet tasks with no ask standing: asked, or at the cap under the pace handed straight back (handBackAtCap).
        var handsBack = !holdAsks || handBackAtCap;
        var quiet = claudes
            .Where(t => !standing.ContainsKey(t.Id) && !worked.Contains(t.Id) && !followed.Contains(t.Id) && now - QuietSince(t) >= After)
            .Select(t => t.Id).ToArray();
        var handBack = claudes
            .Where(t => handsBack && standing.TryGetValue(t.Id, out var at) && !worked.Contains(t.Id) && !followed.Contains(t.Id) && now - at >= Answer)
            .Select(t => t.Id)
            .Concat(holdAsks && handBackAtCap ? quiet : [])
            .ToArray();
        var nudge = holdAsks ? [] : quiet;
        var takeBack = watched
            .Where(t => t.HandedBack.HasValue && t.Assignee.IsMe && settled.Contains(t.Id))
            .Select(t => t.Id).ToArray();
        // A HANDED-BACK TASK WHOSE SESSION WAITS ITS TURN GOES BACK TO CLAUDE (task 5c939199, see the header). Its latest
        // session is in turnHeld (the keeper itself has its resume queued or in flight, or will restart it once a usage
        // limit is behind it, or it waits for the reserve's carry-on), so it is not waiting on Petre: it is Claude's work
        // that the keeper resumes when its turn comes, and it shows in the Claude tab instead of under "Went quiet". Not one
        // taken back above already (working again).
        var waitsItsTurn = watched
            .Where(t => t.HandedBack.HasValue && t.Assignee.IsMe && t.Sessions.Count > 0
                && turn.Contains(t.Sessions.MaxBy(s => s.Joined)!.Id) && !settled.Contains(t.Id))
            .Select(t => t.Id).ToArray();
        // The asks after this poll: those still waiting, less the tasks handed back now, plus the asks made now.
        var nextNudged = standing.RemoveRange(handBack).SetItems(nudge.Select(id => KeyValuePair.Create(id, now)));

        // A task waiting its turn keeps its UpdatedAt (TakeBack's touch: false): the keeper's queue is ordered by it
        // (SessionKeeper.QueueOrder), and a take-back must not move its resume ahead of the others (review of the branch).
        var next = waitsItsTurn.Aggregate(
            takeBack.Aggregate(handBack.Aggregate(board, (b, id) => b.HandBack(id, now)), (b, id) => b.TakeBack(id, now)),
            (b, id) => b.TakeBack(id, now, touch: false));
        return new StalledStep(next, clock, handBack, takeBack, nudge, nextNudged) { WaitsItsTurn = waitsItsTurn };
    }
}

/// <summary>
/// What one poll did: the board (the same reference when nothing changed), the clock to pass to the next poll, the
/// tasks handed back to Petre and taken back by Claude, for the trace, the tasks whose sessions are to be asked now, and
/// every ask still waiting for its answer, to pass to the next poll.
/// </summary>
public sealed record StalledStep(TaskBoard Board, ImmutableDictionary<Guid, DateTimeOffset> LastBusy,
    IReadOnlyList<Guid> HandedBack, IReadOnlyList<Guid> TakenBack, IReadOnlyList<Guid> Nudge,
    ImmutableDictionary<Guid, DateTimeOffset> Nudged)
{
    /// <summary>
    /// The handed-back tasks given back to Claude because their session waits its turn (task 5c939199): the keeper owes it
    /// a resume, or it waits for the usage limit or the reserve. Apart from <see cref="TakenBack"/> for the trace only.
    /// </summary>
    public IReadOnlyList<Guid> WaitsItsTurn { get; init; } = [];
}
