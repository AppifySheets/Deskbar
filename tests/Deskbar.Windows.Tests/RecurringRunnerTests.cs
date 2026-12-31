using System.IO;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// RecurringRunner: the App starting recurring tasks' runs on the snooze sweep (task 0b78269e, spec
// docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run starts"; plan task 7). The board and the sweep's
// decisions are real (TaskService, RecurringRuns.Plan); what touches the machine is faked: `start` records what it was
// asked to start instead of running `claude --bg`, `running` and `folderExists` answer from the test. ClaudeTaskActionsTests
// covers the quiet start itself, CommentWakerTests the comment that asks for a run.
public sealed class RecurringRunnerTests : IDisposable
{
    static readonly DateTimeOffset At = new(2026, 11, 26, 10, 0, 0, TimeSpan.Zero);
    const string Folder = @"C:\repos\Deskbar";

    readonly string inboxFolder = Directory.CreateTempSubdirectory("deskbar-runner-").FullName;
    readonly TaskService tasks;
    readonly List<(Guid Task, string Folder, Maybe<string> Model)> starts = [];
    readonly List<Action<string>> failures = [];
    // Tasks whose last run works, tasks with an idle session left of it, and what ending that one answers.
    readonly HashSet<Guid> working = [];
    readonly HashSet<Guid> idle = [];
    readonly List<Guid> ended = [];
    IObservable<Result> endAnswer = Observable.Return(Result.Success());
    readonly HashSet<string> goneFolders = [];
    DateTimeOffset now = At;
    bool enabled = true;

    public RecurringRunnerTests() => tasks = new TaskService(new MemoryStore(), () => now, zone: TimeZoneInfo.Utc);

    public void Dispose() => Directory.Delete(inboxFolder, recursive: true);

    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    RecurringRunner Runner() => new(tasks, () => enabled, task => working.Contains(task.Id) ? RunPresence.Working : idle.Contains(task.Id) ? RunPresence.Idle : RunPresence.None,
        task =>
        {
            ended.Add(task.Id);
            return endAnswer.Do(_ => idle.Remove(task.Id));
        }, folder => !goneFolders.Contains(folder),
        (task, folder, model, failed, clicked) =>
        {
            starts.Add((task.Id, folder, model));
            failures.Add(failed);
            clicks.Add(clicked);
            return Result.Success();
        });

    // Whether each start was Petre's own (uncapped): his comment or Wake now, never a scheduled occurrence.
    readonly List<bool> clicks = [];

    // Usage pacing step 3, section 4: a comment from Petre on a task between runs starts its run uncapped, like his other
    // comments; a scheduled occurrence goes through the capped start.
    [Fact]
    public void A_comment_starts_the_run_uncapped_and_a_scheduled_one_is_capped()
    {
        var id = Hourly();
        var runner = Runner();
        using var waker = Waker(runner);

        tasks.Comment(id, Maybe<string>.None, "run it now please");
        Assert.Equal([true], clicks);

        // An hour on, the scheduled runs (the new task's first, and the commented task's next) are capped.
        Hourly();
        Pass(PastTheHour);
        runner.RunDue();
        Assert.True(clicks.Count > 1);
        Assert.All(clicks.Skip(1), Assert.False);
    }

    // An hourly note given to Claude, on Haiku, in Folder: its first run is due an hour from At.
    Guid Hourly()
    {
        var id = tasks.AddNote("check the deploy", Maybe<Guid>.None).Value.Id;
        Assert.True(tasks.SetRepeat(id, new TaskRepeat(TaskRepeats.Parse("every 1h").Value, "haiku", Folder)).IsSuccess);
        return id;
    }

    TaskItem Task(Guid id) => tasks.Board.Tasks.Single(t => t.Id == id);

    void Pass(TimeSpan span) => now += span;

    static readonly TimeSpan PastTheHour = TimeSpan.FromMinutes(61);

