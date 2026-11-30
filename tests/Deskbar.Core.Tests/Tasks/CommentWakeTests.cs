using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// How a comment Petre posts reaches the task's Claude session (CommentWake; docs/superpowers/specs/2026-11-24-task-images-design.md,
// PR 2, and the plan docs/superpowers/plans/2026-11-24-comment-wakes-session.md): to which session, by which road, and
// with what words.
public sealed class CommentWakeTests
{
    static readonly DateTimeOffset At = new(2026, 11, 24, 12, 0, 0, TimeSpan.Zero);
    static readonly Guid Id = Guid.Parse("d4ea6cbe-12ef-420c-8847-fa40c302ac48");

    static TaskSession Session(string id, int joinedMinutes, bool live = true) =>
        new(id, @"E:\repos\TaskSpaces", At.AddMinutes(joinedMinutes), live ? Maybe<DateTimeOffset>.None : At.AddMinutes(joinedMinutes + 30));

    static TaskItem Task(TaskStatus status, params TaskSession[] sessions) =>
        new(Id, "paste images", Guid.NewGuid(), status, "", Maybe<string>.None, At, At, At, sessions, []);

    static ClaudeAgent Listed(string sessionId, bool background = true) =>
        new(sessionId, background ? sessionId[..8] : Maybe<string>.None, @"E:\repos\TaskSpaces", background, false, "");

    static bool Everyone(TaskSession _) => true;

    static bool NeverLapsed(string _) => false;

