using Deskbar.Core.Persistence;

namespace Deskbar.Windows.Tests;

// Deskbar task 7328dd4f, Petre: "when deskbar restarts, bring back the open convo in the inbox strip". Shutdown keeps the
// task whose Inbox page is open (AppState.TasksPanel.OpenPage) and the start's Restore opens that page again. A start is
// walked here the way the App walks it: the panel state as Shutdown left it, then TasksBoard.Restore.
public partial class TasksBoardTests
{
    static void LeftOpenOn(Board t, Guid? page) =>
        Assert.True(t.Harness.Manager.SaveTasksPanel(TasksPanelState.Default with { Open = true, Inbox = true, OpenPage = page }).IsSuccess);

    // The page on show at exit is the one saved.
    [Fact]
    public void Shutdown_keeps_the_inbox_page_that_is_open() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(k.Asking);
        Assert.Equal(k.Asking, t.Window.InboxPageShown);

        t.Controller.Shutdown();

        Assert.Equal(k.Asking, t.Harness.Manager.State.TasksPanel!.OpenPage);
        Assert.True(t.Harness.Manager.State.TasksPanel!.Open);
    });

    // The list on show at exit saves no page, so the next start opens on the list.
    [Fact]
    public void Shutdown_on_the_inbox_list_keeps_no_page() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        _ = InboxTasks(t);
        LeftOpenOn(t, Guid.NewGuid());
        t.Controller.Show();
        ChooseInbox(t);

        t.Controller.Shutdown();

        Assert.Null(t.Harness.Manager.State.TasksPanel!.OpenPage);
    });

    // The start: the saved page opens again on the panel restored at start.
    [Fact]
    public void A_start_reopens_the_inbox_page_left_open() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        LeftOpenOn(t, k.Working);

        t.Controller.Restore();

        Assert.Equal(k.Working, t.Window.InboxPageShown);
        Assert.NotNull(t.Window.InboxPageContent);
    });

    // A task deleted since the exit leaves the start on the list.
    [Fact]
    public void A_start_whose_saved_page_task_is_gone_opens_on_the_list() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        _ = InboxTasks(t);
        LeftOpenOn(t, Guid.NewGuid());

        t.Controller.Restore();

        Assert.Null(t.Window.InboxPageShown);
    });

    // The saved Claude switch hides the task (a note has no session), yet its page opens: the page is marked before the
    // redraw, so the board keeps its task past the filters, and the saved switch stays as it was.
    [Fact]
    public void A_start_reopens_a_page_the_saved_claude_switch_would_hide() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        Assert.True(t.Harness.Manager.SaveTasksPanel(TasksPanelState.Default with
        {
            Open = true, Inbox = true, OpenPage = k.Note, ClaudeFilter = Deskbar.Core.Tasks.ClaudeSessionFilter.Any,
        }).IsSuccess);

        t.Controller.Restore();

        Assert.Equal(k.Note, t.Window.InboxPageShown);
        Assert.NotNull(t.Window.InboxPageContent);
        Assert.Equal(Deskbar.Core.Tasks.ClaudeSessionFilter.Any, t.Harness.Manager.State.TasksPanel!.ClaudeFilter);
    });

    // A task closed since the exit leaves the start on the list.
    [Fact]
    public void A_start_whose_saved_page_task_was_closed_opens_on_the_list() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        Assert.True(t.Tasks.Close(k.Note).IsSuccess);
        LeftOpenOn(t, k.Note);

        t.Controller.Restore();

        Assert.Null(t.Window.InboxPageShown);
    });

    // The saved page is spent once read: a later start that skipped Shutdown (a crash) does not bring it back.
    [Fact]
    public void The_saved_page_is_spent_by_the_start_that_reads_it() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        LeftOpenOn(t, k.Working);

        t.Controller.Restore();

        Assert.Null(t.Harness.Manager.State.TasksPanel!.OpenPage);
    });

    // With List chosen over the Inbox no page was ever drawn, so none is opened.
    [Fact]
    public void A_start_on_the_list_view_opens_no_page() => StaThread.Run(() =>
    {
        using var t = Build(workingOf: _ => 1);
        var k = InboxTasks(t);
        Assert.True(t.Harness.Manager.SaveTasksPanel(TasksPanelState.Default with { Open = true, Inbox = false, OpenPage = k.Working }).IsSuccess);

        t.Controller.Restore();

        Assert.Null(t.Window.InboxPageShown);
    });
}
