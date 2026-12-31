using System.Collections.Immutable;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// RECURRING TASKS' RUNS START HERE (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md,
// "A run starts"; plan task 7). The decisions are Core's (RecurringRuns.Plan, through TaskService.DueRuns); this class
// only answers the machine's two questions for them (is a session of the task running, does the folder exist) and
// carries each decision out:
//
//   Start      -> TaskService.RunStarted (the snooze ends, NextRun moves on), then `start`: the App's quiet start
//                 (ClaudeTaskActions.Start(..., quiet: true)) in the repeat's folder with the repeat's model. No window,
//                 no focus, no workspace switch: nobody asked for this run at this moment. A start that fails, at once
//                 or once `claude` has answered, leaves Claude's words in the thread and asks StartFailedQuestion; the
//                 next occurrence tries again.
//   TakeOver   -> Rescheduled, then `end` (ClaudeSessions.EndRun) for what is left of the last run, and only after it
//                 answered the Start above, with a folded line saying so, unless that run had finished (TakeOver.Finished):
//                 then it only left an idle session behind. A session that could not be ended is an alert.
//   Skip       -> TaskService.Rescheduled (the next occurrence, worked out from now: no queue, no catch-up) and a trace
//                 line saying why.
//   Overrun    -> Rescheduled as Skip, and said out loud (Deskbar-reports #118): a folded Deskbar line on the thread naming
//                 the time skipped and how long the run has gone on (RecurringRuns.OverrunNote), an alert for the user
//                 (Deskbar task 91dbb922, Alert), and, on the run's first skip, a message to the open parent task's session
//                 (RecurringRuns.OverrunNudge), which goes through the comment waker like the watch's nudges, so it waits
//                 its turn under the usage pace. A parent that repeats and sleeps between its runs gets the words as a
//                 folded line on its thread instead (ParentBetweenRuns).
//   StartWaits -> Rescheduled and an alert: the run before still waits for its turn and stays the one that goes.
//   FolderGone -> Rescheduled, a note naming the folder and FolderGoneQuestion. Once: Plan then skips the task without a
//                 word while the folder stays gone, and starts it again by itself when it is back.
//   Schedule   -> Rescheduled (a repeat with no NextRun yet gets one).
//
// When it runs: on the App's 30-second snooze sweep, before TaskService.WakeDue (so a task whose run is due is started
// rather than first shown awake for a sweep), and at once for RunNow: a comment on a task between runs (CommentWaker,
// WakePlan.FreshRun). Nothing at all while Claude sessions do not keep their tasks (`enabled`, the App's
// AppState.ClaudeTasksInEffect): a session started then could not join its task.
//
// A START IN FLIGHT COUNTS AS RUNNING. Between RunStarted and the new session's `task join` the task is still Backlog
// with no session of its own listed, so it looks between runs: a comment in those seconds would get FreshRun, and the
// next sweep would see nothing running either, and a second run would start beside the first. So the ids of the starts
// sent are kept, with when they were sent, and count as running both for Plan and for RunNow. An id leaves when
// `running` says a session of the task is listed (the run has joined and shows in `claude agents`), when its start
// fails, or after StartingFor, so a start that vanished without a word cannot hold the task for good.
//
// Everything runs on the UI thread (the sweep, the comment waker and the start's answer are all observed there), which
// is what makes swapping the immutable map safe without a lock.
sealed class RecurringRunner(
    TaskService tasks,
    Func<bool> enabled,
    Func<TaskItem, RunPresence> presence,
    Func<TaskItem, IObservable<Result>> end,
    Func<string, bool> folderExists,
    Func<TaskItem, string, Maybe<string>, Action<string>, bool, Result> start,
    Action<string>? trace = null)
{
    /// <summary>
    /// How long a start sent counts as running without its session being listed. `claude --bg` answers in seconds and the
    /// session joins on its first turn (measured: well under a minute), so five minutes is room, not a guess at the edge.
    /// </summary>
    public static readonly TimeSpan StartingFor = TimeSpan.FromMinutes(5);

    // The tasks whose next run Petre asked for himself (RunNow with byUser: his comment, "Wake now"), taken by Start, so
    // that run starts uncapped like his other acts (usage pacing step 3, section 4). The run is started within the same
    // call (RunNow runs RunDue) and the entry is removed as soon as RunDue returns.
    ImmutableHashSet<Guid> asked = ImmutableHashSet<Guid>.Empty;

    // The starts in flight: task id to when its start was sent, by TaskService's clock.
    ImmutableDictionary<Guid, DateTimeOffset> starting = ImmutableDictionary<Guid, DateTimeOffset>.Empty;

    // The tasks whose last run is being ended right now (TakeOver). They count as running, like a start in flight: a comment
    // in those seconds must not start a run of its own beside the one about to go.
    ImmutableHashSet<Guid> ending = ImmutableHashSet<Guid>.Empty;

    /// <summary>Starts every run that is due and carries out the sweep's other decisions (see the header).</summary>
    public void RunDue()
    {
        if (!enabled()) return;
        Forget();
        tasks.DueRuns(Presence, folderExists, asked.Contains).ToList().ForEach(Apply);
    }

    /// <summary>
    /// A run now, for a task between runs (a comment on it: WakePlan.FreshRun): TaskService.Wake makes its NextRun now, and
    /// RunDue starts it, under every rule a scheduled occurrence goes through. A task whose run is already starting, or
    /// whose session is listed, gets nothing more: the starting run reads the thread when it joins, the comment included.
    /// </summary>
    /// <param name="byUser">Petre asked for it himself (his comment, "Wake now"): the run starts uncapped.</param>
    public Result RunNow(Guid id, bool byUser = false)
    {
        if (!enabled()) return Result.Failure(ClaudeTaskActions.FeatureOff);
        Forget();
        return tasks.Board.Tasks.TryFirst(t => t.Id == id).ToResult($"No task {id}")
            // An idle session left of the last run does not stop it: the run takes over from it (RunDecision.TakeOver).
            .Bind(task => Presence(task) == RunPresence.Working
                ? Result.Success().Tap(() => trace?.Invoke($"recurring: {id} not started again, a run of it is starting or running"))
                : tasks.Wake(id).Tap(() =>
                {
                    if (byUser) asked = asked.Add(id);
                    RunDue();
                    asked = asked.Remove(id);
                }));
    }

    // What the last run is doing, a start in flight and a takeover under way included (see the header).
    RunPresence Presence(TaskItem task) => InFlight(task) ? RunPresence.Working : presence(task);

    bool InFlight(TaskItem task) => starting.ContainsKey(task.Id) || ending.Contains(task.Id);

    // The starts that no longer need holding: the run is listed, the task is gone or closed, or StartingFor has passed.
    void Forget() =>
        starting = starting
            .Where(pair => tasks.Now - pair.Value < StartingFor
                && tasks.Board.Tasks.TryFirst(t => t.Id == pair.Key) is { HasValue: true } task && task.Value.IsOpen && presence(task.Value) == RunPresence.None)
            .ToImmutableDictionary();

    void Apply(RunDecision decision)
    {
        switch (decision)
        {
            case RunDecision.Start(var id, var repeat):
                Start(id, repeat, asked.Contains(id));
                break;
            case RunDecision.TakeOver(var id, var repeat, var due, var since) takeOver:
                TakeOver(id, repeat, due, since, takeOver.Finished, asked.Contains(id));
                break;
            case RunDecision.StartWaits(var id, var due, var line):
                Rescheduled(id);
                Alert(id, RecurringRuns.StartWaitsAlert(due, line, tasks.Now, tasks.Zone));
                break;
            case RunDecision.Skip(var id, var why):
                Rescheduled(id);
                trace?.Invoke($"recurring: {id} skipped this occurrence, {why}");
                break;
            case RunDecision.Overrun(var id, var due, var since, var parent) overrun:
                Rescheduled(id);
                trace?.Invoke($"recurring: {id} skipped the {due:u} occurrence, its last run is still going");
                tasks.FoldedNote(id, RecurringRuns.OverrunNote(due, since, tasks.Now, tasks.Zone))
                    .TapError(e => trace?.Invoke($"recurring: no comment on {id}: {e}"));
                Alert(id, RecurringRuns.OverrunAlert(due, since, tasks.Now, tasks.Zone));
                // The parent is named only on the run's first skip (RecurringRuns.Plan works that out from the thread).
                // A parent between its own runs gets the words folded on its thread instead (Overrun.ParentBetweenRuns).
                parent.Tap(parentId => tasks.Board.Tasks.TryFirst(t => t.Id == id).Tap(task =>
                {
                    var words = RecurringRuns.OverrunNudge(task, due, since, tasks.Now, tasks.Zone);
                    if (overrun.ParentBetweenRuns)
                        tasks.FoldedNote(parentId, words).TapError(e => trace?.Invoke($"recurring: no comment on {parentId}: {e}"));
                    else
                        tasks.SendWatchNudge(new WatchNudge(parentId, words) { Reason = WakeReason.RepeatSkipped });
                    trace?.Invoke($"recurring: told {parentId} ({(overrun.ParentBetweenRuns ? "its thread" : "its session")}) that its subtask {id} skipped a run");
                }));
                break;
            case RunDecision.FolderGone(var id, var folder):
                Rescheduled(id);
                AskAbout(id, RecurringRuns.FolderGoneNote(folder), RecurringRuns.FolderGoneQuestion);
                break;
            case RunDecision.Schedule(var id):
                Rescheduled(id);
                break;
        }
    }

    // Rescheduled first, so the sweeps meanwhile find nothing due; the start works NextRun out again. The task as the board
    // has it when the end answers decides: closed, or its repeat gone or changed meanwhile, starts what holds then.
    // A run that finished (`finished`) leaves no note: "no longer working" would read as a run that failed (Deskbar-reports #216).
    void TakeOver(Guid id, TaskRepeat repeat, DateTimeOffset due, Maybe<DateTimeOffset> since, bool finished, bool byUser)
    {
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is not { } task) return;
        Rescheduled(id);
        ending = ending.Add(id);
        trace?.Invoke($"recurring: ending the last run of {id} so the {due:u} one can start");
        end(task).Catch((Exception e) => Observable.Return(Result.Failure(e.Message))).Subscribe(ended =>
        {
            ending = ending.Remove(id);
            if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is not { IsOpen: true, Repeat: { HasValue: true } now }) return;
            ended.Match(
                () =>
                {
                    if (!finished)
                        tasks.FoldedNote(id, RecurringRuns.TakeOverNote(due, since, tasks.Now, tasks.Zone))
                            .TapError(e => trace?.Invoke($"recurring: no comment on {id}: {e}"));
                    Start(id, now.Value, byUser);
                },
                why => Alert(id, RecurringRuns.NotEndedAlert(due, why, tasks.Now, tasks.Zone)));
        });
    }

    // AN ALERT (RecurringRuns, "An alert is a question of Deskbar's on the task"). Not over a question that already stands:
    // one of the task's own is the user's to answer, and an alert already up says the same thing. Nor over one set aside
    // while the session works on the user's reply, which asking would drop (TaskBoard.SetAsideKept).
    void Alert(Guid id, string alert)
    {
        trace?.Invoke($"recurring: {id}: {alert}");
        if (tasks.Board.Tasks.Any(t => t.Id == id && t.Question.HasNoValue && t.QuestionSetAside.HasNoValue))
            tasks.Ask(id, alert, TaskComment.DeskbarAuthor).TapError(e => trace?.Invoke($"recurring: {id} not alerted: {e}"));
        // The task's own question, set aside or not, already keeps it in front of the user, so the alert goes under it on the thread, unfolded,
        // once: the next ones while that question stands would only repeat it.
        else if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is { } task && !RecurringRuns.IsAlert(task.Question)
                 && !task.Comments.Any(c => c.ByDeskbar && RecurringRuns.IsAlert(c.Markdown) && c.At > RepliedTasks.AskedAt(task)))
            Say(id, alert);
    }

    // One of the runner's own two questions, with a note saying what happened. Said once while it stands, since a start that
    // fails is tried again at every time. A question of the task's own is not replaced: the note alone says it.
    void AskAbout(Guid id, string note, string question)
    {
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == id) is not { } task) return;
        if (task.Question == question || (task.Question.HasValue && task.Comments.LastOrDefault(c => c.ByDeskbar)?.Markdown == note)) return;
        Say(id, note);
        if (task.Question.HasNoValue || RecurringRuns.IsRepeatQuestion(task.Question) || RecurringRuns.IsAlert(task.Question))
            tasks.Ask(id, question).TapError(e => trace?.Invoke($"recurring: {id} not asked: {e}"));
    }

    // RunStarted first, so the board has moved NextRun on before anything else can look at it; then the start, on the
    // task as RunStarted left it. A start refused at once (the task closed meanwhile) goes the way of one that fails later.
    void Start(Guid id, TaskRepeat repeat, bool byUser) =>
        tasks.RunStarted(id)
            .Bind(() => tasks.Board.Tasks.TryFirst(t => t.Id == id).ToResult($"No task {id}"))
            .Tap(task =>
            {
                starting = starting.SetItem(id, tasks.Now);
                trace?.Invoke($"recurring: starting a run of {id} in {repeat.Folder} on {repeat.Model}");
                start(task, repeat.Folder, Maybe.From(repeat.Model), error => Failed(id, repeat.Folder, error), byUser)
                    .TapError(error => Failed(id, repeat.Folder, error));
            })
            .TapError(e => trace?.Invoke($"recurring: {id} not started: {e}"));

    // Claude's own words in the thread, then the question. The next occurrences try again (Deskbar task 91dbb922).
    void Failed(Guid id, string folder, string error)
    {
        // The run DID start; Claude Code only listed its session late (LateListing), and the claim joins it to the task when
        // it shows up. So no question holding the next runs back, and the start stays counted as in flight (`starting`):
        // Forget drops it once the session is seen, or after StartingFor, so a comment in the gap cannot start a second run.
        if (LateListing.Says(error))
        {
            Say(id, error);
            return;
        }
        starting = starting.Remove(id);
        AskAbout(id, $"Could not start a scheduled run in {folder}:\n\n{error}", RecurringRuns.StartFailedQuestion);
    }

    void Rescheduled(Guid id) => tasks.Rescheduled(id).TapError(e => trace?.Invoke($"recurring: {id} not rescheduled: {e}"));

    void Say(Guid id, string markdown) => tasks.Note(id, markdown).TapError(e => trace?.Invoke($"recurring: no comment on {id}: {e}"));
}
