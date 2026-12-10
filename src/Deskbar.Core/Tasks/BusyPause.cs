using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE SOFT PAUSE FOR RUNNING SESSIONS (Deskbar task c454d19a). Petre, 2026-11-29: "you can message claude sessions that
// they're being throttled and should wait until further instruction, not so?", and on the task: "i think it's not only the
// new ones that should be asked to stop if cpu goes above the threshold, but the running ones should also be instructed to
// wait for cpu to go down before continuing".
//
// The machine-busy hold (MachineLoad) stops NEW work through the pace. This class handles the work already RUNNING, and it
// never stops or freezes a process: Claude Code has no pause, a stop loses the turn and a frozen process strands its API
// calls and builds. Instead:
//
//   * PAUSE: while the machine is busy, every BACKGROUND task session busy in a turn is sent PauseMessage, ONCE PER BUSY
//     SPELL, into its mid-turn file (CommentInbox.DeliverNow), which the mail hook hands over after the session's next tool
//     call. The message asks it to start no new build, test run or subagent, to finish the step it is on, end its turn and
//     wait. A build already running carries on until it ends, so relief comes in a minute or two, not at once. It is an
//     instruction the model follows, not enforcement; ClaudeSessions.MachineBusy.cs traces the CPU average when the
//     messages went and two and five minutes later, so whether it works is measured, not assumed.
//   * Left out, as the reserve stop leaves them out: the manager (not a task session), an interactive session and a
//     background one with a Deskbar terminal open (Petre may be typing in it), the usage investigator, and a session whose
//     latest wake was Petre's own AFTER the spell began (he chose to start it while the machine was busy). A session
//     inside a keep-warm round is left out by the caller: its turn is only a ping.
//   * MARK: once a paused session's turn has ended, its task carries Line. That is the RECORD, as with the reserve stop:
//     it lives in tasks.json, so a Deskbar restart in the middle still sends the carry-on. It is written only after the
//     turn ends, because a working session writes its own status line and would overwrite it. While a task carries Line
//     or CarryOnLine, the keeper leaves its session alone, the stalled rules leave it with Claude, and keep-warm counts it
//     as held work, so its cache stays warm however long the spell lasts (ClaudeSessions.ReserveMarked).
//   * CARRY ON: once the machine is no longer busy and Deskbar's own work may go (the pace above 0), each marked task gets
//     CarryOnMessage as a watch nudge (WakeReason.MachineBusyResume). It is Deskbar's own delivery, so the pace holds it
//     for a slot, and the pace climbs back from 0 one a minute after a spell (UsagePace.RampAfterBusy): they come back one
//     at a time. The line becomes CarryOnLine. Not before a whole window of load has been measured since Deskbar started
//     (MachineLoadState.Measuring): right after a restart the empty start reads as calm (Deskbar task d2952322).
//   * A RESTART BEFORE THE MARK: who was told lives in memory until the mark, so a restart between the pause and the turn's
//     end would lose it. After a start the caller takes up the ledger's unanswered pauses (Unanswered) as told.
//   * CLEAR: once the session works again (the carry-on arrived, or Petre commented), or the ledger shows the carry-on
//     delivered, the line is taken back. Only a line that starts exactly with one of the soft pause's lines is ever touched.
//   * A COMMAND CLAUDE CODE STOPPED FOR LOW MEMORY (Deskbar task c8277135, MemoryReap has the story): Claude Code stops a
//     session's background command when memory runs critically low and tells the session to start it again only when
//     asked, so the session waits for an asking nobody sends. The caller reads that from the transcript (the candidate's
//     Reaped). Once the session's turn is over its task carries ReapLine (MarkReap), a record like Line, with the same
//     effects on the keeper, the stalled rules and keep-warm. Once memory has room (ReapRoom: the machine not busy and the
//     memory average under the release threshold, a whole window after the stop) the session gets ReapCarryOnMessage on
//     the same road as CarryOnMessage (CarryOn with Reaped), and the line becomes CarryOnLine as for any carry-on. A task
//     marked Line whose session also waits on such a stop waits for the room too, and gets the reap's words.
//   * FINISHED TASKS ARE NOT HELD (Deskbar task c200edf4). Petre, 2026-12-08, on an iam.ge task whose pull request had
//     merged and deployed and whose session only had a problem-report thread left to answer: "for a finished task, it
//     shouldn't be limited by resources". It was told to pause at 00:01 and again at 00:07, marked twice, and its
//     repository watch's nudge waited five minutes for a slot. A task whose work is merged (the candidate's Finished) is
//     never paused, and one marked before it finished (or a pause that landed just before the merge) is told to carry on
//     at once, busy or not, as long as the usage would let Deskbar's work go if the machine were calm
//     (Plan's finishedMayCarryOn: UsagePace.BesideBusy above 0). The usage reserve and the watch's hold still hold it: they
//     are about the subscription, not the PC. A low-memory stop (Reaped) still waits for memory to have room, since Claude
//     Code would only stop the command again. CommentWaker lets the carry-on, and every other message of Deskbar's to a
//     finished task, past the busy machine the same way (its PastBusy).
//
// A PURE CLASS, like ReserveStop: the verdict, the candidates and what was sent in, the steps out.

