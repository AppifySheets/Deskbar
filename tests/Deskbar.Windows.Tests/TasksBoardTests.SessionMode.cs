using System.Windows;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// Deskbar task 423db406: the session's permission mode under a task page's comment box (TasksWindow.SessionMode.cs), on the
// board's rig with a fake transcript. What the line says comes from the app's ClaudeTaskActions.ModeOf, a seam here.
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
        window.ModeLineShown is { Visibility: Visibility.Visible, Content: TextBlock text } ? text.Text : null;

    [Fact]
    public void A_running_sessions_page_shows_its_mode_under_the_box_and_its_menu_switches_it() => StaThread.Run(() =>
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

        // The terminal's footer, under the box, read from the transcript's word while no hook has spoken.
        Assert.Equal("⏵⏵ auto mode on · change ▾", ModeWords(t.Window));
        Assert.Contains(asked, a => a.Session == "s1" && a.FromTranscript == SessionMode.Auto);

        // The menu: the five modes of the cycle, the one in force ticked; a pick goes to the switch.
        var menu = t.Window.OpenModeMenu(id, "s1", SessionMode.Auto);
        var items = menu.Items.OfType<MenuItem>().ToList();
        Assert.Equal(["Manual", "Accept edits", "Plan", "Auto", "Bypass permissions"],
            items.Select(item => System.Windows.Automation.AutomationProperties.GetName(item)));
        Assert.True(items[3].IsChecked);
        items[2].RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        menu.IsOpen = false;
        PumpUntil(t.Window, () => switched.Count > 0);
        Assert.Equal([("s1", SessionMode.Plan)], switched);
    });

    // Where Deskbar cannot switch (a VS Code session, an open terminal window), the line says why and has no menu to open.
    [Fact]
    public void A_session_Deskbar_cannot_switch_shows_why_and_a_task_without_a_mode_shows_no_line() => StaThread.Run(() =>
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
        Assert.Equal("⏸ manual mode on · " + ClaudeTaskActions.ModeInTerminal, ModeWords(t.Window));

        // No mode known: the line steps aside at the next view the board hands the window.
        known = false;
        t.Controller.Refresh();
        Assert.Null(ModeWords(t.Window));
    });
}
