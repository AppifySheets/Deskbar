using System.Collections.Immutable;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE RESERVE STOP (Deskbar task 543e147b). Petre, 2026-11-29, after the five-hour window ran from 75% to 99% between two
// meter readings and then stopped every session on the limit: "when 85% usage limit is approached, new sessions should be
// denied and existing sessions should not be allowed to continue". He picked option a of the task's question:
//
//   * NEW WORK: the pace (UsagePace, usage pacing step 3) already gives 0 inside the reserve (15% of the five-hour window,
//     10% of the week by default), so none of Deskbar's own starts, resumes, nudges or manager event wakes go. Nothing
//     here adds to that.
//   * RUNNING WORK is what the pace by design left alone ("it never stops a running turn"), and what this class adds: while
//     the pace is inside a reserve, the turn of every BACKGROUND task session that is working is stopped with `claude
//     stop`, its conversation kept. The session is left ended (not resumed idle, as the Stop button does), so keep-warm can
//     keep its cache warm while it waits and nothing of its own wakes it. Its task says so in its status line (Line) and
//     its thread, and the keeper leaves it alone while the line stands.
//   * PETRE'S OWN WORK keeps the reserve, as the pace design promised: a session whose latest recorded wake was his own
//     (OwnReasons: his comment, click, Reevaluate) AND CAME AFTER THE WINDOW ENTERED THE RESERVE is left running (see
//     ONLY WHAT HE WAKES INSIDE THE RESERVE below), and so is any
//     interactive session (a VS Code panel or a terminal he types in), which Deskbar cannot stop anyway, and a background
//     one with a Deskbar terminal attached (he may be typing in it, and a typed prompt leaves no wake in the ledger). The
//     usage investigator's turns are exempt too (Exempt): it runs exactly when usage spikes, on purpose. The manager is
//     not a task session and is never stopped; its automatic wakes already wait inside the reserve.
//   * THE KEEPER, THE STALLED RULES AND KEEP-WARM: while a task carries Line or CarryOnLine the keeper does not resume its
//     session (the carry-on is the one road back), the stalled rules do not hand it to Petre, and keep-warm counts it as
//     held work (while it carries Line).
//   * AFTER THE RESERVE (the window reset, or the reading fell back under the line), each task still carrying Line gets one
//     "carry on" message (CarryOnMessage) as a watch nudge. It is Deskbar's own delivery, so the pace holds it until a slot
//     is free, in the keeper's order: the stopped sessions come back paced, not in one crowd. After the user switches to
//     another Claude account they skip a full pace (Deskbar task 7e9980b9, ClaudeSessions.CarriesPastPace has the why).
//
// THE STATUS LINE IS THE RECORD. It lives in tasks.json, so a Deskbar restart while sessions are stopped still tells them
// to carry on afterwards (held deliveries are in memory only). Two lines, two states:
//   * Line ("Stopped at the usage reserve until Sun 19:10"): stopped, nothing sent yet.
//   * CarryOnLine: the carry-on was handed to the pace and may still wait for a slot. Once the wake ledger shows it
//     delivered (a reserve-resume entry after it was sent), or the session is seen working, the line is taken back
//     (ClearLine) and the session writes its own again. After a Deskbar restart nothing in memory says it was sent, so it
//     is sent again: at worst one extra "carry on", never a session left stopped for good.
// A task whose session is seen working while it carries either line (Petre commented, or the carry-on arrived) has it
// taken back too. Only a line still exactly starting with one of the two is ever touched, never the session's own.
//
// WHY TURNS, NOT SESSIONS. An idle session costs nothing, so it is left as it is, and only busy sessions are stopped (in
// a turn, or with subagents still writing once the turn is over, see the next paragraph). A session that a Monitor or a background job of its own wakes during the reserve is caught on the next poll,
// since that turn has no wake of Petre's behind it.
//
// WORK THAT OUTLIVES THE TURN (Deskbar task 7b445bda). On 2026-11-30 the window went from 85% to 97% with the stop in
// force, and about a third of it was one session (task 918365a8) that the stop never touched, for two reasons:
//   * Its work ran in background subagents. The main turn ends as soon as it has handed them out, and Claude Code then
//     lists the session busy with its turn over (ClaudeAgent.TurnOver), exactly as for a Monitor; the subagents go on
//     writing until each hands back, which starts a short turn of its own. Between those turns (23 minutes at a stretch
//     that day) "in a turn" read false and the poll passed it by. So inside the reserve a background session whose
//     subagents wrote to their transcripts within SubagentsWithin is stopped, its own turn over or not
//     (ReserveCandidate.SubagentsWorking). `claude stop` ends the process and the subagents with it, which is the point;
//     the carry-on message says to start again any job still needed. "Listed busy" was the first idea and was dropped in
//     review: the list cannot tell a subagent (spending) from a Monitor or a background shell job (waiting, free), and a
//     session just resumed reads busy for up to 30 seconds while idle, so a Stop or Compact Petre pressed inside the
//     reserve would have been stopped a second time and told to carry on later. The transcripts tell writing from waiting.
//   * The task had three sessions on record, and the one Deskbar picked (the latest by Joined) was a copy that had ended
//     the day before. The session really running was the task's first one, revived by a comment, and a revival does not
//     restamp Joined. So the poll looked at a session with no process, and the manager's `task hold` at 12:35 stopped
//     nothing for the same reason (no "held by the user, stopping its turn" line in the trace). SessionToStop picks the
//     session to act on from what Claude Code lists: one running in a process first, then any the list still shows, then
//     the latest joined. Keep-warm and the held-work list follow the same pick, so the session stopped is the one kept
//     warm and carried on. (CommentWaker ranks by IsLive, the board's own record of the same list, so the two agree in
//     practice but are not the same code.)
//
// ONLY WHAT HE WAKES INSIDE THE RESERVE (Deskbar task baf83d68, Petre's pick "1a" on 2026-11-30). The first version
// exempted every session whose latest wake was his own anywhere in the five-hour window. On 2026-11-29 between 22:53 and
// 23:12 he answered a run of tasks waiting on him; each answer woke a large build, the window crossed 85% at about 23:11,
// and the reserve stop never fired once (no "stopping its turn" line in the whole trace), because every busy session's
// latest wake was one of those answers. Twelve to thirteen sessions ran from 84% to 94% until he killed every claude
// process by hand. Now an own wake counts only when it came after the window entered the reserve (`ownSince`, which
// ClaudeSessions.ReserveStop.cs keeps as the moment this run of Deskbar first saw the reserve): what he starts or answers
// while already past the line is a choice made knowing the cost, and runs; what he woke before is stopped when the line
// is crossed, like Deskbar's own work, and told to carry on after the reset. Since 2026-12-01 (task 7b445bda, his "ask me
// first") such a start or comment of his is asked about before it goes (ReserveAsk); his Yes is what this exempts. A
// Deskbar terminal attached to the session
// and the usage investigator still count as "now" (ExemptWakeAt), so neither is ever stopped.
//
// NOTHING TO CARRY ON (Deskbar task ebe5e4c6, "Limit resume: skip sessions whose task waits on the user or has nothing
// left, resume the rest one by one"). A carry-on wakes a session that sat idle through the reserve, so its prompt cache is
// gone and its first call writes the whole conversation again: 100K to 500K tokens a wake. Seen in wakes.log and the
// transcripts on 2026-12-06: between 15:51 and 15:58 the carry-ons went to five tasks waiting on Petre, two of them on his
// redeploy, each of which only answered that the portal still ran the old build and needed him to redeploy it; a Done
// task (9c9dcdb0) was told to carry on at 14:44. So a stopped task that waits on Petre (any question: a merge, a deploy, a choice) or is done gets no carry-on
// (ReserveCandidate.Rests, ReserveStep.LetRest): its line is taken back and the thread says why. What it waits for wakes
// it anyway: his answer or comment goes on the comment road, which restarts a stopped session (CommentWaker), and the merge
// and deploy watches nudge on their own. The cost is a turn the stop cut short that waits for that wake: a session that
// asked and went on working (a review restarted after the stop, say) picks it up only then. A task whose last word is
// Petre's reply is carried on as before (Rests, NOT ONCE HE HAS REPLIED).
//
// ONLY THE RESERVE'S CARRY-ON, NOT THE KEEPER'S RESUME AFTER ANTHROPIC'S LIMIT. The note was written on 2026-11-29 about
// that resume (21 of them in six minutes cost 40% of a window), and the same rule was built for it first, then taken out
// in review. Since the reserve stop came in that resume has nearly stopped happening (wakes.log: 40 on 11-29, 2 on 12-01,
// none since, against 358 carry-ons from 11-30 to 12-06). And it is the one road that reads what waited in a session's
// inbox during the limit (CommentWaker's A5: Deskbar's messages and the manager's relay of Petre's words go there), so
// skipping it would strand those, and a Reevaluate press, behind a question that looks unanswered. "One by one" was
// already true: a carry-on is Deskbar's own delivery, which CommentWaker holds until the pace gives it a slot and sends
// one after another (usage pacing step 3), and the keeper's resumes go one at a time, Spacing apart, cheapest reload
// first (pacing step 4).
//
// A PURE CLASS: the pace's verdict, the window and the candidates in, the steps out. ClaudeSessions.ReserveStop.cs takes
// the steps on the UI thread.

