using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE MACHINE-BUSY HOLD, the App's half (Deskbar task c454d19a; the rules and the measurements are in Core's MachineLoad
// and BusyPause).
//
//   * ObserveLoad: the bar's own load readings (SystemStats, one a second; the App subscribes on the UI thread) go through
//     MachineLoad.Next with Petre's settings. A spell's start and end are traced with the averages.
//   * The pace reads it (PaceInputNow's Busy): while busy the pace is 0 with PaceMode.Busy, so every gate the pace feeds
//     holds Deskbar's own work, and the queued status lines say "machine busy" (HeldBecause, UsagePace.QueuedReason).
//   * BusyPauseTick, once a poll after the reserve stop: the soft pause for running sessions. The candidates are built as
//     the reserve stop builds them (a keep-warm round's session left out, a Deskbar terminal counting as Petre's own work
//     now). Pause is a watch nudge that only rides a running turn (WatchNudge.MidTurnOnly; CommentWaker drops it when the
//     turn is over). Mark writes BusyPause.Line once the turn ends, CarryOn sends the paced "carry on" with
//     WakeReason.MachineBusyResume and writes CarryOnLine, ClearLine takes the line back. While a task carries either line,
//     ReserveMarked counts it: the keeper leaves its session alone, the stalled rules leave the task with Claude, and
//     keep-warm keeps its cache warm within its own budget, oldest first as always.
//   * THE MEMORY TRIPS (the memory investigator, spec 2026-12-05-memory-investigator-design.md, section 1): ObserveLoad also feeds
//     MemoryWatch.Next, a second reader of the same samples that trips once per spell when the memory average reaches the
//     threshold, whether or not the hold is on; BusyPauseTick raises a trip once per stop the first time ReapWaiting answers
//     for a session (Claude Code stopped its background command for low memory). Both go out on MemoryTrips, on the UI
//     thread, and the App hands each to MemoryInvestigationActions.Trip, which owns the cooldown and the day's cap.
//   * THE MEASUREMENT (the task: "Measure whether CPU actually falls after the message"): the CPU average when the first
//     pause of a spell went out, and two and five minutes later, is traced and kept for `machine-busy status`.
public sealed partial class ClaudeSessions
{
    MachineLoadState load = MachineLoadState.Empty;

    // Sessions this run of Deskbar told to pause, with when; memory only (the status line is the record once marked).
    ImmutableDictionary<string, DateTimeOffset> busyTold = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // Sessions this run of Deskbar told to carry on after a spell, with when.
    ImmutableDictionary<string, DateTimeOffset> busyCarriedOn = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>
    /// Whether the task's session is being moved to another machine (SessionMover.Moving; Deskbar task 06a12c6c). The busy
    /// hold leaves such a task alone: its Mark, MarkReap or CarryOn would write over the move's "Moving to" line and queue a
    /// wake for a session that is leaving.
    /// </summary>
    public Func<Guid, bool> MovingTask { get; set; } = _ => false;

    // Sessions this run of Deskbar sent back to a command Claude Code stopped for low memory, with that stop's moment
    // (MemoryReap; Deskbar task c8277135). Memory only: after a restart the transcript carries the carry-on's words.
    ImmutableDictionary<string, DateTimeOffset> reapSent = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // Whether the pauses an earlier run sent and nothing followed have been taken up from the wake ledger
    // (BusyPause.Unanswered, Deskbar task d2952322). Once per run, at the first poll that sees the ledger.
    bool busyToldRecovered;

    // The memory watch's state (MemoryWatch: the samples of the last window and whether the average is over the threshold).
    MemoryWatchState memoryWatch = MemoryWatchState.Empty;

    // The memory trips (the header): a Subject written on the UI thread by ObserveLoad and BusyPauseTick.
    readonly Subject<UsageTrip> memoryTrips = new();

    /// <summary>The memory investigator's trips: signal `memory` (the average reached the threshold) and `low-memory-stop` (a command Claude Code stopped for memory).</summary>
    public IObservable<UsageTrip> MemoryTrips => memoryTrips.AsObservable();

    // The stop each session has already raised a trip for (its moment), so one stop trips once, not once a poll. Memory only:
    // after a restart a stop still waiting trips again, which the investigation's cooldown absorbs as a line on the open one.
    ImmutableDictionary<string, DateTimeOffset> reapTripped = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // What the last spell's pause did to the CPU (see the header).
    PauseProbe? pauseProbe;

