using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// PICKUP (Deskbar task 54139aa1): every poll, once the waiting starts have gone (ReleaseStarts), the next of Claude's
// backlog tasks nobody started gets a session when a start would go at once. Which tasks, in what order and why is in
// Core's TaskPickup; this half adds what only the running app knows: a start already in flight, the folder, and the gates.
//
// THE SAME GATES AS A WAITING START, AND ONLY WHEN THE QUEUE IS EMPTY. A start asked for (the manager's, a session's
// `task start`, Start when there's room, a recurring run) goes before anything pickup chooses, so pickup waits while any
// is queued. Then it goes only while a slot is free, the reserve does not hold starts and the login is alive, which is
// ReleaseStarts' own loop condition: the usage pace (machine busy included) and the cap on running sessions are both in
// FreeSlots. So pickup never queues: it writes no "Waits to start" lines and a task it chose goes now or not at all.
//
// ONE A POLL (15 s). A launch counts as running from the moment it goes (Launch, ClaudeRunning's grace), so starting several
// in one poll would be safe for the cap, but one at a time keeps a burst of `claude --bg` processes off a machine that
// was idle a moment ago, and the board fills at a pace the user can follow.
//
// THE FOLDER. A filed task starts in the repo of the task it was filed from (its parent, or the session's task `task later`
// linked it to), the repo whose session knew where the work is; failing that, in the task's own folder when exactly one is
// known (FoldersOf, the rule `task start` and RequeueStart follow). With several or none pickup cannot guess: it skips the
// task and its status line says so (TaskPickup.NoFolderLine), written only over an empty line so nothing of the user's or
// a session's is lost. A start by hand, with the folder pick list, is the way on.
//
// THE "PICKED UP" LINE. Before the launch the task's status line becomes TaskPickup.PickedUpLine. The first message carries
// the status line (ClaudeStart.FirstMessage), which is how the session learns it was started by pickup and must first check
// the work is still needed (the old backlog has stale tasks among it); the board shows the same words, so a session that
// appeared by itself says why. The session replaces the line with its own once it works.
//
// A FAILED START IS TRIED ONCE PER RUN OF THE APP. Launch never faults; a failed Result goes to the task's thread, the
// "Picked up" line comes off, and the task is skipped until Deskbar restarts, so a folder that always fails does not
// launch a doomed `claude --bg` every 15 seconds.
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// Whether pickup runs (TaskPickup). Off by default, so tests about other parts of the start queue see no start they
    /// did not ask for; the App turns it on.
    /// </summary>
    public bool PickUpTasks { get; set; }

    // Tasks whose picked-up start failed in this run of the app: not tried again until a restart (see the header).
    System.Collections.Immutable.ImmutableHashSet<Guid> pickupFailed = [];

    // Every poll, after ReleaseStarts (see the header).
    void PickUp()
    {
        if (!PickUpTasks || !pendingStarts.IsEmpty || FreeSlots() <= 0 || ReserveHoldsStarts() || LoginHoldsStarts()) return;
        var next = TaskPickup.Candidates(tasks.Board)
            .Where(task => !launching.ContainsKey(task.Id) && !pickupFailed.Contains(task.Id))
            .Select(task => (Task: task, Folder: PickupFolder(task)))
            .Where(pick => pick.Folder.HasValue || SayNoFolder(pick.Task))
            .TryFirst();
        if (next.HasNoValue) return;
        var (chosen, folder) = (next.Value.Task, next.Value.Folder.Value);
        // The line first, so the first message Launch builds from this task carries it (see the header).
        tasks.SetStatusLine(chosen.Id, TaskPickup.PickedUpLine)
            .TapError(e => trace?.Invoke($"claude sessions: no picked-up line on {chosen.Id}: {e}"));
        trace?.Invoke($"claude sessions: pickup starts task {chosen.Id} in {folder}, {Running()} task sessions are running, the cap is {Cap}");
        NoteReserveRelease();
        Launch(Current(chosen.Id).GetValueOrDefault(chosen), folder, Maybe<string>.None, WakeReason.QueuedStart)
            .ToObservable()
            .ObserveOn(scheduler)
            .TakeUntil(stopping)
            .Subscribe(went => went.TapError(error => PickupFailed(chosen.Id, folder, error)));
    }

    // The folder a picked-up task starts in: the repo of a task it was filed from that has had a session, then its own one
    // folder (see the header).
    Maybe<string> PickupFolder(TaskItem task) =>
        TaskPickup.Filers(tasks.Board, task)
            .Where(filer => filer.IsClaudes)
            .Select(FoldersOf)
            .Concat([FoldersOf(task)])
            .TryFirst(folders => folders.Count == 1)
            .Map(folders => folders[0]);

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

    // A picked-up start that failed: said in the thread, its line taken back, and the task left alone until a restart.
    void PickupFailed(Guid taskId, string folder, string error)
    {
        pickupFailed = pickupFailed.Add(taskId);
        Current(taskId)
            .Where(task => task.StatusLine == TaskPickup.PickedUpLine)
            .Tap(task => tasks.SetStatusLine(task.Id, "")
                .TapError(e => trace?.Invoke($"claude sessions: picked-up line not cleared on {task.Id}: {e}")));
        Say(taskId, $"Deskbar picked this task up but could not start a Claude session in {folder}: {error}. Start it by hand, or it is tried again after Deskbar restarts.");
    }
}