/// <summary>One open task's latest session, as the reserve stop sees it.</summary>
/// <param name="TaskId">The task.</param>
/// <param name="SessionId">Its latest session.</param>
/// <param name="Background">Whether the session runs in the background (`claude --bg`); an interactive one is never stopped.</param>
/// <param name="InTurn">Whether the session is listed busy in a turn (ClaudeAgent.TurnOver false, with a process).</param>
/// <param name="StatusLine">The task's status line, to tell a stop already made.</param>
/// <param name="OwnWakeAt">When the session's latest wake happened, if it was an exempt one (ExemptWakeAt), or now while Petre has a terminal on it.</param>
/// <param name="CarryOnSent">Whether this run of Deskbar handed the session its carry-on (memory only).</param>
/// <param name="CarryOnDelivered">Whether the wake ledger shows that carry-on delivered (a reserve-resume entry after it was sent).</param>
/// <param name="SubagentsWorking">
/// Whether the session's process runs and one of its subagents wrote to its transcript within ReserveStop.SubagentsWithin,
/// its own turn over or not: background subagents go on spending after the turn that handed them out has ended. See WORK
/// THAT OUTLIVES THE TURN in ReserveStop's header.
/// </param>
/// <param name="Rests">
/// Whether the task waits on Petre or is done (ReserveStop.Rests), so a carry-on would only reload the session for
/// nothing. See NOTHING TO CARRY ON in ReserveStop's header.
/// </param>
public sealed record ReserveCandidate(Guid TaskId, string SessionId, bool Background, bool InTurn, string StatusLine,
    Maybe<DateTimeOffset> OwnWakeAt, bool CarryOnSent = false, bool CarryOnDelivered = false, bool SubagentsWorking = false,
    bool Rests = false, bool Priority = false);

