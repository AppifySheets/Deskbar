using System.IO;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// CommentWaker: Petre's comment on a task reaches the task's Claude session (plan
// docs/superpowers/plans/2026-11-24-comment-wakes-session.md, Task 5). The list of running sessions, the transcripts, the
// resume and the stop are fakes here; ClaudeSessionsTests covers the real resume and stop, ClaudeWaitScriptTests the
// waiter that reads the inbox.
public sealed partial class CommentWakerTests : IDisposable
{
    static readonly DateTimeOffset At = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);

    readonly string folder = Directory.CreateTempSubdirectory("deskbar-waker-").FullName;
    // The tasks' clock: At, unless a test moves it (a deploy check's slot comes 15 minutes after the ask).
    DateTimeOffset clock = At;
    readonly TaskService tasks;
    readonly ReplaySubject<IReadOnlyCollection<ClaudeAgent>> live = new(1);
    readonly List<(Guid Task, string Session, string Message)> resumed = [];
    readonly List<string> stopped = [];
    // Each resume's --chrome (task 3c321bab), in order.
    readonly List<bool> chromes = [];
    // The sessions Deskbar last resumed with --chrome (ClaudeSessions.RunsWithChrome).
    readonly HashSet<string> withChrome = [];
    readonly CommentInbox inbox;

    Func<string, Result> resumeAnswer = _ => Result.Success();
    // What the fake `claude stop` answers; a test sets a failure (a stop refused while Deskbar wakes the session).
    Result stopAnswer = Result.Success();
    bool transcripts = true;
    bool endedOnApiError;

    public CommentWakerTests()
    {
        tasks = new TaskService(new MemoryStore(), () => clock);
        inbox = new CommentInbox(folder, () => At);
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);

    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    bool enabled = true;

    // With "Claude Code sessions keep their tasks" off there are no waiters and no list: a comment is only a comment.
    [Fact]
    public void With_sessions_not_keeping_tasks_nothing_is_sent()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        enabled = false;
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "just a note to self");

        Assert.Empty(resumed);
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar);
    }

    CommentWaker Waker() => new(tasks, () => enabled, live, _ => transcripts, _ => endedOnApiError, inbox,
        (task, session, message, chrome, reason) =>
        {
            resumed.Add((task, session.Id, message));
            chromes.Add(chrome);
            resumeReasons.Add(reason);
            resumeThreads.Add(Environment.CurrentManagedThreadId);
            // A resume that answers later (task 80d999cf), when a test sets one; taken once, so later resumes answer at once.
            if (pendingResume is { } pending)
            {
                pendingResume = null;
                return pending.Task;
            }
            return Task.FromResult(resumeAnswer(session.Id));
        },
        shortId =>
        {
            stopped.Add(shortId);
            return Task.FromResult(stopAnswer);
        },
        startRun: (id, _) =>
        {
            runs.Add(id);
            return Result.Success();
        },
        knowsSkill: (task, skill) => Task.FromResult(task.Sessions.Any(session => knownSkills.Contains((session.Folder, skill)))),
        userOnlySkill: (_, skill) => userOnlySkills.Contains(skill),
        heldByLimit: session => heldByLimit.Contains(session.Id),
        freeSlots: () => atCap ? 0 : 1,
        woke: wokenAt.Add,
        runsWithChrome: withChrome.Contains,
        compactFirst: session => compactFirst.Contains(session.Id),
        recordWake: wakes.Add,
        heldByYou: heldByHand.Contains,
        endHold: id => heldByHand.Remove(id),
        pending: pendingComments,
        pendingNudges: pendingNudges,
        paceStopped: () => paceStopped,
        freeSlotsBesideBusy: () => besideBusy ?? (atCap ? 0 : 1),
        finished: finishedTasks.Contains,
        startNew: (task, byUser, failedLater) =>
        {
            startedNew.Add(task.Id);
            startedNewByUser.Add(byUser);
            // Kept so a test can fail the start after it was accepted (Deskbar task 1a2af3a6).
            startFailedLater.Add(failedLater);
            return startNewAnswer;
        },
        cardHeld: cardsHeld.Contains,
        // Deskbar task 3fa342e8: whether usage is inside the reserve, for his held comments (CommentWakerTests.Marks.cs).
        inReserve: () => inReserve,
        // Deskbar task a70d8864: why the usage holds Deskbar's messages now (ClaudeSessions.MessagesHeldByUsage), set by a test.
        messagesHeldByUsage: () => heldBecause,
        // Deskbar task 7e9980b9: the tasks whose reserve carry-on skips a full pace (ClaudeSessions.CarriesPastPace).
        carriesPastPace: carriesPastPace.Contains);

    // Tasks an account no longer signed in stopped at the reserve (CommentWaker.SkipsPace); none by default.
    readonly HashSet<Guid> carriesPastPace = [];

    // What holds Deskbar's messages, in the pace's words (CommentWaker.ReportHeld); none by default.
    Maybe<string> heldBecause;

    // Sessions whose dialog or permission card the desk still holds (Deskbar task 6dd2fd82, CommentWaker.AnswersDialog).
    readonly HashSet<string> cardsHeld = [];

    // The new sessions a comment started on a task with none left to resume (CommentWaker's startNew, task b3da6664), and
    // what the start answers.
    readonly List<Guid> startedNew = [];
    // For each start in startedNew, whether it was the user's own act (his comment: an uncapped start) or not (a reply on
    // GitHub: a capped one, whole-branch review Important 2).
    readonly List<bool> startedNewByUser = [];
    Result startNewAnswer = Result.Success();
    // For each start in startedNew, what the start calls when it fails after it was accepted (Deskbar task 1a2af3a6).
    readonly List<Action<string>> startFailedLater = [];

    // The queue's file (Deskbar task 42d9a932, PendingComments): what a restart must not lose.
    // One instance, shared by every waker a test builds, as the app has one per run.
    PendingComments pendingComments => queueFile ??= new(Path.Combine(folder, PendingComments.FileName));
    PendingComments? queueFile;

    // The watch nudges' file (Deskbar task 2d78c194, PendingNudges), shared by every waker a test builds the same way.
    PendingNudges pendingNudges => nudgeFile ??= new(Path.Combine(folder, PendingNudges.FileName));
    PendingNudges? nudgeFile;

    // Deskbar task 2d78c194: a followed merge's "runs finished" held for a slot under the pace lived in memory only, so the
    // self-update the merge's own release brought lost it and the session waited for nothing. It is kept in the watch
    // nudges' file while held, and the next start sends it once a slot is free and takes its entry out.
    [Fact]
    public void A_watch_nudge_held_for_a_slot_survives_a_restart()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        atCap = true;
        var waker = Waker();
        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));
        Assert.Empty(resumed);
        Assert.Equal("your merge's runs finished", Assert.Single(pendingNudges.Read()).Nudge.Text);
        waker.Dispose();

        atCap = false;
        using var restarted = Waker();

        Assert.Contains("your merge's runs finished", Assert.Single(resumed).Message);
        Assert.Empty(pendingNudges.Read());
    }

    // A nudge that went leaves no entry, and the two kinds a restart must not repeat are never written: a rebase nudge
    // (the watch tells it again after a restart), the machine-busy pause (its turn is over) and a keeper's carry-on.
    [Fact]
    public void A_delivered_watch_nudge_leaves_the_file_and_a_rebase_nudge_is_never_written()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        atCap = true;
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base main moved: rebase it") { Rebase = true, PullRequests = ["o/x#1"] });
        tasks.SendWatchNudge(new WatchNudge(id, "the machine is busy") { MidTurnOnly = true });
        // A keeper's carry-on is sent again by its keeper after a restart, so it is not kept either.
        tasks.SendWatchNudge(new WatchNudge(id, ReserveStop.CarryOnMessage) { Reason = WakeReason.ReserveResume });
        Assert.Empty(pendingNudges.Read());

        atCap = false;
        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));

        Assert.Contains(resumed, r => r.Message.Contains("your merge's runs finished"));
        Assert.Empty(pendingNudges.Read());
    }

    // What the watch nudges' file still names after a restart is not sent when its task was closed meanwhile, or when it
    // is over a day old; both leave the file.
    [Fact]
    public void A_kept_watch_nudge_on_a_closed_task_or_a_day_old_is_not_sent_after_a_restart()
    {
        var closed = ClaudeTask("aaaaaaaa-1");
        var old = ClaudeTask("bbbbbbbb-2");
        pendingNudges.Add(new PendingNudges.Entry(Guid.NewGuid(), DateTimeOffset.UtcNow, new WatchNudge(closed, "your merge's runs finished")));
        pendingNudges.Add(new PendingNudges.Entry(Guid.NewGuid(), DateTimeOffset.UtcNow - TimeSpan.FromDays(2), new WatchNudge(old, "your merge's runs finished")));
        Assert.True(tasks.Close(closed, stoppingClaude: true, anyway: true).IsSuccess);
        live.OnNext([]);

        using var waker = Waker();

        Assert.Empty(resumed);
        Assert.Empty(pendingNudges.Read());
    }

    // Review of the branch: a manager's comment held for a slot under the pace lives in memory, so its entry stays in the
    // queue's file while it is held, and a restart sends it again once a slot is free, without a second "has not reached
    // the session yet" line in the thread.
    [Fact]
    public void A_comment_held_for_a_slot_survives_a_restart_and_says_so_once()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        atCap = true;
        var waker = Waker();
        tasks.Comment(id, Maybe<string>.From(TaskComment.ManagerAuthor), "PR 653 conflicts with main; rebase it.");
        Assert.Empty(resumed);
        Assert.Single(pendingComments.Read());
        waker.Dispose();

        atCap = false;
        using var restarted = Waker();

        Assert.Contains("PR 653 conflicts", Assert.Single(resumed).Message);
        Assert.Empty(pendingComments.Read());
        Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.Markdown.Contains("has not reached the session yet"));
    }

    // Tasks Petre held by hand (`task hold`, task baf83d68); the waker's endHold takes one out.
    readonly HashSet<Guid> heldByHand = [];

    // Task baf83d68: Deskbar's own message for a task he held waits whatever the slots say, and is not counted among the
    // messages waiting for a slot (HeldCount, which keeps the usage meter reading). His own comment goes, and ends the hold
    // as it goes; the held message then goes once a list comes.
    [Fact]
    public void A_held_tasks_messages_wait_and_his_comment_ends_the_hold()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        heldByHand.Add(id);
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));

        Assert.Empty(resumed);
        Assert.Equal(0, waker.HeldCount);

        tasks.Comment(id, Maybe<string>.None, "carry on please");

        Assert.Contains("carry on please", Assert.Single(resumed).Message);
        Assert.DoesNotContain(id, heldByHand);

        live.OnNext([]);
        Assert.Contains("your merge's runs finished", resumed[1].Message);
    }

    // Deskbar task efab8102: a subtask of a batch (TaskItem.Batch) has no session of its own, so the user's comment on it
    // goes to the batch's session, still naming the subtask, and no new session is started for it.
    [Fact]
    public void A_comment_on_a_batch_subtask_goes_to_the_batchs_session_and_starts_none_of_its_own()
    {
        var batch = ClaudeTask("aaaaaaaa-1");
        Assert.True(tasks.SetBatch(batch, on: true).IsSuccess);
        var child = tasks.AddNote("card colour", Maybe<Guid>.None, parent: batch).Value.Id;
        inbox.Register("aaaaaaaa-1");
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(child, Maybe<string>.None, "make it darker");

        var (task, session, message) = Assert.Single(resumed);
        Assert.Equal((batch, "aaaaaaaa-1"), (task, session));
        Assert.Contains("make it darker", message);
        Assert.Contains(child.ToString()[..8], message);
        Assert.Empty(startedNew);
    }

    // Task 7b445bda (2026-11-30 23:20: a relay two seconds after `task hold` lifted it): the manager's relay of the user's
    // words on a held task waits and says so, and the hold stands. Once the hold is gone (here his Start anyway, which takes
    // the line), the relay goes on the next list even at the cap, since a relay skips the pace.
    [Fact]
    public void A_relay_of_the_user_waits_on_a_held_task_and_goes_once_the_hold_is_gone()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        heldByHand.Add(id);
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.From(TaskComment.ManagerAuthor), "The user says: stop");

        Assert.Empty(resumed);
        Assert.Contains(id, heldByHand);
        Assert.Equal(CommentWaker.HeldByYouLine("the manager's comment"),
            Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);

        heldByHand.Remove(id);
        live.OnNext([]);

        Assert.Contains("stop", Assert.Single(resumed).Message);
        Assert.Equal(WakeReason.ManagerRelay, Assert.Single(resumeReasons));
    }

    // The wake ledger's entries (WakeLedger, Deskbar task ec5efb52), in the order the waker recorded them.
    readonly List<WakeEntry> wakes = [];

    // The reason each resume was asked with: ClaudeSessions records the resume's entry with it once the resume went.
    readonly List<WakeReason> resumeReasons = [];
    // The thread each resume was asked on (task 80d999cf).
    readonly List<int> resumeThreads = [];

    // Task 80d999cf: a delivery that comes up off the thread the waker was built on (measured 2026-11-30: one delivery
    // finished off the UI thread and the six queued behind it failed with "The calling thread must be STA") is moved
    // back to that thread before it touches anything, and goes from there.
    [Fact]
    public void A_delivery_that_comes_up_off_the_home_thread_goes_on_the_home_thread()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        var before = SynchronizationContext.Current;
        var home = new PumpContext();
        SynchronizationContext.SetSynchronizationContext(home);
        try
        {
            using var waker = Waker();
            var homeThread = Environment.CurrentManagedThreadId;

            // The comment is made on another thread, so its delivery comes up there. A plain thread, joined, rather than an
            // awaited task: an await here would itself move the test off the thread under test.
            var other = new Thread(() => tasks.Comment(id, Maybe<string>.None, "from another thread"));
            other.Start();
            other.Join();
            Assert.Empty(resumed);

            home.RunPending();

            Assert.Equal([homeThread], resumeThreads);
            Assert.Single(resumed);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    // The next resume's answer, when a test wants it to come later (task 80d999cf); null answers at once.
    TaskCompletionSource<Result>? pendingResume;

    // Task 80d999cf, the measured road: a resume that really awaits finishes, Rx's FromAsync reports it on the thread
    // pool, and Concat starts the delivery queued behind it there. That delivery must still run on the home thread.
    // Without the move back, the second resume below is asked on a pool thread (in the app: "The calling thread must be
    // STA", and the manager's comments lost).
    [Fact]
    public void A_delivery_queued_behind_a_resume_that_awaited_goes_on_the_home_thread()
    {
        var first = ClaudeTask("aaaaaaaa-1");
        var second = ClaudeTask("bbbbbbbb-2");
        live.OnNext([]);
        var before = SynchronizationContext.Current;
        var home = new PumpContext();
        SynchronizationContext.SetSynchronizationContext(home);
        try
        {
            using var waker = Waker();
            var homeThread = Environment.CurrentManagedThreadId;
            var gate = new TaskCompletionSource<Result>();
            pendingResume = gate;

            tasks.Comment(first, Maybe<string>.None, "first");
            tasks.Comment(second, Maybe<string>.None, "second, queued behind the first");
            Assert.Single(resumed);

            // The first resume answers from another thread, as `claude` does; Deliver's await comes back through the pump.
            var answer = new Thread(() => gate.SetResult(Result.Success()));
            answer.Start();
            answer.Join();
            Assert.True(home.RunUntil(() => resumed.Count == 2, TimeSpan.FromSeconds(10)));

            Assert.Equal([homeThread, homeThread], resumeThreads);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    // Deskbar task 42d9a932, measured 2026-11-30: the manager fanned one instruction out to about forty tasks, each
    // delivery took about 40 seconds, and the user's own comment waited fourteenth in line. His comment now goes as soon
    // as the delivery under way has finished, ahead of the manager's comments that came before it.
    [Fact]
    public void The_users_comment_goes_ahead_of_the_managers_queued_comments()
    {
        var first = ClaudeTask("aaaaaaaa-1");
        var second = ClaudeTask("bbbbbbbb-2");
        var third = ClaudeTask("cccccccc-3");
        var his = ClaudeTask("dddddddd-4");
        live.OnNext([]);
        var before = SynchronizationContext.Current;
        var home = new PumpContext();
        SynchronizationContext.SetSynchronizationContext(home);
        try
        {
            using var waker = Waker();
            var gate = new TaskCompletionSource<Result>();
            pendingResume = gate;

            tasks.Comment(first, Maybe<string>.From(TaskComment.ManagerAuthor), "check your pull request, one");
            tasks.Comment(second, Maybe<string>.From(TaskComment.ManagerAuthor), "check your pull request, two");
            tasks.Comment(third, Maybe<string>.From(TaskComment.ManagerAuthor), "check your pull request, three");
            tasks.Comment(his, Maybe<string>.None, "audit again");
            Assert.Single(resumed);

            var answer = new Thread(() => gate.SetResult(Result.Success()));
            answer.Start();
            answer.Join();
            Assert.True(home.RunUntil(() => resumed.Count == 4, TimeSpan.FromSeconds(10)));

            Assert.Equal(["aaaaaaaa-1", "dddddddd-4", "bbbbbbbb-2", "cccccccc-3"], resumed.Select(r => r.Session));
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    // Deskbar task 42d9a932: a restart (a release's update) while comments wait their turn used to drop them, the user's
    // and the manager's alike. They are kept in the queue's file and go at the next start, the one whose resume the
    // restart cut off as well (at least once, see Finished); once delivered, the file is empty.
    [Fact]
    public void Comments_still_queued_when_Deskbar_closes_go_at_the_next_start()
    {
        var first = ClaudeTask("aaaaaaaa-1");
        var second = ClaudeTask("bbbbbbbb-2");
        live.OnNext([]);
        var before = SynchronizationContext.Current;
        var home = new PumpContext();
        SynchronizationContext.SetSynchronizationContext(home);
        try
        {
            var waker = Waker();
            pendingResume = new TaskCompletionSource<Result>();
            tasks.Comment(first, Maybe<string>.From(TaskComment.ManagerAuthor), "The user says: wake up");
            tasks.Comment(second, Maybe<string>.None, "audit again");
            Assert.Single(resumed);
            // Deskbar closes with the first resume under way and the second comment queued.
            waker.Dispose();
            Assert.Equal(2, pendingComments.Read().Count);

            using var restarted = Waker();
            Assert.True(home.RunUntil(() => resumed.Count == 3, TimeSpan.FromSeconds(10)));

            // At the start the user's own goes first, then the manager's whose resume the restart cut off.
            Assert.Equal(["aaaaaaaa-1", "bbbbbbbb-2", "aaaaaaaa-1"], resumed.Select(r => r.Session));
            Assert.Contains("audit again", resumed[1].Message);
            Assert.Empty(pendingComments.Read());
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(before);
        }
    }

    // What the queue's file still names after a restart is not sent when its task was closed meanwhile, or when it is
    // over a day old: either answers a situation that has moved on. Both leave the file.
    [Fact]
    public void A_queued_comment_on_a_closed_task_or_a_day_old_is_not_sent_after_a_restart()
    {
        var closed = ClaudeTask("aaaaaaaa-1");
        var old = ClaudeTask("bbbbbbbb-2");
        tasks.Comment(closed, Maybe<string>.None, "still wanted?");
        tasks.Comment(old, Maybe<string>.None, "from yesterday");
        var closedComment = tasks.Board.Tasks.Single(t => t.Id == closed).Comments.Last();
        var oldComment = tasks.Board.Tasks.Single(t => t.Id == old).Comments.Last();
        pendingComments.Add(new PendingComments.Entry(closed, closedComment.Id, DateTimeOffset.UtcNow));
        pendingComments.Add(new PendingComments.Entry(old, oldComment.Id, DateTimeOffset.UtcNow - TimeSpan.FromDays(2)));
        Assert.True(tasks.Close(closed, stoppingClaude: true, anyway: true).IsSuccess);
        live.OnNext([]);

        using var waker = Waker();

        Assert.Empty(resumed);
        Assert.Empty(pendingComments.Read());
    }

    // A synchronization context whose posts run only when the test pumps them, on the test's own thread: the stand-in for
    // the dispatcher.
    sealed class PumpContext : SynchronizationContext
    {
        readonly Queue<(SendOrPostCallback Callback, object? State)> posted = new();

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (posted) posted.Enqueue((d, state));
        }

        public void RunPending()
        {
            while (Next() is { } next) next.Callback(next.State);
        }

        // Pumps until `done` holds or the time is up, for work that reaches the queue from the thread pool a moment later.
        public bool RunUntil(Func<bool> done, TimeSpan within)
        {
            var until = DateTime.UtcNow + within;
            while (!done() && DateTime.UtcNow < until)
            {
                RunPending();
                Thread.Sleep(5);
            }
            return done();
        }

        (SendOrPostCallback Callback, object? State)? Next()
        {
            lock (posted) return posted.Count == 0 ? null : posted.Dequeue();
        }
    }

    // The wake ledger: the user's comment that resumed an idle session is handed to the resume as user-comment, and the
    // waker records nothing itself (ClaudeSessions records a resume at the moment it goes, after any compaction).
    [Fact]
    public void A_resume_with_the_users_comment_asks_for_user_comment_and_leaves_the_record_to_the_resume()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "what happened here?");

        Assert.Equal([WakeReason.UserComment], resumeReasons);
        Assert.Empty(wakes);
    }

    // A stranded comment's retries that are refused again land back in the inbox each time, but its words were recorded
    // when they first landed, so twenty failed retries are not twenty more entries.
    [Fact]
    public void A_stranded_comment_is_recorded_once_however_often_its_retry_fails()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        resumeAnswer = _ => Result.Failure("The session is running or being resumed already.");
        using var waker = Waker();
        tasks.Comment(id, Maybe<string>.None, "test");

        Enumerable.Range(0, 5).ToList().ForEach(_ => live.OnNext([Running("aaaaaaaa-1")]));

        Assert.Equal(5, stopped.Count);
        Assert.Equal(WakeReason.UserComment, Assert.Single(wakes).Reason);
    }

    // A resume that failed is not a wake, but the comment then lands in the session's inbox (Strand), and that landing is
    // recorded: the session's next turn reads it there, whichever road starts that turn.
    [Fact]
    public void A_failed_resume_records_only_the_comment_landing_in_the_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        resumeAnswer = _ => Result.Failure("not now");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "what happened here?");

        Assert.Single(resumed);
        Assert.Equal(WakeReason.UserComment, Assert.Single(wakes).Reason);
        Assert.Contains("what happened here?", InboxText("aaaaaaaa-1"));
    }

    // A message into a live waiter's inbox is recorded as it lands, with the reason its sender gave: a plain watch nudge
    // is watch-nudge, the keeper's "carry on" after a usage limit (WatchNudge.Reason) is limit-resume.
    [Fact]
    public void A_nudge_into_the_inbox_is_recorded_with_its_own_reason()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));
        tasks.SendWatchNudge(new WatchNudge(id, "carry on") { Reason = WakeReason.LimitResume });

        Assert.Equal([WakeReason.WatchNudge, WakeReason.LimitResume], wakes.Select(entry => entry.Reason));
        Assert.All(wakes, entry => Assert.Equal("aaaaaaaa-1", entry.SessionId));
    }

    // Sessions a message would compact first (ClaudeSessions.CompactsFirst, task 9368d342): big and gone cold.
    readonly HashSet<string> compactFirst = [];

    // Task 9368d342: an idle background session whose conversation is big and cold is stopped and resumed with the
    // comment (the resume compacts it first) even though its waiter is alive, and that waiter is retired before the stop,
    // so it cannot claim the inbox once its process has gone. Nothing goes into the inbox on the way.
    [Fact]
    public void A_big_cold_idle_session_is_stopped_and_resumed_with_its_waiter_retired()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        compactFirst.Add("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "what happened here?");

        Assert.Equal(["aaaaaaaa"], stopped);
        Assert.Contains("what happened here?", Assert.Single(resumed).Message);
        Assert.True(inbox.Lapsed("aaaaaaaa-1"));
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));
    }

    // The cap on running task sessions reached (ClaudeSessions.AtCap), and the sessions told to the cap as woken.
    bool atCap;

    // The pace is 0 (the reserve, the usage watch's hold), not merely full: a rebase nudge waits then too (task ce120532).
    bool paceStopped;
    readonly List<string> wokenAt = [];

    // The slots the usage would leave if the machine were calm (Deskbar task c200edf4); null: the same as freeSlots.
    int? besideBusy;

    // The tasks TaskService.Finished calls finished (their work merged, or Done).
    readonly HashSet<Guid> finishedTasks = [];

    // Deskbar task c200edf4 (2026-12-08): the busy machine set the pace to 0 and a merged and deployed task's watch nudge
    // waited five minutes with 23 others. A finished task's message now goes on the slots the usage would leave; an
    // unfinished task's still waits, and goes on them too once its task finishes.
    [Fact]
    public void While_the_machine_is_busy_a_finished_tasks_message_goes_on_the_slots_beside_it()
    {
        var working = ClaudeTask("aaaaaaaa-1");
        var merged = ClaudeTask("bbbbbbbb-2");
        inbox.Register("aaaaaaaa-1");
        inbox.Register("bbbbbbbb-2");
        atCap = true;
        besideBusy = 2;
        finishedTasks.Add(merged);
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(working, "the base moved"));
        tasks.SendWatchNudge(new WatchNudge(merged, "your merge's runs finished"));

        Assert.Contains("your merge's runs finished", Assert.Single(resumed).Message);
        Assert.Equal(1, waker.HeldCount);

        finishedTasks.Add(working);
        live.OnNext([]);
        Assert.Equal(0, waker.HeldCount);
        Assert.Contains("the base moved", resumed[1].Message);
    }

    // The usage still holds it: with no slot beside the busy machine either (the reserve, the watch's hold), it waits.
    [Fact]
    public void A_finished_tasks_message_still_waits_when_the_usage_leaves_no_slot()
    {
        var merged = ClaudeTask("bbbbbbbb-2");
        inbox.Register("bbbbbbbb-2");
        atCap = true;
        besideBusy = 0;
        finishedTasks.Add(merged);
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(merged, "your merge's runs finished"));

        Assert.Empty(resumed);
        Assert.Equal(1, waker.HeldCount);
    }

    // Usage pacing step 3 (section 4): at the cap a message Deskbar wrote for a session that does not run waits in the
    // waker, not in an inbox nothing reads, and goes by a resume once a slot frees. The user's own comment is not held.
    [Fact]
    public void At_the_cap_deskbars_message_for_a_dead_session_waits_for_a_slot_then_resumes_it()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));

        Assert.Empty(resumed);
        Assert.Equal(1, waker.HeldCount);
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));

        tasks.Comment(id, Maybe<string>.None, "my own words");
        Assert.Contains("my own words", Assert.Single(resumed).Message);

        atCap = false;
        live.OnNext([]);
        Assert.Equal(0, waker.HeldCount);
        Assert.Contains("your merge's runs finished", resumed[1].Message);
    }

    // Deskbar task bb52a87a (2026-11-30): at the cap under the pace a stalled task's ask used to send its task straight back
    // to the user, unasked. It now waits for a slot like Deskbar's other messages: the task stays Claude's, TaskService hears
    // it waits for a slot (the panel's "Waiting for a slot", the stall rule's waitsForSlot), and the ask resumes the session
    // once a slot frees.
    [Fact]
    public void At_the_cap_a_stalled_tasks_ask_waits_for_a_slot_and_the_task_stays_with_Claude()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();

        clock = At.AddMinutes(16);
        tasks.Stalled(new HashSet<string>(), new HashSet<string>(), holdAsks: true, askInTurn: true);

        Assert.Empty(resumed);
        Assert.Equal(1, waker.HeldCount);
        Assert.True(tasks.WaitsForSlot(id));
        Assert.Equal(Assignee.Claude, tasks.Board.Tasks.Single().Assignee);

        // Polls while it waits neither hand it back nor ask again.
        clock = At.AddMinutes(60);
        tasks.Stalled(new HashSet<string>(), new HashSet<string>(), holdAsks: true, askInTurn: true);
        Assert.Equal(Assignee.Claude, tasks.Board.Tasks.Single().Assignee);
        Assert.Equal(1, waker.HeldCount);

        atCap = false;
        live.OnNext([]);
        Assert.Contains("no session has worked on your task", Assert.Single(resumed).Message);
        Assert.False(tasks.WaitsForSlot(id));
    }

    // Deskbar task a70d8864 (2026-12-15): the week at 99% held eight tasks' wakes, and the panel filed them under "Waiting
    // for a slot". A wake held while the usage holds Deskbar's messages (a usage reason, UsagePace.IsUsageReason) is now
    // reported as held by the usage, with those words; the same wake held by the cap is a slot's. Either way the task waits
    // (WaitsForSlot), so the stall rule leaves it alone.
    [Fact]
    public void A_wake_held_while_the_week_reserve_holds_messages_waits_for_the_usage_not_a_slot()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        atCap = true;
        heldBecause = Maybe.From("week reserve until Fri 10:00");
        live.OnNext([]);
        using var waker = Waker();
        clock = At.AddMinutes(16);
        tasks.Stalled(new HashSet<string>(), new HashSet<string>(), holdAsks: true, askInTurn: true);

        Assert.True(tasks.WaitsForSlot(id));
        Assert.True(tasks.WakeWaitsForUsage(id));
        Assert.Equal("week reserve until Fri 10:00", tasks.WakeHeldByUsage(id).GetValueOrDefault());

        // The reserve over, the cap is what holds it: a slot's wait, read again on the next list.
        heldBecause = Maybe<string>.None;
        live.OnNext([]);
        Assert.True(tasks.WaitsForSlot(id));
        Assert.False(tasks.WakeWaitsForUsage(id));

        atCap = false;
        live.OnNext([]);
        Assert.False(tasks.WaitsForSlot(id));
        Assert.False(tasks.WakeWaitsForUsage(id));
    }

    // A held ask the session answered meanwhile (a status line) is dropped on the next list, so it neither wakes the session
    // for nothing nor keeps the task under "Waiting for a slot".
    [Fact]
    public void A_held_stalled_ask_answered_meanwhile_is_dropped()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();
        clock = At.AddMinutes(16);
        tasks.Stalled(new HashSet<string>(), new HashSet<string>(), holdAsks: true, askInTurn: true);
        Assert.True(tasks.WaitsForSlot(id));

        clock = At.AddMinutes(17);
        tasks.SetStatusLine(id, "Waits on CI");
        tasks.Stalled(new HashSet<string>(), new HashSet<string>(), holdAsks: true, askInTurn: true);
        live.OnNext([]);

        Assert.Equal(0, waker.HeldCount);
        Assert.False(tasks.WaitsForSlot(id));
        atCap = false;
        live.OnNext([]);
        Assert.Empty(resumed);
    }

    // Task de3fbdb6 (2026-11-29 21:26): at the cap, the manager's own comment waits for a slot and the thread says so once,
    // while one that opens with "The user says:" relays the user's words and resumes the session at once, as his would.
    [Fact]
    public void At_the_cap_the_managers_comment_is_held_with_a_line_and_a_relay_of_the_user_goes_at_once()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.From(TaskComment.ManagerAuthor), "PR 653 conflicts with main; rebase it.");

        Assert.Empty(resumed);
        Assert.Equal(1, waker.HeldCount);
        Assert.Equal(CommentWaker.HeldLine("the manager's comment"),
            Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);

        tasks.Comment(id, Maybe<string>.From(TaskComment.ManagerAuthor), "The user says: rebase your prs\n\nFrom the manager: PR 653 conflicts.");

        Assert.Contains("rebase your prs", Assert.Single(resumed).Message);
        Assert.Equal(WakeReason.ManagerRelay, Assert.Single(resumeReasons));
        Assert.Equal(1, waker.HeldCount);
        Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar);
    }

    // Review of task de3fbdb6: a relay skips the pace but not the usage limit's inbox rule (A5). A session stopped on a
    // limit that has not reset gets it in its inbox, where the keeper's resume after the reset reads it.
    [Fact]
    public void A_relay_of_the_user_for_a_limit_held_session_waits_in_its_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        heldByLimit.Add("aaaaaaaa-1");
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.From(TaskComment.ManagerAuthor), "The user says: rebase your prs");

        Assert.Empty(resumed);
        Assert.Contains("rebase your prs", InboxText("aaaaaaaa-1"));
    }

    // A quiet delivery (a watch nudge) held at the cap leaves no line, as it leaves none delivered or not.
    [Fact]
    public void A_held_watch_nudge_leaves_no_line_in_the_thread()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));

        Assert.Equal(1, waker.HeldCount);
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar);
    }

    // Deskbar task ce120532 (2026-12-01): a pull request behind main cannot be merged, and 18 to 20 rebase nudges sat behind
    // the pace that morning. A rebase nudge (WatchNudge.Rebase) skips the pace and resumes the session at once; the watch's
    // other news at the same cap still waits for a slot.
    [Fact]
    public void At_the_cap_a_rebase_nudge_goes_at_once_while_other_watch_news_is_held()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));
        tasks.SendWatchNudge(new WatchNudge(id, "the base main moved: rebase it") { Rebase = true });

        Assert.Contains("rebase it", Assert.Single(resumed).Message);
        Assert.Equal(1, waker.HeldCount);
    }

    // Deskbar task b2b6e226 (2026-12-18): the owner of a red main's fix waited 11.5 minutes for a slot behind 25 held
    // messages. Its news (WatchNudge.MainIsRed) skips a full pace as a rebase nudge does; other watch news still waits.
    [Fact]
    public void At_the_cap_a_red_main_owner_nudge_goes_at_once_while_other_watch_news_is_held()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));
        tasks.SendWatchNudge(new WatchNudge(id, "Main is red: you own its fix") { MainIsRed = true });

        Assert.Contains("you own its fix", Assert.Single(resumed).Message);
        Assert.Equal(1, waker.HeldCount);
    }

    // The rebase nudge skips the pace, not the usage limit's inbox rule (A5): a session stopped on a limit gets it in its
    // inbox, where the keeper's resume after the reset reads it, as a relay of the user's words does.
    [Fact]
    public void A_rebase_nudge_for_a_limit_held_session_waits_in_its_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        heldByLimit.Add("aaaaaaaa-1");
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base main moved: rebase it") { Rebase = true });

        Assert.Empty(resumed);
        Assert.Contains("rebase it", InboxText("aaaaaaaa-1"));
    }

    // Review finding (task ce120532): inside the reserve or the usage watch's hold the pace is 0, and a session woken there
    // is stopped by the reserve stop on the next poll, maybe mid-rebase. So a rebase nudge waits then, and goes without a
    // slot once the pace is above 0 again, even while it is still full.
    [Fact]
    public void A_rebase_nudge_waits_while_the_pace_is_0_and_goes_once_it_is_above_0_though_full()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        atCap = true;
        paceStopped = true;
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base main moved: rebase it") { Rebase = true });

        Assert.Empty(resumed);
        Assert.Equal(1, waker.HeldCount);

        paceStopped = false;
        live.OnNext([]);

        Assert.Contains("rebase it", Assert.Single(resumed).Message);
        Assert.Equal(0, waker.HeldCount);
    }

    // Review finding (task ce120532): one task's rebase nudges for two pull requests, held behind the user's hold, are both
    // kept; the second is not dropped as a repeat of the first, while a repeat for the same pull request is.
    [Fact]
    public void Held_rebase_nudges_are_kept_once_per_pull_request()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        heldByHand.Add(id);
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "x moved to h1: rebase it") { Rebase = true, PullRequests = ["o/x#1"] });
        tasks.SendWatchNudge(new WatchNudge(id, "x moved to h2: rebase it") { Rebase = true, PullRequests = ["o/x#1"] });
        tasks.SendWatchNudge(new WatchNudge(id, "y moved to h3: rebase it") { Rebase = true, PullRequests = ["o/y#2"] });

        Assert.Empty(resumed);
        heldByHand.Remove(id);
        live.OnNext([]);

        // The first resumes the session; the second finds it being woken and goes into its inbox. Either way both arrive,
        // and the repeat for x does not.
        var inboxPath = Path.Combine(folder, "aaaaaaaa-1.md");
        var told = string.Join(" | ", resumed.Select(r => r.Message)) + (File.Exists(inboxPath) ? File.ReadAllText(inboxPath) : "");
        Assert.Contains("x moved to h1", told);
        Assert.Contains("y moved to h3", told);
        Assert.DoesNotContain("x moved to h2", told);
    }

    // Deskbar task cf33474c: Deskbar #918 was rebased once after it had merged. A rebase nudge held behind the user's hold
    // is dropped when the watch has since seen its pull request merged, or seen GitHub able to land it; one whose pull
    // request is still open and blocked still goes.
    [Fact]
    public void Held_rebase_nudge_is_dropped_once_its_pull_request_merged_or_can_land()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        heldByHand.Add(id);
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "x cannot land: rebase it") { Rebase = true, PullRequests = ["o/x#1"] });
        tasks.SendWatchNudge(new WatchNudge(id, "y cannot land: rebase it") { Rebase = true, PullRequests = ["o/y#2"] });
        tasks.SendWatchNudge(new WatchNudge(id, "z cannot land: rebase it") { Rebase = true, PullRequests = ["o/z#3"] });
        // Meanwhile the watch saw x merged, y open and no longer blocked (no memory of a block), z open and still blocked.
        tasks.Watched(new RepoWatchStep(RepoWatchState.Empty with
        {
            Seen = new Dictionary<string, PullRequestState> { ["o/x#1"] = PullRequestState.Merged, ["o/y#2"] = PullRequestState.Open, ["o/z#3"] = PullRequestState.Open },
            ConflictNudged = new Dictionary<string, string> { ["o/z#3"] = "h1" },
        }, []));

        heldByHand.Remove(id);
        live.OnNext([]);

        var inboxPath = Path.Combine(folder, "aaaaaaaa-1.md");
        var told = string.Join(" | ", resumed.Select(r => r.Message)) + (File.Exists(inboxPath) ? File.ReadAllText(inboxPath) : "");
        Assert.DoesNotContain("x cannot land", told);
        Assert.DoesNotContain("y cannot land", told);
        Assert.Contains("z cannot land", told);
    }

    // THE LEAK THIS CLOSES (usage pacing step 3): an idle session with a live waiter reads its inbox at once and starts a
    // turn, so at the cap Deskbar's message waits in the waker instead, and the same news is held once. Once a slot frees
    // it goes into the inbox as before and counts as a wake.
    [Fact]
    public void At_the_cap_deskbars_message_for_an_idle_session_with_a_live_waiter_is_held_not_handed_over()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        atCap = true;
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));
        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));

        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));
        Assert.Empty(wokenAt);
        Assert.Equal(1, waker.HeldCount);

        atCap = false;
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Contains("the base moved", InboxText("aaaaaaaa-1"));
        Assert.Equal(["aaaaaaaa-1"], wokenAt);
        Assert.Equal(0, waker.HeldCount);
    }

    // Task baf83d68, review of the hold-until-limits branch: a reserve carry-on waiting for a slot is dropped once a hold
    // replaces its CarryOnLine, so the hold's own carry-on later is the only one the session gets. Without the hold the
    // same carry-on goes when the slot frees.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_waiting_reserve_carry_on_goes_only_while_its_task_still_carries_the_carry_on_line(bool heldMeanwhile)
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        Assert.True(tasks.SetStatusLine(id, ReserveStop.CarryOnLine).IsSuccess);
        atCap = true;
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, ReserveStop.CarryOnMessage) { Reason = WakeReason.ReserveResume });
        Assert.Equal(1, waker.HeldCount);
        if (heldMeanwhile) Assert.True(tasks.SetStatusLine(id, ReserveStop.LimitsHeldLine + " (since Tue 10:00)").IsSuccess);

        atCap = false;
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Equal(!heldMeanwhile, File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));
        Assert.Equal(0, waker.HeldCount);
    }

    // Deskbar-reports #215: a carry-on waiting behind a full pace goes once the account that stopped its session is switched
    // away, but not while the pace is 0, and Deskbar's other messages to the same task go on waiting.
    [Fact]
    public void A_carry_on_owed_by_the_old_account_skips_a_full_pace_but_not_a_pace_of_0()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        Assert.True(tasks.SetStatusLine(id, ReserveStop.CarryOnLine).IsSuccess);
        atCap = true;
        live.OnNext([]);
        using var waker = Waker();
        tasks.SendWatchNudge(new WatchNudge(id, ReserveStop.CarryOnMessage) { Reason = WakeReason.ReserveResume });
        tasks.SendWatchNudge(new WatchNudge(id, "the runs finished"));
        Assert.Equal(2, waker.HeldCount);

        carriesPastPace.Add(id);
        paceStopped = true;
        live.OnNext([]);
        Assert.Empty(resumed);

        paceStopped = false;
        live.OnNext([]);
        Assert.Contains(ReserveStop.CarryOnMessage, Assert.Single(resumed).Message);
        Assert.Equal(1, waker.HeldCount);
    }

    // A busy session reads its inbox at its Stop, inside a turn already counted: at the cap the message still goes there.
    [Fact]
    public void At_the_cap_deskbars_message_for_a_busy_session_goes_into_its_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        atCap = true;
        live.OnNext([Running("aaaaaaaa-1") with { Busy = true }]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));

        Assert.Contains("the base moved", InboxText("aaaaaaaa-1"));
        Assert.Equal(0, waker.HeldCount);
    }

    // Task f75b93a4: with a day between checks, one whose resume was refused must not count as made. It is neither parked in
    // the inbox nor recorded in the wake ledger, so DeployWaits sends another after RetryAfter.
    [Fact]
    public void A_deploy_check_whose_resume_is_refused_is_not_parked_and_is_tried_again()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        var portal = new PullRequestLink("AppifySheets", "portal", 579);
        Assert.True(tasks.AddPullRequest(id, portal).IsSuccess);
        var none = new HashSet<string>();
        tasks.Stalled(none, none);
        Assert.True(tasks.Ask(id, "Redeploy the portal stack", Maybe<string>.From("aaaaaaaa-1"), deploy: true).IsSuccess);
        tasks.Arrived(new RunningBuild("AppifySheets", "Deskbar", "2.6.104", "0123456789abcdef0123456789abcdef01234567"),
            new Dictionary<string, PullRequestArrival> { [portal.Key] = new(PullRequestState.Merged, false) });
        tasks.WakeEntries = () => wakes;
        resumeAnswer = _ => Result.Failure("not now");
        live.OnNext([]);
        using var waker = Waker();

        // Past the third slot, so the next one is hours away and only the retry can send the second check.
        clock = At.AddMinutes(96);
        tasks.Stalled(none, none);
        Assert.Single(resumed);
        Assert.Empty(wakes);
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));

        clock = At.AddMinutes(96 + 121);
        tasks.Stalled(none, none);
        Assert.Equal(2, resumed.Count);
    }

    // 2026-11-29, 13:50: a deploy check at the cap went into the inbox of a session that did not run, its waiter retired,
    // and nothing ever resumed the session to read it; every later slot then found "only a lapsed inbox" and was skipped.
    // DeployWaits now holds the slot at the cap; this is the race where the cap filled between that poll and the delivery.
    // The check is skipped, not parked: no inbox file, the waiter left as it was, nothing resumed.
    [Fact]
    public void A_deploy_check_held_by_the_cap_for_a_session_that_does_not_run_is_skipped_not_parked()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        var portal = new PullRequestLink("AppifySheets", "portal", 579);
        Assert.True(tasks.AddPullRequest(id, portal).IsSuccess);
        var none = new HashSet<string>();
        tasks.Stalled(none, none);
        Assert.True(tasks.Ask(id, "Redeploy the portal stack", Maybe<string>.From("aaaaaaaa-1"), deploy: true).IsSuccess);
        tasks.Arrived(new RunningBuild("AppifySheets", "Deskbar", "2.6.104", "0123456789abcdef0123456789abcdef01234567"),
            new Dictionary<string, PullRequestArrival> { [portal.Key] = new(PullRequestState.Merged, false) });
        live.OnNext([]);
        using var waker = Waker();
        var checks = new List<Guid>();
        using var heard = tasks.DeployChecks.Subscribe(checks.Add);

        clock = At.AddMinutes(16);
        atCap = true;
        tasks.Stalled(none, none);

        // The check did go out (the poll saw no cap), so what follows is the waker's doing.
        Assert.Equal([id], checks);
        Assert.Empty(resumed);
        Assert.Empty(stopped);
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));
        Assert.False(inbox.Lapsed("aaaaaaaa-1"));
    }

    // Review of the fix: a message into a live waiter's inbox wakes an idle listed session, so the cap counts it.
    [Fact]
    public void A_message_into_an_idle_running_sessions_inbox_counts_as_a_wake()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));

        Assert.Equal(["aaaaaaaa-1"], wokenAt);
        Assert.False(inbox.Lapsed("aaaaaaaa-1"));
    }

    // Sessions stopped on a usage limit that has not reset (A5 of the limit-resume fix).
    readonly HashSet<string> heldByLimit = [];

    // A5: a message Deskbar wrote (here a watch nudge) for a session held by the usage limit waits in its inbox; it is not
    // resumed into the limit. The user's own comment on the same session still resumes it.
    [Fact]
    public void Deskbars_message_for_a_limit_held_session_waits_in_its_inbox_and_the_users_comment_resumes_it()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        heldByLimit.Add("aaaaaaaa-1");
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "the base of your pull request moved"));

        Assert.Empty(resumed);
        Assert.Contains("the base of your pull request moved", InboxText("aaaaaaaa-1"));

        tasks.Comment(id, Maybe<string>.None, "go on anyway");

        Assert.Contains("go on anyway", Assert.Single(resumed).Message);
    }

    // The skills Claude Code listed, by folder (CommentWaker's knowsSkill, task 29bdd158).
    readonly List<(string Folder, string Skill)> knownSkills = [];

    // The recurring runs a comment asked for (CommentWaker's startRun, task 0b78269e), by task.
    readonly List<Guid> runs = [];

    Guid ClaudeTask(string sessionId) => tasks.Create("paste images", Maybe<Guid>.None, tasks.NewSession(sessionId, @"E:\repos\Work")).Value.Id;

    static ClaudeAgent Running(string sessionId, bool background = true) =>
        new(sessionId, background ? sessionId[..8] : Maybe<string>.None, @"E:\repos\Work", background, false, "");

    string InboxText(string sessionId) => File.ReadAllText(Path.Combine(folder, sessionId + ".md"));

    // The session's mid-turn file (task 7bd78518, CommentInbox.DeliverNow), which the mail hook reads after a tool call.
    string NowPath(string sessionId) => Path.Combine(folder, sessionId + ".now.md");

    // A session working on a turn its waiter did not start: its waiter registered at the last Stop, then a prompt came.
    void MidTurn(string sessionId)
    {
        inbox.Register(sessionId);
        clock = At + TimeSpan.FromMinutes(1);
        tasks.TurnStarted(sessionId);
        live.OnNext([Running(sessionId) with { Busy = true }]);
    }

    // The user's comment to a session in the middle of a turn goes into its mid-turn file, for the mail hook to hand over
    // after its next tool call; Deskbar's own nudge at the same moment still waits in the inbox for the turn's end.
    [Fact]
    public void A_comment_to_a_session_mid_turn_goes_to_its_mid_turn_file()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "why did you continue?");
        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));

        Assert.Contains("why did you continue?", File.ReadAllText(NowPath("aaaaaaaa-1")));
        Assert.DoesNotContain("why did you continue?", InboxText("aaaaaaaa-1"));
        Assert.Contains("the base moved", InboxText("aaaaaaaa-1"));
        Assert.Equal(WakeReason.UserComment, wakes.First().Reason);
    }

    // STOP AND SEND (task 060f6502): the user's comment posted with "Stop Claude's turn and send now" ticked, to a background
    // session in the middle of a turn, stops that turn and resumes the session with everything it had not read (here an
    // earlier comment still in its mid-turn file, as behind a long `gh run watch`), then the comment, then the line saying
    // the turn was stopped. The prompt still opens with a comment's words, so it is not taken for the user typing.
    [Fact]
    public void A_stop_and_send_comment_stops_the_turn_and_resumes_with_the_unread_messages_first()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "why are you rebasing anything?");
        Assert.Empty(stopped);
        tasks.Comment(id, Maybe<string>.None, "only rebase if the pull request is still open", stopsTurn: true);

        Assert.Equal("aaaaaaaa", Assert.Single(stopped));
        var message = Assert.Single(resumed).Message;
        Assert.True(message.IndexOf("why are you rebasing", StringComparison.Ordinal) < message.IndexOf("only rebase if", StringComparison.Ordinal));
        Assert.EndsWith(SessionBriefing.StoppedForComment, message);
        Assert.True(SessionBriefing.DeliveredByDeskbar(message));
        Assert.False(File.Exists(NowPath("aaaaaaaa-1")));
        Assert.Equal(CommentWaker.StoppedWithUnreadLine, Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
    }

    // STOP AND SEND ON A WAITING COMMENT (Deskbar task 7db38826): a comment posted plainly to a session mid-turn waits,
    // "sent, not read yet"; the press beside it (TaskService.StopAndSend) stops the turn and resumes the session with that
    // comment first and the press's own words after it, and the comment is read.
    [Fact]
    public void Stop_and_send_on_a_waiting_comment_stops_the_turn_and_resumes_with_it()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        using var waker = Waker();
        tasks.Comment(id, Maybe<string>.None, "what are you doing?");
        var waiting = Assert.Single(tasks.Board.Tasks.Single().Comments, TaskService.WaitsForClaude);
        Assert.Empty(stopped);

        Assert.True(tasks.StopAndSend(waiting.Id).IsSuccess);

        Assert.Equal("aaaaaaaa", Assert.Single(stopped));
        var message = Assert.Single(resumed).Message;
        Assert.True(message.IndexOf("what are you doing?", StringComparison.Ordinal) < message.IndexOf(CommentWaker.StopAndSendWords, StringComparison.Ordinal));
        Assert.EndsWith(SessionBriefing.StoppedForComment, message);
        Assert.True(SessionBriefing.DeliveredByDeskbar(message));
        Assert.False(File.Exists(NowPath("aaaaaaaa-1")));
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Comments, TaskService.WaitsForClaude);
    }

    // A press to a session Deskbar cannot stop (a terminal window) adds nothing to what waits: no second message in its
    // mid-turn file, no resume, only the line saying why (review of Deskbar task 7db38826's branch, finding 3).
    [Fact]
    public void Stop_and_send_to_a_terminal_session_adds_no_message()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1", background: false) with { Busy = true }]);
        using var waker = Waker();
        tasks.Comment(id, Maybe<string>.None, "what are you doing?");
        var waiting = Assert.Single(tasks.Board.Tasks.Single().Comments, TaskService.WaitsForClaude);

        Assert.True(tasks.StopAndSend(waiting.Id).IsSuccess);

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.DoesNotContain(CommentWaker.StopAndSendWords, File.ReadAllText(NowPath("aaaaaaaa-1")));
        Assert.Equal(CommentWaker.NotStoppableLine, Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
        Assert.Contains(tasks.Board.Tasks.Single().Comments, TaskService.WaitsForClaude);
    }

    // With nothing unread, the thread says only that the turn was stopped.
    [Fact]
    public void A_stop_and_send_comment_with_nothing_unread_says_the_turn_was_stopped()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "stop, wrong branch", stopsTurn: true);

        Assert.Single(stopped);
        Assert.Contains("stop, wrong branch", Assert.Single(resumed).Message);
        Assert.Equal(CommentWaker.StoppedLine, Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
    }

    // Task b237f02f: the tick stays under the box while the session is idle too, and ticked it restarts the idle background
    // session with the comment at once, rather than trusting its live waiter (which on 2026-12-04 took a comment and
    // started no turn). The thread and the prompt say it was restarted, not that a turn was cut off.
    [Fact]
    public void A_stop_and_send_comment_to_an_idle_session_restarts_it_with_the_comment()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "carry on", stopsTurn: true);

        Assert.Equal("aaaaaaaa", Assert.Single(stopped));
        var message = Assert.Single(resumed).Message;
        Assert.Contains("carry on", message);
        Assert.EndsWith(SessionBriefing.RestartedForComment, message);
        Assert.DoesNotContain(SessionBriefing.StoppedForComment, message);
        Assert.True(SessionBriefing.DeliveredByDeskbar(message));
        // Never put in the inbox, where the idle session's waiter would have taken it: the file is not even there.
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));
        Assert.Equal(CommentWaker.RestartedLine, Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
    }

    // The case the user met (task b237f02f): an earlier comment the idle session's waiter took and no turn acted on, then a
    // ticked one. The restart carries both, the earlier first, says so in the thread, and no second restart follows when
    // the pickup minute is up.
    [Fact]
    public void A_ticked_comment_after_one_the_waiter_took_restarts_with_both_once()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "where are we?");
        inbox.Take("aaaaaaaa-1");
        clock = At + TimeSpan.FromSeconds(10);
        tasks.Comment(id, Maybe<string>.None, "so?", stopsTurn: true);

        Assert.Single(stopped);
        var message = Assert.Single(resumed).Message;
        Assert.True(message.IndexOf("where are we?", StringComparison.Ordinal) < message.IndexOf("so?", StringComparison.Ordinal));
        Assert.Equal(CommentWaker.RestartedWithUnreadLine, Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);

        clock = At + CommentWaker.PickupWithin + TimeSpan.FromSeconds(30);
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Single(stopped);
        Assert.Single(resumed);
    }

    // A session in a VS Code or terminal window cannot be stopped from outside: the comment reaches it at its next step.
    [Fact]
    public void A_stop_and_send_comment_to_a_terminal_session_goes_to_its_mid_turn_file()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1", background: false) with { Busy = true }]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "stop that", stopsTurn: true);

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.Contains("stop that", File.ReadAllText(NowPath("aaaaaaaa-1")));
        Assert.Equal(CommentWaker.NotStoppableLine, Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
    }

    // A stop that worked and a resume that was refused (review of the branch, finding 3): the thread says so rather than
    // that the session reads the comment, and the words, the unread ones with them, wait in the inbox together.
    [Fact]
    public void A_stop_whose_resume_is_refused_says_so_and_keeps_every_word()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        resumeAnswer = _ => Result.Failure("Claude Code's list of sessions could not be read");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "first, unread");
        tasks.Comment(id, Maybe<string>.None, "second, ticked", stopsTurn: true);

        Assert.Single(stopped);
        Assert.Contains("could not be resumed", Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
        Assert.Contains("first, unread", InboxText("aaaaaaaa-1"));
        Assert.Contains("second, ticked", InboxText("aaaaaaaa-1"));
    }

    // A ticked comment whose road was a stop and a resume already (an idle background session whose waiter lapsed) keeps
    // that road (review, finding 2): nothing says a turn was stopped, and no turn is recorded as cut off.
    [Fact]
    public void A_ticked_comment_to_an_idle_session_with_a_lapsed_waiter_keeps_its_own_road()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "are you there?", stopsTurn: true);

        Assert.Single(stopped);
        var message = Assert.Single(resumed).Message;
        Assert.DoesNotContain(SessionBriefing.StoppedForComment, message);
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar);
    }

    // A stop that is refused leaves the turn running: the comment takes the unticked road, the mid-turn file, and the
    // thread says the turn could not be stopped. Nothing is resumed beside the running process.
    [Fact]
    public void A_refused_stop_sends_the_comment_at_the_next_step_instead()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        stopAnswer = Result.Failure("Deskbar is waking this session already.");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "stop that", stopsTurn: true);

        Assert.Single(stopped);
        Assert.Empty(resumed);
        Assert.Contains("stop that", File.ReadAllText(NowPath("aaaaaaaa-1")));
        Assert.Contains("could not be stopped", Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
    }

    // A background session in a turn that waits on a question dialog or a permission prompt (`claude agents` lists it as
    // "waiting", not busy), its waiter still alive from the last Stop.
    void UnderDialog(string sessionId)
    {
        inbox.Register(sessionId);
        clock = At + TimeSpan.FromMinutes(1);
        tasks.TurnStarted(sessionId);
        // The dialog has waited a while: the turn's prompt is older than anything sent to it now.
        clock = At + TimeSpan.FromMinutes(2);
        live.OnNext([Running(sessionId) with { Waiting = true }]);
    }

    // Deskbar task 6dd2fd82: the user's unticked comment to a background session waiting on a dialog went to its inbox,
    // where Claude Code queued it behind the dialog and no turn came for 13 hours. Nobody can answer that dialog in the
    // background, so his comment now stops the turn and resumes the session with it, ticked or not, and both the prompt
    // and the thread say a dialog was waiting rather than that he cut a turn short.
    [Fact]
    public void A_comment_to_a_session_waiting_on_a_dialog_stops_it_and_goes_at_once()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        UnderDialog("aaaaaaaa-1");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "no person, iam.ge");

        Assert.Equal("aaaaaaaa", Assert.Single(stopped));
        var message = Assert.Single(resumed).Message;
        Assert.Contains("no person, iam.ge", message);
        Assert.EndsWith(SessionBriefing.DialogStoppedForComment, message);
        Assert.True(SessionBriefing.DeliveredByDeskbar(message));
        Assert.Equal(CommentWaker.DialogStoppedLine, Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
    }

    // Only his own act throws the dialog away: the manager's comment and Deskbar's own messages still wait in the inbox
    // for the turn's end (task 1e8c8b98).
    [Fact]
    public void The_managers_comment_to_a_session_waiting_on_a_dialog_waits_in_its_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        UnderDialog("aaaaaaaa-1");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.From(TaskComment.ManagerAuthor), "The user says: go on");
        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.Contains("The user says: go on", InboxText("aaaaaaaa-1"));
        Assert.Contains("the base moved", InboxText("aaaaaaaa-1"));
    }

    // A stop that is refused is not tried again and again: the comment then waits for the session the way it did before.
    [Fact]
    public void A_refused_stop_under_a_dialog_is_not_tried_again()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        UnderDialog("aaaaaaaa-1");
        stopAnswer = Result.Failure("Deskbar is waking this session already.");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "no person, iam.ge");

        Assert.Single(stopped);
        Assert.Empty(resumed);
        Assert.Contains("could not be stopped", Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
        Assert.Contains("no person, iam.ge", InboxText("aaaaaaaa-1"));
    }

    // Review of the branch, findings 1 and 2: after a refused stop the waiter takes the words, no turn comes, and the
    // restart a minute later meets the dialog again. Within the backoff it is not stopped again and writes nothing, the
    // words wait stranded, and once the backoff is over a retry stops the session and resumes it with them, once.
    [Fact]
    public void A_comment_under_a_dialog_whose_stop_was_refused_goes_once_the_backoff_is_over()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        UnderDialog("aaaaaaaa-1");
        stopAnswer = Result.Failure("Deskbar is waking this session already.");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "no person, iam.ge");
        inbox.Take("aaaaaaaa-1");
        stopAnswer = Result.Success();
        clock += CommentWaker.PickupWithin + TimeSpan.FromSeconds(1);
        live.OnNext([Running("aaaaaaaa-1") with { Waiting = true }]);

        Assert.Single(stopped);
        Assert.Empty(resumed);
        Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar);
        Assert.Contains("no person, iam.ge", InboxText("aaaaaaaa-1"));

        clock += CommentWaker.DialogStopBackoff;
        live.OnNext([Running("aaaaaaaa-1") with { Waiting = true }]);

        Assert.Equal(2, stopped.Count);
        var message = Assert.Single(resumed).Message;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(message, "no person, iam.ge"));
    }

    // Review of the branch, finding 3: while the desk still holds the question's card, he can answer it on the page, so
    // his comment does not throw it away. It waits for the turn's end, and the thread says where to answer.
    [Fact]
    public void A_comment_under_a_dialog_whose_card_is_on_the_page_waits_and_says_where_to_answer()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        UnderDialog("aaaaaaaa-1");
        cardsHeld.Add("aaaaaaaa-1");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "and also the footer");

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.Equal(CommentWaker.DialogCardLine, Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar).Markdown);
    }

    // Deskbar task 6dd2fd82, the other half: the thread said "Deskbar restarted the session with your comment" before the
    // restart was planned, and on 2026-12-09 none happened. A restart whose resume is refused no longer claims it.
    [Fact]
    public void A_restart_whose_resume_is_refused_does_not_say_it_restarted()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        resumeAnswer = _ => Result.Failure("The session is running or being resumed already");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "hello over there");
        inbox.Take("aaaaaaaa-1");
        clock = At + CommentWaker.PickupWithin + TimeSpan.FromSeconds(1);
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Single(resumed);
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown.Contains("restarted the session with your comment"));
        Assert.Contains("hello over there", InboxText("aaaaaaaa-1"));
    }

    // Only the user's own comment stops a turn: the manager's, even asked with the flag, goes the usual road.
    [Fact]
    public void The_managers_comment_never_stops_a_turn()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.From(TaskComment.ManagerAuthor), "The user says: stop", stopsTurn: true);

        Assert.Empty(stopped);
        Assert.Empty(resumed);
    }

    // Once the turn has ended by its hooks, a comment goes into the inbox, where the live waiter reads it.
    [Fact]
    public void A_comment_after_the_turn_ended_goes_into_the_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        tasks.TurnEnded("aaaaaaaa-1");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "after the turn");

        Assert.False(File.Exists(NowPath("aaaaaaaa-1")));
        Assert.Contains("after the turn", InboxText("aaaaaaaa-1"));
    }

    // Deskbar-reports #20 (2026-12-03): two watch nudges held for a slot while their session was idle stayed held after the
    // user's comments woke it, for as long as the pace was 0. A session in a turn reads its inbox at that turn's Stop,
    // inside a turn the cap already counts, so a held message for it goes now, free slot or not, into the inbox.
    [Fact]
    public void A_held_nudge_goes_into_the_inbox_once_its_session_is_in_a_turn()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        atCap = true;
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));
        Assert.Equal(1, waker.HeldCount);
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));

        // The user's comment woke it: a prompt, and the list shows it working. Still at the cap.
        clock = At + TimeSpan.FromMinutes(1);
        tasks.TurnStarted("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1") with { Busy = true }]);

        Assert.Equal(0, waker.HeldCount);
        Assert.Contains("your merge's runs finished", InboxText("aaaaaaaa-1"));
        Assert.Empty(resumed);
    }

    // The other half of the same rule: a session listed busy/working whose Stop hook came after its last prompt is waiting
    // on a background job of its own, and its live waiter would read the inbox at once and start a turn. At the cap,
    // Deskbar's message for it waits for a slot like one for an idle session, and goes once a slot frees.
    [Fact]
    public void At_the_cap_a_nudge_for_a_session_waiting_on_its_own_job_waits_for_a_slot()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        clock = At + TimeSpan.FromMinutes(1);
        tasks.TurnStarted("aaaaaaaa-1");
        clock = At + TimeSpan.FromMinutes(2);
        tasks.TurnEnded("aaaaaaaa-1");
        atCap = true;
        live.OnNext([Running("aaaaaaaa-1") with { Busy = true }]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));
        Assert.Equal(1, waker.HeldCount);
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));

        atCap = false;
        live.OnNext([Running("aaaaaaaa-1") with { Busy = true }]);
        Assert.Equal(0, waker.HeldCount);
        Assert.Contains("your merge's runs finished", InboxText("aaaaaaaa-1"));
    }

    // A prompt by the hooks with no Stop after it, but the list shows the session idle (a turn ended by an Esc runs no Stop
    // hook): the comment goes into the inbox, where a live waiter reads it.
    [Fact]
    public void A_comment_to_a_session_listed_idle_goes_into_the_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        MidTurn("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "listed idle");

        Assert.False(File.Exists(NowPath("aaaaaaaa-1")));
        Assert.Contains("listed idle", InboxText("aaaaaaaa-1"));
    }

    [Fact]
    public void A_running_sessions_comment_lands_in_its_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "look at this");

        Assert.Contains("look at this", InboxText("aaaaaaaa-1"));
        Assert.StartsWith("Deskbar: the user commented on your task", InboxText("aaaaaaaa-1"));
        Assert.Empty(resumed);
    }

    // The skills whose file says Claude Code runs them only when typed (CommentWaker's userOnlySkill, Deskbar-reports #13).
    readonly HashSet<string> userOnlySkills = [];

    // Deskbar-reports #13: a comment opening with a skill Claude Code runs only when typed is the session's typed prompt.
    // An idle background session is stopped and resumed with the comment and nothing else (a line of Deskbar's would stop
    // it being a command, or land in the skill's arguments), and nothing goes into its inbox.
    [Fact]
    public void A_user_only_skill_restarts_an_idle_session_with_the_comment_as_its_prompt()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        knownSkills.Add((@"E:\repos\Work", "create-pr"));
        userOnlySkills.Add("create-pr");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "/create-pr 1234 ");

        Assert.Equal(["aaaaaaaa"], stopped);
        Assert.Equal("/create-pr 1234", Assert.Single(resumed).Message);
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")) && InboxText("aaaaaaaa-1").Trim().Length > 0);
    }

    // A session that does not run is resumed with it, as with any comment, and nothing needs stopping.
    [Fact]
    public void A_user_only_skill_resumes_a_session_that_does_not_run_with_the_comment()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        knownSkills.Add((@"E:\repos\Work", "create-pr"));
        userOnlySkills.Add("create-pr");
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "/create-pr");

        Assert.Empty(stopped);
        Assert.Equal("/create-pr", Assert.Single(resumed).Message);
    }

    // A busy background session is never stopped mid-turn: the comment waits, out of its inbox, and goes by a stop and a
    // resume on the first list that shows the session idle.
    [Fact]
    public void A_user_only_skill_waits_for_a_busy_session_to_be_idle()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        knownSkills.Add((@"E:\repos\Work", "create-pr"));
        userOnlySkills.Add("create-pr");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1") with { Busy = true }]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "/create-pr 1234");

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.False(File.Exists(NowPath("aaaaaaaa-1")));
        // Said once in the thread, so the comment does not look delivered while it waits.
        Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown == CommentWaker.TypedWaitsLine);

        live.OnNext([Running("aaaaaaaa-1") with { Busy = true }]);
        Assert.Empty(resumed);

        live.OnNext([Running("aaaaaaaa-1")]);
        Assert.Equal(["aaaaaaaa"], stopped);
        Assert.Equal("/create-pr 1234", Assert.Single(resumed).Message);
        Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown == CommentWaker.TypedWaitsLine);
    }

    // A refused resume keeps the comment waiting rather than putting it in the inbox, where a waiter would hand it over
    // as a hook's words and no slash command runs; the next list tries again.
    [Fact]
    public void A_user_only_skill_whose_resume_is_refused_tries_again_on_the_next_list()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        knownSkills.Add((@"E:\repos\Work", "create-pr"));
        userOnlySkills.Add("create-pr");
        resumeAnswer = _ => Result.Failure("The session is running or being resumed already.");
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "/create-pr");

        Assert.Single(resumed);
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));

        resumeAnswer = _ => Result.Success();
        live.OnNext([]);
        Assert.Equal(["/create-pr", "/create-pr"], resumed.Select(r => r.Message));
    }

    // A session in a terminal or VS Code window cannot be restarted from outside: it gets the comment as plain words, told
    // why the skill cannot run, and is not asked to call the Skill tool that would refuse it.
    [Fact]
    public void A_user_only_skill_reaches_a_terminal_session_as_words_with_the_reason()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        knownSkills.Add((@"E:\repos\Work", "create-pr"));
        userOnlySkills.Add("create-pr");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1", background: false)]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "/create-pr 1234");

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.Contains("/create-pr 1234", InboxText("aaaaaaaa-1"));
        Assert.Contains("runs only when it is typed", InboxText("aaaaaaaa-1"));
        Assert.DoesNotContain("run it now with your Skill tool", InboxText("aaaaaaaa-1"));
    }

    // Task 9884f7ec: an idle session in a terminal window with no waiter (resumed by a click with no message, before the
    // start waiter) cannot be woken from outside. The comment waits in its inbox, and the thread says to type in the window
    // once, not once per comment.
    [Fact]
    public void A_comment_to_a_window_with_no_waiter_says_to_type_there_once()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1", background: false)]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "check again");
        tasks.Comment(id, Maybe<string>.None, "and reevaluate");

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.Contains("check again", InboxText("aaaaaaaa-1"));
        Assert.Contains("and reevaluate", InboxText("aaaaaaaa-1"));
        Assert.Single(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown == CommentWaker.UnwakeableLine);
    }

    // The same window WITH a live waiter (the start waiter registered) is woken by it: nothing to say.
    [Fact]
    public void A_comment_to_a_window_with_a_waiter_says_nothing_more()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1", background: false)]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "check again");

        Assert.Contains("check again", InboxText("aaaaaaaa-1"));
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown == CommentWaker.UnwakeableLine);
    }

    // Task 29bdd158: a comment opening with a skill Claude Code lists in the session's folder asks the session to run it.
    [Fact]
    public void A_comment_opening_with_a_known_skill_asks_for_it()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        knownSkills.Add((@"E:\repos\Work", "refresh-pr"));
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "/refresh-pr 245");

        Assert.Contains("run it now with your Skill tool (skill \"refresh-pr\")", InboxText("aaaaaaaa-1"));
    }

    // A skill the session's folder does not have, or a path that only looks like one, goes as plain words.
    [Theory]
    [InlineData("/logout does nothing")]
    [InlineData("/etc/hosts is wrong")]
    public void A_comment_opening_with_an_unknown_skill_asks_for_none(string comment)
    {
        var id = ClaudeTask("aaaaaaaa-1");
        knownSkills.Add((@"E:\repos\Other", "logout"));
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, comment);

        Assert.Contains(comment, InboxText("aaaaaaaa-1"));
        Assert.DoesNotContain("Skill tool", InboxText("aaaaaaaa-1"));
    }

    // Two comments in a row to an idle session: the first goes to its live waiter, which takes it and ends, so the second
    // goes into the mid-turn file (task 7bd78518), which the turn the first one starts reads at its next tool call or its
    // end. Put in the inbox instead, it waited for that turn's end while a third, once the list showed the turn, went to
    // the mid-turn file and arrived ahead of it.
    [Fact]
    public void A_second_comment_right_after_one_its_waiter_took_goes_to_the_mid_turn_file()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "first");
        tasks.Comment(id, Maybe<string>.None, "second");

        Assert.Contains("first", InboxText("aaaaaaaa-1"));
        Assert.DoesNotContain("second", InboxText("aaaaaaaa-1"));
        Assert.Contains("second", File.ReadAllText(NowPath("aaaaaaaa-1")));
    }

    [Fact]
    public void A_session_that_does_not_run_is_resumed_with_the_comment()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "wake up");

        var (task, session, message) = Assert.Single(resumed);
        Assert.Equal((id, "aaaaaaaa-1"), (task, session));
        Assert.Contains("wake up", message);
    }

    // Task 3c321bab: @browser needs --chrome, so an idle background session is restarted for it even with a live waiter,
    // and told what the mention asks for.
    [Fact]
    public void A_browser_comment_restarts_its_session_with_chrome()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "@browser check the login page");

        Assert.Equal(["aaaaaaaa"], stopped);
        Assert.Equal([true], chromes);
        Assert.Contains("mcp__claude-in-chrome__", resumed.Single().Message);
    }

    // Review item 1: a comment handed to the live waiter a moment ago may be starting a turn the list does not show yet,
    // so an @browser comment right after it is not allowed to stop the session.
    [Fact]
    public void A_browser_comment_right_after_another_does_not_stop_the_session()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "first this");
        inbox.Take("aaaaaaaa-1");
        tasks.Comment(id, Maybe<string>.None, "@browser then this");

        Assert.Empty(stopped);
        // The turn the waiter just started reads it (task 7bd78518: the mid-turn file).
        Assert.Contains("@browser then this", File.ReadAllText(NowPath("aaaaaaaa-1")));
    }

    // Task 9368d342 under the same guard: a session that a message would compact first is not stopped while the turn its
    // waiter was just handed may be starting. Saving tokens never kills a turn; the comment waits for that turn instead
    // (its mid-turn file, task 7bd78518).
    [Fact]
    public void A_comment_that_would_compact_right_after_another_does_not_stop_the_session()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "first this");
        inbox.Take("aaaaaaaa-1");
        compactFirst.Add("aaaaaaaa-1");
        tasks.Comment(id, Maybe<string>.None, "then this");

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.Contains("then this", File.ReadAllText(NowPath("aaaaaaaa-1")));
    }

    // Review item 4: a session Deskbar last resumed with --chrome has the tools; it is not restarted again.
    [Fact]
    public void A_browser_comment_leaves_a_session_with_chrome_running()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        withChrome.Add("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "@browser look again");

        Assert.Empty(stopped);
        Assert.Contains("@browser look again", InboxText("aaaaaaaa-1"));
    }

    // Idle past its waiter's month: a background session is stopped, then resumed with the comment.
    [Fact]
    public void A_lapsed_background_session_is_stopped_then_resumed()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "still there?");

        Assert.Equal(["aaaaaaaa"], stopped);
        Assert.Single(resumed);
    }

    // Deskbar task 7137cf83: its turn is over but a background `sleep 540` of its own runs on, so the list calls it busy
    // with state "done", and no waiter listens. The comment used to wait in the inbox for the whole sleep; now the session is
    // stopped and resumed with it, told the background command ended.
    [Fact]
    public void A_lapsed_session_busy_only_on_its_own_job_is_restarted_over_the_job()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        tasks.TurnStarted("aaaaaaaa-1");
        clock = At + TimeSpan.FromSeconds(5);
        tasks.TurnEnded("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1") with { Busy = true, State = Maybe.From("done") }]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "so");

        Assert.Equal(["aaaaaaaa"], stopped);
        var message = Assert.Single(resumed).Message;
        Assert.Contains("so", message);
        Assert.EndsWith(SessionBriefing.RestartedOverJob, message);
    }

    // Review of the branch: the list still says busy/done, but the job has ended and its notification started a turn the
    // hooks heard (no Stop since). That turn must not be stopped: the comment goes to the inbox, read at its Stop.
    [Fact]
    public void A_job_only_row_whose_hooks_show_a_new_turn_is_not_stopped()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        tasks.TurnStarted("aaaaaaaa-1");
        clock = At + TimeSpan.FromSeconds(5);
        tasks.TurnEnded("aaaaaaaa-1");
        clock = At + TimeSpan.FromSeconds(10);
        tasks.TurnStarted("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1") with { Busy = true, State = Maybe.From("done") }]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "so");

        Assert.Empty(stopped);
        Assert.Empty(resumed);
    }

    // Deskbar task 7137cf83: the same session with a waiter that looks alive (its gen file stands) but never takes the
    // comment. The pickup watch now covers a session busy only on its own job, so the minute's restart comes, rather than
    // the comment waiting for the job's end; the restart goes over the job, its waiter retired first.
    [Fact]
    public void A_comment_not_picked_up_by_a_session_busy_on_its_own_job_restarts_it()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        // Its last turn, heard by the hooks before the comment (a turn at or after the hand-over would count as its pickup).
        clock = At - TimeSpan.FromSeconds(10);
        tasks.TurnStarted("aaaaaaaa-1");
        clock = At - TimeSpan.FromSeconds(5);
        tasks.TurnEnded("aaaaaaaa-1");
        clock = At;
        inbox.Register("aaaaaaaa-1");
        var jobOnly = Running("aaaaaaaa-1") with { Busy = true, State = Maybe.From("done") };
        live.OnNext([jobOnly]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "so");
        Assert.Empty(stopped);

        clock = At + TimeSpan.FromSeconds(30);
        live.OnNext([jobOnly]);
        Assert.Empty(stopped);

        clock = At + CommentWaker.PickupWithin + TimeSpan.FromSeconds(1);
        live.OnNext([jobOnly]);

        Assert.Equal(["aaaaaaaa"], stopped);
        var message = Assert.Single(resumed).Message;
        Assert.Contains("so", message);
        Assert.EndsWith(SessionBriefing.RestartedOverJob, message);
    }

    // Task daeaa26c, session 152ba85d: its waiter fired, the turn it woke died on the usage limit, and a turn that ends on
    // an API error runs no Stop hook, so no waiter followed. The gen file still says one is alive; the comment must not
    // go into an inbox nobody reads.
    [Fact]
    public void A_background_session_whose_last_turn_died_on_an_api_error_is_stopped_then_resumed()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        endedOnApiError = true;
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "carry on");

        Assert.Equal(["aaaaaaaa"], stopped);
        Assert.Contains("carry on", Assert.Single(resumed).Message);
        Assert.False(File.Exists(Path.Combine(folder, "aaaaaaaa-1.md")));
    }

    // A resume refused because the list still shows the session (it came back meanwhile): the comment waits in its inbox.
    [Fact]
    public void A_refused_resume_falls_back_to_the_inbox()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        resumeAnswer = _ => Result.Failure("still running");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "keep this");

        Assert.Contains("keep this", InboxText("aaaaaaaa-1"));
    }

    // Task 777a8519 (measured 2026-11-29, 00:10 to 00:12): a click brought the session back with no message, the user's
    // comment a moment later was refused ("Deskbar is waking this session already") and went to the inbox, and the session
    // came up idle with no turn, so no waiter ever read it. Once a list shows that session idle with no live waiter, the
    // inbox is taken out and the session is stopped and resumed with it.
    [Fact]
    public void A_comment_parked_while_its_session_was_being_woken_goes_once_the_session_is_idle()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        resumeAnswer = _ => Result.Failure("The session is running or being resumed already.");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "test");
        Assert.Contains("test", InboxText("aaaaaaaa-1"));
        Assert.True(inbox.Lapsed("aaaaaaaa-1"));

        // The click's resume brought it up idle: the next list shows it, nothing has read the inbox, so it goes now.
        resumeAnswer = _ => Result.Success();
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Equal(["aaaaaaaa"], stopped);
        Assert.Equal(2, resumed.Count);
        Assert.Contains("test", resumed.Last().Message);
        Assert.False(inbox.Waiting("aaaaaaaa-1"));

        // Delivered once: the next list sends nothing more.
        live.OnNext([Running("aaaaaaaa-1")]);
        Assert.Single(stopped);
    }

    // A retry refused again (still inside the wake's grace) puts the words back and is tried on the next list; after
    // twenty refusals it stops trying and leaves them to the session's next waiter.
    [Fact]
    public void A_refused_retry_keeps_the_words_and_gives_up_after_twenty_tries()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        resumeAnswer = _ => Result.Failure("The session is running or being resumed already.");
        using var waker = Waker();
        tasks.Comment(id, Maybe<string>.None, "test");

        Enumerable.Range(0, 25).ToList().ForEach(_ => live.OnNext([Running("aaaaaaaa-1")]));

        Assert.Equal(20, stopped.Count);
        Assert.Contains("test", InboxText("aaaaaaaa-1"));
    }

    // Deskbar's own message refused the same way is not retried: it carries no StillDue a retry could keep.
    [Fact]
    public void Deskbars_own_refused_message_is_not_retried()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        resumeAnswer = _ => Result.Failure("The session is running or being resumed already.");
        using var waker = Waker();
        tasks.SendWatchNudge(new WatchNudge(id, "the base moved"));

        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Empty(stopped);
        Assert.Contains("the base moved", InboxText("aaaaaaaa-1"));
    }

    // Task 9174d637: his comment handed to an idle background session's live waiter, which took it, and no turn came
    // within a minute (measured on task eb28fb28: Claude Code queued it and never ran it). The next list stops the session
    // and resumes it with his words, the thread and the header say so, and the header clears once the resumed session
    // takes a turn.
    [Fact]
    public void A_comment_taken_but_not_picked_up_restarts_the_session_with_it()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "a");
        // The waiter hands it over and ends.
        var handed = inbox.Take("aaaaaaaa-1").Value;
        Assert.Empty(resumed);

        clock = At + TimeSpan.FromSeconds(30);
        live.OnNext([Running("aaaaaaaa-1")]);
        Assert.Empty(stopped);

        clock = At + CommentWaker.PickupWithin + TimeSpan.FromSeconds(1);
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Equal(["aaaaaaaa"], stopped);
        Assert.Contains(handed.Trim(), Assert.Single(resumed).Message);
        Assert.Contains(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown.Contains("restarted the session with your comment"));
        Assert.Contains("was not picked up", tasks.NotPickedUpWords(id).Value);

        clock += TimeSpan.FromSeconds(5);
        tasks.TurnStarted("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.True(tasks.NotPickedUpWords(id).HasNoValue);
        Assert.Single(resumed);
    }

    // Review of the branch: when nothing answers he writes again, and that second comment can land in the inbox or the
    // mid-turn file before the minute is up. The restart carries both: the first, which the waiter took into Claude Code's
    // queue (the stop ends that copy), and the second, which still waits, each once.
    [Fact]
    public void A_restart_carries_the_taken_comment_and_the_one_written_after_it()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "first words");
        inbox.Take("aaaaaaaa-1");
        clock = At + TimeSpan.FromSeconds(20);
        tasks.Comment(id, Maybe<string>.None, "second words");
        clock = At + CommentWaker.PickupWithin + TimeSpan.FromSeconds(1);
        live.OnNext([Running("aaaaaaaa-1")]);

        var message = Assert.Single(resumed).Message;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(message, "first words"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(message, "second words"));
    }

    // The header's line does not outlive its purpose: a restart whose session never reports a turn (it came back under a
    // new id, or every resume was refused) clears it after UnpickedFor.
    [Fact]
    public void The_not_picked_up_line_clears_after_a_while()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "a");
        inbox.Take("aaaaaaaa-1");
        clock = At + CommentWaker.PickupWithin + TimeSpan.FromSeconds(1);
        live.OnNext([Running("aaaaaaaa-1")]);
        Assert.True(tasks.NotPickedUpWords(id).HasValue);

        clock += CommentWaker.UnpickedFor;
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.True(tasks.NotPickedUpWords(id).HasNoValue);
    }

    // A comment whose turn began (its prompt hook came) was picked up: nothing is stopped and the header stays as it was.
    [Fact]
    public void A_comment_that_started_a_turn_is_left_alone()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "go on");
        inbox.Take("aaaaaaaa-1");
        clock = At + TimeSpan.FromSeconds(2);
        tasks.TurnStarted("aaaaaaaa-1");
        clock = At + CommentWaker.PickupWithin + TimeSpan.FromMinutes(1);
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.True(tasks.NotPickedUpWords(id).HasNoValue);
    }

    // A session in a terminal or VS Code window cannot be restarted from outside: the thread and the header tell him to
    // type into it, nothing is stopped, and the header clears at the session's next turn.
    [Fact]
    public void A_comment_not_picked_up_in_a_window_says_to_type_there()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1", background: false)]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "a");
        inbox.Take("aaaaaaaa-1");
        clock = At + CommentWaker.PickupWithin + TimeSpan.FromSeconds(1);
        live.OnNext([Running("aaaaaaaa-1", background: false)]);

        Assert.Empty(stopped);
        Assert.Empty(resumed);
        Assert.Contains(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown.Contains("type anything there"));
        Assert.Contains("type anything in its terminal", tasks.NotPickedUpWords(id).Value);

        clock += TimeSpan.FromMinutes(3);
        tasks.TurnStarted("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1", background: false)]);

        Assert.True(tasks.NotPickedUpWords(id).HasNoValue);
    }

    // A stranded comment whose session took a turn after all (its Stop started a waiter, so it is not lapsed) is left to
    // that waiter: nothing is stopped.
    [Fact]
    public void A_parked_comment_is_left_to_a_waiter_that_came_back()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        resumeAnswer = _ => Result.Failure("The session is running or being resumed already.");
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "test");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Empty(stopped);
        Assert.Contains("test", InboxText("aaaaaaaa-1"));
    }

    // Final review, I5: one delivery that throws (a resume whose call faulted) does not stop the waker; the next comment
    // still goes, and the one that faulted waits in the inbox.
    [Fact]
    public void A_fault_in_one_delivery_does_not_stop_the_next()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        live.OnNext([]);
        var calls = 0;
        resumeAnswer = _ => ++calls == 1 ? throw new InvalidOperationException("the call faulted") : Result.Success();
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "first");
        tasks.Comment(id, Maybe<string>.None, "second");

        Assert.Equal(2, resumed.Count);
        Assert.Contains("first", InboxText("aaaaaaaa-1"));
    }

    // Deskbar task b3da6664 ("commenting should wake it up"): the user's comment on a task none of whose sessions can be
    // resumed starts a new session, which reads the thread, and the thread says so.
    [Fact]
    public void The_users_comment_on_a_task_with_nothing_to_resume_starts_a_new_session()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        transcripts = false;
        clock = At.AddMinutes(30);
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "close this task if it is irrelevant");

        Assert.Equal([id], startedNew);
        // His comment is his act: the start goes uncapped.
        Assert.Equal([true], startedNewByUser);
        Assert.Empty(resumed);
        Assert.Contains(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown == CommentWaker.StartedNewLine);
    }

    // PR comment watch (spec docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "The flow" step 7 and 11): the
    // reply on a thread the session asked on, picked up or filed (WatchNudge.StartsNew) starts a new session when none is
    // left to resume, as the user's comment does, through the same start; the thread says so in the watch's words.
    [Fact]
    public void Watch_nudge_that_may_start_new_starts_one_when_none_resumes()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        transcripts = false;
        clock = At.AddMinutes(30);
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "New on the pull request [r#7], from the other side: because of the cache.") { StartsNew = true });

        Assert.Equal([id], startedNew);
        // A colleague's reply is no act of the user's (whole-branch review, Important 2): the start is capped, so the
        // held-start and running-holder guards apply and the wake ledger does not call it his click (user-start).
        Assert.Equal([false], startedNewByUser);
        Assert.Empty(resumed);
        Assert.Contains(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown == CommentWaker.StartedNewForWatchLine);
    }

    // Deskbar task 1a2af3a6 (Deskbar #1381's review finding 4): the other side finished a filed issue, the nudge started a
    // new session, and the start, accepted at first, failed later (the folder gone, say). Before, only the thread said so
    // and the task sat "in progress" with nobody on it; now it goes to its user, waiting, with the outcome as its question.
    [Fact]
    public void Finished_issue_whose_start_fails_later_goes_to_the_user()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        transcripts = false;
        clock = At.AddMinutes(30);
        live.OnNext([]);
        using var waker = Waker();
        const string outcome = "[i#3] was closed as completed by lika";

        tasks.SendWatchNudge(new WatchNudge(id, "The other side finished [i#3].") { StartsNew = true, Outcome = outcome });
        Assert.Equal([id], startedNew);
        Assert.NotEqual(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou, tasks.Board.Tasks.Single().Status);

        Assert.Single(startFailedLater)("The folder E:\\repos\\Work is gone.");

        var task = tasks.Board.Tasks.Single();
        Assert.Equal(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal(outcome, task.StatusLine);
        Assert.Contains(task.Comments, c => c.Markdown == TaskService.FinishedQuestion(outcome));
    }

    // Its pair: a plain reply's start that fails later leaves the task as it is. Only a nudge saying the other side
    // finished (WatchNudge.Outcome) hands a task over; a reply still needs a session, which the next comment can start.
    [Fact]
    public void Reply_whose_start_fails_later_leaves_the_task_alone()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        transcripts = false;
        clock = At.AddMinutes(30);
        live.OnNext([]);
        using var waker = Waker();
        var before = tasks.Board.Tasks.Single();

        tasks.SendWatchNudge(new WatchNudge(id, "New on the pull request [r#7], from the other side: because of the cache.") { StartsNew = true });
        Assert.Single(startFailedLater)("The folder E:\\repos\\Work is gone.");

        var after = tasks.Board.Tasks.Single();
        Assert.Equal(before.Status, after.Status);
        Assert.Equal(before.StatusLine, after.StatusLine);
    }

    // Its pair: a watch nudge that may not start one (a task's own pull request, or RepoWatch's news) starts nothing on a
    // task with nothing to resume. It waits for the next session instead (CommentWaker.WaitForSession, Deskbar task
    // 5f6b6e46), and the thread's only line says so.
    [Fact]
    public void Watch_nudge_that_may_not_start_new_starts_nothing_when_none_resumes()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        transcripts = false;
        clock = At.AddMinutes(30);
        live.OnNext([]);
        using var waker = Waker();

        tasks.SendWatchNudge(new WatchNudge(id, "your merge's runs finished"));

        Assert.Empty(startedNew);
        Assert.Empty(resumed);
        Assert.Equal([CommentWaker.NoSessionForNudgeLine], tasks.Board.Tasks.Single().Comments.Where(c => c.ByDeskbar).Select(c => c.Markdown));
    }

    // Deskbar task 3dba7cb0: a task whose only session moved on to another task. The user's comment no longer reaches that
    // session; it starts a new one here, and the thread names and links the task the old session went to.
    [Fact]
    public void A_comment_on_a_task_whose_session_moved_on_starts_a_new_one_and_names_where_it_went()
    {
        var plan = ClaudeTask("aaaaaaaa-1");
        clock = At.AddMinutes(5);
        var other = tasks.Create("Claude sessions on the server", Maybe<Guid>.None, tasks.NewSession("bbbbbbbb-2", @"E:\repos\Work")).Value.Id;
        Assert.True(tasks.Join(other, tasks.NewSession("aaaaaaaa-1", @"E:\repos\Work")).IsSuccess);
        clock = At.AddMinutes(30);
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(plan, Maybe<string>.None, "how shall deskbar talk to the server sessions?");

        Assert.Equal([plan], startedNew);
        Assert.Empty(resumed);
        var line = Assert.Single(tasks.Board.Tasks.Single(t => t.Id == plan).Comments, c => c.ByDeskbar && c.Markdown.Contains("moved on to")).Markdown;
        Assert.Contains($"[Claude sessions on the server]({TaskLink.Web(other)})", line);
        Assert.Contains("new session is starting here", line);
    }

    // The same task's Reevaluate press starts nothing (only the user's comment does, task b3da6664), and the line says
    // where the session went and to Start Claude here.
    [Fact]
    public void Reevaluate_on_a_task_whose_session_moved_on_says_where_it_went()
    {
        var plan = ClaudeTask("aaaaaaaa-1");
        clock = At.AddMinutes(5);
        var other = tasks.Create("Claude sessions on the server", Maybe<Guid>.None, tasks.NewSession("bbbbbbbb-2", @"E:\repos\Work")).Value.Id;
        Assert.True(tasks.Join(other, tasks.NewSession("aaaaaaaa-1", @"E:\repos\Work")).IsSuccess);
        clock = At.AddMinutes(30);
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        Assert.True(tasks.Reevaluate(plan).IsSuccess);

        Assert.Empty(startedNew);
        Assert.Empty(resumed);
        var line = Assert.Single(tasks.Board.Tasks.Single(t => t.Id == plan).Comments, c => c.ByDeskbar && c.Markdown.Contains("moved on to")).Markdown;
        Assert.Contains("not asked to reevaluate", line);
        Assert.Contains($"[Claude sessions on the server]({TaskLink.Web(other)})", line);
    }

    // A start refused at once says why in the thread, in place of the line that a new session is on its way.
    [Fact]
    public void A_new_session_that_cannot_start_says_why_in_the_thread()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        transcripts = false;
        startNewAnswer = Result.Failure("No folder is known");
        clock = At.AddMinutes(30);
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "anyone?");

        var lines = tasks.Board.Tasks.Single().Comments.Where(c => c.ByDeskbar).Select(c => c.Markdown).ToList();
        Assert.Contains(lines, line => line.Contains("no new one could be started") && line.Contains("No folder is known"));
        Assert.DoesNotContain(CommentWaker.StartedNewLine, lines);
    }

    // Review: a session that joined moments ago may have no transcript yet and not be on the list, so a comment then must
    // not start a second session beside it.
    [Fact]
    public void A_comment_right_after_a_session_joined_starts_no_second_one()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        transcripts = false;
        clock = At.AddMinutes(1);
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "and the other one");

        Assert.Empty(startedNew);
    }

    // Deskbar-reports #168: the manager's comment on such a task (the timed sweep's, an inspector finding's) starts a new
    // session too, the user's choice, so the finding is acted on instead of coming back every 24 hours to "was not sent".
    // It is no act of the user's, so the start is capped, and the thread says whose comment it is for.
    [Fact]
    public void A_managers_comment_with_nothing_to_resume_starts_a_capped_new_session()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        transcripts = false;
        live.OnNext([]);
        using var waker = Waker();

        clock = At.AddMinutes(30);
        tasks.Comment(id, Maybe<string>.From(TaskComment.ManagerAuthor), "anyone?");

        Assert.Equal([id], startedNew);
        Assert.Equal([false], startedNewByUser);
        Assert.Empty(resumed);
        Assert.Contains(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar && c.Markdown == CommentWaker.StartedNewForManagerLine);
    }

    // Only Petre's own comments wake: a session's comment does nothing, and neither does a note with no session (a plain
    // note of his has no session to wake either, and says nothing about it).
    [Fact]
    public void A_sessions_comment_and_a_plain_note_wake_nothing()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        var note = tasks.AddNote("Dishwasher tablets", Maybe<Guid>.None).Value.Id;
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, "aaaaaaaa-1", "a session's own");
        tasks.Comment(note, Maybe<string>.None, "his note's comment");

        Assert.Empty(resumed);
        Assert.DoesNotContain(tasks.Board.Tasks.Single(t => t.Id == note).Comments, c => c.ByDeskbar);
    }

    // --- recurring tasks between runs (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md) ---

    static TaskRepeat Hourly => new(TaskRepeats.Parse("every 1h").Value, TaskRepeat.DefaultModel, @"E:\repos\Work");

    // "A run ends": a comment on a recurring task between runs starts a run (a fresh session that reads the thread, the
    // comment included), as Wake now does. The last run's session, stopped and not listed, is not resumed with it.
    [Fact]
    public void A_comment_between_runs_starts_a_run_and_resumes_nothing()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        Assert.True(tasks.SetRepeat(id, Hourly).IsSuccess);
        Assert.True(tasks.SetStatus(id, Deskbar.Core.Tasks.TaskStatus.Backlog).IsSuccess);
        Assert.True(tasks.Board.Tasks.Single().IsBetweenRuns);
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "check the staging one too");

        Assert.Equal([id], runs);
        Assert.Empty(resumed);
        Assert.Empty(stopped);
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar);
    }

    // A recurring task that has never run has no session at all, and a comment on it still starts its first run: the
    // "no session, nothing to wake" shortcut is for plain notes only.
    [Fact]
    public void A_comment_on_a_recurring_task_that_never_ran_starts_a_run()
    {
        var id = tasks.AddNote("check the deploy", Maybe<Guid>.None).Value.Id;
        Assert.True(tasks.SetRepeat(id, Hourly).IsSuccess);
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "start with the logs");

        Assert.Equal([id], runs);
        Assert.DoesNotContain(tasks.Board.Tasks.Single().Comments, c => c.ByDeskbar);
    }
}
