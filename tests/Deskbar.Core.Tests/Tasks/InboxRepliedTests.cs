using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A question Petre has replied to leaves Questions (task 1500626c, "when the last message is mine, remove from
// questions"): RepliedTasks.LastWordIsYours decides, InboxTabs.Split draws the line under the Claude tab's "Your reply"
// with a working or idle mark. These build the List's groups the way TasksBoard.View does, as InboxTabsTests does.
public class InboxRepliedTests
{
    DateTimeOffset clock = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    TaskBoard board = TaskBoard.Empty;
    ImmutableDictionary<string, DateTimeOffset> prompted = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // A Claude task with one live session, waiting on its question.
    Guid Asking(string session = "s1")
    {
        var id = Guid.NewGuid();
        board = board.Create("Pick a colour", Maybe<Guid>.None,
            new TaskSession(session, @"C:\repos\Example", clock, Maybe<DateTimeOffset>.None), clock, id).Value.Board;
        Tick();
        Change(b => b.Ask(id, "Blue or green?", clock));
        return id;
    }

    void Tick() => clock = clock.AddMinutes(1);

    void Change(Func<TaskBoard, Result<TaskBoard>> change)
    {
        board = change(board).Value;
        Tick();
    }

    // His comment, a session's, Deskbar's own line and the manager's.
    void Yours(Guid id) => Change(b => b.Comment(id, Maybe<string>.None, "Green.", clock, Guid.NewGuid()));
    void Sessions(Guid id) => Change(b => b.Comment(id, Maybe.From("s1"), "Still checking the palette.", clock, Guid.NewGuid()));
    void Deskbars(Guid id) => Change(b => b.Comment(id, Maybe.From(TaskComment.DeskbarAuthor), "Resumed.", clock, Guid.NewGuid()));
    void Managers(Guid id) => Change(b => b.Comment(id, Maybe.From(TaskComment.ManagerAuthor), "Carry on.", clock, Guid.NewGuid()));

    TaskItem Task(Guid id) => board.Tasks.Single(t => t.Id == id);

    bool Replied(TaskItem task) => RepliedTasks.LastWordIsYours(task, prompted);

    InboxView Inbox(Func<TaskItem, bool>? busy = null, bool withReplied = true)
    {
        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, busy: busy));
        return InboxTabs.Split(listed, nested, board, _ => false, busy, replied: withReplied ? Replied : null);
    }

    InboxLine Line(Guid id, Func<TaskItem, bool>? busy = null) => Inbox(busy).Lines.Single(l => l.Id == id);

    [Fact]
    public void An_unanswered_question_stays_a_question()
    {
        var task = Asking();

        Assert.False(Replied(Task(task)));
        Assert.Equal((InboxTab.NeedsYou, InboxSection.Questions, InboxMark.Asks), (Line(task).Tab, Line(task).Section, Line(task).Mark));
    }

    [Fact]
    public void His_comment_after_the_ask_moves_it_to_the_Claude_tab()
    {
        var task = Asking();
        Yours(task);

        var line = Line(task, busy: _ => false);
        Assert.Equal((InboxTab.Claude, InboxSection.Replied, InboxMark.Idle), (line.Tab, line.Section, line.Mark));
        // Working while a session of it is busy on the reply.
        Assert.Equal(InboxMark.Working, Line(task, busy: _ => true).Mark);
        // Still waiting on him: only the session settles the question (Ruling 49).
        Assert.Equal(TaskStatus.WaitingOnYou, Task(task).Status);
        Assert.Equal(0, Inbox().Count(InboxTab.NeedsYou));
        Assert.Equal(1, Inbox().Count(InboxTab.Claude));
    }

    [Fact]
    public void A_comment_from_the_session_after_his_reply_brings_it_back()
    {
        var task = Asking();
        Yours(task);
        Sessions(task);

        Assert.False(Replied(Task(task)));
        Assert.Equal(InboxSection.Questions, Line(task).Section);
    }

    [Fact]
    public void A_new_ask_after_his_reply_brings_it_back()
    {
        var task = Asking();
        Yours(task);
        Change(b => b.Ask(task, "And the border?", clock));

        Assert.False(Replied(Task(task)));
        Assert.Equal(InboxSection.Questions, Line(task).Section);
    }

    [Fact]
    public void Deskbars_and_the_managers_lines_leave_his_reply_the_last_word()
    {
        var task = Asking();
        Yours(task);
        Deskbars(task);
        Managers(task);

        Assert.True(Replied(Task(task)));
        Assert.Equal(InboxSection.Replied, Line(task).Section);
    }

    // Task c45eb527: another session's `task comment <id>` (stored with no session id, marked FromClaude: reply false) on a
    // task waiting on him drew its unanswered question under "Your reply" with an idle mark.
    void AnotherSessions(Guid id) => Change(b => b.Comment(id, Maybe<string>.None, "Hold off, this is answered elsewhere.",
        clock, Guid.NewGuid(), reply: false));

    [Fact]
    public void Another_sessions_comment_by_id_is_not_his_reply()
    {
        var task = Asking();
        AnotherSessions(task);

        Assert.False(Replied(Task(task)));
        Assert.Equal((InboxTab.NeedsYou, InboxSection.Questions), (Line(task).Tab, Line(task).Section));
    }

    [Fact]
    public void Another_sessions_comment_by_id_after_his_reply_puts_the_question_back()
    {
        var task = Asking();
        Yours(task);
        AnotherSessions(task);

        Assert.False(Replied(Task(task)));
        Assert.Equal(InboxSection.Questions, Line(task).Section);
    }

    [Fact]
    public void A_reply_the_manager_relays_for_him_is_his_reply()
    {
        var task = Asking();
        Change(b => b.Comment(task, Maybe.From(TaskComment.ManagerAuthor), $"{ManagerSession.QuoteMarker} green.", clock,
            Guid.NewGuid()));

        Assert.True(Replied(Task(task)));
        Assert.Equal(InboxSection.Replied, Line(task).Section);
    }

    [Fact]
    public void A_comment_of_his_from_before_the_ask_is_not_a_reply()
    {
        var id = Guid.NewGuid();
        board = board.Create("Pick a colour", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\repos\Example", clock, Maybe<DateTimeOffset>.None), clock, id).Value.Board;
        Tick();
        Yours(id);
        Change(b => b.Ask(id, "Blue or green?", clock));

        Assert.False(Replied(Task(id)));
    }

    [Fact]
    public void His_prompt_in_a_live_session_is_a_reply()
    {
        var task = Asking();
        prompted = prompted.SetItem("s1", clock);

        Assert.True(Replied(Task(task)));
        Assert.Equal(InboxSection.Replied, Line(task).Section);
        // A prompt in a session that is not the task's is not.
        prompted = ImmutableDictionary<string, DateTimeOffset>.Empty.SetItem("other", clock);
        Assert.False(Replied(Task(task)));
    }

    [Fact]
    public void A_question_the_keeper_gave_up_on_stays_with_him()
    {
        var task = Asking();
        Change(b => b.Ask(task, SessionKeeper.LoopGaveUp, clock));
        Yours(task);

        Assert.False(Replied(Task(task)));
        Assert.Equal(InboxTab.NeedsYou, Line(task).Tab);
    }

    [Fact]
    public void A_deploy_wait_he_commented_on_stays_under_To_deploy()
    {
        var task = Asking();
        Change(b => b.Ask(task, "Install v2.6.86.", clock, deploy: true));
        Yours(task);

        var (listed, nested) = TaskViews.UnderParents(TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All, hollow: _ => true));
        var line = InboxTabs.Split(listed, nested, board, _ => false, hollow: _ => true, replied: Replied).Lines.Single(l => l.Id == task);
        Assert.Equal((InboxSection.Deploys, InboxMark.WaitsForDeploy), (line.Section, line.Mark));
    }

    [Fact]
    public void A_turn_the_session_ran_after_his_reply_answers_it()
    {
        var task = Asking();
        Yours(task);
        var reply = clock;
        // The turn that asked ends just after his quick reply: not an answer, it started before the ask.
        var started = new Dictionary<string, DateTimeOffset> { ["s1"] = reply.AddMinutes(-10) };
        var ended = new Dictionary<string, DateTimeOffset> { ["s1"] = reply.AddSeconds(5) };
        Assert.True(RepliedTasks.LastWordIsYours(Task(task), prompted, started, ended));
        // A turn started after his reply, still running: Claude at work, still his word last.
        started["s1"] = reply.AddSeconds(10);
        Assert.True(RepliedTasks.LastWordIsYours(Task(task), prompted, started, ended));
        // That turn ended: Claude answered in the terminal, so it is a question again.
        ended["s1"] = reply.AddSeconds(25);
        Assert.False(RepliedTasks.LastWordIsYours(Task(task), prompted, started, ended));
    }

    // The session's answer in its reply, stored on the task (TaskItem.AnsweredInReply), counts with the turn maps EMPTY, as
    // they are after a Deskbar restart (seen 2026-11-30: a question answered in the reply drew as "Claude is idle").
    [Fact]
    public void A_stored_answer_after_his_reply_brings_the_question_back_with_the_turn_maps_empty()
    {
        var task = Asking();
        Yours(task);
        var answered = clock;
        Assert.True(Replied(Task(task)));

        board = new TaskBoard(board.Tasks.Select(t => t.Id == task ? t with { AnsweredInReply = answered } : t).ToArray());

        Assert.False(Replied(Task(task)));
        Assert.False(RepliedTasks.LastWordIsYours(Task(task), prompted, new Dictionary<string, DateTimeOffset>(), new Dictionary<string, DateTimeOffset>()));
        Assert.Equal(InboxSection.Questions, Line(task).Section);
    }

    [Fact]
    public void A_reply_of_his_after_the_stored_answer_is_the_last_word()
    {
        var task = Asking();
        var answered = clock;
        Tick();
        board = new TaskBoard(board.Tasks.Select(t => t.Id == task ? t with { AnsweredInReply = answered } : t).ToArray());
        Yours(task);
        Assert.True(Replied(Task(task)));

        // A tie goes to him, as for a comment of the session's.
        var tied = Task(task).Comments.Single(c => c.SessionId.HasNoValue).At;
        board = new TaskBoard(board.Tasks.Select(t => t.Id == task ? t with { AnsweredInReply = tied } : t).ToArray());
        Assert.True(Replied(Task(task)));
    }

    [Fact]
    public void A_stored_answer_from_before_the_ask_is_ignored()
    {
        var task = Asking();
        var asked = Task(task).WaitingSince.Value;
        Yours(task);
        // An answer to an older question, and one at the very moment of the ask: neither answers this one.
        foreach (var old in new[] { asked.AddMinutes(-1), asked })
        {
            board = new TaskBoard(board.Tasks.Select(t => t.Id == task ? t with { AnsweredInReply = old } : t).ToArray());
            Assert.True(Replied(Task(task)));
        }
    }

    [Fact]
    public void A_subtask_that_still_asks_keeps_its_replied_parent_among_the_questions()
    {
        var parent = Asking("s1");
        var child = Asking("s2");
        Change(b => b.SetParent(child, parent, clock));
        Yours(parent);

        Assert.True(Replied(Task(parent)));
        Assert.Equal(InboxSection.Questions, Line(parent).Section);
        Assert.Equal(InboxTab.NeedsYou, Line(child).Tab);
        // Once he has replied to the subtask too, the whole block is Claude's turn.
        Yours(child);
        Assert.Equal((InboxTab.Claude, InboxSection.Replied), (Line(parent).Tab, Line(parent).Section));
        Assert.Equal(InboxTab.Claude, Line(child).Tab);
    }

    [Fact]
    public void Without_the_test_every_question_stays_a_question()
    {
        var task = Asking();
        Yours(task);

        Assert.Equal(InboxSection.Questions, Inbox(withReplied: false).Lines.Single(l => l.Id == task).Section);
    }
}
