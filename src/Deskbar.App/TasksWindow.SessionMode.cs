using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE SESSION'S PERMISSION MODE UNDER THE COMMENT BOX (Deskbar task 423db406; the owner: "print session mode as with
// terminal/vscode and allow switching, auto, manual, bypass, etc."; look A of the mockup, picked on 2026-12-07).
//
//   ⏵⏵ auto mode on · change ▾
//
// The terminal's own footer line, in its own glyphs and words (SessionModes.Line), right under the box of a task's page
// whose session runs. A click opens the menu of modes (SessionModes.Offered: manual, accept edits, plan, auto, bypass
// permissions), each with a line on what it lets Claude do and the mode in force ticked; picking one switches the running
// session (TasksWindowActions.SwitchMode, ClaudeTaskActions.SwitchMode in the app, through a hidden `claude attach` that
// presses Shift+Tab). Where Deskbar cannot switch it, the line says why and where to do it instead ("in VS Code or a
// terminal: press Shift+Tab there"), and a click does nothing. A mode is a glyph and a word, never colour alone.
//
// WHERE THE MODE COMES FROM: the session's hooks (TaskService.ModeOf), else the transcript's last word, read by the page's
// poll (ChatProgress.Mode). Neither draws the page: a hook's mode, or a switch starting or ending, pulses the board
// (ClaudeTaskActions.Changed), whose view reaches Present, which updates the line in place (ShowModeLine) even when the
// page itself is unchanged and not drawn; the poll's word updates it the same way from ApplyTranscript. One line per
// window, moved into each rebuilt page like the working line above the box (ProgressFor), so a redraw does not flicker it.
//
// Only for a page that follows a RUNNING session (ChatSourceKind.Live): an asleep session comes back in the user's own
// default mode, so the last mode it ran in would be a promise nothing keeps.
public partial class TasksWindow
{
    /// <summary>The Tag of the mode line, for the tests.</summary>
    internal const string ModeLineTag = "page-mode-line";

    // The terminal's face, so the line reads as the terminal's footer does; Segoe UI Symbol behind it for ⏸ and ⏵.
    static readonly FontFamily ModeFont = new("Cascadia Mono, Consolas, Segoe UI Symbol");

    // The line the page docks, and the words inside it. Kept across redraws (see the header).
    Button? modeLine;
    TextBlock? modeText;

    // The task whose page the line belongs to now.
    Guid? modeLineTask;

    /// <summary>For the tests: the mode line, null before a page with a running session has been drawn.</summary>
    internal Button? ModeLineShown => modeLine;

    // The line for the page of `task`, when that page follows a session and the window can ask for its mode; null
    // otherwise. Returned collapsed while the mode is not known yet, so the poll's first read can show it in place.
    UIElement? ModeLineFor(Guid task)
    {
        if (Actions?.SessionModeOf is null || transcript is not { Task: { } followed } || followed != task) return null;
        if (modeLine is null)
        {
            modeText = new TextBlock { FontFamily = ModeFont, FontSize = 12, Foreground = InboxLook.Ink2, TextTrimming = TextTrimming.CharacterEllipsis };
            modeLine = Flat(modeText, "Permission mode", OpenModeMenu, new Thickness(4, 1, 4, 1), ClickIgnored);
            modeLine.Tag = ModeLineTag;
            modeLine.Background = Brushes.Transparent;
            modeLine.HorizontalAlignment = HorizontalAlignment.Left;
            modeLine.Margin = new Thickness(0, 4, 0, 0);
        }
        if (modeLine.Parent is Panel old) old.Children.Remove(modeLine);
        modeLineTask = task;
        ShowModeLine();
        return modeLine;
    }

    // What the line shows now: the session the page follows, if it runs, and its mode as the app sees it.
    (string SessionId, SessionModeView View)? ModeNow() =>
        modeLineTask is { } task && Actions?.SessionModeOf is { } of
        && transcript is { Task: { } followed, Source: { Kind: ChatSourceKind.Live, SessionId: { } session } } poll && followed == task
        && of(task, session, poll.Latest?.Progress.Mode ?? Maybe<SessionMode>.None) is { } view
            ? (session, view)
            : null;

    // The line follows the mode now: hidden while none is known, its words otherwise, a hand only where a click switches.
    void ShowModeLine()
    {
        if (modeLine is null || modeText is null) return;
        var now = ModeNow();
        modeLine.Visibility = now is null ? Visibility.Collapsed : Visibility.Visible;
        if (now is not { View: var view }) return;
        modeText.Text = SessionModes.Line(view);
        modeLine.Cursor = view.Switchable ? Cursors.Hand : Cursors.Arrow;
        modeLine.ToolTip = view.Switchable
            ? "Claude's permission mode in this session. Click to change it, as Shift+Tab does in the terminal."
            : "Claude's permission mode in this session.";
        AutomationProperties.SetName(modeLine, $"Permission mode: {SessionModes.Name(view.Mode)}");
    }

    // The line's click: the menu of modes, where the session can be switched from here; nothing otherwise (the line says why).
    void OpenModeMenu()
    {
        if (ModeNow() is { View.Switchable: true } now && modeLineTask is { } task) OpenModeMenu(task, now.SessionId, now.View.Mode);
    }

    /// <summary>
    /// The menu of modes under the line (see the header), the mode in force ticked and taking no click. Internal, and
    /// answering the menu, for the tests.
    /// </summary>
    internal ContextMenu OpenModeMenu(Guid task, string session, SessionMode current)
    {
        var menu = new ContextMenu { PlacementTarget = modeLine, Placement = PlacementMode.Bottom };
        SessionModes.Offered.ToList().ForEach(mode =>
        {
            var item = new MenuItem { Header = ModeItem(mode), IsChecked = mode == current };
            AutomationProperties.SetName(item, SessionModes.Name(mode));
            // Run once the menu has closed, so the redraw the switch causes is not held back by it (MustWait).
            if (mode != current)
                item.Click += (_, _) => Dispatcher.BeginInvoke(() => Actions?.SwitchMode?.Invoke(task, session, mode),
                    System.Windows.Threading.DispatcherPriority.Input);
            menu.Items.Add(item);
        });
        OpenMenu(menu);
        return menu;
    }

    // One mode in the menu: its glyph in the terminal's face, its name, and under it what it lets Claude do.
    static UIElement ModeItem(SessionMode mode)
    {
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = SessionModes.Name(mode), FontWeight = FontWeights.SemiBold });
        words.Children.Add(new TextBlock { Text = SessionModes.What(mode), FontSize = 11.5, Foreground = InboxLook.Ink3 });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(new TextBlock { Text = SessionModes.Glyph(mode), FontFamily = ModeFont, Width = 24, Foreground = InboxLook.Ink2 });
        row.Children.Add(words);
        return row;
    }
}