/// <summary>What the reserve stop does to one task this poll.</summary>
public abstract record ReserveStep(Guid TaskId, string SessionId)
{
    /// <summary>Stop the session's running turn and mark its task with Line.</summary>
    public sealed record Stop(Guid TaskId, string SessionId) : ReserveStep(TaskId, SessionId);

    /// <summary>The reserve is over: tell the session to carry on (paced as Deskbar's own delivery) and mark CarryOnLine.</summary>
    public sealed record CarryOn(Guid TaskId, string SessionId) : ReserveStep(TaskId, SessionId);

    /// <summary>The session works again: take Line back, so the session's own status line shows.</summary>
    public sealed record ClearLine(Guid TaskId, string SessionId) : ReserveStep(TaskId, SessionId);

    /// <summary>
    /// The reserve is over, but the task waits on Petre or is done (ReserveCandidate.Rests): take Line back and say why
    /// the session is not told to carry on. See NOTHING TO CARRY ON in ReserveStop's header.
    /// </summary>
    public sealed record LetRest(Guid TaskId, string SessionId) : ReserveStep(TaskId, SessionId);
}

public static class ReserveStop
{
    /// <summary>
    /// The status line a stopped task carries, before the reset time ("Sun 19:10"). The record of the stop (see the
    /// header), so it must not change between releases while a task might carry it.
    /// </summary>
    public const string Line = "Stopped at the usage reserve until ";

    /// <summary>The status line while the carry-on waits to be delivered (see the header). A record too, like Line.</summary>
    public const string CarryOnLine = "Told to carry on after the usage reserve";