/// <summary>One open task's latest session, as the soft pause sees it.</summary>
/// <param name="TaskId">The task.</param>
/// <param name="SessionId">Its latest session.</param>
/// <param name="Background">Whether the session runs in the background (`claude --bg`); an interactive one is never paused.</param>
/// <param name="InTurn">Whether the session is in a turn by ClaudeRunning.InTurn: listed working AND no Stop hook since its last prompt.</param>
/// <param name="StatusLine">The task's status line, to tell a pause already marked.</param>
/// <param name="OwnWakeAt">When its latest wake happened if that was an exempt one (ReserveStop.ExemptWakeAt), or now while a Deskbar terminal is open on it.</param>
/// <param name="Told">When this run of Deskbar sent it PauseMessage, for the spell that was busy then; none if it was not.</param>
/// <param name="PauseDelivered">Whether the wake ledger shows that message landed (CommentWaker drops it when the turn ended first).</param>
/// <param name="CarryOnSent">Whether this run of Deskbar handed it its carry-on (memory only).</param>
/// <param name="CarryOnDelivered">Whether the wake ledger shows that carry-on delivered.</param>
/// <param name="PauseTurn">
/// Whether the session's latest recorded wake is the pause itself. A pause that lands after the turn's last tool call is
/// folded into the inbox when the turn ends and starts a turn of its own (CommentInbox's mid-turn file); that turn is the
/// session reading "wait", not the session working again, so it must not take the line back (review of the branch).
/// </param>
/// <param name="Done">Whether the task is Done: a session that finished its work during the spell is not waiting for anything.</param>
/// <param name="Reaped">When Claude Code stopped the session's background command for low memory, while the session still waits to run it again (MemoryReap.Waiting); none otherwise.</param>
/// <param name="Finished">
/// Whether the task's work is merged (TaskService.Merged) while the task is still open: what is left is the wrap-up (a
/// release to follow, a deploy to check, a thread to answer), which the busy machine does not hold (see FINISHED TASKS).
/// </param>
public sealed record BusyCandidate(Guid TaskId, string SessionId, bool Background, bool InTurn, string StatusLine,
    Maybe<DateTimeOffset> OwnWakeAt, Maybe<DateTimeOffset> Told = default, bool PauseDelivered = false, bool CarryOnSent = false,
    bool CarryOnDelivered = false, bool PauseTurn = false, bool Done = false, Maybe<DateTimeOffset> Reaped = default,
    bool Finished = false, bool Priority = false);

/// <summary>
/// Whether memory has room for a command Claude Code stopped for low memory (see BusyPause's header): Room says the machine
/// is not busy and the memory average is under the release threshold; a stop counts only once Settle has passed since it,
/// so the average covers a stretch after the shortage rather than the moments before it.
/// </summary>
public sealed record ReapRoom(bool Room, DateTimeOffset Now, TimeSpan Settle)
{
    /// <summary>No room: nothing stopped for low memory is sent back.</summary>
    public static readonly ReapRoom None = new(false, DateTimeOffset.MinValue, TimeSpan.Zero);

