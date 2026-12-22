using System.IO;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A RECURRING TASK'S NEXT RUN TAKES OVER FROM THE LAST ONE (Deskbar task 91dbb922; the rules are in RecurringRuns, "a run that
// holds the next one up"). This is the machine's half: when the last run gave its last sign of life, and ending what is left
// of it. RecurringRunner decides when, starts the new run after it, and says on the task what happened.
//
// Each session is ended the way End ends one (ClaudeSessions.End.cs) and marked the same (TaskSession.EndedByUser), since
// the mark is what keeps the keeper, a poll's Reconcile and a double start's stand-down from bringing it back beside the new
// run. Nothing is lost: the conversation is kept, and Open brings it back.
//   * A session in VS Code or a terminal is the user's own window: only marked, never killed. It leaves the task, so the
//     new run is not told to stand down for it.
//   * A session on a paired server is ended by an act that is answered or fails within HostedEndWithin and is never queued
//     (AskHosted): a queued End would reach a server that was away hours later, long after the run it made way for.
public sealed partial class ClaudeSessions
{
    static readonly TimeSpan HostedEndWithin = TimeSpan.FromMinutes(1);

    /// <summary>
    /// When the task's sessions last showed a sign of life: the newest write of their transcripts and of their helpers'.
    /// None when one of them has no transcript here (it runs on a server), since its silence cannot be judged.
    /// </summary>
    // Reads file times on the UI thread, a handful of files: RecurringRunner asks only for a task whose run is due now.
    public Maybe<DateTimeOffset> LastSignOf(TaskItem task)
    {
        var transcripts = task.Sessions.Where(s => s.IsLive && RecurringRuns.StillTheTasks(s)).Select(TranscriptOf).ToList();
        if (transcripts.Count == 0 || transcripts.Any(t => t.HasNoValue)) return Maybe<DateTimeOffset>.None;
        try
        {
            return transcripts.SelectMany(t => SubagentFiles.WritesOf(t.Value).Append(new DateTimeOffset(File.GetLastWriteTimeUtc(t.Value))))
                .OrderByDescending(at => at).TryFirst();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace?.Invoke($"claude sessions: last sign of task {task.Id} not read: {e.Message}");
            return Maybe<DateTimeOffset>.None;
        }
    }

    /// <summary>
    /// Ends what is left of the task's last run (see the header). One answer, on the UI thread: success once every session is
    /// ended and marked, or why the first one that could not be was not.
    /// </summary>
    public IObservable<Result> EndRun(TaskItem task) =>
        RecurringRuns.SessionsToEnd(task, session => lastLive.Any(agent => agent.SessionId == session.Id))
            .Select(session => EndForNextRun(task.Id, session))
            .Merge()
            .ToList()
            .Select(ended => Result.Combine(ended, "; "));

    IObservable<Result> EndForNextRun(Guid taskId, TaskSession session)
    {
        if (session.Hosted)
            return Observable.FromAsync(() => AskHosted(taskId, session, HostedActKind.End, "", HostedEndWithin))
                .ObserveOn(scheduler)
                .Select(done => done.Bind(_ => tasks.EndedByUser(taskId, session.Id)));
        if (lastLive.Any(agent => agent.SessionId == session.Id && !agent.Background))
            return Observable.Return(tasks.EndedByUser(taskId, session.Id).Tap(() => retireWaiter(session.Id)));
        return Observable.FromAsync(() => EndSession(taskId, session, forNextRun: true))
            .ObserveOn(scheduler)
            .Select(ended => ended.Bind(_ => Result.Success()));
    }
}