    /// <summary>
    /// The status line of a task Petre held by hand (`task hold`, the line menu's Hold; task baf83d68, his "a verb to stop
    /// the session too, to hold it rather"). The same machinery as the reserve stop holds it: its turn was stopped with
    /// `claude stop` and left ended, the keeper does not resume it, the stalled rules leave it with Claude, keep-warm keeps
    /// its cache warm, and Deskbar's own messages for it wait (CommentWaker). Unlike Line it is never followed by a
    /// carry-on: it ends only when Petre (or the manager on his word) starts it again with `task start --anyway` or Start
    /// anyway, or he comments on it himself (the manager's relay of his words waits, task 7b445bda), and the session
    /// working again takes the line back (ClearLine). A record like Line.
    ///
    /// IT NAMES WHAT REALLY LIFTS IT (task 80d999cf). It used to read "Held by you: start it again to carry on", and on
    /// 2026-11-30 the manager did just that: a plain `task start` on two held tasks, which a hold refuses (it is not
    /// Petre's click), so nothing moved. The line now names Start anyway and a comment, the two things that do.
    /// Compare with IsHeld, never with ==: a task held before this change still carries the old words (LegacyHeldLine).
    /// </summary>
    public const string HeldLine = "Held by you: Start anyway or a comment carries on";

    /// <summary>
    /// HeldLine's words before task 80d999cf. Stored in tasks.json on any task held before then, so it still means held:
    /// otherwise such a task would silently stop being held when the new build starts.
    /// </summary>
    public const string LegacyHeldLine = "Held by you: start it again to carry on";

    // TWO KINDS OF HOLD, AND SINCE WHEN (task baf83d68, Petre's pick "a" on 2026-12-01, after "i think holds that are
    // because of the limits should be lifted as soon as the limits are back"). On 2026-11-30 at 19:20 UTC the manager held
    // "make it better" on his word, and the task then sat under "Held by you" for about ten hours until he asked "why is it
    // on hold?": nothing on it said since when, or whether the limits were the reason, and Deskbar could not tell "the
    // limits" from "I do not want this running". So a hold now says which it is when it is placed:
    //   * A plain hold (HeldSinceLine, `task hold <id>`, Hold on the line's menu) stays until he lifts it, as before, and
    //     its line names the moment it was placed ("Held by you since Mon 19:20: ...").
    //   * A hold until the limits are back (LimitsHeldLine, `task hold <id> --until-limits`, "Hold until the limits are
    //     back" on the menu) is the reserve stop placed by hand: StoppedForLimits counts it with Line, so the poll tells
    //     the session to carry on (CarryOn) once usage is out of the reserve and the pace gives Deskbar's own work a slot,
    //     and the keeper, the stalled rules and keep-warm treat it as they treat a reserve stop.

    /// <summary>The start of a plain hold's line placed since 2026-12-01, before the moment it was placed (HeldSinceLine).</summary>
    public const string HeldSince = "Held by you since ";

    // What every plain hold's line ends with: the two ways back (HeldLine's own words after "Held by you").
    const string HeldTail = ": Start anyway or a comment carries on";

    /// <summary>A plain hold's line, naming when it was placed ("Mon 19:20", local, as the reserve stop's reset is said).</summary>
    public static string HeldSinceLine(string placedAt) => HeldSince + placedAt + HeldTail;

    /// <summary>
    /// Whether a status line is Petre's plain hold: HeldSinceLine, or HeldLine and LegacyHeldLine on a task held before
    /// they were replaced (both stored in tasks.json, so both still mean held). Not LimitsHeldLine, which is a reserve stop.
    /// </summary>
    public static bool IsHeld(string statusLine) =>
        statusLine is HeldLine or LegacyHeldLine
        || statusLine.StartsWith(HeldSince, StringComparison.Ordinal) && statusLine.EndsWith(HeldTail, StringComparison.Ordinal);

    /// <summary>
    /// The start of the line of a hold placed until the usage limits are back (see TWO KINDS OF HOLD above), followed by
    /// " (since Mon 19:20)". A record in tasks.json like Line, so it must not change between releases.
    /// </summary>
    public const string LimitsHeldLine = "Held by you until the usage limits are back";