    sealed record PauseProbe(DateTimeOffset At, double CpuAt, int Sessions, double? After2, double? After5);

    static readonly TimeSpan ProbeFirst = TimeSpan.FromMinutes(2), ProbeSecond = TimeSpan.FromMinutes(5);

    // A pause CommentWaker dropped (the turn ended first) is forgotten after this, so the memory does not grow.
    static readonly TimeSpan UnlandedPauseKept = TimeSpan.FromMinutes(10);

    /// <summary>One load reading (CPU and memory in use, 0..100), from the bar's SystemStats. Called on the UI thread.</summary>
    public void ObserveLoad(double cpu, double memory)
    {
        var settings = manager.State.BusySettings;
        var next = MachineLoad.Next(load, new LoadSample(scheduler.Now, cpu, memory), settings);
        if (next.Busy != load.Busy) trace?.Invoke(MachineLoad.TraceLine(next, settings));
        load = next;
        // The memory watch reads the same sample with the same settings but ignores settings.On (MemoryWatch's header).
        var (watch, tripped) = MemoryWatch.Next(memoryWatch, new LoadSample(scheduler.Now, cpu, memory), settings);
        memoryWatch = watch;
        if (tripped)
            memoryTrips.OnNext(new UsageTrip(scheduler.Now, MemoryInvestigations.BusySignal, Inv($"{MemoryWatch.Average(watch):0}% in use")));
    }

    // The pace's Busy input (PaceInputNow).
    // Also the hosted start's hold on a server (RemoteHosting): a busy server refuses a start and the client re-sends it.
    internal Maybe<string> BusyHold() => MachineLoad.Hold(load);

    // This PC's load as server-first placement's overflow line reads it (SessionPlacement.WhyNotHere): the busy hold's
    // averages over its window, none before the first reading, and the sessions in a turn as this PC's own cap counts them,
    // plus the local starts still waiting for a slot (review finding 7): those will run here too, so one placement pass
    // cannot move every waiting start into the local queue past the overflow cap.
    // WouldWait is StartHere's own gate for a start nobody clicked for (second review, finding 4): the overflow line counts
    // sessions against the configured cap, but StartHere launches only on a free slot under the PACE (Cap), with nothing
    // queued and no reserve or login hold, so a start placed here past those would sit in "Waits to start" while a server
    // freed up. Placement waits on it instead.
    internal Core.Remote.ThisPcLoad PlacementLoad() =>
        new(load.Cpu, load.Memory, SessionsInTurn() + pendingStarts.Count())
        {
            WouldWait = !pendingStarts.IsEmpty ? "other starts wait their turn here"
                : FreeSlots() <= 0 ? $"no free slot, {Running()} of {Cap} running"
                : ReserveHoldsStarts() ? "the usage reserve holds starts"
                : LoginHoldsStarts() ? "the Claude login is not working"
                : Maybe<string>.None,
        };

    // The pace's Calm input (PaceInputNow): the last few seconds' load is under the release thresholds, so the climb out
    // of a busy spell may step faster (Deskbar task b4030bec, MachineLoad.Calm).
    bool LoadCalm() => MachineLoad.Calm(load, manager.State.BusySettings, scheduler.Now);

    /// <summary>`machine-busy status` in words: the averages now, whether it holds, and what the last pause did.</summary>
    public Maybe<string> MachineBusyNow()
    {
        var settings = manager.State.BusySettings;
        if (load.Samples.IsEmpty) return Maybe<string>.None;
        var averages = Inv($"over the last {settings.Minutes} min the CPU averaged {load.Cpu.GetValueOrDefault():0}% and memory in use {load.Memory.GetValueOrDefault():0}%");
        var state = !settings.On ? "off"
            : load.Busy ? $"busy since {Clock(load.BusySince.Value)}: Deskbar's own work waits"
            : "not busy";
        var probe = pauseProbe is { } p
            ? Inv($"; the last pause told {p.Sessions} session{(p.Sessions == 1 ? "" : "s")} to wait at {Clock(p.At)} with the CPU at {p.CpuAt:0}%")
                + (p.After2 is { } two ? Inv($", {two:0}% two minutes later") : "")
                + (p.After5 is { } five ? Inv($", {five:0}% five minutes later") : "")
            : "";
        return $"{state}; {averages}{probe}";
    }