    /// <summary>Whether a command stopped at <paramref name="stoppedAt"/> may be run again now.</summary>
    public bool For(DateTimeOffset stoppedAt) => Room && Now - stoppedAt >= Settle;
}

/// <summary>What the soft pause does to one task this poll.</summary>
public abstract record BusyStep(Guid TaskId, string SessionId)
{
    /// <summary>Send the working session PauseMessage, into its mid-turn file.</summary>
    public sealed record Pause(Guid TaskId, string SessionId) : BusyStep(TaskId, SessionId);

    /// <summary>The paused session's turn ended: mark its task with Line.</summary>
    public sealed record Mark(Guid TaskId, string SessionId) : BusyStep(TaskId, SessionId);

    /// <summary>
    /// The machine calmed down: tell the session to carry on (paced) and mark CarryOnLine. Reaped: the session waits to run
    /// again a command Claude Code stopped for low memory, so it is told that (ReapCarryOnMessage) instead.
    /// </summary>
    public sealed record CarryOn(Guid TaskId, string SessionId, bool Reaped = false) : BusyStep(TaskId, SessionId);

    /// <summary>
    /// Claude Code stopped the session's background command for low memory at <paramref name="StoppedAt"/> and its turn is
    /// over: mark its task with ReapLine (the thread note goes once per stop, ReapNotedSince).
    /// </summary>
    public sealed record MarkReap(Guid TaskId, string SessionId, DateTimeOffset StoppedAt) : BusyStep(TaskId, SessionId);

    /// <summary>The session works again: take the line back.</summary>
    public sealed record ClearLine(Guid TaskId, string SessionId) : BusyStep(TaskId, SessionId);
}

public static class BusyPause
{
    /// <summary>The status line of a task whose session waits out a busy spell. A record (see the header): never change it.</summary>
    public const string Line = "Waiting for the machine to calm down";

    /// <summary>
    /// The status line of a task whose session waits to run again a command Claude Code stopped for low memory (MarkReap).
    /// A record too: never change it.
    /// </summary>
    public const string ReapLine = "Waiting for memory to free up";

    /// <summary>The thread line Deskbar writes when it marks a task with ReapLine.</summary>
    public const string ReapNote =
        "Claude Code stopped this session's background command because memory ran low. Deskbar tells it to run the command again once memory has room.";

    /// <summary>
    /// What a session waiting on a command Claude Code stopped for low memory is told once memory has room (a watch nudge,
    /// WakeReason.MachineBusyResume, as CarryOnMessage). It carries MemoryReap.ToldMarker, which is how the transcript shows
    /// it was told, and says outright that this is the asking Claude Code's note waits for.
    /// </summary>
    public const string ReapCarryOnMessage =
        "memory has room again, so " + MemoryReap.ToldMarker + " and carry on with your task: this is the asking Claude "
        + "Code's note waits for. If you asked the user when to run it, run it now and settle that question with task "
        + "answered. If it is stopped for low memory again, end your turn: Deskbar tells you once there is room. If your "
        + "work no longer needs it, just carry on.";

    /// <summary>The status line while its carry-on waits to be delivered. A record too.</summary>
    public const string CarryOnLine = "Told to carry on after the machine calmed down";

    /// <summary>
    /// What a working session is told while the machine is busy (see the header), after the load in words ("the CPU
    /// averaged 91% over the last 2 minutes"). Keep-warm's rounds may reach it while it waits; they say what they are
    /// themselves (KeepWarm's message), and this says to expect them.
    /// </summary>
    public static string PauseMessage(string why) =>
        // It rides the watch nudge's frame (SessionBriefing.WatchNudge), which ends "Act on it, then go on": the words here
        // say plainly that acting on it means ending the turn, so "go on" is not read as "go on with the work".
        $"this computer is busy ({why}). Do not start any new build, test run or subagent now. Finish the step you are "
        + "on, then end your turn and wait, without going on to the next step: Deskbar sends you \"carry on\" once the "
        + "load drops. Do not change your status line for this. While you wait, Deskbar may send you short keep-warm "
        + "messages that only keep your cache alive; answer them as they ask and do not act on them.";