    /// <summary>
    /// Whether a task stopped for the limits has nothing to carry on: it waits on Petre (any question: a merge, a deploy, a
    /// choice) with the last word not his, or it is done. Its carry-on would only reload a cold conversation to find
    /// nothing to do, so it gets a LetRest instead (ReserveCandidate.Rests; NOTHING TO CARRY ON in the header).
    /// </summary>
    // NOT ONCE HE HAS REPLIED (review of this change): a task stays Waiting on you after his reply until its session settles
    // the question (`task answered`, Ruling 49), so a waiting task whose last word is his own comment
    // (RepliedTasks.LastWordIsYours, from the thread alone) is carried on as before. A session working on his reply has its
    // question set aside and its task In progress anyway (RepliedTasks.SetAside), so this is the rarer case.
    // Waiting on others rests too (Deskbar-reports #137, IsSettled): its own side is finished until the other side answers.
    public static bool Rests(TaskItem task) =>
        task.Status.IsSettled()
        || task.Status == TaskStatus.WaitingOnYou && !RepliedTasks.LastWordIsYours(task, ImmutableDictionary<string, DateTimeOffset>.Empty);

    /// <summary>
    /// Whether a status line says the session is stopped until the limits allow it again: stopped at the reserve (Line),
    /// or held by hand until the limits are back (LimitsHeldLine). Both are carried on alike once they do.
    /// </summary>
    public static bool StoppedForLimits(string statusLine) =>
        statusLine.StartsWith(Line, StringComparison.Ordinal) || statusLine.StartsWith(LimitsHeldLine, StringComparison.Ordinal);

    /// <summary>
    /// Whether Petre held the task by hand, either kind (IsHeld, or LimitsHeldLine). Everything that keeps a hold of his
    /// reads this (review of the branch): Deskbar's own messages wait for it (CommentWaker), a start nobody clicked for is
    /// refused on it (`task start`, ClaudeSessions.Start), and his comment or his own start lifts it (EndHold). Before, those
    /// read IsHeld only, so a watch nudge found a free slot near the line and woke a task held until the limits were back,
    /// and his comment left the line standing until a reset's carry-on told a finished session to carry on.
    /// </summary>
    public static bool HeldByHand(string statusLine) =>
        IsHeld(statusLine) || statusLine.StartsWith(LimitsHeldLine, StringComparison.Ordinal);

    /// <summary>
    /// Why a hold until the limits are back is refused on a task with no session yet, only a start waiting for a slot:
    /// nothing would ever carry it on (the reserve stop's carry-on goes to a session), and the pace already keeps that
    /// start waiting until the limits allow it.
    /// </summary>
    public const string LimitsHoldNoSessionRefusal =
        "The task has no session yet, only a start waiting for a slot, and the pace already keeps that start waiting until "
        + "the limits allow it. Hold it with a plain `task hold` to keep it from starting at all.";

    /// <summary>
    /// Why a hold until the limits are back is refused while nothing limits: it would be carried on at the next poll, a
    /// few seconds later, so it would hold nothing. A plain hold is the one to use then.
    /// </summary>
    public const string LimitsHoldRefusal =
        "Usage is not at its limits now (outside the reserve, and the pace gives Deskbar's own work a slot), so a hold until "
        + "the limits are back would lift at once. Hold it with a plain `task hold` instead, which stays until you lift it.";

    /// <summary>
    /// Why a start nobody clicked for (the pipe's plain `task start`, a recurring run, a subtask's session) does not go on a
    /// task Petre held, with the way past it. Said at once by `task start` (RemoteControl.TaskStart, task 80d999cf), so
    /// its caller hears it and the exit code is not 0, and by ClaudeSessions.Start for the other capped starts.
    /// </summary>
    public static string HeldStartRefusal(Guid taskId) =>
        $"The task is held by you, so a plain start does not go. Start it with `task start {taskId.ToString()[..8]} --anyway` "
        + "(Start anyway on its menu), or comment on it.";

    /// <summary>What a stopped session is told once the reserve is over (a watch nudge, WakeReason.ReserveResume).</summary>
    public const string CarryOnMessage =
        "Deskbar stopped your turn when the usage window reached the reserve kept for the user. The reserve is over now, so "
        + "carry on with your task from where you stopped. Background jobs you had started (a Monitor, a build) ended with the "
        + "stop: start again any you still need.";

    /// <summary>What a session held until the limits are back (LimitsHeldLine) is told once they are.</summary>
    public const string LimitsCarryOnMessage =
        "The user held your task until the usage limits were back, and Deskbar stopped your turn for it. The limits are back "
        + "now, so carry on with your task from where you stopped. Background jobs you had started (a Monitor, a build) ended "
        + "with the stop: start again any you still need.";

