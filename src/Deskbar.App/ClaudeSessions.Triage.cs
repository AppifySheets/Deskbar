using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE TRIAGE OF NEW TASKS, the app's half (rules and texts in Deskbar.Core's TaskTriage, applied by
// TaskService.ApplyTriage; Deskbar task d425527d). Each task TaskService.Added announces waits until it has gone
// untouched for TaskTriage.Settle with no start in flight or queued (Settled), and is then queued here; one triage call
// runs at a time, so a burst of adds becomes a short row of calls rather than a burst of processes. Each call:
//   * is skipped when the task is no longer one TaskTriage.Wanted takes (a session joined it, it was closed or moved
//     under a parent before its turn came), when it has no open task and no task finished lately to be compared with
//     (TaskTriage.Candidates, TaskTriage.Finished), when Claude tasks are off,
//     or while the usage pace stops automatic work (StopsAutomaticWork: the triage spends usage like any other call,
//     and a session's own start-of-work check still catches a duplicate later);
//   * runs under a session id chosen here and kept in probeIds, like the usage probe, so `claude agents` listing the
//     running call does not make it a stranger for the keeper or a slot of the cap (WithoutProbes);
//   * on an answer that reads, hands it to TaskService.ApplyTriage on the UI thread; anything else (a timeout, an
//     error, an answer naming a task it was not shown) decides nothing and is traced.
// Nothing is saved: a restart drops the queue, and the tasks in it simply go without a triage.
//
// A TASK STARTED AT ONCE (TaskTriage, "A TASK STARTED AT ONCE IS TRIAGED TOO", Deskbar task 09d9e800). A task the user
// made (TaskTriage.Wanted when it was added) whose start is asked for before it settles used to be dropped here, leaving
// the check to its session; a session on another PC could not make it. Now such a task waits instead, re-checked every
// Settle, until a session has joined it (a local start, or a hosted one, which joins on its first call), for at most
// TaskTriage.StartedWait from the add. It is then queued at once, with no quiet wait (a working session changes its task
// all the time, and the words it was started with are what is judged), and its answer reaches the session as a
// suggestion (TaskService.ApplyTriage's path for a task with a session). Deskbar runs the call on this PC wherever the
// session runs, so the triage no longer depends on the session's PC being able to read the task list.
public sealed partial class ClaudeSessions
{
    // Each queued task, when it was added, and whether it is one started at once (its answer may only be a suggestion to
    // its session).
    ImmutableQueue<(Guid Id, DateTimeOffset AddedAt, bool Started)> triageQueue = ImmutableQueue<(Guid, DateTimeOffset, bool)>.Empty;
    bool triageRunning;

    // Called once from the constructor: every new task waits to settle (TaskTriage.Settle, "IT WAITS FOR THE TASK TO
    // SETTLE"), on the UI thread where the rest of the state lives. Whether it is the user's (Wanted) is read now, at its
    // add: a start makes it Claude's within seconds, and after that only this says it was the user's to begin with.
    void WatchNewTasks() => subscriptions.Add(tasks.Added.ObserveOn(scheduler).Subscribe(id =>
        SettleThenTriage(id, TaskTriage.Settle, scheduler.Now,
            usersAtAdd: tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is { } added && TaskTriage.Wanted(added))));

    void SettleThenTriage(Guid id, TimeSpan wait, DateTimeOffset addedAt, bool usersAtAdd) =>
        Observable.Timer(wait, scheduler).TakeUntil(stopping).Subscribe(_ => Settled(id, addedAt, usersAtAdd));

