using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// Task e89c5fa8 on a real page: the Chat | Terminal tabs (TasksWindow.Terminal.cs) and the working line docked above the
// comment box (ChatProgressPanel). All text is made up.
public partial class TasksBoardTests
{
    static IEnumerable<object> Under(object node) =>
        new[] { node }.Concat(node is DependencyObject d ? LogicalTreeHelper.GetChildren(d).Cast<object>().SelectMany(Under) : []);

    static Button? PageTab(Board t, string name) =>
        Under(t.Window).OfType<Button>().FirstOrDefault(b => AutomationProperties.GetName(b) == name);

    static void Press(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public void A_page_with_a_session_switches_between_the_chat_and_the_terminal() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript();
        fake.Add(ClaudeSaid("Looking at it", 1));
        fake.Add(StepsRun("r1", 2, new ChatStep("t1", StepKind.Run, "dotnet test", false, true, Moment(2))
        {
            Tool = "Bash", Detail = "dotnet test --filter Chat", Result = "Passed!", Output = "Build ok\nPassed!",
        }));
        using var t = BuildWithTranscript(fake);
        var id = SessionTask(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);

        Assert.NotNull(PageTab(t, "Chat"));
        Assert.False(t.Window.TerminalShown);
        Press(PageTab(t, "Terminal")!);

        Assert.True(t.Window.TerminalShown);
        var terminal = Assert.IsType<TerminalPanel>(t.Window.TerminalOf);
        var words = Under(terminal).OfType<TextBlock>().Select(b => string.Concat(b.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text)) + b.Text).ToList();
        Assert.Contains(words, w => w.Contains("Bash(dotnet test --filter Chat)"));
        Assert.Contains(words, w => w.Contains("└  Build ok"));
        Assert.Contains(words, w => w.Contains("Looking at it"));
        // The comment box stays under the terminal.
        Assert.NotNull(t.Window.CommentBoxOf(id));

        Press(PageTab(t, "Chat")!);
        Assert.False(t.Window.TerminalShown);
        Assert.NotNull(t.Window.StreamShown);
    });

    [Fact]
    public void A_page_with_no_session_has_no_tabs() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript();
        using var t = BuildWithTranscript(fake);
        var note = t.Tasks.AddNote("Book the dentist", Maybe<Guid>.None).Value.Id;
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(note);

        Assert.Null(PageTab(t, "Terminal"));
    });

    [Fact]
    public void A_turn_under_way_docks_the_working_line_above_the_comment_box() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript { Progress = new ChatProgress(true, Moment(0), 1200, [new PlanItem("Run the tests", PlanState.Active)]) };
        fake.Add(StepsRun("r1", 1, new ChatStep("t1", StepKind.Run, "dotnet test", false, false, Moment(1)) { Tool = "Bash" }));
        using var t = BuildWithTranscript(fake);
        var id = SessionTask(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);

        var progress = Assert.IsType<ChatProgressPanel>(t.Window.ProgressShown);
        Assert.Equal(Visibility.Visible, progress.Visibility);
        Assert.Contains("running Ran dotnet test", progress.WorkingWords);
        Assert.Equal("Claude's plan · 0 of 1 done", progress.PlanWords);
    });
}
