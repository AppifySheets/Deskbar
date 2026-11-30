using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// THE PAGE'S MENU ACTIONS ON ITS HEADER (task 36df8809, TasksWindow.PageButtons.cs; Petre picked option A: "bring out some
// of those buttons outside the three dots"). A task's page shows the "⋯" menu's everyday actions as icon buttons right
// before "⋯", the one nearest "⋯" kept longest as the panel narrows. The thread's row leaves out what the header shows,
// and Claude's Stop and Reevaluate stand beside the docked Claude button.
public partial class TasksBoardTests
{
    static FitStrip PageStrip(Board t) =>
        Inside(t.Window.InboxPageContent!).OfType<FitStrip>().Single(s => Equals(s.Tag, TasksWindow.PageButtonsTag));

    // The names of the strip's buttons that show now, nearest "⋯" first, "⋯" left out.
    static string[] PageStripShown(Board t)
    {
        var strip = PageStrip(t);
        return strip.Children.OfType<Button>().Take(strip.Shown).Select(AutomationProperties.GetName).ToArray();
    }

    static Board OpenIdlePage(double width, out Guid id)
    {
        var t = Build(width: width, sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray());
        id = InboxTasks(t).Idle;
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        t.Window.UpdateLayout();
        return t;
    }

    [Fact]
    public void A_wide_page_shows_every_action_beside_the_dots_and_its_thread_row_goes() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(Wide, out _);
        var shown = PageStripShown(t);
        Console.WriteLine($"MEASURED: {string.Join(", ", shown)}");

        Assert.Equal([TasksWindow.CloseTaskText, "Snooze", TasksWindow.PinToTopText, "Add subtask", TasksWindow.OpenInWindowText, "Edit",
            TaskLinkClipboard.CopyLinkText], shown);
        // "⋯" is the strip's last child, at its right end, and the first button stands right before it.
        var strip = PageStrip(t);
        var more = (Button)strip.Children[^1];
        Assert.Equal("More", AutomationProperties.GetName(more));
        var close = (Button)strip.Children[0];
        Assert.Equal(PlaceIn(more, strip).X - 30, PlaceIn(close, strip).X, 1);
        // Every button the thread's row had is now up here or beside the box, so the row is gone.
        Assert.Equal(Visibility.Collapsed, PageRow(t).Visibility);
    });

    [Fact]
    public void A_narrow_page_keeps_the_buttons_nearest_the_dots_and_the_title_its_floor() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(TasksPanelLayout.MinWidth, out _);
        var shown = PageStripShown(t);
        var title = Inside(t.Window.InboxPageContent!).OfType<TextBlock>().First(b => Equals(b.Tag, "task-title"));
        Console.WriteLine($"MEASURED: {shown.Length} shown ({string.Join(", ", shown)}), title {title.ActualWidth:0.#} wide");

        Assert.InRange(shown.Length, 1, 6);
        Assert.Equal(TasksWindow.CloseTaskText, shown[0]);
        Assert.True(title.ActualWidth + title.Margin.Right >= TasksWindow.PageTitleFloor - 1);
        // What the header has no room for stays in the thread's row.
        var row = PageRow(t);
        Assert.Equal(Visibility.Visible, row.Visibility);
        Assert.Equal(Visibility.Visible, ButtonNamed(row, TasksWindow.OpenInWindowText).Visibility);
    });

    [Fact]
    public void Reevaluate_stands_beside_the_docked_claude_button_not_in_the_row() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(460, out _);
        var frame = DockedBoxFrame(t);

        Assert.True(HasButtonNamed(frame, TasksWindow.OpenClaudeText));
        Assert.True(HasButtonNamed(frame, TasksWindow.ReevaluateText));
        Assert.DoesNotContain(TasksWindow.ReevaluateText, PageRow(t).Children.OfType<Button>().Select(AutomationProperties.GetName));
    });

    [Fact]
    public void The_header_buttons_pin_snooze_edit_and_close() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(Wide, out var id);
        var page = t.Window.InboxPageContent!;

        Click(ButtonNamed(page, TasksWindow.PinToTopText));
        Assert.True(t.Tasks.Board.Tasks.Single(x => x.Id == id).PinnedOnTop);
        Assert.True(HasButtonNamed(t.Window.InboxPageContent!, TasksWindow.UnpinText));

        var snooze = t.Window.OpenSnoozeMenu(id, ButtonNamed(t.Window.InboxPageContent!, "Snooze"));
        Assert.NotEmpty(snooze.Items.OfType<MenuItem>());
        snooze.IsOpen = false;

        Click(ButtonNamed(t.Window.InboxPageContent!, "Edit"));
        Assert.Contains(Inside(t.Window.InboxPageContent!).OfType<TextBox>(), box => box.Text.StartsWith("Read the extension"));
    });

    [Fact]
    public void A_parent_with_open_subtasks_has_its_close_button_dimmed() => StaThread.Run(() =>
    {
        using var t = OpenIdlePage(Wide, out var id);
        var sub = t.Tasks.AddNote("A step", t.Gepha).Value.Id;
        t.Tasks.SetParent(sub, id);
        t.Window.UpdateLayout();

        var close = ButtonNamed(t.Window.InboxPageContent!, TasksWindow.CloseTaskText);
        Assert.False(close.IsEnabled);
        Assert.Equal(TaskViews.CloseSubtasksFirst(1), close.ToolTip);
    });
}