    /// <summary>
    /// The load for the manager's overview and `machine-busy status` (task 42c36ad7, MachineLoadReport): the averages, the
    /// spell, and the open tasks whose session was asked to finish its step and wait. None before the first reading.
    /// </summary>
    public Maybe<MachineLoadNow> MachineLoadNow() =>
        load.Samples.IsEmpty
            ? Maybe<MachineLoadNow>.None
            : new MachineLoadNow(load.Cpu.GetValueOrDefault(), load.Memory.GetValueOrDefault(), load.BusySince, load.Why,
                // busyTold is keyed by session; a pause Mark has taken is gone from it, its task's line says the rest. Only a
                // pause that LANDED (its wake was recorded) counts: one CommentWaker dropped because the turn ended first stays
                // in busyTold for UnlandedPauseKept, and that session finished on its own and waits for nothing (review).
                AskedToPause(WakeEntries()));

    // The open tasks whose session was told to pause, the pause landed, and Mark has not taken it yet.
    IReadOnlyList<Guid> AskedToPause(IReadOnlyList<WakeEntry> entries) =>
        busyTold
            .Where(pair => LatestWake(entries, pair.Key, entry => entry.Reason == WakeReason.MachineBusyPause && entry.At >= pair.Value).HasValue)
            .Select(pair => LatestOfOpenTask(pair.Key))
            .Where(task => task.HasValue)
            .Select(task => task.Value.Id)
            .Distinct()
            .ToList();

