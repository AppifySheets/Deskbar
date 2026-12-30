using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE PACE (step 3 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md; the sum, the reserves and the guards are in
// Core's UsagePace). This half keeps the decision and hands it to every gate:
//
//   * Cap (ClaudeSessions.cs) reads CurrentPace().Pace instead of AppState.ClaudeMaxSessions, so FreeSlots and AtCap, and
//     with them the keeper's resumes, the queued starts, the wrap_up and held wakes, the stalled ask and CommentWaker's
//     held deliveries, all follow the window. The setting stays the ceiling.
//   * The decision is worked out again whenever a gate asks, from the last reading (state.json), the latest dead
//     reckoning (Estimate) and the settings, with the decision before it for the guards. Asking twice in one moment gives
//     the same answer: the rise guard counts from when the pace last changed. A change is traced once.
//   * PaceHold is the usage watch's seam (task ec5efb52, docs/superpowers/specs/2026-11-29-usage-watch-design.md, section
//     3): a reason while its hold is tripped, which sets the pace to 0 for every road but Petre's own. None by default.
//   * KEEP-WARM'S SET-ASIDE (task c7626c04, docs/superpowers/specs/2026-11-29-keep-warm-while-held-design.md, "The
//     budget"): while keep-warm is on, what is left of its budget this window (KeepWarm.Budget less the rounds' spend,
//     ClaudeSessions.KeepWarm.cs) slows the pace's even sum, so Deskbar's own work thins out before the line. It no longer
//     moves the reserve line itself (task ec032b42: with 4.4 points set aside the stop fired at 81%), so the rounds' pings
//     past the line spend from the reserve. Only what is LEFT of the budget: what the rounds already spent is in the
//     meter's `used`, and counting it again would hold Deskbar's work back twice.
//   * The manager (ManagerActions) asks Stops before an event wake: none while Deskbar's own work is stopped (the reserve
//     or a hold). Petre's own message to it goes another road and is never held.
//   * `task go` and `task open-session` through the pipe resume only while a slot is free (WakeNow, PipeHeld).
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// The usage watch's hold (see the header): a reason while it is tripped, which sets the pace to 0 for Deskbar's own
    /// work. None by default.
    /// </summary>
    public Func<Maybe<string>> PaceHold { get; set; } = () => Maybe<string>.None;

    // Points of the five-hour window kept out of the pace's `left` for keep-warm rounds (see the header).
    double KeepWarmSetAside() =>
        manager.State.ClaudeKeepWarmInEffect
            ? Math.Max(0, KeepWarm.Budget - KeepWarm.Spent(keptRounds, KeepWarm.WindowStart(manager.State.Usage, scheduler.Now)))
            : 0;

    /// <summary>How many of Deskbar's own deliveries wait in CommentWaker for a slot (its HeldCount), for the bar's count.</summary>
    public Func<int> HeldDeliveries { get; set; } = () => 0;

    Maybe<PaceDecision> pace = Maybe<PaceDecision>.None;

    /// <summary>The pace now (UsagePace.Next over the decision before). Called on the UI thread.</summary>
    // What the pace is worked out from now; the reserve stop (ClaudeSessions.ReserveStop.cs) reads the same input.
    PaceInput PaceInputNow() =>
        new(scheduler.Now, manager.State.Usage, Estimate, manager.State.PaceSettings, KeepWarmSetAside(), PaceHold(),
            // Pacing step 4 (ClaudeSessions.Reloads.cs): admitted cold reloads the reckoning has not seen yet.
            ReloadsUnread(),
            // The machine-busy hold (task c454d19a, ClaudeSessions.MachineBusy.cs): 0 while the machine is busy.
            BusyHold(),
            // The climb out of a busy spell steps faster while the load stays low (task b4030bec, MachineLoad.Calm).
            LoadCalm());

    /// <summary>
    /// The pace's decision while the window is inside a reserve (UsagePace.Reserve, whatever the alarm's hold or the
    /// machine-busy hold say), none otherwise: what Petre's own start or comment asks about first (ReserveAsk, task
    /// 7b445bda). Called on the UI thread.
    /// </summary>
    public Maybe<PaceDecision> InReserve() => UsagePace.Reserve(PaceInputNow());

    public PaceDecision CurrentPace()
    {
        var next = UsagePace.Next(pace, PaceInputNow());
        if (pace.HasNoValue || pace.Value.Pace != next.Pace || pace.Value.Mode != next.Mode)
        {
            trace?.Invoke(UsagePace.TraceLine(next));
            // The usage log (task 3206e543): every change, with its why.
            Log(UsageEventKind.Pace, Maybe<Guid>.None, UsageEvents.Pace(pace, next));
        }
        pace = next;
        return next;
    }

    /// <summary>
    /// Whether Deskbar's own automatic work is stopped altogether (the reserve, or the usage watch's hold): the manager's
    /// event wakes wait then (section 4 of the design).
    /// </summary>
    public bool StopsAutomaticWork() => CurrentPace().Stops;

    /// <summary>How many starts, resumes and deliveries of Deskbar's own wait for a slot now.</summary>
    public int Waiting() => QueuedForSlot() + pendingStarts.Count() + HeldDeliveries();

    // THE QUEUED RESUMES THAT WAIT FOR A SLOT, not for the reset (task 7b445bda, review of the branch). A cold resume past
    // the setting's line (ColdWakeHeld) waits at the head of the queue until the five-hour window resets, hours perhaps,
    // so it takes no slot: counted, it kept every message of Deskbar's waiting "for a free slot" behind it, a warm one's
    // too, and kept pickup from starting anything (Waiting) until the reset. CommentWaker's cold-held messages are left
    // out of HeldDeliveries the same way (its HeldCount).
    // A priority task's resume is never held by the line (NextAdmitted), so it counts as before.
    int QueuedForSlot() => queue.Count(resume => PriorityRuns(resume.TaskId) || ColdWakeHeld(resume.Session.Id).HasNoValue);

    /// <summary>
    /// How many of Deskbar's own messages may start a turn now (CommentWaker holds and releases by it): the free slots
    /// less the starts and resumes already queued for one, which were asked for first and go first. Without that, a held
    /// watch nudge on a Backlog task, released on the list's emission before the poll drains the queue, would take the
    /// slot of a queued resume of a task that waits on Petre, and under a low pace for hours (review of step 3).
    /// </summary>
    public int FreeSlotsForMessages() => Math.Max(0, FreeSlots() - QueuedForSlot() - pendingStarts.Count());

    // THE SLOTS BESIDE THE BUSY MACHINE (Deskbar task c200edf4, UsagePace.BesideBusy): what the usage alone would allow,
    // the machine's load set aside. A finished task's messages (TaskService.Finished) and the deploy checks go on these
    // while the machine is busy (CommentWaker's PastBusy), and a finished task's carry-on is planned on them
    // (BusyPause's finishedMayCarryOn). The queued starts and resumes are not taken off, unlike FreeSlotsForMessages:
    // the busy machine holds them all, so on a busy evening they would take every slot from the light work this is for.
    // While the machine is NOT what holds the pace this is FreeSlotsForMessages itself, so outside a spell nothing jumps
    // the queue it would otherwise wait behind.

    /// <summary>The pace the usage alone gives now (UsagePace.BesideBusy): the pace itself unless the machine is what holds it.</summary>
    public int PaceBesideBusy() => UsagePace.BesideBusy(CurrentPace(), PaceInputNow());

    /// <summary>How many of Deskbar's own messages that the busy machine does not hold may start a turn now (see above).</summary>
    public int FreeSlotsBesideBusy() =>
        CurrentPace().Mode == PaceMode.Busy ? ClaudeRunning.FreeSlots(PaceBesideBusy(), Running()) : FreeSlotsForMessages();

    // A CARRY-ON SAYS WHAT HOLDS IT (task f60e7e6f; the reasons and the readers are in Core's CarryOnWait). Once a poll,
    // after the reserve stop and the machine-busy pause have written their carry-ons: every open task whose line is a
    // carry-on gets, after the line's own words, what keeps its message back now, or the bare words once nothing does.
    // CommentWaker holds a carry-on while FreeSlotsForMessages is 0, so that is the test. The words are HeldBecause's,
    // the same a queued resume's line carries, when the pace or the cap is full; when slots are free and the queued
    // starts and resumes take them all, those are what it waits behind. Written only when the words change, as
    // NoteQueuedResumes does, so a long wait costs one save per task, not one per poll, and reworded in place
    // (RewordStatusLine): the task's UpdatedAt stays, so the order held wakes go in when a slot frees, which ends with
    // UpdatedAt, does not move a carry-on ahead each time its reason changes (review of the branch). Only a task whose
    // line is still a carry-on is touched: a session that wrote its own line, or a hold placed meanwhile, is left alone.
    void NoteCarryOnWaits()
    {
        var reason = MessagesHeldBecause();
        var stops = StopsAutomaticWork();
        tasks.Board.Tasks
            .Where(task => task.IsOpen)
            // One that skips a full pace (CarriesPastPace, Deskbar task 7e9980b9) is not held by it, so its line names nothing.
            .Select(task => (Task: task, Line: CarryOnWait.LineFor(task.StatusLine,
                !stops && CarriesPastPace(task.Id) ? Maybe<string>.None : reason)))
            .Where(item => item.Line.HasValue && item.Line.Value != item.Task.StatusLine)
            .ToList()
            .ForEach(item => tasks.RewordStatusLine(item.Task.Id, item.Line.Value)
                .TapError(e => trace?.Invoke($"claude sessions: no carry-on reason on {item.Task.Id}: {e}")));
    }

    /// <summary>
    /// What holds Deskbar's own messages now, or None while one may go: the words a carry-on's line gets (NoteCarryOnWaits),
    /// and, outside a busy spell, what MessagesHeldByUsage reads for CommentWaker (Deskbar task a70d8864).
    /// </summary>
    public Maybe<string> MessagesHeldBecause() =>
        FreeSlotsForMessages() > 0 ? Maybe<string>.None
        : FreeSlots() == 0 ? Maybe.From(HeldBecause("runs"))
        : Maybe.From(QueuedAhead(QueuedForSlot() + pendingStarts.Count()));

    /// <summary>
    /// Why the USAGE holds Deskbar's own messages now, in the pace's words, or None while nothing does or only a slot does
    /// (the cap, starts and resumes ahead). CommentWaker reads it to file a held wake under Usage limit rather than under
    /// "Waiting for a slot" (Deskbar task a70d8864, TaskService.WakeHeldByUsage).
    /// </summary>
    // THE BUSY MACHINE HIDES THE USAGE (review of the branch). UsagePace.Target decides the busy machine before the reserves,
    // so in a busy spell MessagesHeldBecause gives "machine busy" even with the week at 99%, and every held wake would read
    // as a slot's although the week reserve still holds it once the load drops. So in a busy spell the usage alone is asked,
    // as UsagePace.BesideBusy does: what holds the messages with the machine set aside, and only if that is a usage reason.
    // That is also exactly what holds a finished task's message (CommentWaker's PastBusy, held on FreeSlotsBesideBusy).
    public Maybe<string> MessagesHeldByUsage()
    {
        if (CurrentPace().Mode != PaceMode.Busy) return MessagesHeldBecause().Where(UsagePace.IsUsageReason);
        var alone = UsagePace.Target(PaceInputNow() with { Busy = Maybe<string>.None });
        // Full slots under a pace at its ceiling are the cap's, not the usage's (task d5ffd8e0, UsagePace.UsageHoldsBesideBusy).
        return ClaudeRunning.FreeSlots(alone.Pace, Running()) > 0 ? Maybe<string>.None
            : UsagePace.UsageHoldsBesideBusy(alone, HeldUntil(alone.Mode), TimeZoneInfo.Local);
    }

    // The words for starts and resumes that take every free slot ahead of the messages (FreeSlotsForMessages).
    static string QueuedAhead(int ahead) =>
        ahead == 1 ? "a start or resume goes first" : $"{ahead} starts and resumes go first";

    // The words after "Waits to start: " or "Waits to resume: ", and in the cap's trace: the pace's when it, not the
    // setting, holds the work (section 7), naming what holds it and until when (UsagePace.QueuedReason, task baf83d68),
    // else the plain cap's as before.
    // With pacing off (or no reading) the plain cap's words stay, except while the pace climbs back out of a busy spell
    // (RampAfterBusy climbs there too): then the machine holds the work, and "10 task sessions are running" would file it
    // under "Waiting for a slot" while fewer run (Deskbar-reports #47).
    string HeldBecause(string verb) =>
        CurrentPace() is { Binds: true } decision && (decision.Mode is not (PaceMode.Off or PaceMode.NoReading) || UsagePace.ClimbsBackAfterBusy(decision))
            ? UsagePace.QueuedReason(decision, HeldUntil(decision.Mode), TimeZoneInfo.Local,
                // The hold's signals (task 3206e543): "usage held (reload-storm) until 20:36", so the time says what it ends.
                decision.Mode == PaceMode.Held ? LiveHold(scheduler.Now).Map(h => string.Join(", ", h.Trips.Select(trip => trip.Signal))) : Maybe<string>.None)
            : $"{Cap} task sessions are running, the most Deskbar {verb} at once";

    // THE RESERVE HOLDS A START NOBODY CLICKED FOR, PACING ON OR OFF (Deskbar task 6ea4e6fb, review of the branch). With
    // pacing on, the pace is 0 inside the reserve, so FreeSlots already holds the start queue. With pacing off the pace is
    // the setting's number, and a capped start launched on any free slot while the reserve question
    // (UsagePace.Reserve, which holds "either way") went on asking. So an add box's task Petre answered No for, which waits
    // in this queue until the usage allows, would have started at once, and ReserveStop would have stopped it a poll later.
    // Starts only: what the cap holds of resumes and deliveries is unchanged.
    //
    // NOT ON A BLIP (second review). Near the line the reserve's answer flickers (a fresh reading pulls the estimate back to
    // 84.6%, ClaudeSessions.ReserveStop.cs). With pacing on the pace rises by one a minute at most after the reserve
    // (UsagePace.RiseEvery), so a blip lets one start go; with pacing off one poll outside it would let every waiting start
    // go up to the cap, and the next poll back inside would stop them all at the reserve. So the hold lasts until the
    // reserve has been clear for RiseEvery, and the queue then drains one start per RiseEvery (lastReserveRelease), as the
    // pace's own rise would let it.
    bool ReserveHoldsStarts()
    {
        var now = scheduler.Now;
        if (InReserve().HasValue)
        {
            lastInReserve = now;
            return true;
        }
        return lastInReserve is { } inside && (now - inside < UsagePace.RiseEvery
            || lastReserveRelease is { } released && released > inside && now - released < UsagePace.RiseEvery);
    }

    // When the reserve last held the start queue, and when a start last went after it (ReserveHoldsStarts, NoteReserveRelease).
    DateTimeOffset? lastInReserve;
    DateTimeOffset? lastReserveRelease;

    // A waiting start went while the reserve's after-blip pacing applies (ReleaseStarts): the next waits RiseEvery.
    void NoteReserveRelease()
    {
        if (lastInReserve is not null) lastReserveRelease = scheduler.Now;
    }

    // The words after "Waits to start: ": the pace's or the cap's (HeldBecause), but the reserve's own words while the
    // reserve holds the queue with pacing off (ReserveHoldsStarts), so the task's line says "usage reserve until the 14:50
    // reset" and the Inbox files it under Usage limit, not under Waiting for a slot.
    // While the Claude login is dead, the login's words (task f106a9d2, LoginHoldsStarts): no slot or pace frees the start then.
    string StartHeldBecause() =>
        LoginHoldsStarts() ? ClaudeLogin.StartReason
        : CurrentPace() is { Binds: true } decision && decision.Mode is not (PaceMode.Off or PaceMode.NoReading)
            ? HeldBecause("starts")
            : InReserve() is { HasValue: true } reserve
                ? UsagePace.QueuedReason(reserve.Value, HeldUntil(reserve.Value.Mode), TimeZoneInfo.Local)
                : HeldBecause("starts");

    // When what holds the work ends, for HeldBecause: the usage watch's hold its EndsAt (renewed by a new trip, so it can
    // move later), the reserve the five-hour window's reset, the week reserve the week's. None for the pace's own sum,
    // which has no end time, and when the reading lacks the window.
    Maybe<DateTimeOffset> HeldUntil(PaceMode mode) => mode switch
    {
        PaceMode.Held => LiveHold(scheduler.Now).Map(hold => hold.EndsAt),
        PaceMode.Reserve when manager.State.Usage?.FiveHour is { } five => Maybe.From(five.ResetsAt),
        PaceMode.WeekReserve when manager.State.Usage?.SevenDay is { } week => Maybe.From(week.ResetsAt),
        _ => Maybe<DateTimeOffset>.None,
    };

    // `task go` and `task open-session` sent through the pipe (a session's or the manager's call, WakeReason.PipeGo) go
    // through the pace like the keeper's resumes (section 4): with no free slot the session is not resumed, since a
    // limit-stopped or cut-off session resumed that way reloads its whole context. Petre's own clicks are not held.
    // ClaudeTaskActions asks first, so the pipe's reply carries the refusal to the caller; WakeNow asks again as the last
    // word, for a slot taken in between.
    // A priority task's session (Deskbar task 861bbb5a, PriorityRuns) is resumed past the pace, as it is started past it.
    public Maybe<string> ResumeHeld(WakeReason reason, Guid taskId) =>
        reason == WakeReason.PipeGo && FreeSlots() == 0 && !PriorityRuns(taskId)
            ? Maybe.From($"The session was not resumed: Deskbar's own resumes wait for a free slot now ({UsagePace.Summary(CurrentPace())}). "
                + "Try again later; going to the task by hand is not held.")
            : Maybe<string>.None;
}
