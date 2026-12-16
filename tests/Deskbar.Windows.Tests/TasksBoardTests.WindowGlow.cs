using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// Deskbar task 65ddc874, Petre: "blink these windows as did vscode for a question or waiting on me". A task window glows on
// the bar while its task waits on him and he has not looked at the window since (TasksBoard.WindowGlow.cs). The bar asks
// WindowAsks for each row it draws; these tests ask it directly, by the window's handle.
public partial class TasksBoardTests
{
    // Since Deskbar task d696b5fd only what ALERTS glows (ClaudeRuns.Alerts): a session stuck on a click of his, or a task
    // with others that waits on him. These tests ask the stuck way, a permission dialog the Notification hook put on the
    // task (SessionPrompt.IsStuckQuestion's "Allow <tool> in the session: ..." shape); a plain question no longer glows.
    const string StuckAsk = "Allow Bash in the session: git push";

    // A question Claude asked itself (`task ask`) waits in the Inbox without blinking (Deskbar task d696b5fd).
    [Fact]
    public void A_plain_question_does_not_make_a_task_window_glow() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        Assert.True(t.Controller.OpenWindow(id, activate: false).IsSuccess);
        var hwnd = t.Controller.WindowOf(id)!.ListedHandle;

        Assert.True(t.Tasks.Ask(id, "Merge the pull request?").IsSuccess);
        Assert.False(t.Controller.WindowAsks(hwnd));
        t.Controller.Shutdown();
    });

    // A question makes the window glow and tells the bar once; answering it (the task stops waiting) ends the glow.
    [Fact]
    public void A_task_window_glows_while_its_task_asks_and_stops_when_answered() => StaThread.Run(() =>
    {
        var told = 0;
        using var t = Build(glowingChanged: () => told++);
        var id = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        // Opened quietly, as a background start's window is: not the window he is in, so nothing has been seen.
        Assert.True(t.Controller.OpenWindow(id, activate: false).IsSuccess);
        var hwnd = t.Controller.WindowOf(id)!.ListedHandle;
        Assert.NotEqual(0, hwnd);
        Assert.False(t.Controller.WindowAsks(hwnd));

        Assert.True(t.Tasks.Ask(id, StuckAsk).IsSuccess);
        Assert.True(t.Controller.WindowAsks(hwnd));
        Assert.Equal(1, told);

        Assert.True(t.Tasks.SetStatus(id, TaskStatus.InProgress).IsSuccess);
        Assert.False(t.Controller.WindowAsks(hwnd));
        Assert.Equal(2, told);
        t.Controller.Shutdown();
    });

    // Looking at the window answers its glow, as with VS Code; a new question afterwards glows again.
    [Fact]
    public void Looking_at_a_task_window_ends_its_glow_until_the_next_question() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        Assert.True(t.Controller.OpenWindow(id, activate: false).IsSuccess);
        var window = t.Controller.WindowOf(id)!;
        Assert.True(t.Tasks.Ask(id, StuckAsk).IsSuccess);
        Assert.True(t.Controller.WindowAsks(window.ListedHandle));

        // What the window's Activated event runs: the tests' hidden desktop never activates a window itself.
        t.Controller.SeeWindow(id);
        Assert.False(t.Controller.WindowAsks(window.ListedHandle));

        // The question is answered and a new one comes: it glows again.
        Assert.True(t.Tasks.SetStatus(id, TaskStatus.InProgress).IsSuccess);
        Assert.True(t.Tasks.Ask(id, "Allow Edit in the session: src/App.cs").IsSuccess);
        Assert.True(t.Controller.WindowAsks(window.ListedHandle));
        t.Controller.Shutdown();
    });

    // A task that stops waiting forgets what was seen, so a return to waiting glows again even where nothing moved the
    // question's time (review finding: a second permission card, a question back after his reply).
    // The task has others in it (a filed issue, TaskItem.WithOthers), so it alerts whenever it waits on him (ClaudeRuns.Alerts,
    // Deskbar task d696b5fd): a bare status back to waiting carries no stuck question to alert on.
    [Fact]
    public void A_task_back_to_waiting_after_a_seen_ask_glows_again() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        Assert.True(t.Tasks.AddIssue(id, new IssueLink("o", "r", 3), IssueSide.Filed).IsSuccess);
        Assert.True(t.Controller.OpenWindow(id, activate: false).IsSuccess);
        var hwnd = t.Controller.WindowOf(id)!.ListedHandle;
        Assert.True(t.Tasks.Ask(id, StuckAsk).IsSuccess);
        t.Controller.SeeWindow(id);
        Assert.False(t.Controller.WindowAsks(hwnd));

        Assert.True(t.Tasks.SetStatus(id, TaskStatus.InProgress).IsSuccess);
        Assert.True(t.Tasks.SetStatus(id, TaskStatus.WaitingOnYou).IsSuccess);
        Assert.True(t.Controller.WindowAsks(hwnd));
        t.Controller.Shutdown();
    });

    // A task that waits on nothing from him never glows, and a closed window leaves the glowing set.
    [Fact]
    public void A_closed_task_window_stops_glowing() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Ship the release", t.Gepha).Value.Id;
        Assert.True(t.Controller.OpenWindow(id, activate: false).IsSuccess);
        var window = t.Controller.WindowOf(id)!;
        var hwnd = window.ListedHandle;
        Assert.True(t.Tasks.Ask(id, StuckAsk).IsSuccess);
        Assert.True(t.Controller.WindowAsks(hwnd));

        window.Close();
        Assert.False(t.Controller.WindowAsks(hwnd));
        t.Controller.Shutdown();
    });
}