    void BusyPauseTick(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now)
    {
        ProbeAfterPause(now);
        var spell = manager.State.BusySettings.On ? load.BusySince : Maybe<DateTimeOffset>.None;
        var entries = WakeEntries();
        RecoverBusyTold(entries, now);
        // Grouped once per tick (ReserveStop's BySession): each candidate below reads only its own session's entries.
        var bySession = BySession(entries);
        var candidates = tasks.Board.Tasks
            // Not a helper (Deskbar task 2cac9192): its starter decides when it runs, and Deskbar never writes into it.
            .Where(task => task.IsClaudes && task.IsOpen && !task.IsHelper && !MovingTask(task.Id))
            .Select(task => (Task: task, Session: LatestSession(task)))
            .Where(pair => pair.Session.HasValue && !InKeepWarm(pair.Session.Value.Id))
            .Select(pair => (pair.Task, Session: pair.Session.Value, Agent: listed.TryFirst(agent => agent.SessionId == pair.Session.Value.Id)))
            .Select(item =>
            {
                var told = busyTold.TryGetValue(item.Session.Id, out var toldAt) ? Maybe.From(toldAt) : Maybe<DateTimeOffset>.None;
                var hosted = item.Session.Hosted;
                return (Host: hosted ? item.Session.Host : Maybe<Guid>.None, Candidate: new BusyCandidate(item.Task.Id, item.Session.Id,
                    // A session on the paired server (part B) runs there as Deskbar started it, never in a terminal here: a
                    // background one. Petre's terminal on its task still exempts it (OwnWakeAt below).
                    hosted || item.Agent.Map(agent => agent.Background).GetValueOrDefault(false),
                    // In a turn by the hooks as well as the list (ClaudeRunning.InTurn, Deskbar-reports #20): a paused
                    // session that ends its turn with a background build or a Monitor still running stays listed WORKING
                    // until that job ends. By the list alone it was never marked, so never told to carry on.
                    // A hosted session is in a turn when the server's rows say it is busy, or its hooks (which reach this PC)
                    // say a turn began and has not ended.
                    hosted
                        ? HostedBusy(item.Session.Id) || HookTurn(item.Session.Id)
                        : item.Agent.Map(agent => ClaudeRunning.InTurn(agent, tasks.TurnsStarted, tasks.TurnsEnded)).GetValueOrDefault(false),
                    item.Task.StatusLine,
                    // As the reserve stop: a Deskbar terminal on it is where Petre types, his own work now.
                    WindowOpenOn(item.Task.Id) ? Maybe.From(now) : ReserveStop.ExemptWakeAt(bySession[item.Session.Id], item.Session.Id, now, TurnEndedOf(item.Session.Id)),
                    told,
                    told.HasValue && LatestWake(bySession[item.Session.Id], item.Session.Id, entry => entry.Reason == WakeReason.MachineBusyPause && entry.At >= toldAt).HasValue,
                    busyCarriedOn.ContainsKey(item.Session.Id),
                    busyCarriedOn.TryGetValue(item.Session.Id, out var sentAt)
                        && LatestWake(bySession[item.Session.Id], item.Session.Id, entry => entry.Reason == WakeReason.MachineBusyResume && entry.At >= sentAt).HasValue,
                    // The turn running is the pause's own when the pause is the session's latest wake (BusyCandidate.PauseTurn).
                    bySession[item.Session.Id].OrderByDescending(entry => entry.At).TryFirst()
                        .Map(entry => entry.Reason == WakeReason.MachineBusyPause).GetValueOrDefault(false),
                    item.Task.Status == Core.Tasks.TaskStatus.Done,
                    // Claude Code stopped its background command for low memory and it waits to be asked to run it again
                    // (MemoryReap, Deskbar task c8277135); read from the transcript's tail, cached per file state. A stop
                    // this run already sent back is not waiting (reapSent): the ledger calls the carry-on delivered before
                    // the transcript holds its words, and in between the stop would read as untold (review of the branch).
                    // Not for a hosted session: its transcript is on the server.
                    hosted ? Maybe<DateTimeOffset>.None
                        : ReapWaitingTripping(item.Task, item.Session, now).Where(at => !reapSent.TryGetValue(item.Session.Id, out var sent) || sent != at),
                    // Its work is merged (Deskbar task c200edf4, BusyPause's FINISHED TASKS): never paused, carried on at once.
                    tasks.Merged(item.Task),
                    // A priority task (Deskbar task 861bbb5a): never paused for the busy machine (BusyPause.Plan).
                    item.Task.Priority));
            })
            .ToList();
        // A SESSION ON THE PAIRED SERVER IS PAUSED BY THE SERVER'S LOAD, NOT THIS PC'S (remote sessions step 5, part B;
        // Petre: "busy pause decided on the server"). Its server sends its own busy spell on its rows (HostedLoad, judged by
        // the server's own settings), and its sessions go through the same rules with that spell: paused once per spell,
        // marked when the turn ends, told to carry on once the server is calm and has measured a whole window. Not this PC's
        // usage pace, which is this PC's subscription, not necessarily the server's (Petre: "multi subscriptions"). A server
        // that sends no load (an older one) pauses nothing, and a task marked under it is told to carry on.
        var hostedSteps = candidates.Where(c => c.Host.HasValue)
            .GroupBy(c => c.Host.Value)
            .SelectMany(server =>
            {
                var serverLoad = HostedLoadOf(server.Key);
                var steps = BusyPause.Plan(serverLoad.Bind(l => l.Spell), serverLoad.Map(l => !l.Measuring).GetValueOrDefault(true),
                    server.Select(c => c.Candidate), reserveStopping.Union(reserveStopped.Keys), ReapRoom.None,
                    finishedMayCarryOn: true, priorityMayCarryOn: PriorityHeld().HasNoValue && !LoginHoldsStarts());
                var why = serverLoad.Map(l => l.Why).GetValueOrDefault("");
                return steps.Select(step => (Step: step, Why: Maybe.From(why)));
            })
            .ToList();
        var local = candidates.Where(c => c.Host.HasNoValue).Select(c => c.Candidate).ToList();
        // Carry-ons wait while Deskbar's own work may not go at all (the reserve, the usage hold), like the reserve's own,
        // and while the load since Deskbar started has not yet covered a window (MachineLoadState.Measuring, Deskbar task
        // d2952322): until then "not busy" is only the empty start, and a restart mid-spell sent four carry-ons into a CPU
        // at 82%.
        // A finished task's carry-on waits only for the usage (Deskbar task c200edf4): the pace with the machine's load set
        // aside (PaceBesideBusy), and no measuring window, since how busy the machine is does not matter to it.
        var steps = BusyPause.Plan(spell, CurrentPace().Pace > 0 && !load.Measuring(now, manager.State.BusySettings.Window), local,
            reserveStopping.Union(reserveStopped.Keys), ReapRoomNow(now), finishedMayCarryOn: PaceBesideBusy() > 0,
            // A priority task's carry-on waits only for the 5% usage line, his hold and the login (Deskbar task 861bbb5a).
            priorityMayCarryOn: PriorityHeld().HasNoValue && !LoginHoldsStarts());
        var paused = steps.OfType<BusyStep.Pause>().Count();
        if (paused > 0) NotePauseForProbe(paused, now);
        steps.ToList().ForEach(step => TakeBusyStep(step, now));
        hostedSteps.ForEach(hosted => TakeBusyStep(hosted.Step, now, hosted.Why));
        // Pruned against the board, not the candidates, which leave out a session inside a keep-warm round: keep-warm keeps
        // exactly these sessions warm, and forgetting a carry-on during a round would send a second one (review). A pause
        // that never landed (the turn ended first) is forgotten after a while; a landed one stays until Mark takes it, while
        // its session is still its open task's latest.
        busyTold = busyTold
            .Where(pair => LatestOfOpenTask(pair.Key).HasValue
                && (now - pair.Value < UnlandedPauseKept
                    || LatestWake(bySession[pair.Key], pair.Key, entry => entry.Reason == WakeReason.MachineBusyPause && entry.At >= pair.Value).HasValue))
            .ToImmutableDictionary();
        busyCarriedOn = busyCarriedOn
            .Where(pair => LatestOfOpenTask(pair.Key).Map(task => task.StatusLine.StartsWith(BusyPause.CarryOnLine, StringComparison.Ordinal)).GetValueOrDefault(false))
            .ToImmutableDictionary();
        // Kept while its session is an open task's latest: the stop it names is in that transcript until a newer one.
        reapSent = reapSent.Where(pair => LatestOfOpenTask(pair.Key).HasValue).ToImmutableDictionary();
        reapTripped = reapTripped.Where(pair => LatestOfOpenTask(pair.Key).HasValue).ToImmutableDictionary();
    }