    [Fact]
    public void RunDue_starts_a_due_run_quietly_in_its_folder_with_its_model()
    {
        var id = Hourly();
        var runner = Runner();

        runner.RunDue();
        Assert.Empty(starts);

        Pass(PastTheHour);
        runner.RunDue();

        Assert.Equal([(id, Folder, Maybe.From("haiku"))], starts);
        Assert.True(Task(id).NextRun.Value > now);
        Assert.False(Task(id).IsSnoozed);
    }

    // At most one run per task (spec): an occurrence that finds the last run's session listed is dropped, not queued, and
    // the next one is worked out from now.
    [Fact]
    public void RunDue_skips_a_task_with_a_running_session_and_reschedules_it()
    {
        var id = Hourly();
        working.Add(id);
        var runner = Runner();

        Pass(PastTheHour);
        runner.RunDue();

        Assert.Empty(starts);
        Assert.Empty(ended);
        Assert.True(Task(id).NextRun.Value > now);
        // Deskbar task 91dbb922: and the user is alerted.
        Assert.True(RecurringRuns.IsAlert(Task(id).Question));
    }

    // Deskbar task 91dbb922, Deskbar-reports #190: a finished run's session that never closed is ended and the run starts on
    // time. Nothing starts before the end has answered, and a comment meanwhile starts no second run. A run that had not
    // finished leaves one folded line; a finished one leaves none (Deskbar-reports #216: the line reads as a failed run).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunDue_ends_an_idle_last_run_and_then_starts(bool finished)
    {
        var id = Hourly();
        Assert.True(tasks.Join(id, new TaskSession("s1", Folder, now, Maybe<DateTimeOffset>.None)).IsSuccess);
        if (finished) Assert.True(tasks.MarkDone(id).IsSuccess);
        idle.Add(id);
        var answer = new Subject<Result>();
        endAnswer = answer;
        var runner = Runner();
        Pass(PastTheHour);

        runner.RunDue();
        Assert.Equal([id], ended);
        Assert.Empty(starts);
        Assert.True(runner.RunNow(id).IsSuccess);
        Assert.Empty(starts);

        answer.OnNext(Result.Success());

        Assert.Equal(id, Assert.Single(starts).Task);
        var lines = Task(id).Comments.Where(c => c.ByDeskbar).ToList();
        Assert.Equal(finished ? 0 : 1, lines.Count);
        Assert.All(lines, line => Assert.True(line.Settled.HasValue));
        Assert.False(Task(id).Question.HasValue);
    }

    [Fact]
    public void A_last_run_that_cannot_be_ended_alerts_and_the_next_time_tries_again()
    {
        var id = Hourly();
        idle.Add(id);
        endAnswer = Observable.Return(Result.Failure("the other PC is not connected"));
        var runner = Runner();
        Pass(PastTheHour);

        runner.RunDue();

        Assert.Empty(starts);
        Assert.Contains("the other PC is not connected", Task(id).Question.GetValueOrDefault());
        idle.Add(id);
        endAnswer = Observable.Return(Result.Success());
        Pass(PastTheHour);
        runner.RunDue();
        Assert.Single(starts);
    }

    // The task's own question is never replaced by an alert, and it holds no run back.
    [Fact]
    public void An_open_question_stays_while_the_runs_go_on()
    {
        var id = Hourly();
        Assert.True(tasks.Ask(id, "which branch?").IsSuccess);
        var runner = Runner();
        Pass(PastTheHour);
        runner.RunDue();
        Assert.Single(starts);

        working.Add(id);
        Pass(PastTheHour);
        runner.RunDue();
        Pass(PastTheHour);
        runner.RunDue();

        Assert.Equal("which branch?", Task(id).Question.GetValueOrDefault());
        Assert.Single(Task(id).Comments, c => RecurringRuns.IsAlert(c.Markdown));
    }

