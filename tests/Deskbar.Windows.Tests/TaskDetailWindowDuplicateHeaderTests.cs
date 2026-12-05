using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// A CLOSED DUPLICATE NAMES ITS ORIGINAL IN THE PAGE HEADER (Deskbar task 3c6918f0, TasksWindow.InboxPage.cs): the state
// says "Duplicate of" and the original's title follows as a button that shows that task. Drawn from a task window's view
// (TasksBoard.DetailViewFor), whose row is not an expanded one: the header must not depend on the row's Links.
public partial class TaskDetailWindowInboxTests
{
    [Fact]
    public void A_closed_duplicates_header_names_its_original_and_shows_it() => StaThread.Run(() =>
    {
        using var t = Build();
        var original = t.Tasks.Create("Session ended shown while Claude works", t.Sparrow, Session("s1")).Value.Id;
        var duplicate = t.Tasks.AddNote("Waiting on a question shown as idle", t.Sparrow).Value.Id;
        Assert.True(t.Tasks.MarkDuplicate(duplicate, original).IsSuccess);
        var detail = t.Board.DetailViewFor(duplicate);
        Assert.NotNull(detail?.Page);
        Assert.Equal(original, detail!.Row.DuplicateOfId);

        var shown = new List<Guid>();
        var seconds = 0;
        var renderer = new TasksWindow
        {
            Quiet = true, Now = () => Start.AddHours(1), StateDir = t.Scratch, OpenImage = _ => { },
            ClickClock = () => Start.UtcDateTime.AddSeconds(seconds++),
        };
        renderer.Actions = t.Panel.Actions! with { ShowTask = shown.Add };
        renderer.ShowPage(detail.Page!, duplicate);
        var host = renderer.TakePageHost();

        var state = Inside(host).OfType<TextBlock>().First(b => AutomationProperties.GetName(b) == "State");
        Assert.Equal("Duplicate of", state.Text);
        ButtonNamed(host, "Duplicate of Session ended shown while Claude works").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal([original], shown);
    });

    [Fact]
    public void A_plain_closed_task_still_says_closed() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Nothing to do", t.Sparrow).Value.Id;
        Assert.True(t.Tasks.Close(id).IsSuccess);
        var detail = t.Board.DetailViewFor(id);
        Assert.Null(detail!.Row.DuplicateOfId);

        var renderer = new TasksWindow { Quiet = true, Now = () => Start.AddHours(1), StateDir = t.Scratch, OpenImage = _ => { } };
        renderer.Actions = t.Panel.Actions;
        renderer.ShowPage(detail.Page!, id);
        var host = renderer.TakePageHost();

        Assert.Equal("Closed", Inside(host).OfType<TextBlock>().First(b => AutomationProperties.GetName(b) == "State").Text);
        Assert.DoesNotContain(Inside(host).OfType<Button>(), b => (AutomationProperties.GetName(b) ?? "").StartsWith("Duplicate of", StringComparison.Ordinal));
    });
}