    /// <summary>What a paused session is told once the machine calmed down (a watch nudge, WakeReason.MachineBusyResume).</summary>
    public const string CarryOnMessage =
        "the computer is no longer busy, so carry on with your task from where you paused. If your work was already "
        + "finished, just end your turn.";

    /// <summary>The steps for this poll.</summary>
    /// <param name="spell">When the current busy spell began; none while the machine is not busy.</param>
    /// <param name="mayCarryOn">Whether Deskbar's own work may go at all now (the pace above 0); carry-ons wait otherwise.</param>
    /// <param name="candidates">The latest session of every open Claude task.</param>
    /// <param name="inFlight">Sessions something is already being done to this poll.</param>
    /// <param name="room">Whether memory has room for a command Claude Code stopped (ReapRoom); none when left out.</param>
    /// <param name="finishedMayCarryOn">
    /// Whether Deskbar's own work could go now if the machine were calm (UsagePace.BesideBusy above 0): a finished task's
    /// carry-on goes then, busy spell or not (see FINISHED TASKS in the header).
    /// </param>
    /// <param name="priorityMayCarryOn">Whether a PRIORITY task's session may be told to carry on now (Deskbar task 861bbb5a,
    /// ClaudeSessions.PriorityRuns): such a task is never paused for the busy machine, and one paused before it was marked
    /// is carried on as a finished one is, without waiting for the spell to end.</param>
    public static IReadOnlyList<BusyStep> Plan(Maybe<DateTimeOffset> spell, bool mayCarryOn, IEnumerable<BusyCandidate> candidates,
        IReadOnlySet<string> inFlight, ReapRoom? room = null, bool finishedMayCarryOn = false, bool priorityMayCarryOn = false) =>
        candidates
            .Where(c => !inFlight.Contains(c.SessionId))
            // A PRIORITY TASK IS NOT HELD BY THE BUSY MACHINE (Deskbar task 861bbb5a, TaskItem.Priority): Step treats it as it
            // treats a FINISHED one (the header), with its own "may carry on", which the 5% usage line and his hold decide.
            // A merged priority task carries on when either rule lets it (review).
            .Select(c => c.Priority
                ? Step(spell, mayCarryOn, priorityMayCarryOn || c.Finished && finishedMayCarryOn, room ?? ReapRoom.None, c with { Finished = true })
                : Step(spell, mayCarryOn, finishedMayCarryOn, room ?? ReapRoom.None, c))
            .Where(step => step.HasValue)
            .Select(step => step.Value)
            .ToList();

