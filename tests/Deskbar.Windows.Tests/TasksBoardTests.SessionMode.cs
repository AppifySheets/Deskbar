using System.Windows;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// Deskbar task 423db406: the session's permission mode on a task page (TasksWindow.SessionMode.cs), on the board's rig with a
// fake transcript. What the pill says comes from the app's ClaudeTaskActions.ModeOf, a seam here. Task afeee4ef made the line
// under the box a pill on the tick's row, at its right end.
public partial class TasksBoardTests
{
    // A board whose task's session runs (Idle), with the mode seams given.
    static Board BuildWithMode(FakeTranscript fake, Func<TaskItem, string, Maybe<SessionMode>, SessionModeView?> modeOf,
        Func<TaskItem, string, SessionMode, Result>? switchMode = null)
    {
        var t = Build(width: 460, transcriptOf: TranscriptPath,
            sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray(),
            sessionModeOf: modeOf, switchMode: switchMode ?? ((_, _, _) => Result.Success()));
        t.Window.TranscriptInline = true;
        t.Window.TranscriptTimer = t.Timers.Start;
        t.Window.TranscriptReader = () => fake.Read;
        return t;
    }

    static string? ModeWords(TasksWindow window) =>
        window.ModeLineShown is { Visibility: Visibility.Visible } && window.ModeTextShown is { } text ? text.Text : null;

    static bool CaretShown(TasksWindow window) => window.ModeCaretShown is { Visibility: Visibility.Visible };

    [Fact]
    public void A_running_sessions_page_shows_its_mode_in_a_pill_and_its_menu_switches_it() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript { Progress = ChatProgress.None with { Mode = SessionMode.Auto } };
        fake.Add(ClaudeSaid("Hello", 1));
        var asked = new List<(string Session, Maybe<SessionMode> FromTranscript)>();
        var switched = new List<(string Session, SessionMode Mode)>();
        using var t = BuildWithMode(fake,
            (_, session, fromTranscript) =>
            {
                asked.Add((session, fromTranscript));
                return fromTranscript.Map(mode => new SessionModeView(mode, Maybe<string>.None, Maybe<SessionMode>.None)).GetValueOrDefault();
            },
            (_, session, mode) =>
            {
                switched.Add((session, mode));
                return Result.Success();
            });
        var id = SessionTask(t);
        t.Controller.Show();
        ChooseInbox(t);

        t.Controller.ShowTask(id);
        PumpUntil(t.Window, () => ModeWords(t.Window) is not null);

        // The mode's name as the pill's words, read from the transcript's word while no hook has spoken; the caret says a click
        // opens the menu.
        Assert.Equal("Auto", ModeWords(t.Window));
        Assert.True(CaretShown(t.Window));
        Assert.Contains(asked, a => a.Session == "s1" && a.FromTranscript == SessionMode.Auto);
        // The pill wears its mode's own picture, and no two modes share one.
        Assert.Same(TasksWindow.ModeIcon(SessionMode.Auto), t.Window.ModeIconShown);
        Assert.Equal(6, Enum.GetValues<SessionMode>().Select(TasksWindow.ModeIcon).Distinct().Count());

