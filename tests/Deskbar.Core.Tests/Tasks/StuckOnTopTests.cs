using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task d696b5fd, pick A: a session stopped on a click of the user's (a permission card, a dialog on its screen, a
// permission placed from Claude Code's Notification hook) is drawn in a Stuck section above every other, on every tab;
// Claude's own questions stay in Questions; and only stuck sessions and tasks with others that wait on the user alert
// (ClaudeRuns.Alerts).
public sealed class StuckOnTopTests
{
    DateTimeOffset clock = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    static readonly Maybe<Guid> Free = Maybe<Guid>.None;
    TaskBoard board = TaskBoard.Empty;

    Guid Claudes(string title, string session)
    {
        var id = Guid.NewGuid();
        board = board.Create(title, Free, new TaskSession(session, @"C:\repos\Example", clock, Maybe<DateTimeOffset>.None), clock, id).Value.Board;
        clock = clock.AddMinutes(1);
        return id;
    }

    void Change(Func<TaskBoard, Result<TaskBoard>> change)
    {
        board = change(board).Value;
        clock = clock.AddMinutes(1);
    }

    TaskItem Task(Guid id) => board.Tasks.Single(t => t.Id == id);

    InboxView Inbox(Func<TaskItem, bool>? asksPermission = null)
    {
        var grouped = TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All);
        var ownKinds = grouped.SelectMany(g => g.Tasks.Select(t => (t.Id, g.Kind))).ToDictionary(x => x.Id, x => x.Kind);
        var (listed, nested) = TaskViews.UnderParents(grouped, pins: true);
        return InboxTabs.Split(listed, nested, board, _ => false, asksPermission: asksPermission, ownKinds: ownKinds);
    }

    [Fact]
    public void A_permission_card_is_on_top_of_every_tab_and_counts_under_Needs_you()
    {
        var pinned = Claudes("Pinned work", "s0");
        Change(b => b.PinOnTop(pinned, true, clock));
        var asking = Claudes("Asks a question", "s1");
        Change(b => b.Ask(asking, "Which field?", clock));
        var held = Claudes("Wants to run a command", "s2");

        var view = Inbox(t => t.Id == held);

        Assert.All(Enum.GetValues<InboxTab>().Where(tab => tab != InboxTab.Recent), tab =>
            Assert.Equal((held, InboxSection.Stuck), (view.In(tab)[0].Id, view.In(tab)[0].Section)));
        var line = view.Lines.Single(l => l.Id == held);
        Assert.Equal((InboxTab.NeedsYou, InboxMark.AsksPermission), (line.Tab, line.Mark));
        // Claude's own question stays where it was, below the pin.
        Assert.Equal(InboxSection.Questions, view.Lines.Single(l => l.Id == asking).Section);
        Assert.Equal(InboxSection.Pinned, view.Lines.Single(l => l.Id == pinned).Section);
    }

    [Theory]
    [InlineData(ScreenQuestion.Opening + " of this task's session on this PC, so it has stopped.", true)]
    [InlineData(SessionPrompt.Lead + " Claude needs your permission", true)]
    [InlineData("Allow Bash in the session: git push", true)]
    [InlineData("Answer github in the session: pick a repo", true)]
    [InlineData(SessionPrompt.PlanOnCardLead + ": rename the bar", false)]
    [InlineData("Which field should the number go in?", false)]
    [InlineData("Allow Bash in the session", true)]
    [InlineData("Allow the migration to run in the session?", false)]
    [InlineData(SessionPrompt.Lead + " " + SessionPrompt.PlanText, false)]
    public void A_dialog_question_is_stuck_and_Claudes_own_question_is_not(string question, bool stuck)
    {
        var id = Claudes("Some work", "s1");
        Change(b => b.Ask(id, question, clock));

        var line = Inbox().Lines.Single();

        Assert.Equal(stuck ? InboxSection.Stuck : InboxSection.Questions, line.Section);
        Assert.Equal(stuck, ClaudeRuns.Alerts(Task(id), line.Mark));
    }

    [Fact]
    public void A_task_with_others_comes_to_the_top_and_alerts_only_while_it_waits_on_you()
    {
        var id = Claudes("tools issue #4 Add the car's number", "s1");
        Change(b => b.AddIssue(id, new IssueLink("octo-org", "briefs", 4), IssueSide.Picked, clock));

        var idle = Inbox().Lines.Single();
        Assert.NotEqual(InboxSection.WithOthers, idle.Section);
        Assert.False(ClaudeRuns.Alerts(Task(id), idle.Mark));

        Change(b => b.Ask(id, "Which field?", clock));
        var asking = Inbox().Lines.Single();
        Assert.Equal(InboxSection.WithOthers, asking.Section);
        Assert.True(ClaudeRuns.Alerts(Task(id), asking.Mark));
    }

    [Fact]
    public void A_stuck_question_he_replied_to_leaves_Stuck_and_stops_alerting()
    {
        var id = Claudes("Some work", "s1");
        Change(b => b.Ask(id, "Allow Bash in the session: git push", clock));
        var grouped = TaskViews.Grouped(board, TaskFilter.Open, TaskWorkspaceFilter.All);
        var (listed, nested) = TaskViews.UnderParents(grouped, pins: true);

        var line = InboxTabs.Split(listed, nested, board, _ => false, replied: _ => true).Lines.Single();

        Assert.NotEqual(InboxSection.Stuck, line.Section);
        Assert.False(ClaudeRuns.Alerts(Task(id), line.Mark));
    }
}
