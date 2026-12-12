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
public sealed partial class ClaudeSessions
{
    ImmutableQueue<Guid> triageQueue = ImmutableQueue<Guid>.Empty;
    bool triageRunning;

    // Called once from the constructor: every new task waits to settle (TaskTriage.Settle, "IT WAITS FOR THE TASK TO
    // SETTLE"), on the UI thread where the rest of the state lives.
    void WatchNewTasks() => subscriptions.Add(tasks.Added.ObserveOn(scheduler).Subscribe(id => SettleThenTriage(id, TaskTriage.Settle)));

    void SettleThenTriage(Guid id, TimeSpan wait) =>
        Observable.Timer(wait, scheduler).TakeUntil(stopping).Subscribe(_ => Settled(id));

    // The wait is over: a task changed meanwhile waits again for what is left of a quiet Settle; one no longer wanted, or
    // with a start in flight or queued (its session will make its own check), is dropped; the rest is queued.
    void Settled(Guid id)
    {
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == id);
        if (task is null || !TaskTriage.Wanted(task) || StartingOrQueued(id)) return;
        var quiet = scheduler.Now - task.UpdatedAt;
        if (quiet < TaskTriage.Settle)
        {
            SettleThenTriage(id, TaskTriage.Settle - quiet);
            return;
        }
        triageQueue = triageQueue.Enqueue(id);
        RunNextTriage();
    }

    // A start of a session on the task is in flight (`launching`) or waits for a slot (`pendingStarts`).
    bool StartingOrQueued(Guid id) => launching.ContainsKey(id) || pendingStarts.Any(pending => pending.TaskId == id);

    void RunNextTriage()
    {
        if (triageRunning || triageQueue.IsEmpty) return;
        triageQueue = triageQueue.Dequeue(out var id);
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == id);
        if (task is null || !TaskTriage.Wanted(task) || StartingOrQueued(id) || !manager.State.ClaudeTasksInEffect)
        {
            RunNextTriage();
            return;
        }
        if (StopsAutomaticWork())
        {
            trace?.Invoke($"claude sessions: no triage for new task {id.ToString()[..8]}, the usage pace stops automatic work");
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
        trace?.Invoke($"claude sessions: triage of new task {id.ToString()[..8]} against {candidates.Count} open and {finished.Count} finished tasks");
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
                            // A start asked for while the call ran: its session makes its own check, nothing is changed
                            // under it. Otherwise the answer is applied to the task as it was when the prompt was built.
                            if (StartingOrQueued(id)) trace?.Invoke($"claude sessions: a start of {id.ToString()[..8]} began during its triage, the answer is dropped");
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