    // ReapWaiting for a candidate, and the memory investigator's `low-memory-stop` trip the FIRST time it answers with a
    // stop's moment for this session (the stop is the signal: memory was short enough for Claude Code to end a command).
    // The summary names the task, since the title of such an investigation is fixed words. Once per stop: reapTripped holds
    // the moment already raised.
    Maybe<DateTimeOffset> ReapWaitingTripping(TaskItem task, TaskSession session, DateTimeOffset now)
    {
        var at = ReapWaiting(session, now);
        if (at.HasValue && !(reapTripped.TryGetValue(session.Id, out var raised) && raised == at.Value))
        {
            reapTripped = reapTripped.SetItem(session.Id, at.Value);
            memoryTrips.OnNext(new UsageTrip(now, MemoryInvestigations.ReapSignal,
                $"Claude Code stopped a command of task {task.Id.ToString()[..8]} \"{task.Title}\" for low memory") { StoppedAt = at.Value });
        }
        return at;
    }

    // A RESTART BEFORE THE MARK (Deskbar task d2952322, BusyPause.Unanswered has the story): the pauses an earlier run sent
    // that nothing has followed are taken up as told by this run, so Mark still writes the line once the turn is over and
    // the carry-on still comes. Once per run, at the first poll with the ledger read (it is empty until the App hands it
    // over, and an empty ledger has nothing to take up anyway). Pauses this run sends are in busyTold already, and none
    // can have gone before the first poll, which is where they are sent.
    void RecoverBusyTold(IReadOnlyList<WakeEntry> entries, DateTimeOffset now)
    {
        if (busyToldRecovered || entries.Count == 0) return;
        busyToldRecovered = true;
        // Not one the earlier run already marked (BusyPause.MarkedSince): its Mark note is on the task's thread, and taking it
        // up again could overwrite a line the session wrote since. Nor one whose session is no longer its open task's
        // latest: the pruning below would drop it anyway.
        var recovered = BusyPause.Unanswered(entries, now)
            .Where(pair => !busyTold.ContainsKey(pair.Key))
            .Where(pair => LatestOfOpenTask(pair.Key).Map(task => !BusyPause.MarkedSince(task, pair.Value)).GetValueOrDefault(false))
            .ToList();
        busyTold = busyTold.SetItems(recovered);
        recovered.ForEach(pair => trace?.Invoke(
            $"claude sessions: {pair.Key} was asked to wait out the busy machine at {Clock(pair.Value)}, before this start, and nothing has woken it since; taken up as told"));
    }