    [Fact]
    public void A_listed_session_with_a_waiter_gets_the_comment_in_its_inbox()
    {
        var plan = CommentWake.Plan(Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0)), [Listed("aaaaaaaa-1")], Everyone, NeverLapsed);

        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), plan);
    }

    // Its waiter has lapsed (idle past the hook's timeout) and it runs in the background: stopped, then resumed with the
    // comment, because resuming a running session starts a copy (measured 2026-11-23).
    [Fact]
    public void A_lapsed_background_session_is_stopped_then_resumed()
    {
        var session = Session("aaaaaaaa-1", 0);

        var plan = CommentWake.Plan(Task(TaskStatus.InProgress, session), [Listed("aaaaaaaa-1")], Everyone, _ => true);

        Assert.Equal(new WakePlan.StopThenResume(session, "aaaaaaaa"), plan);
    }

    // Final review, I3: a lapsed background session that is busy is never stopped (that would kill the turn it is in);
    // its comment waits in the inbox, where the waiter its turn's Stop starts finds it at once.
    [Fact]
    public void A_busy_lapsed_background_session_gets_the_comment_in_its_inbox()
    {
        var busy = Listed("aaaaaaaa-1") with { Busy = true };

        var plan = CommentWake.Plan(Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0)), [busy], Everyone, _ => true);

        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), plan);
    }

    // A5 of the limit-resume fix: a message Deskbar wrote for a session held by the usage limit (the caller's toInbox) goes
    // to its inbox on every road, a stop and resume included, since a resume only hits the limit again.
    [Fact]
    public void A_wake_kept_to_the_inbox_never_resumes_or_stops()
    {
        var session = Session("aaaaaaaa-1", 0);
        var task = Task(TaskStatus.InProgress, session);

        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(task, [], Everyone, NeverLapsed, _ => true));
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(task, [Listed("aaaaaaaa-1")], Everyone, _ => true, _ => true));
        Assert.Equal(new WakePlan.Resume(session), CommentWake.Plan(task, [], Everyone, NeverLapsed, _ => false));
    }

    // A terminal or VS Code session cannot be restarted from outside, so the comment waits in its inbox for its next turn.
    [Fact]
    public void A_lapsed_interactive_session_gets_the_comment_in_its_inbox()
    {
        var plan = CommentWake.Plan(Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0)), [Listed("aaaaaaaa-1", background: false)], Everyone, _ => true);

        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), plan);
    }

    // Task 9368d342: a big background session gone cold (the caller's compactFirst) is stopped and resumed with the comment
    // even though its waiter is alive, because only a resume can compact it first. A busy one is never stopped, a terminal
    // or VS Code one cannot be restarted from outside, and a wake kept to the inbox (toInbox: the cap, a usage limit) stays
    // there: compactFirst is asked last and overrides none of them.
    [Fact]
    public void A_big_cold_background_session_is_stopped_and_resumed_to_compact_it_first()
    {
        var session = Session("aaaaaaaa-1", 0);
        var task = Task(TaskStatus.InProgress, session);
        bool Big(TaskSession _) => true;

        Assert.Equal(new WakePlan.StopThenResume(session, "aaaaaaaa"),
            CommentWake.Plan(task, [Listed("aaaaaaaa-1")], Everyone, NeverLapsed, compactFirst: Big));
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"),
            CommentWake.Plan(task, [Listed("aaaaaaaa-1") with { Busy = true }], Everyone, NeverLapsed, compactFirst: Big));
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"),
            CommentWake.Plan(task, [Listed("aaaaaaaa-1", background: false)], Everyone, NeverLapsed, compactFirst: Big));
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"),
            CommentWake.Plan(task, [Listed("aaaaaaaa-1")], Everyone, NeverLapsed, toInbox: _ => true, compactFirst: Big));
        // Small or still warm: its waiter hands it the comment, as before.
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"),
            CommentWake.Plan(task, [Listed("aaaaaaaa-1")], Everyone, NeverLapsed, compactFirst: _ => false));
    }

    [Fact]
    public void A_session_that_is_not_running_is_resumed_with_the_comment()
    {
        var session = Session("aaaaaaaa-1", 0, live: false);

        var plan = CommentWake.Plan(Task(TaskStatus.Done, session), [], Everyone, NeverLapsed);

        Assert.Equal(new WakePlan.Resume(session), plan);
    }

    [Fact]
    public void A_task_with_no_session_that_can_be_resumed_wakes_nothing()
    {
        Assert.IsType<WakePlan.Nothing>(CommentWake.Plan(Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0, live: false)), [], _ => false, NeverLapsed));
        Assert.IsType<WakePlan.Nothing>(CommentWake.Plan(Task(TaskStatus.Backlog), [], Everyone, NeverLapsed));
    }

    // One comment, one session: the live one first, then the newest, as a double-click goes to (TaskViews.SessionToGoTo),
    // among those with a transcript.
    [Fact]
    public void The_live_newest_session_with_a_transcript_is_the_one()
    {
        var old = Session("aaaaaaaa-1", 0, live: false);
        var live = Session("bbbbbbbb-2", 5);
        var newestEnded = Session("cccccccc-3", 10, live: false);

        Assert.Equal(new WakePlan.Inbox("bbbbbbbb-2"), CommentWake.Plan(Task(TaskStatus.InProgress, old, live, newestEnded), [Listed("bbbbbbbb-2")], Everyone, NeverLapsed));
        Assert.Equal(new WakePlan.Resume(old), CommentWake.Plan(Task(TaskStatus.InProgress, old, newestEnded), [], s => s.Id != "cccccccc-3", NeverLapsed));
    }

    // --- the words ----------------------------------------------------------------------------------------------------

    [Fact]
    public void The_message_names_the_task_and_carries_the_comment_whole()
    {
        var text = SessionBriefing.Commented(Task(TaskStatus.InProgress), "Look at **this**\nsecond line");

        Assert.StartsWith("Deskbar: the user commented on your task d4ea6cbe \"paste images\":\n\nLook at **this**\nsecond line", text);
        Assert.DoesNotContain("Read tool", text);
        Assert.DoesNotContain("\u2014", text);
    }

    // Task 31b3446f: a woken session posted its answer with `task comment` and then wrote it again as its reply, and the
    // page drew both. The message, the user's and the manager's alike, says the reply is where the answer goes.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_message_says_to_answer_in_the_reply_not_a_comment_too(bool byManager)
    {
        var text = SessionBriefing.Commented(Task(TaskStatus.InProgress), "is this a warm session?", byManager);

        Assert.Contains("Answer in your reply", text);
        Assert.Contains("do not also post the answer with task comment", text);
        Assert.DoesNotContain("—", text);
    }

    [Fact]
    public void A_comment_with_a_picture_says_to_read_it()
    {
        var text = SessionBriefing.Commented(Task(TaskStatus.InProgress), "See\n\n![image](<C:\\S\\task-images\\t\\1.png>)");

        Assert.Contains("![image](<C:\\S\\task-images\\t\\1.png>)", text);
        Assert.Contains("Read each image path above with your Read tool.", text);
    }

    // Task 29bdd158: a comment that opens with a skill Claude Code lists where the session runs asks the session to run it
    // with its Skill tool, the rest of the comment being the arguments. The opening stays Deskbar's (DeliveredByDeskbar).
    [Fact]
    public void A_comment_opening_with_a_known_skill_asks_the_session_to_run_it()
    {
        var text = SessionBriefing.Commented(Task(TaskStatus.InProgress), "/iam-logs mails 14 and 15", skill: Maybe.From("iam-logs"));

        Assert.StartsWith("Deskbar: the user commented on your task d4ea6cbe", text);
        Assert.Contains("/iam-logs mails 14 and 15", text);
        Assert.Contains("run it now with your Skill tool (skill \"iam-logs\")", text);
        Assert.True(SessionBriefing.DeliveredByDeskbar(text));
        Assert.DoesNotContain("—", text);
    }

    // Deskbar-reports #13: the typed prompt for a skill that runs only when typed is the comment and nothing else, so it
    // stays a command and the skill's arguments are only what the user wrote.
    [Fact]
    public void A_typed_comment_is_the_comment_alone() =>
        Assert.Equal("/create-pr 1234\nsecond line", SessionBriefing.Typed("  /create-pr 1234\nsecond line \n"));

    // ...and a session Deskbar cannot restart (a terminal window) gets it as words, told why the Skill tool will refuse
    // it, and is not asked to call it.
    [Fact]
    public void A_user_only_skill_for_a_terminal_session_says_why_it_cannot_run()
    {
        var text = SessionBriefing.Commented(Task(TaskStatus.InProgress), "/create-pr 1234", skill: Maybe.From("create-pr"), userOnly: true);

        Assert.Contains("/create-pr 1234", text);
        Assert.Contains("runs only when it is typed as a prompt", text);
        Assert.DoesNotContain("run it now with your Skill tool", text);
        Assert.True(SessionBriefing.DeliveredByDeskbar(text));
        Assert.DoesNotContain("—", text);
    }

    // No skill named (CommentWaker found none it knows), no request: the comment goes as plain words.
    [Fact]
    public void A_comment_without_a_known_skill_asks_for_none()
    {
        var text = SessionBriefing.Commented(Task(TaskStatus.InProgress), "/etc/hosts is wrong");

        Assert.DoesNotContain("Skill tool", text);
    }

    // A comment on a finished task may be a question about it or more work; the session decides, as for a prompt.
    [Fact]
    public void A_done_task_carries_the_done_rule()
    {
        var text = SessionBriefing.Commented(Task(TaskStatus.Done), "is it shipped?");

        Assert.Contains("task join d4ea6cbe --session", text);
        Assert.Contains("leave it done", text);
    }

    // Task daeaa26c, measured 2026-11-26: Claude Code lists a session whose process has ended, without a pid, and its
    // orphaned waiter empties the inbox to nobody. Such a session is never handed the inbox, whatever its waiter says.
    [Fact]
    public void A_listed_session_without_a_process_is_stopped_and_resumed_never_given_the_inbox()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0));

        var background = CommentWake.Plan(task, [Listed("aaaaaaaa-1") with { HasProcess = false }], Everyone, NeverLapsed);
        var interactive = CommentWake.Plan(task, [Listed("aaaaaaaa-1", background: false) with { HasProcess = false }], Everyone, NeverLapsed);

        Assert.Equal("aaaaaaaa", Assert.IsType<WakePlan.StopThenResume>(background).ShortId);
        Assert.IsType<WakePlan.Resume>(interactive);
    }

    // --- task 0b78269e: recurring tasks (spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run ends") --

    static readonly TaskRepeat Hourly = new(TaskRepeats.Parse("every 1h").Value, "sonnet", @"E:\repos\TaskSpaces");

    static TaskItem Recurring(TaskStatus status, params TaskSession[] sessions) => Task(status, sessions) with { Repeat = Hourly };

    // Between runs the old run's session is over; a comment starts a run straight away (a fresh session that reads the
    // thread), as "Wake now" does, rather than resuming the last run. A task with no sessions yet starts one too.
    [Theory]
    [InlineData(TaskStatus.Backlog)]
    [InlineData(TaskStatus.Done)]
    public void A_comment_between_runs_with_no_session_listed_starts_a_fresh_run(TaskStatus status)
    {
        Assert.IsType<WakePlan.FreshRun>(CommentWake.Plan(Recurring(status, Session("aaaaaaaa-1", 0, live: false)), [], Everyone, NeverLapsed));
        Assert.IsType<WakePlan.FreshRun>(CommentWake.Plan(Recurring(status), [], Everyone, NeverLapsed));
        // Not even a session whose transcript has gone is in the way: the fresh run needs none.
        Assert.IsType<WakePlan.FreshRun>(CommentWake.Plan(Recurring(status, Session("aaaaaaaa-1", 0, live: false)), [], _ => false, NeverLapsed));
    }

    // The last run's session has not been stopped yet (a minute idle, or a window attached): it is still there to read
    // the comment, and a fresh run beside it would put two sessions on one task.
    [Fact]
    public void A_comment_between_runs_while_the_last_run_is_still_listed_goes_to_its_inbox() =>
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"),
            CommentWake.Plan(Recurring(TaskStatus.Backlog, Session("aaaaaaaa-1", 0)), [Listed("aaaaaaaa-1")], Everyone, NeverLapsed));

    // A run in progress, or one waiting on Petre, is not between runs: its session is reached as any task's is.
    [Theory]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.WaitingOnYou)]
    public void A_comment_on_a_recurring_task_in_progress_takes_the_usual_road(TaskStatus status)
    {
        var ended = Session("aaaaaaaa-1", 0, live: false);

        Assert.Equal(new WakePlan.Resume(ended), CommentWake.Plan(Recurring(status, ended), [], Everyone, NeverLapsed));
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"),
            CommentWake.Plan(Recurring(status, Session("aaaaaaaa-1", 0)), [Listed("aaaaaaaa-1")], Everyone, NeverLapsed));
        Assert.IsType<WakePlan.Nothing>(CommentWake.Plan(Recurring(status), [], Everyone, NeverLapsed));
    }
}