    static Maybe<BusyStep> Step(Maybe<DateTimeOffset> spell, bool mayCarryOn, bool finishedMayCarryOn, ReapRoom room, BusyCandidate c)
    {
        var marked = c.StatusLine.StartsWith(Line, StringComparison.Ordinal);
        var told = c.StatusLine.StartsWith(CarryOnLine, StringComparison.Ordinal);
        var reapMarked = c.StatusLine.StartsWith(ReapLine, StringComparison.Ordinal);
        // A Done task's session finished its work: nothing waits, so its line goes and it is never marked or carried on
        // (a carry-on for a Done task is dropped by CommentWaker, and its line would then stand for good; review).
        if (c.Done) return marked || told || reapMarked ? new BusyStep.ClearLine(c.TaskId, c.SessionId) : Maybe<BusyStep>.None;
        // Working again while marked: the carry-on arrived, Petre commented, or something of his woke it. Not the turn the
        // pause itself started (PauseTurn): that is the session reading "wait".
        if ((marked || told || reapMarked) && c.InTurn && !c.PauseTurn) return new BusyStep.ClearLine(c.TaskId, c.SessionId);
        // Marked for a low-memory stop the transcript no longer shows waiting: it ran the command again (Petre told it to)
        // or the stops came too often (MemoryReap.MaxStops), so nothing of Deskbar's is due and the line goes.
        if (reapMarked && c.Reaped.HasNoValue) return new BusyStep.ClearLine(c.TaskId, c.SessionId);
        if (told && c.CarryOnSent && c.CarryOnDelivered) return new BusyStep.ClearLine(c.TaskId, c.SessionId);
        if (spell.TryGetValue(out var since) && c.Background && c.InTurn)
        {
            // Once per spell: a session told in this spell is not told again, however long its step takes; nor one already
            // marked (its turn now is the pause's own), nor one in the turn the pause started.
            var toldThisSpell = c.Told.Map(at => at >= since).GetValueOrDefault(false);
            var own = c.OwnWakeAt.Map(at => at >= since).GetValueOrDefault(false);
            // Nor a finished task's (FINISHED TASKS in the header): its wrap-up is not held by the busy machine.
            return toldThisSpell || own || marked || told || c.PauseTurn || c.Finished ? Maybe<BusyStep>.None : new BusyStep.Pause(c.TaskId, c.SessionId);
        }
        // Told to pause, the message landed, and its turn is over: the record goes on its task, busy or not (it is waiting
        // for "carry on"). A message CommentWaker dropped (the turn ended before it could land) marks nothing: that session
        // finished on its own and is not waiting for anything.
        // Never over another record: the reserve stop's lines or Petre's hold (ReserveStop) say more, and their own roads
        // bring the session back.
        // A finished task (the header) is not marked when its carry-on may go now: it is told to carry on straight away, so
        // its thread does not say it waits out the busy machine a moment before the carry-on says it no longer does.
        if (c.Told.HasValue && c.PauseDelivered && !c.InTurn && !marked && !told && !reapMarked && !OtherRecord(c.StatusLine))
            return c.Finished && finishedMayCarryOn && c.Reaped.HasNoValue
                ? new BusyStep.CarryOn(c.TaskId, c.SessionId)
                : new BusyStep.Mark(c.TaskId, c.SessionId);
        // Claude Code stopped its background command for low memory and its turn is over: the record goes on its task, so
        // the carry-on below is due once memory has room. Never over another record, as Mark. Only a background session,
        // as the pause (review of the branch): in an interactive one Petre is at the keyboard and decides himself.
        if (c.Reaped.TryGetValue(out var stoppedAt) && c.Background && !c.InTurn && !marked && !told && !reapMarked && !OtherRecord(c.StatusLine))
            return new BusyStep.MarkReap(c.TaskId, c.SessionId, stoppedAt);
        // Calm again and Deskbar's own work may go: told to carry on, paced. A CarryOnLine this run did not send (a restart
        // in between) is sent again: at worst one extra "carry on", never a session left waiting for good.
        // The turn the pause itself started (PauseTurn) does not hold the carry-on back (Deskbar-reports #20, review): after
        // a Deskbar restart no hook has been heard, so InTurn falls back to the list, which calls a session waiting on a
        // background job of its own "working" until that job ends. Its line would then stand with nothing to take it back.
        // If the session really is in a turn, the carry-on goes into its inbox and is read at that turn's Stop.
        // A session waiting to run again what Claude Code stopped for low memory waits for the room too (ReapRoom), and is
        // told that in so many words (CarryOn's Reaped); a CarryOnLine sent again after a restart picks the same words.
        // A FINISHED TASK (the header) is told to carry on while the machine is still busy, as soon as the usage alone would
        // let Deskbar's work go (finishedMayCarryOn): a session that paused before its pull request merged, or one whose
        // pause landed just before, does not wait out the spell for its wrap-up.
        var reaped = c.Reaped.HasValue;
        var calm = spell.HasNoValue && mayCarryOn || c.Finished && finishedMayCarryOn;
        if ((marked || reapMarked || (told && !c.CarryOnSent)) && calm && (!c.InTurn || c.PauseTurn)
            && (!reaped || room.For(c.Reaped.Value)))
            return new BusyStep.CarryOn(c.TaskId, c.SessionId, reaped);
        return Maybe<BusyStep>.None;
    }

    /// <summary>
    /// The thread line Deskbar writes when it marks a task (Mark). A record too: Unanswered's caller reads it to tell a
    /// pause an earlier run already marked, so never change it.
    /// </summary>
    public const string MarkNote =
        "The machine is busy, so this task's session finished its step and waits. Deskbar tells it to carry on once the load drops.";