    // Deskbar-reports #118: an hourly subtask whose run is still working at the next two hours. Each skipped time leaves a
    // folded Deskbar line on its thread, and the parent's session hears of the first one only.
    [Fact]
    public void RunDue_says_a_skipped_time_on_the_thread_and_tells_the_parent_once()
    {
        var parent = tasks.AddNote("oversee the checks", Maybe<Guid>.None).Value.Id;
        var id = Hourly();
        Assert.True(tasks.SetParent(id, parent).IsSuccess);
        Assert.True(tasks.Join(id, new TaskSession("s1", Folder, now, Maybe<DateTimeOffset>.None)).IsSuccess);
        working.Add(id);
        var nudges = new List<WatchNudge>();
        using var watching = tasks.WatchNudges.Subscribe(nudges.Add);
        var runner = Runner();

        Pass(PastTheHour);
        runner.RunDue();
        Pass(PastTheHour);
        runner.RunDue();

        Assert.Empty(starts);
        // One alert for the two skips (Deskbar task 91dbb922), besides the line each leaves.
        Assert.Single(Task(id).Comments, c => RecurringRuns.IsAlert(c.Markdown));
        var lines = Task(id).Comments.Where(c => c.ByDeskbar && !RecurringRuns.IsAlert(c.Markdown)).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, line => Assert.StartsWith(RecurringRuns.OverrunPrefix, line.Markdown));
        Assert.All(lines, line => Assert.True(line.Settled.HasValue));
        var nudge = Assert.Single(nudges);
        Assert.Equal(parent, nudge.TaskId);
        Assert.Equal(WakeReason.RepeatSkipped, nudge.Reason);
        Assert.Contains(id.ToString(), nudge.Text);
    }

    // A removed worktree: one note in the thread and the question, and the occurrences after it say nothing more while the
    // question waits.
    [Fact]
    public void RunDue_asks_once_when_the_folder_is_gone()
    {
        var id = Hourly();
        goneFolders.Add(Folder);
        var runner = Runner();

        Pass(PastTheHour);
        runner.RunDue();

        Assert.Empty(starts);
        Assert.Equal(RecurringRuns.FolderGoneNote(Folder), Assert.Single(Task(id).Comments, c => c.ByDeskbar).Markdown);
        Assert.Equal(TaskStatus.WaitingOnYou, Task(id).Status);
        Assert.Equal(RecurringRuns.FolderGoneQuestion, Task(id).Question.GetValueOrDefault());

        Pass(PastTheHour);
        runner.RunDue();

        Assert.Single(Task(id).Comments, c => c.ByDeskbar);
        Assert.Empty(starts);
    }

    // A start that fails after it was sent (an untrusted folder, no Claude Code) says Claude's words in the thread and asks
    // the question. The next occurrence tries again (Deskbar task 91dbb922), and one that fails the same way says nothing new.
    [Fact]
    public void A_start_that_fails_later_asks_once_and_the_next_time_tries_again()
    {
        var id = Hourly();
        var runner = Runner();
        Pass(PastTheHour);
        runner.RunDue();

        Assert.Single(failures)("Workspace not trusted.");

        Assert.Equal(TaskStatus.WaitingOnYou, Task(id).Status);
        Assert.Equal(RecurringRuns.StartFailedQuestion, Task(id).Question.GetValueOrDefault());
        Assert.Contains(Task(id).Comments, c => c.ByDeskbar && c.Markdown.Contains("Workspace not trusted."));

        Pass(PastTheHour);
        runner.RunDue();

        Assert.Equal(2, starts.Count);
        var said = Task(id).Comments.Count;
        failures[1]("Workspace not trusted.");
        Assert.Equal(said, Task(id).Comments.Count);
    }

    // A run whose session Claude Code listed late (LateListing) DID start, and its claim joins it when it shows up. So its
    // line goes to the thread as it is, no question holds the next runs back, and the start still counts as in flight: a
    // comment in the gap starts no second run beside it.
    [Fact]
    public void A_late_listed_run_asks_nothing_and_still_counts_as_starting()
    {
        var id = Hourly();
        var runner = Runner();
        using var waker = Waker(runner);
        Pass(PastTheHour);
        runner.RunDue();
        var line = LateListing.Line("4643b31d", Folder, 12);

        Assert.Single(failures)(line);

        Assert.False(Task(id).Question.HasValue);
        Assert.NotEqual(TaskStatus.WaitingOnYou, Task(id).Status);
        Assert.Contains(Task(id).Comments, c => c.ByDeskbar && c.Markdown == line);

        tasks.Comment(id, Maybe<string>.None, "also look at the logs");

        Assert.Single(starts);
    }

    // "Claude Code sessions keep their tasks" off: no session can join its task, so no run starts and nothing moves.
    [Fact]
    public void RunDue_does_nothing_while_claude_tasks_are_off()
    {
        var id = Hourly();
        var next = Task(id).NextRun;
        enabled = false;
        var runner = Runner();

        Pass(PastTheHour);
        runner.RunDue();

        Assert.Empty(starts);
        Assert.Equal(next, Task(id).NextRun);
    }

    // "Wake now", and a comment between runs: the run starts at once, not at the next sweep.
    [Fact]
    public void RunNow_starts_a_task_between_runs_at_once()
    {
        var id = Hourly();
        var runner = Runner();

        Assert.True(runner.RunNow(id).IsSuccess);

        Assert.Equal([(id, Folder, Maybe.From("haiku"))], starts);
    }

    // Review of the branch: a held task's own times pass in silence, but the user's Wake now is them asking for the run.
    [Fact]
    public void Wake_now_starts_a_held_task_that_its_schedule_leaves_alone()
    {
        var id = Hourly();
        Assert.True(tasks.SetStatusLine(id, ReserveStop.LimitsHeldLine).IsSuccess);
        var runner = Runner();
        Pass(PastTheHour);
        runner.RunDue();
        Assert.Empty(starts);
        Assert.False(Task(id).Question.HasValue);

        Assert.True(runner.RunNow(id, byUser: true).IsSuccess);

        Assert.Single(starts);
    }

    // A START IN FLIGHT COUNTS AS RUNNING. Between the start and the new session's `task join` the task is still Backlog with
    // no session listed, so it looks between runs, and a comment in that moment would start a second run beside the first.
    [Fact]
    public void A_comment_while_a_run_is_starting_starts_nothing_more()
    {
        var id = Hourly();
        var runner = Runner();
        using var waker = Waker(runner);
        Pass(PastTheHour);
        runner.RunDue();

        tasks.Comment(id, Maybe<string>.None, "also look at the logs");

        Assert.Single(starts);
        Assert.DoesNotContain(Task(id).Comments, c => c.ByDeskbar);
    }

    // A start that never showed up in `claude agents` and never failed stops counting after five minutes, so a run that
    // went missing does not hold the task forever: a comment then starts one.
    [Fact]
    public void A_start_that_never_shows_stops_counting_after_five_minutes()
    {
        var id = Hourly();
        var runner = Runner();
        using var waker = Waker(runner);
        Pass(PastTheHour);
        runner.RunDue();

        Pass(RecurringRunner.StartingFor);
        tasks.Comment(id, Maybe<string>.None, "anyone?");

        Assert.Equal(2, starts.Count);
    }

    // A real CommentWaker over an empty list, whose fresh runs go to the runner the way the App wires them.
    CommentWaker Waker(RecurringRunner runner)
    {
        var live = new ReplaySubject<IReadOnlyCollection<ClaudeAgent>>(1);
        live.OnNext([]);
        return new CommentWaker(tasks, () => enabled, live, _ => true, _ => false, new CommentInbox(inboxFolder, () => now),
            (_, _, _, _, _) => System.Threading.Tasks.Task.FromResult(Result.Success()), _ => System.Threading.Tasks.Task.FromResult(Result.Success()),
            startRun: runner.RunNow);
    }
}
