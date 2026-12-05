using System.Collections.Immutable;
using System.IO;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE TRIAGE OF NEW TASKS, the app's half (rules and texts in Deskbar.Core's TaskTriage, applied by
// TaskService.ApplyTriage; Deskbar task d425527d). Each task TaskService.Added announces is queued here; one triage call
// runs at a time, so a burst of adds becomes a short row of calls rather than a burst of processes. Each call:
//   * is skipped when the task is no longer one TaskTriage.Wanted takes (a session joined it, it was closed or moved
//     under a parent before its turn came), when it has no open task to be compared with, when Claude tasks are off,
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

    // Called once from the constructor: every new task is queued, on the UI thread where the rest of the state lives.
    void WatchNewTasks() => subscriptions.Add(tasks.Added.ObserveOn(scheduler).Subscribe(id =>
    {
        triageQueue = triageQueue.Enqueue(id);
        RunNextTriage();
    }));

    void RunNextTriage()
    {
        if (triageRunning || triageQueue.IsEmpty) return;
        triageQueue = triageQueue.Dequeue(out var id);
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == id);
        if (task is null || !TaskTriage.Wanted(task) || !manager.State.ClaudeTasksInEffect)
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
        var candidates = TaskTriage.Candidates(tasks.Board, task);
        if (candidates.Count == 0)
        {
            RunNextTriage();
            return;
        }

        triageRunning = true;
        var now = scheduler.Now;
        var sessionId = Guid.NewGuid().ToString();
        probeIds = probeIds.Where(pair => now - pair.Value < ProbeKept).ToImmutableDictionary().SetItem(sessionId, now);
        var arguments = TaskTriage.Arguments(TaskTriage.Prompt(task, candidates), sessionId);
        trace?.Invoke($"claude sessions: triage of new task {id.ToString()[..8]} against {candidates.Count} open tasks");
        OffThread(() => cli.Run(arguments, Path.GetTempPath(), TaskTriage.Timeout))
            .TakeUntil(stopping)
            .Subscribe(
                output =>
                {
                    triageRunning = false;
                    output.Bind(text => TaskTriage.Parse(text, candidates)).Match(
                        verdict =>
                        {
                            trace?.Invoke($"claude sessions: triage of {id.ToString()[..8]} answered {verdict.Kind}: {Clip(verdict.Reason)}".ReplaceLineEndings(" "));
                            tasks.ApplyTriage(id, verdict);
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