    /// <summary>
    /// A carry-on sent again after Deskbar restarted (Step: a CarryOnLine this run did not send). CarryOnLine does not say
    /// whether the reserve stopped the turn or Petre held it until the limits were back, so these words fit both.
    /// </summary>
    public const string CarryOnAgainMessage =
        "Deskbar stopped your turn for the usage limits, and they allow work again now, so carry on with your task from "
        + "where you stopped. Background jobs you had started (a Monitor, a build) ended with the stop: start again any you "
        + "still need.";

    /// <summary>
    /// The wakes that are Petre's own work, which the reserve is kept for: a session last woken by one of these inside the
    /// current window is left running.
    /// </summary>
    public static readonly ImmutableHashSet<WakeReason> OwnReasons =
    [
        WakeReason.UserComment, WakeReason.UserStart, WakeReason.UserOpen, WakeReason.Reevaluate, WakeReason.UserMessage,
        // The manager relaying the user's own words (task de3fbdb6): it skips the pace as his comment does, so a turn it
        // starts inside the reserve must not be stopped on the next poll. Unlike his comment it never lifts his hold and is
        // not asked about first (ReserveAsk, task 7b445bda): no one is at the desktop to ask when the manager relays.
        WakeReason.ManagerRelay,
    ];

    /// <summary>
    /// The wakes whose turns the reserve leaves running: Petre's own, and the usage investigator's (task 5037cb22), which is
    /// started on purpose exactly when usage spikes and must be able to finish looking.
    /// </summary>
    public static readonly ImmutableHashSet<WakeReason> Exempt = OwnReasons.Add(WakeReason.UsageInvestigation).Add(WakeReason.MemoryInvestigation);

    /// <summary>
    /// When the session's LATEST recorded wake happened, if that wake was an exempt one; none when its latest wake was
    /// Deskbar's own work, or it has none. Only the latest counts: Petre's start at 14:00 does not cover a watch nudge's
    /// turn at 16:30 (review of the branch). The usage investigator's wake answers <paramref name="now"/>: it is started
    /// on purpose when usage spikes, usually just before the reserve, and must never be stopped by it (task baf83d68
    /// moved the cut-off from the window's start to the reserve's, which would otherwise catch it).
    /// </summary>
    /// <param name="entries">The wake ledger's entries.</param>
    /// <param name="sessionId">The session.</param>
    /// <param name="now">Now, the investigators' answer.</param>
    /// <param name="turnEnded">
    /// When the session's hooks last reported a Stop that ended a turn (TaskService.TurnsEnded); none when not known (after a
    /// restart). Decides how long an entry that landed in a running turn stays out of the way (see the remarks).
    /// </param>
    /// <remarks>
    /// MESSAGES THAT LAND IN A RUNNING TURN DO NOT OWN IT (Deskbar task b99ae6c5). Measured on 2026-12-08 between 09:50 and
    /// 10:19 (+04:00), with the week inside its reserve: the user's comment, his Reevaluate press and the manager's relay of
    /// his words each resumed a session that the reserve stop had stopped earlier, and every one of those turns was stopped
    /// again 14 to 30 seconds later. Each time the stop's own carry-on, held for a slot since the first stop, went into the
    /// turn the user had just started (CommentWaker's INTO A TURN ALREADY RUNNING), was recorded as the session's latest
    /// wake, and so stood in front of his. Eight nudged tasks, his "push it baby" and his "rebase" all ended that way. So an
    /// entry of Deskbar's marked IntoTurn is passed over here while the turn it landed in runs: no Stop after it
    /// (<paramref name="turnEnded"/> before it, or not known). Once that turn has ended the entry counts again, since the
    /// session's next turn is the one it wakes (WakeLedger's CauseOf), and that turn is Deskbar's work. The user's own words
    /// landing in a turn (an exempt reason) are never passed over: they say he wants the turn running, as before.
    /// </remarks>
    public static Maybe<DateTimeOffset> ExemptWakeAt(IEnumerable<WakeEntry> entries, string sessionId, DateTimeOffset now,
        Maybe<DateTimeOffset> turnEnded = default) =>
        // The machine-busy pause (task c454d19a) is left out: it lands inside a running turn and starts none, so it must not
        // stand in front of the wake that did start the turn (review: Petre's own turn lost its exemption to it).
        entries.Where(entry => entry.SessionId == sessionId && entry.Reason != WakeReason.MachineBusyPause
                && !InRunningTurn(entry, turnEnded))
            .OrderByDescending(entry => entry.At)
            .TryFirst()
            .Where(entry => Exempt.Contains(entry.Reason))
            .Map(entry => entry.Reason is WakeReason.UsageInvestigation or WakeReason.MemoryInvestigation ? now : entry.At);

