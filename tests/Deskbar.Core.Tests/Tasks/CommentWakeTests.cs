using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// How a comment Petre posts reaches the task's Claude session (CommentWake; docs/superpowers/specs/2026-11-24-task-images-design.md,
// PR 2, and the plan docs/superpowers/plans/2026-11-24-comment-wakes-session.md): to which session, by which road, and
// with what words.
[Trait("Category", "WindowsOnly")]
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

    // Task 1e8c8b98: a background session blocked on a permission question or a dialog lists as not busy ("waiting"), with
    // state "blocked". Stopping it would throw the user's question away, so even with its waiter lapsed the comment waits
    // in the inbox for the turn's end. The manager asks since that task; its event wakes plan through PlanFor the same way.
    [Fact]
    public void A_session_blocked_on_a_prompt_is_never_stopped()
    {
        var session = Session("aaaaaaaa-1", 0);
        var blocked = Listed("aaaaaaaa-1") with { State = Maybe.From(PermissionKeeper.Blocked), Waiting = true };

        var plan = CommentWake.Plan(Task(TaskStatus.InProgress, session), [blocked], Everyone, _ => true, compactFirst: _ => true);

        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), plan);
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.PlanFor([session], [blocked], Everyone, _ => true));
    }

    // Task 7bd78518, measured 2026-12-05: a session whose last turn ENDED with a question lists idle with state "blocked",
    // at a plain prompt. That is no prompt to protect, so with its waiter lapsed it is stopped and resumed with the comment
    // like any idle one; read as a prompt, its comments sat in an inbox nobody would read.
    [Fact]
    public void An_idle_session_whose_turn_ended_with_a_question_is_stopped_then_resumed()
    {
        var session = Session("aaaaaaaa-1", 0);
        var asked = Listed("aaaaaaaa-1") with { State = Maybe.From(PermissionKeeper.Blocked) };

        var plan = CommentWake.Plan(Task(TaskStatus.InProgress, session), [asked], Everyone, _ => true);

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

    // Deskbar task 7137cf83: busy only on a job of its own (a background `sleep 540`), its turn over (state "done"), and no
    // waiter listening. The inbox would wait for the job's end, so it is stopped and resumed, told the job ended.
    [Fact]
    public void A_lapsed_session_busy_only_on_its_own_job_is_stopped_then_resumed_over_the_job()
    {
        var session = Session("aaaaaaaa-1", 0);
        var jobOnly = Listed("aaaaaaaa-1") with { Busy = true, State = Maybe.From("done") };

        var plan = CommentWake.Plan(Task(TaskStatus.InProgress, session), [jobOnly], Everyone, _ => true, overJob: _ => true);

        Assert.Equal(new WakePlan.StopThenResume(session, "aaaaaaaa") { EndsJob = true }, plan);
        // Opt-in (review of the branch): a caller that does not ask (the manager), or whose hooks heard no Stop after the
        // last prompt, keeps the inbox, so a turn the job's end just started is never stopped.
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(Task(TaskStatus.InProgress, session), [jobOnly], Everyone, _ => true));
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(Task(TaskStatus.InProgress, session), [jobOnly], Everyone, _ => true, overJob: _ => false));
    }

    // The same row with a live waiter: the waiter takes the message at once (Claude Code starts a turn on its wake while the
    // job runs, measured 2026-12-18), so the job is spared. Nor do @browser or a cold compaction stop it.
    [Fact]
    public void A_session_busy_only_on_its_own_job_with_a_live_waiter_gets_the_inbox()
    {
        var session = Session("aaaaaaaa-1", 0);
        var jobOnly = Listed("aaaaaaaa-1") with { Busy = true, State = Maybe.From("done") };

        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(Task(TaskStatus.InProgress, session), [jobOnly], Everyone, NeverLapsed));
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"),
            CommentWake.PlanFor([session], [jobOnly], Everyone, NeverLapsed, chrome: true, compactFirst: _ => true, overJob: _ => true));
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

    // Deskbar task b3da6664 ("commenting should wake it up"): the user's own comment (startsNew) on an open task whose
    // sessions can none of them be resumed starts a new session, Done included, since a resumable one would be resumed.
    [Theory]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.WaitingOnYou)]
    [InlineData(TaskStatus.Done)]
    public void The_users_comment_on_a_task_with_no_session_left_to_resume_starts_a_new_one(TaskStatus status) =>
        Assert.IsType<WakePlan.StartNew>(CommentWake.Plan(Task(status, Session("aaaaaaaa-1", 0, live: false)), [], _ => false, NeverLapsed, startsNew: true));

    // Not without the caller's leave (Deskbar's messages and the manager's), not on a plain note that never had a
    // session, not on a closed task, and never in place of a session that can still be resumed.
    [Fact]
    public void A_new_session_is_started_only_for_an_open_task_whose_sessions_are_all_gone()
    {
        var gone = Session("aaaaaaaa-1", 0, live: false);

        Assert.IsType<WakePlan.Nothing>(CommentWake.Plan(Task(TaskStatus.InProgress, gone), [], _ => false, NeverLapsed));
        Assert.IsType<WakePlan.Nothing>(CommentWake.Plan(Task(TaskStatus.Backlog), [], Everyone, NeverLapsed, startsNew: true));
        Assert.IsType<WakePlan.Nothing>(CommentWake.Plan(Task(TaskStatus.Closed, gone), [], _ => false, NeverLapsed, startsNew: true));
        Assert.Equal(new WakePlan.Resume(gone), CommentWake.Plan(Task(TaskStatus.InProgress, gone), [], Everyone, NeverLapsed, startsNew: true));
    }

    // Review: a session whose worktree was removed under it counts as not resumable, but while it still runs no second
    // session starts beside it. Listed with no process, it is gone, and the comment does start one.
    [Fact]
    public void No_new_session_starts_beside_one_that_still_runs()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0));

        Assert.IsType<WakePlan.Nothing>(CommentWake.Plan(task, [Listed("aaaaaaaa-1")], _ => false, NeverLapsed, startsNew: true));
        Assert.IsType<WakePlan.StartNew>(CommentWake.Plan(task, [Listed("aaaaaaaa-1") with { HasProcess = false }], _ => false, NeverLapsed, startsNew: true));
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

    // Deskbar-reports #22 (Petre's pick "a"): with the skill's file found, that terminal session follows the file itself,
    // since the user typed the command, and still does not call the Skill tool, which would refuse.
    [Fact]
    public void A_user_only_skill_with_its_file_is_followed_from_the_file()
    {
        var file = @"C:\Users\u\.claude\skills\create-pr\SKILL.md";
        var text = SessionBriefing.Commented(Task(TaskStatus.InProgress), "/create-pr 1234", skill: Maybe.From("create-pr"), userOnly: true,
            skillFile: Maybe.From(file));

        Assert.Contains("/create-pr 1234", text);
        Assert.Contains(file, text);
        Assert.Contains("carry out its instructions yourself", text);
        // What Claude Code does to a skill's file before running it, the session now does by hand.
        Assert.Contains("$ARGUMENTS", text);
        Assert.Contains("!`command`", text);
        Assert.Contains(@"as the folder C:\Users\u\.claude\skills\create-pr.", text);
        Assert.Contains("do not call the Skill tool", text);
        Assert.DoesNotContain("did not run", text);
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

    // ---- two live sessions on one task (SessionRank, Deskbar task 34de1617, Deskbar #868) ----------------------------

    static TaskComment Wrote(string by, int minutes) => new(Guid.NewGuid(), by, At.AddMinutes(minutes), "words");

    static TaskItem Talked(TaskSession[] sessions, params TaskComment[] thread) => Task(TaskStatus.WaitingOnYou, sessions) with { Comments = thread };

    // The case measured on 2026-12-01: the terminal session asked at 14:24, a VS Code session in the same worktree joined
    // at 14:49 without writing anything, and the user's answer at 14:53 went to the newcomer's unread inbox. The answer
    // belongs to the session that asked.
    [Fact]
    public void A_comment_goes_to_the_session_that_asked_not_to_one_that_joined_later()
    {
        var task = Talked([Session("asker-01", 0), Session("joined-later", 25)], Wrote("asker-01", 24));

        var plan = CommentWake.Plan(task, [Listed("asker-01"), Listed("joined-later", background: false)], Everyone, NeverLapsed);

        Assert.Equal(new WakePlan.Inbox("asker-01"), plan);
    }

    // Both wrote: the one that wrote last is the one talking to the user now.
    [Fact]
    public void Of_two_sessions_that_wrote_the_later_writer_gets_the_comment()
    {
        var task = Talked([Session("first-01", 0), Session("second-01", 5)], Wrote("second-01", 10), Wrote("first-01", 20));

        var plan = CommentWake.Plan(task, [Listed("first-01"), Listed("second-01")], Everyone, NeverLapsed);

        Assert.Equal(new WakePlan.Inbox("first-01"), plan);
    }

    // Deskbar's own lines and the manager's carry reserved authors, not a session's id, and Petre's carry none: none of
    // them makes a session the one that last wrote, so with no session's word the newest joined still wins, as before.
    [Fact]
    public void Lines_by_Deskbar_the_manager_or_the_user_do_not_rank_a_session()
    {
        var task = Talked([Session("older-01", 0), Session("newer-01", 5)],
            Wrote(TaskComment.DeskbarAuthor, 30), Wrote(TaskComment.ManagerAuthor, 31), new TaskComment(Guid.NewGuid(), Maybe<string>.None, At.AddMinutes(32), "hi"));

        var plan = CommentWake.Plan(task, [Listed("older-01"), Listed("newer-01")], Everyone, NeverLapsed);

        Assert.Equal(new WakePlan.Inbox("newer-01"), plan);
    }

    // A live session still beats one that wrote but has ended: the rule ranks within the live ones first.
    [Fact]
    public void A_live_session_still_comes_before_an_ended_one_that_wrote()
    {
        var task = Talked([Session("ended-01", 0, live: false), Session("live-0001", 5)], Wrote("ended-01", 20));

        var plan = CommentWake.Plan(task, [Listed("live-0001")], Everyone, NeverLapsed);

        Assert.Equal(new WakePlan.Inbox("live-0001"), plan);
    }

    // Review of the branch: among ENDED sessions the newest joined still wins, whoever wrote. A resumed copy under a new id
    // (or the session after a /clear) may never write, and the older one's word is stale; resuming it would bring back
    // the conversation that was carried on, or cleared, elsewhere.
    [Fact]
    public void Among_ended_sessions_the_newest_joined_wins_even_if_an_older_one_wrote()
    {
        var older = Session("older-01", 0, live: false);
        var copy = Session("copy-0001", 5, live: false);
        var task = Talked([older, copy], Wrote("older-01", 4));

        Assert.Equal(new WakePlan.Resume(copy), CommentWake.Plan(task, [], Everyone, NeverLapsed));
        Assert.Equal("copy-0001", TaskViews.SessionToGoTo(task).Value.Id);
    }

    // Open Claude and the bar's icon pick the same session the comment goes to.
    [Fact]
    public void Open_Claude_goes_to_the_session_that_asked()
    {
        var task = Talked([Session("asker-01", 0), Session("joined-later", 25)], Wrote("asker-01", 24));

        Assert.Equal("asker-01", TaskViews.SessionToGoTo(task).Value.Id);
    }

    // --- a session the user ended (Deskbar-reports #32) ---------------------------------------------------------

    static TaskSession UserEnded(string id, int joinedMinutes) =>
        Session(id, joinedMinutes, live: false) with { EndedByUserAt = At.AddMinutes(joinedMinutes + 30) };

    [Fact]
    public void A_task_whose_only_sessions_the_user_ended_wakes_nothing_even_when_a_new_one_is_asked()
    {
        var task = Task(TaskStatus.InProgress, UserEnded("aaaaaaaa-1", 0));

        Assert.Equal(new WakePlan.Nothing(CommentWake.EndedByUserNote), CommentWake.Plan(task, [], Everyone, NeverLapsed, startsNew: true));
        Assert.Equal(new WakePlan.Nothing(CommentWake.EndedByUserNote), CommentWake.Plan(task, [], Everyone, NeverLapsed));
    }

    [Fact]
    public void Chosen_skips_a_session_the_user_ended_and_picks_another_resumable_one()
    {
        var ended = UserEnded("aaaaaaaa-1", 20);
        var other = Session("aaaaaaaa-2", 0, live: false);

        Assert.Equal("aaaaaaaa-2", CommentWake.Chosen([ended, other], Everyone).Value.Id);
        Assert.True(CommentWake.Chosen([ended], Everyone).HasNoValue);
    }

    // --- a session waiting on a question at its start (Deskbar-reports #32, WaitingAtStart) ---------------------------

    // Listed with no pid, state "blocked": what the report's stuck sessions and ordinary finished ones both look like.
    static ClaudeAgent NoProcess(string sessionId) => Listed(sessionId) with { HasProcess = false, State = Maybe.From("blocked") };

    // The report's case: the task's only session never began (no transcript), so before this the user's comment found
    // nothing to resume and nothing running, and started a new session (StartNew) into the same question.
    [Fact]
    public void A_comment_on_a_task_whose_session_waits_at_its_start_starts_nothing()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0));

        var plan = CommentWake.Plan(task, [NoProcess("aaaaaaaa-1")], _ => false, NeverLapsed, startsNew: true, unbegun: _ => true);

        Assert.Equal(new WakePlan.WaitsAtStart("aaaaaaaa-1"), plan);
    }

    // Without the new seam the old road stands, which is the pile-on the report saw: pinned so the seam is what changes it.
    [Fact]
    public void Without_the_seam_the_same_comment_still_starts_a_new_session()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0));

        Assert.Equal(new WakePlan.StartNew(), CommentWake.Plan(task, [NoProcess("aaaaaaaa-1")], _ => false, NeverLapsed, startsNew: true));
    }

    // An older session with a transcript would be resumed in the same folder, where the same question waits: not resumed.
    [Fact]
    public void An_older_resumable_session_is_not_resumed_beside_one_waiting_at_its_start()
    {
        var older = Session("aaaaaaaa-1", 0, live: false);
        var waiting = Session("bbbbbbbb-2", 10);
        var task = Task(TaskStatus.InProgress, older, waiting);

        var plan = CommentWake.Plan(task, [NoProcess("bbbbbbbb-2")], s => s.Id == older.Id, NeverLapsed, unbegun: s => s.Id == waiting.Id);

        Assert.Equal(new WakePlan.WaitsAtStart("bbbbbbbb-2"), plan);
    }

    // Claude Code cleans old transcripts up: a row older than a week with no transcript is a finished session, not a stuck
    // start, so a comment takes the usual road (here a fresh session, as the task has nothing to resume).
    [Fact]
    public void A_week_old_row_with_no_transcript_is_not_taken_for_a_stuck_start()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0));
        var old = NoProcess("aaaaaaaa-1") with { StartedAt = Maybe.From(At.AddDays(-8)) };

        var plan = CommentWake.Plan(task, [old], _ => false, NeverLapsed, startsNew: true, unbegun: _ => true, now: At);

        Assert.Equal(new WakePlan.StartNew(), plan);
    }

    // The same row started yesterday still waits.
    [Fact]
    public void A_recent_row_with_no_transcript_still_waits_at_its_start()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0));
        var recent = NoProcess("aaaaaaaa-1") with { StartedAt = Maybe.From(At.AddDays(-1)) };

        var plan = CommentWake.Plan(task, [recent], _ => false, NeverLapsed, startsNew: true, unbegun: _ => true, now: At);

        Assert.Equal(new WakePlan.WaitsAtStart("aaaaaaaa-1"), plan);
    }

    // --- a session started moments ago and not listed yet (Deskbar task 2d7d202f, LateListing) -------------------------

    // Deskbar-reports #36: the task's old session cannot be resumed, a start's session is on its way but not listed, and the
    // user's comment started one more. With the start's claim passed in, nothing starts beside the coming session.
    [Fact]
    public void A_comment_while_a_started_session_is_not_listed_yet_starts_nothing()
    {
        var task = Task(TaskStatus.InProgress, Session("aaaaaaaa-1", 0, live: false));

        var plan = CommentWake.Plan(task, [], _ => false, NeverLapsed, startsNew: true, unlisted: Maybe.From("cccccccc"));

        Assert.Equal(new WakePlan.NotListedYet("cccccccc"), plan);
    }

    // An older session with a transcript is not resumed beside the coming one either: that would be two sessions again.
    [Fact]
    public void An_older_resumable_session_is_not_resumed_beside_one_still_to_be_listed()
    {
        var older = Session("aaaaaaaa-1", 0, live: false);
        var task = Task(TaskStatus.InProgress, older);

        var plan = CommentWake.Plan(task, [], s => s.Id == older.Id, NeverLapsed, unlisted: Maybe.From("cccccccc"));

        Assert.Equal(new WakePlan.NotListedYet("cccccccc"), plan);
    }

    // A session of the task that runs still takes the comment: it can read it, and the coming one joins beside it anyway.
    [Fact]
    public void A_running_session_still_gets_the_comment_while_another_start_is_not_listed()
    {
        var running = Session("aaaaaaaa-1", 0);
        var task = Task(TaskStatus.InProgress, running);

        var plan = CommentWake.Plan(task, [Listed("aaaaaaaa-1")], _ => true, NeverLapsed, unlisted: Maybe.From("cccccccc"));

        Assert.IsNotType<WakePlan.NotListedYet>(plan);
    }

    // The claim holds its task for LateListing.HoldsFor, then holds nothing (the late line tells Petre to start again).
    [Fact]
    public void A_start_claim_holds_its_task_for_five_minutes()
    {
        Assert.True(LateListing.Holds(At, At.AddMinutes(4)));
        Assert.False(LateListing.Holds(At, At.AddMinutes(5)));
        Assert.True(LateListing.Says(LateListing.StillComingLine("cccccccc")));
    }

    // A session of the task that runs takes the comment by the usual road: it can read it.
    [Fact]
    public void A_running_session_of_the_task_still_gets_the_comment()
    {
        var running = Session("aaaaaaaa-1", 0);
        var task = Task(TaskStatus.InProgress, running, Session("bbbbbbbb-2", 10));

        var plan = CommentWake.Plan(task, [Listed("aaaaaaaa-1"), NoProcess("bbbbbbbb-2")], s => s.Id == running.Id, NeverLapsed, unbegun: _ => true);

        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), plan);
    }

    // An ordinary finished session listed with no pid has begun (its transcript is there): resumed by
    // the usual road, a stop and a resume for a background row, exactly as before.
    [Fact]
    public void A_finished_session_listed_with_no_process_is_resumed_as_before()
    {
        var session = Session("aaaaaaaa-1", 0, live: false);

        var plan = CommentWake.Plan(Task(TaskStatus.InProgress, session), [NoProcess("aaaaaaaa-1")], Everyone, NeverLapsed, unbegun: _ => false);

        Assert.Equal(new WakePlan.StopThenResume(session, "aaaaaaaa"), plan);
    }

    // Deskbar task 7aeaa377: a comment on a task never goes to a session that moved on to another task.
    [Fact]
    public void Chosen_skips_a_session_that_moved_to_another_task()
    {
        var moved = Session("aaaaaaaa-1", 20) with { MovedAt = DateTimeOffset.UnixEpoch };
        var other = Session("aaaaaaaa-2", 0, live: false);

        Assert.Equal("aaaaaaaa-2", CommentWake.Chosen([moved, other], Everyone).Value.Id);
        Assert.True(CommentWake.Chosen([moved], Everyone).HasNoValue);
    }

    // remote sessions step 3
    [Fact]
    public void A_task_with_a_live_hosted_session_gets_the_hosted_note_instead_of_a_wake()
    {
        var plain = Session("aaaaaaaa-1", 0);
        var hosted = plain with { Host = Guid.NewGuid() };

        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(Task(TaskStatus.InProgress, plain), [Listed("aaaaaaaa-1")], Everyone, NeverLapsed));
        Assert.Equal(new WakePlan.Nothing(CommentWake.HostedNote),
            CommentWake.Plan(Task(TaskStatus.InProgress, hosted), [Listed("aaaaaaaa-1")], Everyone, NeverLapsed));
    }

    // remote sessions step 3
    [Fact]
    public void Chosen_skips_a_hosted_session()
    {
        var hosted = Session("aaaaaaaa-1", 20) with { Host = Guid.NewGuid() };
        var other = Session("aaaaaaaa-2", 0, live: false);

        Assert.Equal("aaaaaaaa-2", CommentWake.Chosen([hosted, other], Everyone).Value.Id);
        Assert.True(CommentWake.Chosen([hosted], Everyone).HasNoValue);
    }

    // remote sessions step 3, review of PR C finding 6: after the newest session ran on the server and ended, an older
    // session of this PC is not woken; a new start is planned where one may start, else nothing.
    [Fact]
    public void A_task_whose_newest_session_ended_on_the_server_starts_anew()
    {
        var older = Session("aaaaaaaa-1", 0, live: false);
        var hosted = Session("aaaaaaaa-2", 20, live: false) with { Host = Guid.NewGuid() };
        var task = Task(TaskStatus.InProgress, older, hosted);

        Assert.Equal(new WakePlan.StartNew(), CommentWake.Plan(task, [], Everyone, NeverLapsed, startsNew: true));
        Assert.Equal(new WakePlan.Nothing(CommentWake.HostedEndedNote), CommentWake.Plan(task, [], Everyone, NeverLapsed));
    }

    // remote sessions step 5, part A: a comment for a live hosted session goes to its server when the server can take it,
    // and the server picks the road. Without that (an older server), the old note.
    [Fact]
    public void A_live_hosted_session_takes_the_comment_through_its_server()
    {
        var hosted = Session("aaaaaaaa-1", 0) with { Host = Guid.NewGuid() };
        var task = Task(TaskStatus.InProgress, hosted);

        Assert.Equal(new WakePlan.Server(hosted), CommentWake.Plan(task, [], Everyone, NeverLapsed, toServer: _ => true));
        Assert.Equal(new WakePlan.Nothing(CommentWake.HostedNote), CommentWake.Plan(task, [], Everyone, NeverLapsed, toServer: _ => false));
    }

    // step 5, part A: the newest session ended on the server, which still keeps it: the comment goes there and resumes it,
    // ahead of a new start, but never for a session the user ended.
    [Fact]
    public void An_ended_hosted_session_its_server_still_keeps_is_resumed_there()
    {
        var older = Session("aaaaaaaa-1", 0, live: false);
        var hosted = Session("aaaaaaaa-2", 20, live: false) with { Host = Guid.NewGuid() };
        var ended = hosted with { EndedByUserAt = DateTimeOffset.UnixEpoch };

        Assert.Equal(new WakePlan.Server(hosted),
            CommentWake.Plan(Task(TaskStatus.InProgress, older, hosted), [], Everyone, NeverLapsed, startsNew: true, toServer: _ => true));
        Assert.Equal(new WakePlan.StartNew(),
            CommentWake.Plan(Task(TaskStatus.InProgress, older, ended), [], Everyone, NeverLapsed, startsNew: true, toServer: _ => true));
        Assert.Equal(new WakePlan.Nothing(CommentWake.HostedEndedNote),
            CommentWake.Plan(Task(TaskStatus.InProgress, older, hosted), [], Everyone, NeverLapsed, toServer: _ => false));
    }
    // Deskbar task 45474ac2: after the Stop button on the server (a `claude stop` and a bare resume) this PC may hold the
    // hosted entry as ended, or a local session may be the newest, while the server's rows still say the session runs. The
    // comment goes to that session through its server, never to a new start the server would ignore; never to one the
    // user ended; and not through a server that cannot take it.
    [Fact]
    public void A_hosted_session_its_server_still_runs_takes_the_comment_even_when_not_live_here()
    {
        var hosted = Session("aaaaaaaa-1", 10, live: false) with { Host = Guid.NewGuid() };
        var local = Session("aaaaaaaa-2", 20, live: false);
        var task = Task(TaskStatus.InProgress, hosted, local);

        Assert.Equal(new WakePlan.StartNew(),
            CommentWake.Plan(task, [], _ => false, NeverLapsed, startsNew: true, toServer: _ => true));
        Assert.Equal(new WakePlan.Server(hosted),
            CommentWake.Plan(task, [], _ => false, NeverLapsed, startsNew: true, toServer: _ => true, serverRuns: s => s.Id == hosted.Id));
        // A server that cannot take it (unpaired, its last rows left behind) is passed over: the old roads decide.
        Assert.Equal(new WakePlan.StartNew(),
            CommentWake.Plan(task, [], _ => false, NeverLapsed, startsNew: true, toServer: _ => false, serverRuns: s => s.Id == hosted.Id));
        var endedByYou = Task(TaskStatus.InProgress, hosted with { EndedByUserAt = DateTimeOffset.UnixEpoch }, local);
        Assert.Equal(new WakePlan.Nothing(CommentWake.EndedByUserNote),
            CommentWake.Plan(endedByYou, [], _ => false, NeverLapsed, startsNew: true, toServer: _ => true, serverRuns: _ => true));
    }
}
