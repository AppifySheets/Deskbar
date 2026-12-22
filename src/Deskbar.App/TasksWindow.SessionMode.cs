using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE SESSION'S PERMISSION MODE, A PILL ON THE COMMENT BOX'S TICK ROW (Deskbar task 423db406; the owner: "print session mode as
// with terminal/vscode and allow switching, auto, manual, bypass, etc."; task afeee4ef, 2026-12-08, changed its look and place).
//
//   Stop Claude's turn and send now                                   [ (bolt) Auto ▾ ]
//
// THE FIRST LOOK (task 423db406; look A of the first mockup, picked on 2026-12-07) was the terminal's own footer line, in its
// own glyphs and words ("⏵⏵ auto mode on · change ▾", in Cascadia Mono), on a row of its own under the tick. A user reported it
// on 2026-12-08: "this button 'auto mode', it looks ugly and out of place". It was the only text on the page in a terminal font,
// it took a row of its own, and it began at the far left edge while the tick above it is indented under the comment field. The
// user picked a new look from a mockup: a small pill at the right end of the tick's row,
// in the app's own face. Same menu, same behaviour, one row less.
//
// WHAT THE PILL HOLDS, left to right: the mode's picture, the mode's name as the menu has it (SessionModes.Pill: "Auto", "Accept edits",
// "Switching to plan…"; the first builds said "Auto mode", and the user: "just Auto should be enought like in vs code"), and a caret while a click opens the menu. The caret shows only where a click does something
// (SessionModeView.Switchable); a pill without it, with the arrow cursor, is how "a click does nothing here" shows. WHY it does
// nothing (a VS Code session, an open terminal window, a question waiting) is no longer part of the words: it is the pill's
// tooltip (ClaudeTaskActions.ModeInTerminal and the others), and a switch under way says so there too.
//
// EVERY MODE HAS A PICTURE OF ITS OWN (ModeIcon), on the pill and in the menu. The pill's first build drew the terminal's two
// marks itself (two arrowheads where Claude goes ahead, two bars where it stops), and the menu still wrote the terminal's ⏵⏵ and
// ⏸ glyphs, which its face draws small and far apart. The user, on that build, 2026-12-10, beside a screenshot of the mode menu
// in Claude Code's VS Code panel: "I dont like icons, change that icons to vs code icons". That menu has one picture per mode,
// and so has this one now: a raised hand (manual), code brackets (accept edits), a scroll (plan), a lightning bolt (auto), a
// route between two points (bypass permissions) and a struck circle (don't ask, shown but never offered). The same ideas as
// that panel's, drawn for Deskbar and not copied from it: line drawings on a 16 x 16 grid, stroked as the Claude spark is
// (TasksWindow.ClaudeSpark). Six shapes tell six modes apart where two marks told two kinds; a mode is still a shape and a word,
// never colour alone.
//
// THE WORDS ARE 13 DIP, the size that panel writes its mode in, and in the same face: Segoe UI is VS Code's face on Windows
// and this window's. The first build gave them the tick's 11; the user, the same day: "use same font as vs code also, this
// font on button looks ugly".
//
// WHERE IT SITS: at the right end of the tick's row, its right edge on the comment field's, in the comment box's foot row
// (CommentFootRow, which CommentBox always builds and registers per task in commentFeet; DockBottom puts the pill in it). When
// the tick and the pill do not fit on one row (the panel's narrowest width is 360 DIP; "Bypass permissions" is the widest pill) the
// pill takes a row of its own under the tick, still at the right end, its words uncut.
//
// A click opens the menu of modes (SessionModes.Offered: manual, accept edits, plan, auto, bypass permissions), each with a line
// on what it lets Claude do and the mode in force ticked; picking one switches the running session
// (TasksWindowActions.SwitchMode, ClaudeTaskActions.SwitchMode in the app, through a hidden `claude attach` that presses
// Shift+Tab). Each item wears its mode's picture (above), in the menu's own face.
//
// THE MENU'S LOOK (the user on the second build, 2026-12-10, beside that panel's menu: "vs code bar looks much cleaner than
// ours, maybe move this check sign on right side, and also background color does not match deskbar tasks bar itself"). The tick
// is drawn here, at the right end of the row of the mode in force, as that panel has it: the theme's own tick stands in a
// column at the left, before the pictures, and pushed all five rows in. The rows share one width for their words (a shared
// size scope on the menu), so the tick's column is one column down the menu. And the menu is filled with the panel's own
// sheet colour (InboxLook.Sheet) and edged with its line, not the theme's neutral grey, which stood out over the panel's blue.
//
// WHERE THE MODE COMES FROM: the session's hooks (TaskService.ModeOf), else the transcript's last word, read by the page's
// poll (ChatProgress.Mode). Neither draws the page: a hook's mode, or a switch starting or ending, pulses the board
// (ClaudeTaskActions.Changed), whose view reaches Present, which updates the pill in place (ShowModeLine) even when the
// page itself is unchanged and not drawn; the poll's word updates it the same way from ApplyTranscript. One pill per
// window, moved into each rebuilt page's foot row like the working line above the box (ProgressFor), so a redraw does not
// flicker it.
//
// Only for a page that follows a RUNNING session (ChatSourceKind.Live): an asleep session comes back in the user's own
// default mode, so the last mode it ran in would be a promise nothing keeps.
public partial class TasksWindow
{
    /// <summary>The Tag of the mode pill, for the tests.</summary>
    internal const string ModeLineTag = "page-mode-line";

    // The size of the pill's words (see the header): the size Claude Code's VS Code panel writes its mode in.
    const double ModeTextSize = 13;

    // The modes' pictures (see the header), frozen (an unfrozen static takes thread affinity and throws): line drawings on a
    // 16 x 16 grid, stroked by ModePath. The hand is four fingers, each a round-topped column, and a thumb at the left; the
    // scroll a sheet with a roll at its top left and its foot and two lines of writing; the route two rings joined by a line
    // that turns twice, a diamond on its middle; the struck circle a ring with a stroke across it.
    static readonly Geometry HandIcon = FrozenShape(
        "M5.5,9.8 V3.6 a1,1 0 0 1 2,0 V7.4 M7.5,7.2 V2.6 a1,1 0 0 1 2,0 V7.2 M9.5,7.4 V3.4 a1,1 0 0 1 2,0 V8 "
        + "M11.5,8 V5.6 a1,1 0 0 1 2,0 V10 a4.5,4.5 0 0 1 -4.5,4.5 H8.4 c-1.4,0 -2.5,-0.6 -3.3,-1.7 L2.7,9.6 a1.05,1.05 0 0 1 1.7,-1.25 L5.5,9.8");
    static readonly Geometry CodeIcon = FrozenShape("M5.4,4.6 L2,8 L5.4,11.4 M10.6,4.6 L14,8 L10.6,11.4 M9.3,3 L6.7,13");
    static readonly Geometry ScrollIcon = FrozenShape(
        "M3.5,2.5 H11 a1.5,1.5 0 0 1 1.5,1.5 V10.5 M5,5.5 H2.9 a0.9,0.9 0 0 1 -0.9,-0.9 V4 a1.5,1.5 0 0 1 3,0 V12 a1.5,1.5 0 0 0 3,0 "
        + "V11.4 a0.9,0.9 0 0 1 0.9,-0.9 H13.1 a0.9,0.9 0 0 1 0.9,0.9 V12 a1.5,1.5 0 0 1 -1.5,1.5 H6.5 M7.3,5.4 H10.2 M7.3,7.7 H10.2");
    static readonly Geometry BoltIcon = FrozenShape("M9.2,1.8 L3.4,9.2 H7.6 L6.8,14.2 L12.6,6.8 H8.4 Z");
    static readonly Geometry RouteIcon = FrozenShape(
        "M2.5,3.6 a1.5,1.5 0 1 0 3,0 a1.5,1.5 0 1 0 -3,0 M10.5,12.4 a1.5,1.5 0 1 0 3,0 a1.5,1.5 0 1 0 -3,0 "
        + "M5.5,3.6 H11.2 a2.2,2.2 0 0 1 0,4.4 H9.7 M6.3,8 H4.8 a2.2,2.2 0 0 0 0,4.4 H10.5 M8,6.3 L9.7,8 L8,9.7 L6.3,8 Z");
    static readonly Geometry StruckIcon = FrozenShape("M2.5,8 a5.5,5.5 0 1 0 11,0 a5.5,5.5 0 1 0 -11,0 M4.1,4.1 L11.9,11.9");

    // The menu's tick, on the same grid and stroked as the pictures are.
    static readonly Geometry TickShape = FrozenShape("M3,8.4 L6.4,11.8 L13,4.6");

    /// <summary>The Tag of the tick a menu row holds, shown on the row of the mode in force. For the tests.</summary>
    internal const string ModeTickTag = "mode-tick";

    // The shared width of the menu rows' words (see the header).
    const string ModeWordsColumn = "ModeWords";

    // The pill's caret: a chevron, 8 x 6 DIP, drawn with a stroke.
    static readonly Geometry CaretShape = FrozenShape("M1,1.5 L4,4.5 L7,1.5");

    static Geometry FrozenShape(string data)
    {
        var shape = Geometry.Parse(data);
        shape.Freeze();
        return shape;
    }

    /// <summary>The picture of <paramref name="mode"/> (see the header). Internal for the tests.</summary>
    internal static Geometry ModeIcon(SessionMode mode) => mode switch
    {
        SessionMode.Manual => HandIcon,
        SessionMode.AcceptEdits => CodeIcon,
        SessionMode.Plan => ScrollIcon,
        SessionMode.Auto => BoltIcon,
        SessionMode.Bypass => RouteIcon,
        _ => StruckIcon,
    };

    // A mode's picture as an element: the 16 x 16 drawing, stroked 1.2 with round ends and joins and no fill. The menu shows it
    // at this size; the pill scales it to 14 (ModeLineFor).
    static System.Windows.Shapes.Path ModePath(Geometry? icon = null) => new()
    {
        Data = icon,
        Width = 16,
        Height = 16,
        Stroke = InboxLook.Ink2,
        StrokeThickness = 1.2,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // The pill the page's foot row holds, and its parts. Kept across redraws (see the header).
    Button? modeLine;
    TextBlock? modeText;
    System.Windows.Shapes.Path? modeMark;
    System.Windows.Shapes.Path? modeCaret;

    // The task whose page the pill belongs to now.
    Guid? modeLineTask;

    /// <summary>For the tests: the mode pill, null before a page with a running session has been drawn.</summary>
    internal Button? ModeLineShown => modeLine;

    /// <summary>For the tests: the pill's words.</summary>
    internal TextBlock? ModeTextShown => modeText;

    /// <summary>For the tests: the pill's caret, shown only where a click opens the menu.</summary>
    internal UIElement? ModeCaretShown => modeCaret;

    /// <summary>For the tests: the picture the pill wears now.</summary>
    internal Geometry? ModeIconShown => modeMark?.Data;

    // The pill for the page of `task`, when that page follows a session and the window can ask for its mode; null
    // otherwise. Returned collapsed while the mode is not known yet, so the poll's first read can show it in place. The caller
    // puts it in the page's foot row (DockBottom).
    UIElement? ModeLineFor(Guid task)
    {
        if (Actions?.SessionModeOf is null || transcript is not { Task: { } followed } || followed != task) return null;
        if (modeLine is null)
        {
            modeMark = ModePath();
            var picture = new Viewbox { Width = 14, Height = 14, Child = modeMark, VerticalAlignment = VerticalAlignment.Center };
            // The words take the column between the picture and the caret.
            modeText = new TextBlock
            {
                FontSize = ModeTextSize,
                Foreground = InboxLook.DoneInk,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 0, 0),
            };
            modeCaret = new System.Windows.Shapes.Path
            {
                Data = CaretShape,
                Width = 8,
                Height = 6,
                Stroke = InboxLook.Ink2,
                StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 0, 0),
            };
            var face = new Grid();
            face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            face.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            face.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(modeText, 1);
            Grid.SetColumn(modeCaret, 2);
            face.Children.Add(picture);
            face.Children.Add(modeText);
            face.Children.Add(modeCaret);
            modeLine = InboxButton(face, "Permission mode", OpenModeMenu, new Thickness(9, 2, 9, 3), InboxLook.Raised, 11, ignoredWhen: ClickIgnored);
            modeLine.Tag = ModeLineTag;
            // 2 DIP down, as the "Stop Claude's turn and send now" tick had beside it before it became a button in the
            // box (Deskbar task 7db38826).
            modeLine.Margin = new Thickness(0, 2, 0, 0);
        }
        if (modeLine.Parent is Panel old) old.Children.Remove(modeLine);
        modeLineTask = task;
        ShowModeLine();
        return modeLine;
    }

    // What the pill shows now: the session the page follows, if it runs, and its mode as the app sees it.
    (string SessionId, SessionModeView View)? ModeNow() =>
        modeLineTask is { } task && Actions?.SessionModeOf is { } of
        && transcript is { Task: { } followed, Source: { Kind: ChatSourceKind.Live, SessionId: { } session } } poll && followed == task
        && of(task, session, poll.Latest?.Progress.Mode ?? Maybe<SessionMode>.None) is { } view
            ? (session, view)
            : null;

    // The pill follows the mode now: hidden while none is known, its picture and words otherwise, a caret and a hand only where
    // a click switches, and in the tooltip why not where it does not.
    void ShowModeLine()
    {
        if (modeLine is null || modeText is null || modeMark is null || modeCaret is null) return;
        var now = ModeNow();
        modeLine.Visibility = now is null ? Visibility.Collapsed : Visibility.Visible;
        if (now is not { View: var view }) return;
        modeMark.Data = ModeIcon(view.Mode);
        modeText.Text = SessionModes.Pill(view);
        modeCaret.Visibility = view.Switchable ? Visibility.Visible : Visibility.Collapsed;
        modeLine.Cursor = view.Switchable ? Cursors.Hand : Cursors.Arrow;
        const string About = "Claude's permission mode in this session.";
        modeLine.ToolTip = view.Switchable
            ? $"{About} Click to change it, as Shift+Tab does in the terminal."
            : view.SwitchingTo.HasValue
                ? $"{About} Deskbar is switching it now."
                : $"{About} It cannot be changed from here: {view.Blocked.GetValueOrDefault("")}.";
        AutomationProperties.SetName(modeLine, $"Permission mode: {SessionModes.Name(view.Mode)}");
    }

    // The pill's click: the menu of modes, where the session can be switched from here; nothing otherwise (its tooltip says why).
    void OpenModeMenu()
    {
        if (ModeNow() is { View.Switchable: true } now && modeLineTask is { } task) OpenModeMenu(task, now.SessionId, now.View.Mode);
    }

    /// <summary>
    /// The menu of modes under the pill (see the header), the mode in force ticked and taking no click. Internal, and
    /// answering the menu, for the tests.
    /// </summary>
    internal ContextMenu OpenModeMenu(Guid task, string session, SessionMode current)
    {
        // The panel's own sheet and line, and one width for every row's words (see the header).
        var menu = new ContextMenu
        {
            PlacementTarget = modeLine,
            Placement = PlacementMode.Bottom,
            Background = InboxLook.Sheet,
            BorderBrush = InboxLook.StrongLine,
        };
        Grid.SetIsSharedSizeScope(menu, true);
        SessionModes.Offered.ToList().ForEach(mode =>
        {
            // Not IsChecked: the theme's tick would stand at the left (see the header). The row draws its own.
            var item = new MenuItem { Header = ModeItem(mode, ticked: mode == current) };
            AutomationProperties.SetName(item, SessionModes.Name(mode));
            // The drawn tick says nothing to a screen reader, so the row of the mode in force says it is the current one.
            if (mode == current) AutomationProperties.SetItemStatus(item, "Current");
            // Run once the menu has closed, so the redraw the switch causes is not held back by it (MustWait).
            if (mode != current)
                item.Click += (_, _) => Dispatcher.BeginInvoke(() => Actions?.SwitchMode?.Invoke(task, session, mode),
                    System.Windows.Threading.DispatcherPriority.Input);
            menu.Items.Add(item);
        });
        OpenMenu(menu);
        return menu;
    }

    // The name wears the panel's ink, not the theme's: the menu's fill is the panel's dark sheet whatever the Windows theme,
    // and the theme's own ink is near black in light mode.
    // One mode in the menu: its picture, its name with what it lets Claude do under it, and at the right end the tick, shown
    // on the mode in force and only keeping its place on the others.
    static UIElement ModeItem(SessionMode mode, bool ticked) => MenuRow(ModeIcon(mode), SessionModes.Name(mode), SessionModes.What(mode), ticked);

    // The row itself, shared with the model's menu (TasksWindow.SessionModel.cs), whose rows have no picture.
    static UIElement MenuRow(Geometry? icon, string name, string what, bool ticked)
    {
        var words = new StackPanel();
        words.Children.Add(new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, Foreground = InboxLook.Ink });
        words.Children.Add(new TextBlock { Text = what, FontSize = 11.5, Foreground = InboxLook.Ink3 });
        var tick = ModePath(TickShape);
        tick.Tag = ModeTickTag;
        tick.Stroke = InboxLook.Ink;
        tick.StrokeThickness = 1.5;
        tick.Margin = new Thickness(16, 0, 0, 0);
        tick.Visibility = ticked ? Visibility.Visible : Visibility.Hidden;
        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto, SharedSizeGroup = ModeWordsColumn });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(words, 1);
        Grid.SetColumn(tick, 2);
        if (icon is not null)
        {
            var picture = ModePath(icon);
            picture.Margin = new Thickness(0, 0, 9, 0);
            row.Children.Add(picture);
        }
        row.Children.Add(words);
        row.Children.Add(tick);
        return row;
    }
}