    // Deskbar's own message that landed in a turn still running (see ExemptWakeAt's remarks): marked IntoTurn, not one of
    // the exempt reasons, and no Stop heard since it landed.
    static bool InRunningTurn(WakeEntry entry, Maybe<DateTimeOffset> turnEnded) =>
        entry.IntoTurn && !Exempt.Contains(entry.Reason) && turnEnded.Map(ended => ended < entry.At).GetValueOrDefault(true);

    /// <summary>
    /// The steps for this poll.
    /// </summary>
    /// <param name="inReserve">Whether the pace is inside a reserve now (PaceMode.Reserve or WeekReserve).</param>
    /// <param name="mayResume">Whether Deskbar's own work may go at all now (the pace is above 0); carry-ons wait otherwise.</param>
    /// <param name="ownSince">
    /// When the window entered the reserve (see ONLY WHAT HE WAKES INSIDE THE RESERVE): an own wake before it no longer
    /// exempts a session from the stop. Outside the reserve nothing is stopped, so its value does not matter then.
    /// </param>
    /// <param name="candidates">The latest session of every open Claude task.</param>
    /// <param name="busy">Sessions a stop or a carry-on is in flight for; nothing more is done to them this poll.</param>
    /// <param name="inPriorityReserve">Whether either window is inside the 5% a priority task leaves (UsagePace.PriorityHeld);
    /// read instead of <paramref name="inReserve"/> for a candidate whose task is a priority task (Deskbar task 861bbb5a).</param>
    /// <param name="priorityMayResume">The carry-on margin for a priority candidate, over the priority pace (PriorityTarget).</param>
    public static IReadOnlyList<ReserveStep> Plan(bool inReserve, bool mayResume, DateTimeOffset ownSince,
        IEnumerable<ReserveCandidate> candidates, IReadOnlySet<string> busy, bool inPriorityReserve = false, bool priorityMayResume = false) =>
        candidates
            .Where(c => !busy.Contains(c.SessionId))
            // A PRIORITY TASK ANSWERS TO ITS OWN LINE (Deskbar task 861bbb5a, TaskItem.Priority): its session is stopped only
            // inside the last 5% of a window, not at the 85% and week reserve that stops the others, and a session of it
            // stopped at the reserve before it was marked is told to carry on as soon as the 5% line allows. Everything
            // else in Step (his own wakes, the lines, NOTHING TO CARRY ON, his hold by hand) is the same for it.
            // Not one Petre holds by hand (HeldByHand, a plain hold or one until the limits are back): his hold wins over
            // the mark, so such a candidate answers to the ordinary reserve, which carries a limits hold on only once the
            // limits are back (review).
            .Select(c => c.Priority && !HeldByHand(c.StatusLine)
                ? Step(inPriorityReserve, priorityMayResume, ownSince, c)
                : Step(inReserve, mayResume, ownSince, c))
            .Where(step => step.HasValue)
            .Select(step => step.Value)
            .ToList();

    static Maybe<ReserveStep> Step(bool inReserve, bool mayResume, DateTimeOffset ownSince, ReserveCandidate c)
    {
        // Stopped at the reserve, or held by hand until the limits are back (TWO KINDS OF HOLD): carried on alike.
        var stopped = StoppedForLimits(c.StatusLine);
        var told = c.StatusLine.StartsWith(CarryOnLine, StringComparison.Ordinal);
        // Held by Petre's own hand (HeldLine): never carried on below, only cleared once the session works again.
        var held = IsHeld(c.StatusLine);
        var own = c.OwnWakeAt.Map(at => at >= ownSince).GetValueOrDefault(false);
        // Working in the reserve without a wake of Petre's made inside it: stopped (again, if something woke it after a stop).
        // Subagents still writing count as working, not only a turn in flight (WORK THAT OUTLIVES THE TURN in the header).
        if (inReserve && c.Background && (c.InTurn || c.SubagentsWorking) && !own) return new ReserveStep.Stop(c.TaskId, c.SessionId);
        // Working again (Petre's comment, the carry-on arrived, or he started a held task again), or the carry-on is seen
        // delivered: the line is done.
        if ((stopped || told || held) && c.InTurn) return new ReserveStep.ClearLine(c.TaskId, c.SessionId);
        if (told && c.CarryOnSent && c.CarryOnDelivered) return new ReserveStep.ClearLine(c.TaskId, c.SessionId);
        // Stopped and idle, and the reserve is over: told to carry on, the pace pacing the delivery. A CarryOnLine this run
        // of Deskbar did not send (a restart in between) is sent again. Unless the task waits on Petre or is done: then
        // the line is only taken back (NOTHING TO CARRY ON in the header).
        if ((stopped || (told && !c.CarryOnSent)) && !inReserve && mayResume)
            return c.Rests ? new ReserveStep.LetRest(c.TaskId, c.SessionId) : new ReserveStep.CarryOn(c.TaskId, c.SessionId);
        return Maybe<ReserveStep>.None;
    }