    /// <summary>
    /// THE SESSIONS A BUSY MACHINE COULD LET GO (Deskbar task 06a12c6c, Core's BusyMove): the open tasks whose session ended
    /// its turn to wait out a busy machine (BusyMove.Waiting: the soft pause's line, or a command Claude Code stopped for low
    /// memory), with that session. Left out as the busy hold leaves them out: a helper, a session inside a keep-warm round,
    /// one with a Deskbar terminal open on its task (Petre may be typing in it), and one with work of its own still running
    /// (RunsInBackground). Where it may go is HostedStarts.RoomFor's to say; whether it is in a turn after all, SessionMover's own check.
    /// </summary>
    internal IReadOnlyList<(TaskItem Task, TaskSession Session)> WaitingOutBusy() =>
        tasks.Board.Tasks
            .Where(task => task.IsClaudes && task.IsOpen && !task.IsHelper && BusyMove.Waiting(task.StatusLine))
            .Select(task => (Task: task, Session: LatestSession(task)))
            .Where(pair => pair.Session.HasValue && !InKeepWarm(pair.Session.Value.Id) && !WindowOpenOn(pair.Task.Id)
                && !RunsInBackground(pair.Session.Value))
            .Select(pair => (pair.Task, pair.Session.Value))
            .ToList();

    // A SESSION WITH WORK OF ITS OWN STILL RUNNING STAYS (Deskbar-reports #173): a move ends its process, and a background
    // command or a Monitor ends with it. SessionMover's "in a turn" refusal covers a subagent (it counts as working,
    // ClaudeActivity) but not those two, whose session reads idle while they run (BackgroundWork.WaitWords). Asked of
    // `claude agents`, which lists a session busy until the last job of its own ends (ClaudeAgent.TurnOver), and not of
    // BackgroundOf: that one reads only the transcript's last 2 MB, so a Monitor launched before them would be missed, which
    // costs a label there and the job itself here. A session just resumed reads busy for some seconds too; it waits for the
    // next look. Known only for a session on this PC: one on a server is not in this list.
    bool RunsInBackground(TaskSession session) =>
        lastLive.Any(agent => agent.SessionId == session.Id && agent is { HasProcess: true, Busy: true });

    /// <summary>
    /// Whether a message of Deskbar's for the task waits in CommentWaker for one of this PC's slots, and only for that
    /// (CommentWaker.HeldForSlot, set by the App once both exist; Deskbar task b34d2279). Null: nothing moves for a slot.
    /// </summary>
    public Func<Guid, bool>? HeldForSlot { get; set; }

    /// <summary>
    /// THE WAKES THIS PC'S CAP HOLDS (Deskbar task b34d2279, Core's BusyMove header): the open tasks with a message of
    /// Deskbar's waiting in CommentWaker for a free slot and not yet let go (HeldForSlot, CommentWaker.HeldForSlot), with
    /// their latest session, while this PC has no slot for Deskbar's messages. SessionMover moves one where placement finds
    /// room. Left out:
    ///   * one the usage holds (WakeWaitsForUsage): a server spends the same account, so moving it frees nothing;
    ///   * one he held by hand (HeldByYou): he wants it to wait;
    ///   * a session on a server already: its wake never waits for this PC's cap (CommentWaker.StartsTurn);
    ///   * a helper, one inside a keep-warm round, one with a Deskbar terminal open on its task, and one with work of its own
    ///     still running (RunsInBackground), as WaitingOutBusy.
    /// Whether it is in a turn after all, and whether its work can leave, is SessionMover's own check.
    /// </summary>
    internal IReadOnlyList<(TaskItem Task, TaskSession Session)> WaitingForSlot() =>
        HeldForSlot is null ? [] :
        FreeSlotsForMessages() > 0
            ? []
            : tasks.Board.Tasks
                .Where(task => task.IsClaudes && task.IsOpen && !task.IsHelper && HeldForSlot?.Invoke(task.Id) == true
                    && !tasks.WakeWaitsForUsage(task.Id) && !HeldByYou(task.Id))
                .Select(task => (Task: task, Session: LatestSession(task)))
                .Where(pair => pair.Session.HasValue && !pair.Session.Value.Hosted
                    && !InKeepWarm(pair.Session.Value.Id) && !WindowOpenOn(pair.Task.Id)
                    && !RunsInBackground(pair.Session.Value))
                .Select(pair => (pair.Task, pair.Session.Value))
                .ToList();

    // The open task whose latest session this is, if any.
    Maybe<TaskItem> LatestOfOpenTask(string sessionId) =>
        tasks.Board.Tasks.TryFirst(task => task.IsOpen && LatestSession(task).Map(session => session.Id == sessionId).GetValueOrDefault(false));