    // The wait is over. A started task (a start in flight or queued, or a session on it) goes by StartedSettled. Otherwise:
    // a task changed meanwhile waits again for what is left of a quiet Settle; one no longer wanted is dropped; the rest is
    // queued.
    void Settled(Guid id, DateTimeOffset addedAt, bool usersAtAdd)
    {
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == id);
        if (task is null) return;
        if (StartingOrQueued(id) || task.IsClaudes)
        {
            StartedSettled(task, addedAt, usersAtAdd);
            return;
        }
        if (!TaskTriage.Wanted(task)) return;
        var quiet = scheduler.Now - task.UpdatedAt;
        if (quiet < TaskTriage.Settle)
        {
            SettleThenTriage(id, TaskTriage.Settle - quiet, addedAt, usersAtAdd);
            return;
        }
        triageQueue = triageQueue.Enqueue((id, addedAt, false));
        RunNextTriage();
    }

    // A task started before its triage: only one the user made, and still one to triage (TaskTriage.WantedStarted). With a
    // session on it, it is queued now; with its start still on the way, it is looked at again after another Settle, until
    // StartedWait from its add has passed.
    void StartedSettled(TaskItem task, DateTimeOffset addedAt, bool usersAtAdd)
    {
        if (!usersAtAdd || !TaskTriage.WantedStarted(task)) return;
        if (task.IsClaudes)
        {
            triageQueue = triageQueue.Enqueue((task.Id, addedAt, true));
            RunNextTriage();
            return;
        }
        if (scheduler.Now - addedAt < TaskTriage.StartedWait) SettleThenTriage(task.Id, TaskTriage.Settle, addedAt, usersAtAdd);
        else trace?.Invoke($"claude sessions: no triage for started task {task.Id.ToString()[..8]}, no session joined it in time");
    }

    // A start of a session on the task is in flight (`launching`), waits for a slot (`pendingStarts`), or is on its way to a
    // server (WaitsForServer: in its checks, waiting for one, or sent and not answered yet; review of task 09d9e800). Without
    // the last, a hosted start slower than Settle looked unstarted, and the triage could close the task under the session
    // that server was about to start.
    bool StartingOrQueued(Guid id) =>
        launching.ContainsKey(id) || pendingStarts.Any(pending => pending.TaskId == id) || WaitsForServer(id);

    void RunNextTriage()
    {
        if (triageRunning || triageQueue.IsEmpty) return;
        triageQueue = triageQueue.Dequeue(out var next);
        var (id, addedAt, started) = next;
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == id);
        // Queued unstarted, but started while it waited its turn (another call ran ahead of it; review of task 09d9e800):
        // it goes the started task's way instead of being dropped. It was Wanted when queued, so it was the user's.
        if (task is not null && !started && (StartingOrQueued(id) || task.IsClaudes))
        {
            StartedSettled(task, addedAt, usersAtAdd: true);
            RunNextTriage();
            return;
        }
        // Still one to triage: an unstarted task as before, a started one while it has a session and is still wanted.
        var still = task is not null && (started
            ? task.IsClaudes && TaskTriage.WantedStarted(task)
            : TaskTriage.Wanted(task) && !StartingOrQueued(id));
        if (task is null || !still || !manager.State.ClaudeTasksInEffect)
        {
            RunNextTriage();
            return;
        }
        if (StopsAutomaticWork())
        {
            trace?.Invoke($"claude sessions: no triage for task {id.ToString()[..8]}, the usage pace stops automatic work");
            RunNextTriage();
            return;
        }
        // The open tasks it may join, and the tasks finished lately it may only be linked to (TaskTriage, "TASKS FINISHED
        // LATELY ARE SHOWN TOO"); with neither there is nothing to compare it with.
        var candidates = TaskTriage.Candidates(tasks.Board, task);
        var finished = TaskTriage.Finished(tasks.Board, task, scheduler.Now);
        if (candidates.Count == 0 && finished.Count == 0)
        {
            RunNextTriage();
            return;
        }
        var shown = candidates.Concat(finished).ToList();

        triageRunning = true;
        var now = scheduler.Now;
        var sessionId = Guid.NewGuid().ToString();
        probeIds = probeIds.Where(pair => now - pair.Value < ProbeKept).ToImmutableDictionary().SetItem(sessionId, now);
        var arguments = TaskTriage.Arguments(TaskTriage.Prompt(task, candidates, finished), sessionId);
        var seen = task.UpdatedAt;
        trace?.Invoke($"claude sessions: triage of {(started ? "started" : "new")} task {id.ToString()[..8]} against {candidates.Count} open and {finished.Count} finished tasks");
        OffThread(() => cli.Run(arguments, Path.GetTempPath(), TaskTriage.Timeout))
            .TakeUntil(stopping)
            .Subscribe(
                output =>
                {
                    triageRunning = false;
                    output.Bind(text => TaskTriage.Parse(text, shown)).Match(
                        verdict =>
                        {
                            trace?.Invoke($"claude sessions: triage of {id.ToString()[..8]} answered {verdict.Kind}: {Clip(verdict.Reason)}".ReplaceLineEndings(" "));
                            // A start asked for while the call ran, on a task no session has joined yet: nothing is
                            // changed under the start, and the task is triaged again once its session is on it (as a
                            // started task, StartedSettled). Otherwise the answer is applied to the task as it was when the
                            // prompt was built; a task with a session on it (a started one, or one joined during the call)
                            // gets it as a suggestion (TaskService.ApplyTriage).
                            if (StartingOrQueued(id) && tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is { IsClaudes: false })
                            {
                                trace?.Invoke($"claude sessions: a start of {id.ToString()[..8]} began during its triage, it is triaged again once a session joins");
                                if (!started) SettleThenTriage(id, TaskTriage.Settle, addedAt, usersAtAdd: true);
                            }
                            else tasks.ApplyTriage(id, verdict, seen);
                        },
                        error => trace?.Invoke($"claude sessions: triage of {id.ToString()[..8]} decided nothing: {Clip(error)}".ReplaceLineEndings(" ")));
                    RunNextTriage();
                },
                error =>
                {
                    triageRunning = false;
                    trace?.Invoke($"claude sessions: triage of {id.ToString()[..8]} failed: {error.Message}");
                    RunNextTriage();
                });
    }
}