    /// <summary>
    /// Whether an earlier run already marked this task for a pause sent at <paramref name="pausedAt"/>: its thread carries
    /// Deskbar's MarkNote from then on. Such a pause is not taken up again (review of the branch): the session may have
    /// worked since, woken by something the ledger does not record (a background job of its own finishing), and written a
    /// line of its own, which a second Mark would overwrite and the carry-on's ClearLine would then empty.
    /// </summary>
    public static bool MarkedSince(TaskItem task, DateTimeOffset pausedAt) =>
        task.Comments.Any(comment => comment.At >= pausedAt && comment.Markdown == MarkNote
            && comment.SessionId.Map(id => id == TaskComment.DeskbarAuthor).GetValueOrDefault(false));

    /// <summary>
    /// Whether the task's thread already says ReapNote for a stop at <paramref name="stoppedAt"/> (review of the branch): a
    /// comment of Petre's takes the line back while the session answers, and the turn's end marks it again for the same
    /// stop, which must not write the note a second time. Read from the thread, so it holds across a restart.
    /// </summary>
    public static bool ReapNotedSince(TaskItem task, DateTimeOffset stoppedAt) =>
        task.Comments.Any(comment => comment.At >= stoppedAt && comment.Markdown == ReapNote
            && comment.SessionId.Map(id => id == TaskComment.DeskbarAuthor).GetValueOrDefault(false));

    /// <summary>How old a pause an earlier run of Deskbar sent may be and still be taken up after a restart (Unanswered).</summary>
    public static readonly TimeSpan RecoverFor = TimeSpan.FromHours(12);

    /// <summary>
    /// The pauses an earlier run of Deskbar sent that nothing has followed: each session whose latest wake in the ledger is
    /// a MachineBusyPause no older than RecoverFor, with when that pause went. The caller reads this once after a start and
    /// treats each as told by this run (its Told), so the turn's end still marks the task and the carry-on still comes.
    /// </summary>
    /// <remarks>
    /// WHY (Deskbar task d2952322). Who was told lives in memory until Mark writes Line onto the task, and Mark waits for the
    /// turn to end. On 2026-12-04 Deskbar told four sessions to pause at 11:28:58 and restarted at 11:30:20 (an update);
    /// two of them ended their turns after that, the new run had no memory of telling them, so neither was marked and
    /// neither was ever told to carry on. They wrote "waiting for the CPU" lines of their own and sat idle long after the
    /// machine calmed down. The wake ledger is on disk, and a pause enters it only once it landed in the session, so it
    /// survives the restart; a later wake of any kind (the carry-on, a comment, a stall ask) means the pause is no longer
    /// the last word and nothing is taken up. RecoverFor keeps a pause from days ago, followed only by Petre typing in the
    /// terminal (which no ledger entry records), from being marked long after.
    /// </remarks>
    public static IReadOnlyDictionary<string, DateTimeOffset> Unanswered(IEnumerable<WakeEntry> entries, DateTimeOffset now) =>
        entries
            .GroupBy(entry => entry.SessionId)
            .Select(group => group.MaxBy(entry => entry.At)!)
            .Where(entry => entry.Reason == WakeReason.MachineBusyPause && now - entry.At <= RecoverFor)
            .ToDictionary(entry => entry.SessionId, entry => entry.At);

    // Internal for MachineLoadReport.How (task 42c36ad7): a task under one of these records is not held by the machine.
    internal static bool OtherRecord(string line) =>
        ReserveStop.StoppedForLimits(line) || line.StartsWith(ReserveStop.CarryOnLine, StringComparison.Ordinal)
        || ReserveStop.IsHeld(line);

    /// <summary>Whether a task carries one of the soft pause's lines (the keeper, the stalled rules and keep-warm read it).</summary>
    public static bool Marked(string statusLine) =>
        statusLine.StartsWith(Line, StringComparison.Ordinal) || statusLine.StartsWith(CarryOnLine, StringComparison.Ordinal)
        || statusLine.StartsWith(ReapLine, StringComparison.Ordinal);
}