    // why: the spell's reason when it is not this PC's (a hosted session paused for its server's load, part B).
    void TakeBusyStep(BusyStep step, DateTimeOffset now, Maybe<string> why = default)
    {
        var busyWhy = why.GetValueOrDefault(load.Why);
        switch (step)
        {
            case BusyStep.Pause pause:
                busyTold = busyTold.SetItem(pause.SessionId, now);
                trace?.Invoke($"claude sessions: {pause.SessionId} (task {pause.TaskId}) works while {(why.HasValue ? "its server" : "the machine")} is busy ({busyWhy}); asked to finish its step and wait");
                tasks.SendWatchNudge(new WatchNudge(pause.TaskId, BusyPause.PauseMessage(busyWhy))
                {
                    Reason = WakeReason.MachineBusyPause,
                    MidTurnOnly = true,
                });
                break;
            case BusyStep.Mark mark:
                // The line is the record from here on; the memory goes, so a line the session later writes over (its carry-on
                // turn, `task done`) is never marked a second time (review).
                busyTold = busyTold.Remove(mark.SessionId);
                trace?.Invoke($"claude sessions: {mark.SessionId} (task {mark.TaskId}) ended its turn to wait out the busy machine");
                tasks.SetStatusLine(mark.TaskId, BusyPause.Line)
                    .TapError(e => trace?.Invoke($"claude sessions: no status line on {mark.TaskId}: {e}"));
                Say(mark.TaskId, BusyPause.MarkNote);
                break;
            case BusyStep.MarkReap reap:
                // Claude Code stopped the session's background command for low memory (MemoryReap): the line is the record,
                // and the thread says once why the task waits and that Deskbar sends it back.
                trace?.Invoke($"claude sessions: {reap.SessionId} (task {reap.TaskId}) had its background command stopped for low memory and waits to run it again");
                tasks.SetStatusLine(reap.TaskId, BusyPause.ReapLine)
                    .TapError(e => trace?.Invoke($"claude sessions: no status line on {reap.TaskId}: {e}"));
                // Once per stop: a comment of Petre's clears the line while the session answers, and the turn's end marks
                // the same stop again (BusyPause.ReapNotedSince).
                if (!tasks.Board.Tasks.TryFirst(task => task.Id == reap.TaskId).Map(task => BusyPause.ReapNotedSince(task, reap.StoppedAt)).GetValueOrDefault(false))
                    Say(reap.TaskId, BusyPause.ReapNote);
                break;
            case BusyStep.CarryOn carryOn:
                busyCarriedOn = busyCarriedOn.SetItem(carryOn.SessionId, now);
                // A finished task is carried on without a Mark first (BusyPause's FINISHED TASKS), so the pause is forgotten
                // here; after a Mark it is gone already.
                busyTold = busyTold.Remove(carryOn.SessionId);
                // The stop it sends back, so the same stop is never marked or sent again this run (see the candidates).
                if (carryOn.Reaped)
                    LatestOfOpenTask(carryOn.SessionId).Bind(LatestSession).Bind(session => ReapWaiting(session, now))
                        .Tap(at => reapSent = reapSent.SetItem(carryOn.SessionId, at));
                trace?.Invoke(carryOn.Reaped
                    ? Inv($"claude sessions: {carryOn.SessionId} (task {carryOn.TaskId}) waited for memory to run again what Claude Code stopped; memory in use averages {load.Memory.GetValueOrDefault():0}%, told to run it (paced)")
                    : $"claude sessions: {carryOn.SessionId} (task {carryOn.TaskId}) waited out the busy machine; told to carry on (paced)");
                tasks.SetStatusLine(carryOn.TaskId, BusyPause.CarryOnLine)
                    .TapError(e => trace?.Invoke($"claude sessions: no status line on {carryOn.TaskId}: {e}"));
                tasks.SendWatchNudge(new WatchNudge(carryOn.TaskId, carryOn.Reaped ? BusyPause.ReapCarryOnMessage : BusyPause.CarryOnMessage)
                {
                    Reason = WakeReason.MachineBusyResume,
                });
                break;
            case BusyStep.ClearLine clear:
                busyTold = busyTold.Remove(clear.SessionId);
                busyCarriedOn = busyCarriedOn.Remove(clear.SessionId);
                tasks.Board.Tasks.TryFirst(task => task.Id == clear.TaskId)
                    .Where(task => BusyPause.Marked(task.StatusLine))
                    .Tap(task => tasks.SetStatusLine(task.Id, "")
                        .TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {task.Id}: {e}")));
                break;
        }
    }

    // WHETHER MEMORY HAS ROOM FOR A COMMAND CLAUDE CODE STOPPED (BusyPause's ReapRoom, Deskbar task c8277135): a whole window
    // of load measured since Deskbar started (the empty start reads as calm, as for the carry-on), the machine not busy, and
    // the memory average under the release threshold Petre's memory setting gives (90% busy, 85% release until set). Asked
    // whether the machine-busy hold is on or not: a stopped command is no less stopped with the hold off, and the readings
    // come from the bar either way. The stop's own moment is a window back at least (ReapRoom.Settle), so the average is
    // all after the shortage. Claude Code's own threshold is a moment of "critically low" that no average here sees (on
    // 2026-12-04 the stop at 16:10 came with no busy spell at all), so this is the room the hold's own rule calls calm,
    // not a promise the command fits: a stop again is sent back again, up to MemoryReap.MaxStops.
    ReapRoom ReapRoomNow(DateTimeOffset now)
    {
        var settings = manager.State.BusySettings;
        var room = !load.Samples.IsEmpty && !load.Measuring(now, settings.Window) && !load.Busy
            && load.Memory.Map(memory => memory < settings.MemoryRelease).GetValueOrDefault(false);
        return new ReapRoom(room, now, settings.Window);
    }

    // WHETHER CLAUDE CODE STOPPED THE SESSION'S BACKGROUND COMMAND FOR LOW MEMORY and it still waits to run it again
    // (MemoryReap.Waiting), cached like LastTurnError until the transcript changes. The cache keeps the verdict for the
    // moment it was read; MemoryReap's loop window is hours, so a verdict a few polls old is still right.
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Length, DateTime Written, Maybe<DateTimeOffset> At)> reapStops = new();

