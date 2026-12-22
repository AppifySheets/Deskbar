using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// Deskbar task 86347515: the session's model on a task page (TasksWindow.SessionModel.cs), on the board's rig with a fake
// transcript. What the pill says comes from the app's ClaudeTaskActions.ModelOf, a seam here.
public partial class TasksBoardTests
{
    static Board BuildWithModel(FakeTranscript fake, SessionState state, Func<Maybe<string>, SessionModelView?> modelOf,
        Func<TaskItem, string, ModelChoice, Result>? switchModel = null)
    {
        var t = Build(width: 460, transcriptOf: TranscriptPath,
            sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, state)).ToArray(),
            // The mode's pill beside it, so the two are seen to share the row.
            sessionModeOf: (_, _, _) => new SessionModeView(SessionMode.Auto, Maybe<string>.None, Maybe<SessionMode>.None),
            sessionModelOf: (_, _, fromTranscript) => modelOf(fromTranscript), switchModel: switchModel ?? ((_, _, _) => Result.Success()));
        t.Window.TranscriptInline = true;
        t.Window.TranscriptTimer = t.Timers.Start;
        t.Window.TranscriptReader = () => fake.Read;
        return t;
    }

    static string? ModelWords(TasksWindow window) =>
        window.ModelLineShown is { Visibility: Visibility.Visible } && window.ModelTextShown is { } text ? text.Text : null;

    [Fact]
    public void A_sessions_page_shows_its_model_beside_the_mode_and_its_menu_changes_it() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript { Progress = ChatProgress.None with { Model = "Opus 5.6" } };
        fake.Add(ClaudeSaid("Hello", 1));
        var switched = new List<(string Session, string Alias)>();
        using var t = BuildWithModel(fake, SessionState.Idle,
            name => name.Map(n => new SessionModelView(n, Maybe<string>.None, Maybe<string>.None)).GetValueOrDefault(),
            (_, session, model) =>
            {
                switched.Add((session, model.Alias));
                return Result.Success();
            });
        var id = SessionTask(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        PumpUntil(t.Window, () => ModelWords(t.Window) is not null);

        Assert.Equal("Opus 5.6", ModelWords(t.Window));
        Assert.Equal(Visibility.Visible, t.Window.ModelCaretShown!.Visibility);
        // The model first and the mode second in the foot row, which puts them at its left and right ends.
        Assert.Equal([t.Window.ModelLineShown!, t.Window.ModeLineShown!], ((Panel)t.Window.ModelLineShown!.Parent).Children.Cast<UIElement>());

        var menu = t.Window.OpenModelMenu(id, "s1", "Opus 5.6");
        var items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(["Opus", "Fable", "Sonnet", "Haiku"], items.Select(AutomationProperties.GetName));
        Assert.Equal(["Current", "", "", ""], items.Select(AutomationProperties.GetItemStatus));
        items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.IsOpen = false;
        PumpUntil(t.Window, () => switched.Count > 0);
        Assert.Equal([("s1", "sonnet")], switched);

        // The page drawn again keeps both pills, once each.
        t.Controller.Refresh();
        Assert.Equal([t.Window.ModelLineShown!, t.Window.ModeLineShown!], ((Panel)t.Window.ModelLineShown!.Parent).Children.Cast<UIElement>());
    });

    // Where the model cannot be changed the pill still names it, with no caret and the reason in its tooltip.
    [Fact]
    public void A_model_that_cannot_be_changed_is_still_named_with_the_reason() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript { Progress = ChatProgress.None with { Model = "Opus 5.5" } };
        fake.Add(ClaudeSaid("Hello", 1));
        using var t = BuildWithModel(fake, SessionState.Idle,
            name => name.Map(n => new SessionModelView(n, ClaudeTaskActions.ModelAsleep, Maybe<string>.None)).GetValueOrDefault());
        var id = SessionTask(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        PumpUntil(t.Window, () => ModelWords(t.Window) is not null);

        Assert.Equal("Opus 5.5", ModelWords(t.Window));
        Assert.Equal(Visibility.Collapsed, t.Window.ModelCaretShown!.Visibility);
        Assert.Contains(ClaudeTaskActions.ModelAsleep, (string)t.Window.ModelLineShown!.ToolTip);
    });
}
