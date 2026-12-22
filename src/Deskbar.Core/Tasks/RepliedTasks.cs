using System.Collections.Immutable;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A WAITING TASK STOPS WAITING ONCE CLAUDE WORKS ON IT AGAIN AFTER PETRE'S REPLY (task 8bd18246).
//
// WHY. A task waits on Petre from a session's `task ask` until the session runs `task answered` (Ruling 49: a prompt
// proves nothing, the session decides). Sessions often skip that: Petre replies (a comment on the task, or a message in
// the session's terminal), the session gets to work on the reply, and the task sits on top of "Waiting on you" with a
// question that no longer holds while Claude is busy on it. On 2026-11-25 a task asking "Review and merge #285" stayed
// waiting while its session reworked the pull request on Petre's comment "remove footnote about ai".
//
// THE RULE, per open task Waiting on you with a question:
//   * one of its LIVE sessions is working (busy and listed for StalledTasks.BusyGrace, the set StalledTasks takes a task
//     back on), AND
//   * Petre has replied since the task began waiting (WaitingSince, or Raised for a file from before it): a comment of his
//     own on the task (MemoryStops.IsUsersReply: no author and not marked FromClaude, so not a session's, Deskbar's or
//     the manager's own, though a reply the manager relays for him counts), or a prompt in one of the task's live
//     sessions (TaskService.Prompted; Deskbar's own resume message is not counted, see RemoteControl.Prompted).
// Both are needed. Working alone is not enough: a session is busy for a while right after it asks, finishing its turn,
// and a session watching its pull request wakes to rebase it while the merge question still holds. A reply alone is not
// enough either: until the session works on it, the question is still what Petre sees.
//
// WHAT HAPPENS is a SET-ASIDE, not a settlement (TaskBoard.SetQuestionAside): the task goes In progress and to Claude,
// leaves the waiting block, and keeps the question in TaskItem.QuestionSetAside. The session decides at the end of its
// turn (Ruling 49 stands): the Stop hook asks it once (SessionBriefing.SetAsideNudge) to run `task ask` if the question
// still holds or `task answered` if the reply settled it. Asking the same question again restores it as it was (its place
// in the block, WaitingSince). If the session does neither, the first poll that finds none of its sessions busy asks it
// to write the question afresh from the facts (task 0cac3082, TaskService's `regenerating`, SessionBriefing.Regenerate),
// and only if that brings nothing either is the old question restored (Restore; TaskBoard.HandBack does the same as a
// fallback). So a reply that did not settle the question costs
// it nothing but a stretch in "Claude working".
//
// KNOWN LIMITATION (Ruling 33's): a /loop or scheduled check-in arrives as a prompt that cannot be told from Petre's. In a
// session whose task waits, it sets the question aside while the check-in runs, and the session then asks it again or it
// is restored. The cost is the question leaving the block for that turn and one line in the thread; a snoozed task is left
// alone. Prompts Deskbar itself delivers (a comment by resume, the keeper's resume message) are not counted, nor are those
// Claude Code delivers (a subagent's hand-back, another session's message, a background job's notice, an idle notice;
// task b846f5ad), see
// SessionBriefing.FromTheUser.
//
// THIS IS A PURE FUNCTION over the board, the working set and the prompt times; TaskService keeps the prompt times in
// memory (a prompt before a Deskbar restart is not seen, so a restart can only make this rule wait for the next reply).
public static class RepliedTasks
{
    /// <summary>
    /// The waiting tasks whose question to set aside now, each with the question as it was read (so a new ask that lands
    /// meanwhile is not the one set aside, see TaskBoard.SetQuestionAside).
    /// </summary>
    /// <param name="working">The sessions busy and listed for at least StalledTasks.BusyGrace.</param>
    /// <param name="prompted">When each session last had a prompt submitted, by session id.</param>
    public static IReadOnlyList<(Guid TaskId, string Question)> SetAside(TaskBoard board, IReadOnlySet<string> working,
        ImmutableDictionary<string, DateTimeOffset> prompted) =>
        board.Tasks
            // A snoozed waiting task is left alone: Petre has seen the question and put it off, and setting it aside would
            // end the snooze (TaskBoard.Woken) for every check-in its session runs.
            .Where(t => t is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true, IsSnoozed: false })
            // Deskbar's alert about a skipped run asks for no answer and goes with that run (RecurringRuns.WithoutAlert); set
            // aside, it would send the session after a question it never asked (Deskbar task 91dbb922).
            .Where(t => !RecurringRuns.IsAlert(t.Question))
            .Where(t => t.Sessions.Any(s => s.IsLive && working.Contains(s.Id)))
            .Where(t => RepliedSince(t, AskedAt(t), prompted))
            .Select(t => (t.Id, t.Question.Value))
            .ToArray();

    // When the question last began to stand: the ask (WaitingSince, or Raised in a file from before it), or a later restore
    // of a set-aside question, which keeps WaitingSince (for the pull request watch) and moves only Raised
    // (TaskBoard.Restored). So the reply that set a question aside never sets it aside a second time.
    public static DateTimeOffset AskedAt(TaskItem task) =>
        task.WaitingSince.GetValueOrDefault(task.Raised) is var since && since > task.Raised ? since : task.Raised;

    /// <summary>
    /// The set-aside questions to restore now (TaskBoard.RestoreQuestion): an open, In progress task with a question set
    /// aside and no live session busy. The session's turn is over and it neither asked again nor settled the question, for
    /// instance because the set-aside landed just after its Stop hook had run, so nothing asked it. Waiting for
    /// StalledTasks.After instead would hide the question for a quarter of an hour.
    /// </summary>
    /// <param name="busy">Every session the list shows busy now, grace or not.</param>
    public static IReadOnlyList<Guid> Restore(TaskBoard board, IReadOnlySet<string> busy) =>
        board.Tasks
            .Where(t => t is { IsOpen: true, Status: TaskStatus.InProgress, QuestionSetAside.HasValue: true })
            .Where(t => !t.Sessions.Any(s => s.IsLive && busy.Contains(s.Id)))
            .Select(t => t.Id)
            .ToArray();

    // Petre's own comment after the task began waiting, or a prompt in one of its live sessions after it. His comment is
    // MemoryStops.IsUsersReply's: no session id and NOT marked FromClaude, or a reply the manager relayed for him. A
    // session's `task comment <id>` on a task that is not its own is stored with no session id too, but marked FromClaude,
    // and it is no reply of his (task c45eb527: another session's "hold off building" note on b2c9fd38 set its question
    // aside and moved it under "Your reply" though he had written nothing).
    static bool RepliedSince(TaskItem task, DateTimeOffset since, ImmutableDictionary<string, DateTimeOffset> prompted) =>
        task.Comments.Any(c => MemoryStops.IsUsersReply(c) && c.At > since)
        || task.Sessions.Any(s => s.IsLive && prompted.TryGetValue(s.Id, out var at) && at > since);

    // THE LAST WORD IS PETRE'S (task 1500626c, "when the last message is mine, remove from questions"). Task e7c8fe57 moved
    // a question he had replied to down to the bottom of the questions; he wanted it out of them altogether, since a
    // question he has answered is Claude's turn, not his. The Inbox (InboxTabs.Split) reads this to draw such a task under
    // the Claude tab's "Your reply" section instead of among the questions in Needs you. Nothing is stored and no status
    // changes: the task still waits on him until its session settles the question (Ruling 49), and SetAside above still
    // takes it out of the waiting block once the session works on the reply. This only decides where the Inbox draws it
    // in between, so it can never lose a question: a new ask (WaitingSince moves, see AskedAt) or a comment from the
    // session after his reply makes the session's the last word, and the line goes back to the questions.
    //
    // His words are his own comments (no author and not marked FromClaude: not a session's, Deskbar's or the manager's,
    // though a reply the manager relays for him counts) and his prompts in one of the
    // task's live sessions (TaskService.PromptTimes, the same as SetAside reads). The session's words are its comments.
    // Deskbar's lines ("Stopped on the usage limit", "Resumed") and the manager's nudges are neither, so they leave the
    // last word where it was. A task Deskbar gave up restarting (SessionKeeper.GivenUp) is left a question: no session
    // will pick his reply up, so it stays his to deal with.
    /// <summary>
    /// Whether a task waiting on Petre has his reply as the last word since its question was asked: his comment or his
    /// prompt in one of its live sessions, with no comment from a session after it.
    /// </summary>
    /// <param name="prompted">When each session last got words of his, by session id: the app passes TaskService.ReplyTimes,
    /// his typed prompts and the deliveries of his comments.</param>
    // A DELIVERY OF HIS COMMENT IS HIS WORD TOO (Deskbar task 85207bf6). His comment counts at the time he wrote it, which is
    // enough while the question stands as asked. But a session can put a set-aside question back (`task ask --again`)
    // before it has read a comment he wrote meanwhile: the comment then predates the restored question (AskedAt) and the
    // line went back to "?" while Claude, a second later, was busy on his words. The app's `prompted` therefore also holds
    // when a prompt carrying his comment reached the session (TaskService.CommentTaken), so that delivery is his last word
    // until the session's next one. SetAside reads TaskService.PromptTimes alone, so a delivery never sets a question aside.
    // THE SESSION'S WORD is its comment, and also a turn of its that ran after the question was asked and has ended: a
    // session answers in its reply, not with `task comment` (SessionBriefing.AnswerInReply), so "what does option B mean?"
    // answered in the terminal in fifteen seconds leaves no comment, is too short for SetAside, and would otherwise keep
    // the task under "Your reply" while the answer waits for him (review finding). Only a turn STARTED after the ask
    // counts: the turn that asked goes on for a moment after the ask, and its end is not an answer to a reply that came
    // in meanwhile. A turn still running (it started after its last end) is Claude at work, so his reply stays the last
    // word. Both maps are TaskService's, in memory only, so the end of such a turn is also stored on the task
    // (TaskItem.AnsweredInReply, written by TaskBoard.AnsweredInReply when the turn ends) and read here as one more word of
    // the session's: after a Deskbar restart the maps are empty but the stored time is not, so an answer given before the
    // restart still counts (seen 2026-11-30: a question answered in the reply drew as "Claude is idle" after a restart).
    // Nothing clears it: a new ask moves the question's time (AskedAt) past it, and his next comment is later than it.
    /// <param name="turnsStarted">When each session's turn last started (TaskService.TurnsStarted); none: comments only.</param>
    /// <param name="turnsEnded">When each session's turn last ended (TaskService.TurnsEnded); none: comments only.</param>
    /// <param name="takingMessage">Whether Deskbar is taking a message to one of the task's sessions right now
    /// (ClaudeTaskActions.TakingMessage), for a recheck whose resume has not begun its turn yet (RecheckUnderWay); none: the
    /// hooks' turns alone.</param>
    public static bool LastWordIsYours(TaskItem task, IReadOnlyDictionary<string, DateTimeOffset> prompted,
        IReadOnlyDictionary<string, DateTimeOffset>? turnsStarted = null, IReadOnlyDictionary<string, DateTimeOffset>? turnsEnded = null,
        Func<TaskItem, bool>? takingMessage = null, DateTimeOffset? now = null)
    {
        if (task is not { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true } || SessionKeeper.GivenUp(task))
            return false;
        var since = AskedAt(task);
        // His latest word after the ask: a comment of his own, or a prompt in a live session of the task. A comment with no
        // session id is his only when it is not marked FromClaude (MemoryStops.IsUsersReply, which also counts a reply the
        // manager relayed for him): a session's `task comment <id>` on a task not its own is stored with no session id too
        // (task c45eb527, where another session's "hold off" note drew a question he never answered under "Your reply").
        // His press of a recheck counts too, but only while Claude is at work on it (RecheckUnderWay says why).
        var prompts = task.Sessions.Where(s => s.IsLive)
            .Select(s => prompted.TryGetValue(s.Id, out var at) ? at : DateTimeOffset.MinValue);
        var recheck = RecheckUnderWay(task, turnsStarted, turnsEnded, takingMessage, now);
        var yours = task.Comments.Where(MemoryStops.IsUsersReply).Select(c => c.At).Concat(prompts).Concat(recheck.ToList())
            .Where(at => at > since).DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        // The session's latest word: its comments (Deskbar's and the manager's are not the session talking), and the end of
        // a turn it started after the ask (see THE SESSION'S WORD above).
        var turns = task.Sessions.Select(s =>
            turnsStarted is not null && turnsEnded is not null
            && turnsStarted.TryGetValue(s.Id, out var started) && turnsEnded.TryGetValue(s.Id, out var ended)
            && started > since && ended >= started
                ? ended
                : DateTimeOffset.MinValue);
        // The stored end of such a turn counts when it is after the ask (it was stored for this question or an older one).
        var stored = task.AnsweredInReply.HasValue && task.AnsweredInReply.Value > since
            ? task.AnsweredInReply.Value
            : DateTimeOffset.MinValue;
        // A FromClaude comment counts as a session's word too: Claude wrote it, and erring this way puts the question back
        // among the questions rather than hiding it under "Your reply" (this rule must never lose a question).
        var sessions = task.Comments.Where(c => c.BySession || c.FromClaude).Select(c => c.At).Concat(turns).Append(stored)
            .DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        // A tie goes to him: a session's word must come after his to answer it.
        return yours > since && yours >= sessions;
    }

    // A RECHECK UNDER WAY SHOWS (Deskbar task d2ad43c0, 2026-12-12). Petre clicked a waiting task's state tile in the Inbox
    // to have Claude recheck it (task c980f8c0), and nothing on the line changed: "just let me know that the task is being
    // reevaluated at somewhere, it's doing it silently. change nothing in the design". Measured in the trace the same day:
    // four presses on one task in ten seconds, each taken by the live session within half a second (a prompt hook at
    // 14:24:13, a Stop at 14:24:26). The session did the work, but a task waiting on him keeps its "?" bubble or merge glyph
    // whatever its session does, so the line looked dead. (A task in progress or finished already turns to the working
    // mark on the hooks' word, ClaudeTaskActions.WorkingCount and InboxTabs.DoneAtWork.)
    // So a press counts as his word, as a reply does: the line wears the working mark and sits under "Your reply" while the
    // recheck runs, with no new look. Unlike a reply it counts ONLY WHILE CLAUDE IS AT WORK ON IT: a turn of one of the
    // task's sessions that began at or after the press and has not ended, or a message Deskbar is still taking to one of
    // its sessions (a cold resume compacts first and starts no turn for a minute). When that turn ends the press no longer
    // counts and the question is back among the questions, whether the session asked again, settled it or said nothing.
    // A press that reached no session (CommentWaker's "not asked" line) starts no turn, so it never hides the question.
    // The press is TaskService.Reevaluate's line in the thread (ReevaluateNote), the one place every recheck is recorded.
    /// <summary>
    /// When the latest recheck press on the task (TaskService.Reevaluate's line) was made, while Claude is at work on it: a
    /// turn of one of the task's sessions began at or after the press and has not ended, or <paramref name="takingMessage"/>
    /// says Deskbar is taking a message to one of its sessions. None otherwise, or with no turn maps.
    /// </summary>
    // Only THE RECHECK'S OWN TURN counts, never a later one (review of the branch): an old press would otherwise come back to
    // life with any turn that starts after it (a pull request watch's wake, his prompt in the terminal) or any message
    // Deskbar takes to the session, and hide a question nobody is rechecking. So:
    //   * the press must come after the question began to stand (AskedAt) on a waiting task: a press from before the ask
    //     rechecked something else;
    //   * the turn must be the first one since the press: no turn of that session has ended since the press, and it began
    //     within RecheckWindow of it (a cold resume compacts first, which takes a minute or two);
    //   * a message being taken counts only within RecheckWindow of the press, and only with `now` given.
    // A press that reached no session starts no turn in the window, so it shows nothing and the question stays.
    /// <param name="now">The time now, for the window on <paramref name="takingMessage"/>; none: takingMessage is not asked.</param>
    public static Maybe<DateTimeOffset> RecheckUnderWay(TaskItem task, IReadOnlyDictionary<string, DateTimeOffset>? turnsStarted,
        IReadOnlyDictionary<string, DateTimeOffset>? turnsEnded, Func<TaskItem, bool>? takingMessage = null, DateTimeOffset? now = null)
    {
        if (turnsStarted is null || turnsEnded is null) return Maybe<DateTimeOffset>.None;
        var pressed = task.Comments.Where(c => c.ByDeskbar && c.Markdown == TaskService.ReevaluateNote).Select(c => c.At)
            .DefaultIfEmpty(DateTimeOffset.MinValue).Max();
        if (pressed == DateTimeOffset.MinValue) return Maybe<DateTimeOffset>.None;
        if (task.Status == TaskStatus.WaitingOnYou && pressed <= AskedAt(task)) return Maybe<DateTimeOffset>.None;
        // The recheck's own turn: begun at the press or within the window after it, no turn of that session ended since the
        // press, so this is the first turn since it, and still running.
        var turnRuns = task.Sessions.Any(s => turnsStarted.TryGetValue(s.Id, out var started)
            && started >= pressed && started - pressed <= RecheckWindow
            && !(turnsEnded.TryGetValue(s.Id, out var ended) && ended >= pressed));
        var taking = now is { } at && at - pressed <= RecheckWindow && takingMessage?.Invoke(task) == true;
        return turnRuns || taking ? pressed : Maybe<DateTimeOffset>.None;
    }

    /// <summary>How long after a recheck press its turn may begin and still be the recheck's (RecheckUnderWay).</summary>
    public static readonly TimeSpan RecheckWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How Deskbar's set-aside line opens. TaskComment.IsSetAsideNote finds the line by it, so TaskBoard can fold it once
    /// the question it reports on is settled or back on the line.
    /// </summary>
    public const string NoteOpening = "Set aside while Claude works on your reply:";

    /// <summary>
    /// The opening of the same line before task aa42794f shortened it ("too much bla bla"), so the lines already in
    /// tasks.json fold too.
    /// </summary>
    public const string OldNoteOpening = "Deskbar set the question aside at ";

    /// <summary>
    /// Deskbar's line in the thread when it sets a question aside: why, and the question itself as a quote, so the thread
    /// still says what was asked once the line under the title no longer does. Short on purpose (task aa42794f, Petre:
    /// "too much bla bla"): the thread's header already says Deskbar wrote it and at what time, so the line repeats
    /// neither. TaskBoard folds it once it no longer matters (FoldSetAsideNotes).
    /// </summary>
    public static string Note(string question) =>
        $"{NoteOpening}\n\n"
        +string.Join("\n", question.Split('\n').Select(line => $"> {line.TrimEnd('\r')}"));
}