    Maybe<DateTimeOffset> ReapWaiting(TaskSession session, DateTimeOffset now)
    {
        try
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } path) return Maybe<DateTimeOffset>.None;
            var file = new FileInfo(path);
            // Length and write time BEFORE the content, as in LastTurnError (an append between the reads is read next time).
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            if (reapStops.TryGetValue(path, out var known) && known.Length == length && known.Written == written) return known.At;
            var at = MemoryReap.Waiting(Tail(path), now);
            reapStops[path] = (length, written, at);
            return at;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Maybe<DateTimeOffset>.None;
        }
    }

    // The first pause of a spell starts a probe; later ones in the same spell add their sessions to it.
    void NotePauseForProbe(int sessions, DateTimeOffset now)
    {
        var cpu = load.Cpu.GetValueOrDefault();
        pauseProbe = pauseProbe is { } p && load.BusySince.TryGetValue(out var since) && p.At >= since
            ? p with { Sessions = p.Sessions + sessions }
            : new PauseProbe(now, cpu, sessions, null, null);
        trace?.Invoke(Inv($"machine busy: asked {sessions} working session{(sessions == 1 ? "" : "s")} to wait, the CPU averaging {cpu:0}% and memory {load.Memory.GetValueOrDefault():0}%"));
    }

    // Two and five minutes after the first pause, the averages then: whether the message brought the load down.
    void ProbeAfterPause(DateTimeOffset now)
    {
        if (pauseProbe is not { } p) return;
        var cpu = load.Cpu.GetValueOrDefault();
        if (p.After2 is null && now - p.At >= ProbeFirst)
        {
            pauseProbe = p with { After2 = cpu };
            trace?.Invoke(Inv($"machine busy: two minutes after asking {p.Sessions} session{(p.Sessions == 1 ? "" : "s")} to wait, the CPU averages {cpu:0}% (it was {p.CpuAt:0}%)"));
        }
        else if (p.After2 is not null && p.After5 is null && now - p.At >= ProbeSecond)
        {
            pauseProbe = p with { After5 = cpu };
            trace?.Invoke(Inv($"machine busy: five minutes after asking {p.Sessions} session{(p.Sessions == 1 ? "" : "s")} to wait, the CPU averages {cpu:0}% (it was {p.CpuAt:0}%)"));
        }
    }

    static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
