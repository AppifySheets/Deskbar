using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// PICKUP (Deskbar task 54139aa1): every poll, once the waiting starts have gone (ReleaseStarts), the next of Claude's
// backlog tasks nobody started gets a session when a start would go at once. Which tasks, in what order and why is in
// Core's TaskPickup; this half adds what only the running app knows: what else waits for a slot, a start already in
// flight, the investigators' tasks, the folder, and the gates.
//
// LAST IN LINE FOR A SLOT. Everything Deskbar was asked for goes before anything pickup chooses (review of the branch):
// a waiting start (the manager's, a session's `task start`, Start when there's room, a recurring run), a queued resume of
// a session the keeper brings back (a cut-off one, one stopped at the limit), and a message CommentWaker holds for a slot
// (his own reply among them). So pickup waits while any of those waits (Waiting), while a resume is in flight or the
// queue drains, and in the first SessionKeeper.Settle after watching began, when the keeper takes no step yet and the
// sessions a reboot cut off are not queued: otherwise a restart would fill every slot with new backlog tasks and the
// cut-off work would wait behind them. Then it goes only while a slot is free, the reserve does not hold starts and the
// login is alive, ReleaseStarts' own loop condition: the usage pace (machine busy included) and the cap on running
// sessions are both in FreeSlots. So pickup never queues: it writes no "Waits to start" lines, and a task it chose goes
// now or not at all.
//
// NOT ON A BLIP OF THE RESERVE (review of the branch). ReserveHoldsStarts lets a queued start go only once the reserve has
// been clear for UsagePace.RiseEvery, but its memory of the reserve is reset by ReleaseStarts whenever no start waits,
// which is always the case when pickup runs. So pickup keeps its own: in the reserve, and for RiseEvery after, it starts
// nothing. Asked first in the gate, so it sees every poll spent inside the reserve.
//
// ONE A POLL (15 s). A launch counts as running from the moment it goes (Launch, ClaudeRunning's grace), so starting several
// in one poll would be safe for the cap, but one at a time keeps a burst of `claude --bg` processes off a machine that
// was idle a moment ago, and the board fills at a pace the user can follow.
//
// THE FOLDER. A filed task starts in the repo of the task it was filed from (its parent, or the session's task `task later`
// linked it to), the repo whose session knew where the work is; failing that, in the task's own folder when exactly one
// is known (FoldersOf, the rule `task start` and RequeueStart follow), but only for a task on a workspace: for one on
// none, the folder lookup falls back to the workspace in front (right for a click, "the one he is looking at"), and
// pickup must not start a session wherever he happens to look (review of the branch). With several or none pickup
// cannot guess: it skips the task and its status line says so (TaskPickup.NoFolderLine), written only over an empty line
// so nothing of the user's or a session's is lost. Any start takes that line back (ClearStartLine), and Start Claude on
// this asks for the folder.
//
// "PICKED UP" IN THE FIRST MESSAGE ONLY. The session is launched with the task as it is plus TaskPickup.PickedUpLine as its
// status line, never stored: the first message carries the status line (ClaudeStart.FirstMessage), so the session
// learns nobody asked for this start just now and checks first that the work is still needed (the old backlog has stale
// tasks among it). Stored, the line would be repeated to every later session of the task until one wrote its own.
//
// A FAILED START IS TRIED ONCE PER RUN OF THE APP. Launch never faults; a failed Result goes to the task's thread, and the
// task is skipped until Deskbar restarts, so a folder that always fails does not launch a doomed `claude --bg` every 15
// seconds. A session Claude Code listed late (LateListing) or one waiting on a question at its start (WaitingAtStart) did
// start: its own words go to the thread, as ClaudeTaskActions.Start says them, with no "start it by hand".
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// Whether pickup runs (TaskPickup). Off by default, so tests about other parts of the start queue see no start they
    /// did not ask for; the App turns it on.
    /// </summary>
    public bool PickUpTasks { get; set; }

    /// <summary>
    /// Whether a start of the task is on its way to the paired server (HostedStarts.Waits): pickup leaves such a task alone.
    /// Left unset (tests, a PC never paired), none is.
    /// </summary>
    public Func<Guid, bool> WaitsForServer { get; set; } = _ => false;

    /// <summary>
    /// Where a start of the task in this folder would go now (HostedStarts.PlaceFor, server-first placement PR 3): a server,
    /// this PC, or nowhere yet. Pickup's starts go now or not at all, so it passes over a task that would only wait; and
    /// only a start placed here is held by this PC's own gates (see PickUp). Left unset (tests, a PC never paired), every
    /// start is this PC's.
    /// </summary>
    public Func<TaskItem, string, Core.Remote.Placed> PlaceFor { get; set; } = (_, _) => new Core.Remote.Placed.Here();

    // Tasks whose picked-up start failed in this run of the app: not tried again until a restart (see the header).
    ImmutableHashSet<Guid> pickupFailed = [];

    // When pickup last saw usage inside the reserve (see the header).
    DateTimeOffset? pickupSawReserve;

    // Every poll, after ReleaseStarts (see the header).
    void PickUp()
    {
        if (!PickUpTasks) return;
        // Before any gate, so a held task says why it waits even while nothing could start (see SayWhyWaiting).
        SayWhyWaiting();
        // Asked first, so the reserve blip is noted on every poll pickup runs, as before (see the header).
        var blip = ReserveBlipHoldsPickup();
        if (inFlight.HasValue || draining || scheduler.Now - watchingSince < SessionKeeper.Settle) return;
        // The usage, the cap and the work already waiting hold pickup, except for a PRIORITY task (Deskbar task 861bbb5a,
        // PriorityRuns), which is picked up past them and ahead of the rest: work waiting for a slot is exactly what the
        // mark says it does not wait behind (review).
        // TWO KINDS OF HOLD (server-first placement PR 3, review finding 5). The account's (the reserve and its blip) hold
        // every pick, wherever it would run, since every machine spends the same account. This PC's own (its slots, its
        // waiting work, its Claude login) hold only a pick that placement puts on this PC: a full or busy PC must still
        // send backlog to an idle server, which is the point of the servers.
        var accountHeld = blip || ReserveHoldsStarts();
        var localHeld = Waiting() > 0 || FreeSlots() <= 0 || LoginHoldsStarts();
        var investigated = (manager.State.UsageInvestigations ?? []).Concat(manager.State.MemoryInvestigations ?? [])
            .Select(investigation => investigation.TaskId)
            .ToHashSet();
        var next = TaskPickup.Candidates(tasks.Board)
            .Where(task => !accountHeld || PriorityRuns(task))
            .OrderByDescending(task => task.Priority)
            .Where(task => !launching.ContainsKey(task.Id) && !pickupFailed.Contains(task.Id) && !investigated.Contains(task.Id))
            // A start on its way to the paired server is a start in flight too, and a live session there holds the task
            // (report Deskbar-reports#78, fault 1): a hosted start leaves the task in the backlog until its session joins,
            // and pickup gave it a second, local session ten seconds after it was sent.
            .Where(task => !WaitsForServer(task.Id) && !task.Sessions.Any(s => s is { Hosted: true, IsLive: true }))
            .Select(task => (Task: task, Folder: PickupFolder(task)))
            .Where(pick => pick.Folder.HasValue || SayNoFolder(pick.Task))
            // Placed: never one that would only wait for a server, and one placed here only past this PC's own gates.
            .Select(pick => (pick.Task, pick.Folder, Place: PlaceFor(pick.Task, pick.Folder.Value)))
            .Where(pick => pick.Place is Core.Remote.Placed.Server
                || (pick.Place is Core.Remote.Placed.Here && (!localHeld || PriorityRuns(pick.Task))))
            .TryFirst();
        if (next.HasNoValue) return;
        var (chosen, folder, place) = (next.Value.Task, next.Value.Folder.Value, next.Value.Place);
        trace?.Invoke($"claude sessions: pickup starts task {chosen.Id} in {folder}, {Running()} task sessions are running, the cap is {Cap}");
        // The "Picked up" line goes in the first message only (see the header).
        var picked = chosen with { StatusLine = TaskPickup.PickedUpLine };
        // Placed here: its gates were just passed, so it launches now. Placed on a server: sent there, as Start sends it
        // (HostedStarts.Take); before report Deskbar-reports#78 pickup launched every task here, past the setting and
        // without a word. Should that start come back to this PC later (a refusal, then placement here), it goes through
        // StartHere as a capped start, past this PC's gates, never a bare launch (review finding 5).
        Task<Result<string>> Gated() => StartHere(picked, folder, Maybe<string>.None, capped: true, WakeReason.QueuedStart);
        (place is Core.Remote.Placed.Here
                ? Launch(picked, folder, Maybe<string>.None, WakeReason.QueuedStart)
                : toServer(picked, folder, Maybe<string>.None, false, Gated) is { HasValue: true } toTheServer ? toTheServer.Value : Gated())
            .ToObservable()
            .ObserveOn(scheduler)
            .TakeUntil(stopping)
            .Subscribe(went => went.TapError(error => PickupFailed(chosen.Id, folder, error)));
    }

    // In the reserve, or within RiseEvery of the last poll that was (see the header).
    bool ReserveBlipHoldsPickup()
    {
        var now = scheduler.Now;
        if (InReserve().HasValue) pickupSawReserve = now;
        return pickupSawReserve is { } seen && now - seen < UsagePace.RiseEvery;
    }

    // The folder a picked-up task starts in: the repo of a task it was filed from that has had a session, then its own one
    // folder when it is on a workspace (see the header).
    Maybe<string> PickupFolder(TaskItem task) =>
        TaskPickup.Filers(tasks.Board, task)
            .Where(filer => filer.IsClaudes)
            .Select(FoldersOf)
            .Concat(task.WorkspaceId.HasValue ? [FoldersOf(task)] : Array.Empty<IReadOnlyList<string>>())
            .TryFirst(folders => folders.Count == 1)
            .Map(folders => folders[0]);

    // SAY WHY IT WAITS (Deskbar task 33dbf200, TaskPickup.WantedLine): a task pickup holds back for another task's work gets
    // a line naming that task, and loses it once the hold lifts. Only open tasks, only over an empty line or pickup's own,
    // and only when the line changes, so a poll writes nothing once the lines are right. RewordStatusLine, not
    // SetStatusLine: these are Deskbar's words, so they neither move the task's UpdatedAt nor count as a session heard.
    void SayWhyWaiting() =>
        tasks.Board.Tasks
            // A task whose start is already on its way (here or to a server) is left alone: it is no longer waiting, and its
            // session's join turns whatever line it has into "Working on it." (WorkingLine.For).
            .Where(task => task.IsOpen && !Starting(task.Id) && !WaitsForServer(task.Id))
            .Select(task => (Task: task, Line: TaskPickup.WantedLine(tasks.Board, task)))
            .Where(pick => pick.Line.HasValue)
            .ToList()
            .ForEach(pick => tasks.RewordStatusLine(pick.Task.Id, pick.Line.Value)
                .Tap(() => trace?.Invoke($"claude sessions: pickup line on {pick.Task.Id}: '{pick.Line.Value}'"))
                .TapError(e => trace?.Invoke($"claude sessions: no pickup line on {pick.Task.Id}: {e}")));

    // A task with no one folder: its status line says so, over an empty line only and once. Always false, so the task is
    // skipped and the next one is tried in the same poll.
    bool SayNoFolder(TaskItem task)
    {
        if (task.StatusLine.Length == 0)
            tasks.SetStatusLine(task.Id, TaskPickup.NoFolderLine)
                .Tap(() => trace?.Invoke($"claude sessions: pickup skips task {task.Id}, no one folder is known"))
                .TapError(e => trace?.Invoke($"claude sessions: no pickup line on {task.Id}: {e}"));
        return false;
    }

    // A picked-up start that failed: said in the thread, and the task left alone until a restart (see the header).
    void PickupFailed(Guid taskId, string folder, string error)
    {
        pickupFailed = pickupFailed.Add(taskId);
        Say(taskId, LateListing.Says(error) || WaitingAtStart.Says(error)
            ? error
            : $"Deskbar picked this task up but could not start a Claude session in {folder}: {error}. Start it by hand, or it is tried again after Deskbar restarts.");
    }
}