    /// <summary>
    /// The thread's line for a stop: the pace's own reason (PaceDecision.Why, e.g. "the five-hour window is at 86%, inside
    /// the 15% kept for you", which names the full setting too while the reserve has shrunk toward the reset, so the
    /// figure is never claimed wrong), and when the session will be told to carry on.
    /// </summary>
    public static string StoppedNote(string why, bool week, string resetsAt) =>
        week
            ? $"Stopped at the weekly usage reserve: {why}. Deskbar tells it to carry on once the week resets ({resetsAt})."
            // The five-hour reserve shrinks toward the reset (UsagePace.ReserveAt, task ec032b42), so the carry-on can come
            // before it: the reset is the latest it comes, never a promise of that moment.
            : $"Stopped at the usage reserve: {why}. Deskbar tells it to carry on after the reset at {resetsAt}, or sooner as the reserve shrinks toward it.";

    /// <summary>
    /// Points the five-hour window must have left above the reserve before a carry-on goes: a reading that dips just
    /// under the line (the dead reckoning ran ahead of the meter) would otherwise give stop, carry-on, stop again.
    /// </summary>
    public const double CarryOnMargin = 5;

    /// <summary>Whether carry-ons may go: Deskbar's own work goes at all (pace above 0) and the window has the margin left.</summary>
    public static bool MayCarryOn(int pace, double? left) => pace > 0 && (left ?? CarryOnMargin) >= CarryOnMargin;

    /// <summary>
    /// Whether the reading still names the window whose reset is <paramref name="until"/>, the five-hour one or the week's
    /// (their resets within UsageReckoning.SameWindow of it). False after an account switch or a reset by hand, which give
    /// another reset (task baf83d68), and with no reading at all.
    /// </summary>
    public static bool StillTheWindow(DateTimeOffset until, UsageReading? usage) =>
        new[] { usage?.FiveHour?.ResetsAt, usage?.SevenDay?.ResetsAt }
            .Any(reset => reset is { } at && (at - until).Duration() <= UsageReckoning.SameWindow);

    /// <summary>How recently a subagent must have written to its transcript to count as working (SubagentsWorking).</summary>
    public static readonly TimeSpan SubagentsWithin = TimeSpan.FromMinutes(2);

    /// <summary>
    /// The task's session the reserve stop and the hold act on (WORK THAT OUTLIVES THE TURN in the header): one the list
    /// shows running in a process first, then one the list still shows (a session the stop already ended stays listed
    /// without a process, so the same one is followed through its carry-on), then the latest joined. Ties keep the latest
    /// joined, so a task with one session, or whose newest session is the running one, gets the same answer as before.
    /// </summary>
    public static Maybe<TaskSession> SessionToStop(IEnumerable<TaskSession> sessions, IReadOnlyCollection<ClaudeAgent> listed) =>
        sessions
            // Never one that moved to another task (TaskSession.Moved, Deskbar task 7aeaa377): it runs for that task, and
            // on 2026-12-02 the task it had left took seven reserve stops and their thread lines for it.
            .Where(session => !session.Moved)
            .OrderByDescending(session => listed.Any(agent => agent.SessionId == session.Id && agent.HasProcess))
            .ThenByDescending(session => listed.Any(agent => agent.SessionId == session.Id))
            .ThenByDescending(session => session.Joined)
            .TryFirst();
}