        // The menu: the five modes of the cycle, each with its picture, the one in force ticked; a pick goes to the switch.
        var menu = t.Window.OpenModeMenu(id, "s1", SessionMode.Auto);
        var items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(["Manual", "Accept edits", "Plan", "Auto", "Bypass permissions"],
            items.Select(item => System.Windows.Automation.AutomationProperties.GetName(item)));
        Assert.Equal(SessionModes.Offered.Select(TasksWindow.ModeIcon),
            items.Select(item => ((Panel)item.Header).Children.OfType<System.Windows.Shapes.Path>().First().Data));
        // The tick is the row's own, at its right end, shown on the mode in force only and keeping its place on the others;
        // the theme's tick, which stands at the left, is not used.
        var ticks = items.Select(item => ((Panel)item.Header).Children.OfType<System.Windows.Shapes.Path>().Last()).ToList();
        Assert.All(ticks, tick => Assert.Equal(TasksWindow.ModeTickTag, tick.Tag));
        Assert.Equal([Visibility.Hidden, Visibility.Hidden, Visibility.Hidden, Visibility.Visible, Visibility.Hidden],
            ticks.Select(tick => tick.Visibility));
        Assert.All(ticks, tick => Assert.Equal(2, Grid.GetColumn(tick)));
        Assert.All(items, item => Assert.False(item.IsChecked || item.IsCheckable));
        // The panel's own sheet behind it, not the theme's grey.
        Assert.Same(InboxLook.Sheet, menu.Background);
        // On that dark sheet every word wears the panel's ink, also when Windows is in light mode and the theme's ink is dark.
        Assert.All(items, item => Assert.All(((Panel)item.Header).Children.OfType<Panel>().Single().Children.OfType<TextBlock>(),
            words => Assert.Contains(words.Foreground, new[] { InboxLook.Ink, InboxLook.Ink3 })));
        // A screen reader hears which mode is the current one.
        Assert.Equal(["", "", "", "Current", ""], items.Select(item => System.Windows.Automation.AutomationProperties.GetItemStatus(item)));
        items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.IsOpen = false;
        PumpUntil(t.Window, () => switched.Count > 0);
        Assert.Equal([("s1", SessionMode.Plan)], switched);
    });

    // Where Deskbar cannot switch (a VS Code session, an open terminal window), the pill has no caret and its tooltip says why.
    [Fact]
    public void A_session_Deskbar_cannot_switch_shows_why_and_a_task_without_a_mode_shows_no_pill() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript();
        fake.Add(ClaudeSaid("Hello", 1));
        var known = true;
        using var t = BuildWithMode(fake, (_, _, _) => known
            ? new SessionModeView(SessionMode.Manual, ClaudeTaskActions.ModeInTerminal, Maybe<SessionMode>.None)
            : null);
        var id = SessionTask(t);
        t.Controller.Show();
        ChooseInbox(t);

        t.Controller.ShowTask(id);
        PumpUntil(t.Window, () => ModeWords(t.Window) is not null);
        Assert.Equal("Manual", ModeWords(t.Window));
        Assert.False(CaretShown(t.Window));
        Assert.Contains(ClaudeTaskActions.ModeInTerminal, (string)t.Window.ModeLineShown!.ToolTip);
        Assert.Equal(System.Windows.Input.Cursors.Arrow, t.Window.ModeLineShown.Cursor);

        // No mode known: the pill steps aside at the next view the board hands the window.
        known = false;
        t.Controller.Refresh();
        Assert.Null(ModeWords(t.Window));
    });

    // A board whose page shows the pill for `mode`, drawn and laid out at `width`.
    static (Board T, Guid Id) PageWithPill(FakeTranscript fake, SessionMode mode, double width)
    {
        var t = Build(width: width, transcriptOf: TranscriptPath,
            sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray(),
            sessionModeOf: (_, _, _) => new SessionModeView(mode, Maybe<string>.None, Maybe<SessionMode>.None),
            switchMode: (_, _, _) => Result.Success(),
            // The tick needs a stop wired (TasksWindow.StopTickRow shows it only then); the pill stands on its row.
            stopClaude: _ => Result.Success());
        t.Window.TranscriptInline = true;
        t.Window.TranscriptTimer = t.Timers.Start;
        t.Window.TranscriptReader = () => fake.Read;
        var id = SessionTask(t);
        t.Controller.Show();
        ChooseInbox(t);
        t.Controller.ShowTask(id);
        PumpUntil(t.Window, () => ModeWords(t.Window) is not null);
        t.Window.UpdateLayout();
        return (t, id);
    }

    // Task afeee4ef: the pill stands on the tick's row, at its right end, its right edge on the comment field's.
    [Fact]
    public void The_pill_stands_on_the_ticks_row_at_its_right_end() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript();
        fake.Add(ClaudeSaid("Hello", 1));
        var (t, _) = PageWithPill(fake, SessionMode.Auto, 460);
        using var board = t;
        var page = (UIElement)t.Window.InboxPageContent!;
        var frame = DockedBoxFrame(t);
        var tick = ButtonNamed(frame, TasksWindow.StopAndSendText);
        var pill = t.Window.ModeLineShown!;
        var field = Inside(frame).OfType<Border>().First(b => b.CornerRadius.TopLeft == 15);

        var (tickAt, pillAt, fieldAt) = (PlaceIn(tick, page), PlaceIn(pill, page), PlaceIn(field, page));
        // On one row: the two overlap vertically (their centres are within a DIP of each other, the 2 DIP margin both carry).
        Assert.True(pillAt.Y < tickAt.Y + tick.ActualHeight && tickAt.Y < pillAt.Y + pill.ActualHeight);
        Assert.Equal(tickAt.Y + tick.ActualHeight / 2, pillAt.Y + pill.ActualHeight / 2, 1);
        // Right of the tick, and its right edge on the comment field's.
        Assert.True(pillAt.X >= tickAt.X + tick.ActualWidth);
        Assert.Equal(fieldAt.X + field.ActualWidth, pillAt.X + pill.ActualWidth, 1);
        // The mode costs no row of its own: the foot row is as tall as the tick's or the pill's, whichever is taller.
        var foot = (CommentFootRow)pill.Parent;
        Assert.True(foot.OnOneRow);
        Assert.True(foot.ActualHeight <= Math.Max(tick.ActualHeight, pill.ActualHeight) + tick.Margin.Top + 1);
        // Drawn in the app's own face, at the size Claude Code's VS Code panel writes its mode in, not in the terminal's.
        Assert.Equal(13, t.Window.ModeTextShown!.FontSize);
        Assert.NotEqual("Cascadia Mono", t.Window.ModeTextShown.FontFamily.Source.Split(',')[0]);
    });

    // At the panel's narrowest the tick and "Bypass permissions" do not fit side by side: the pill takes the row under the tick,
    // still at the right end, its words whole.
    [Fact]
    public void At_the_narrowest_width_the_widest_pill_takes_the_row_under_the_tick_with_its_words_whole() => StaThread.Run(() =>
    {
        var fake = new FakeTranscript();
        fake.Add(ClaudeSaid("Hello", 1));
        var (t, _) = PageWithPill(fake, SessionMode.Bypass, 360);
        using var board = t;
        var page = (UIElement)t.Window.InboxPageContent!;
        var frame = DockedBoxFrame(t);
        var tick = ButtonNamed(frame, TasksWindow.StopAndSendText);
        var pill = t.Window.ModeLineShown!;
        var field = Inside(frame).OfType<Border>().First(b => b.CornerRadius.TopLeft == 15);

        Assert.Equal("Bypass permissions", ModeWords(t.Window));
        var (tickAt, pillAt, fieldAt) = (PlaceIn(tick, page), PlaceIn(pill, page), PlaceIn(field, page));
        Assert.False(((CommentFootRow)pill.Parent).OnOneRow);
        Assert.True(pillAt.Y >= tickAt.Y + tick.ActualHeight - 1);
        Assert.Equal(fieldAt.X + field.ActualWidth, pillAt.X + pill.ActualWidth, 1);
        // Not trimmed: the words have the width they ask for.
        var words = t.Window.ModeTextShown!;
        var shown = words.ActualWidth;
        words.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        // DesiredSize counts the words' left margin, ActualWidth does not.
        var wanted = words.DesiredSize.Width - words.Margin.Left - words.Margin.Right;
        Assert.True(shown >= wanted - 0.5, $"words shown {shown} DIP, wanted {wanted}");
    });

    // No pill on a page that follows no session: the foot row holds the tick alone, as the tick stood alone before.
    [Fact]
    public void A_page_with_no_pill_keeps_the_tick_alone_in_its_foot_row() => StaThread.Run(() =>
    {
        using var t = Build(width: 460,
            sessionsOf: task => task.Sessions.Select(s => new SessionView(s.Id, s.Joined, SessionState.Idle)).ToArray(),
            stopClaude: _ => Result.Success());
        PageTaskWithLongChat(t);
        var tick = ButtonNamed(DockedBoxFrame(t), TasksWindow.StopAndSendText);

        var foot = Assert.IsType<CommentFootRow>(tick.Parent);
        Assert.Single(foot.Children);
        Assert.Equal(tick.ActualHeight + tick.Margin.Top, foot.ActualHeight, 1);
    });
}
