using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Deskbar.Core.Overview;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A SESSION ASKING FOR YOU, DRAWN. Petre: "i also want to tell claude through the deskbar that if it needs attention, it
// should alert the deskbar, which should alert me by having that bar on the deskbar blink", "and the app itself should
// also glow, most likely vscode", then "c" from the mockup of three blinks: the workspace's NAME and its colour RAIL
// flash orange, and the session's icon glows orange with them. Not the ring (the amber hover ring's shape) and not a
// filled row.
//
// Orange is the attention dot's colour (AttentionDot), so the bar keeps one colour for "something here wants you".
//
// A window whose TASKBAR BUTTON flashed (the attention dot, WindowRow.WantsAttention) glows the same way. Petre, of
// Teams with a dot next to a glowing VS Code: "does it make sense to do the same for apps that have a golden dot",
// "have them do the same kind of glow". The ICON only: the name and rail stay a session's, because Teams flashes
// for every chat message and a row that blinked for each one would drown out the session that is stuck waiting.
//
// Two brushes, one per bar, animated together at 1.2 s a cycle:
//
//   AskingPulse     orange, its opacity running 1 -> 0.15 -> 1. Laid OVER the rail, so the rail alternates between
//                   orange and its own colour, and used as the asking icon's ring and glow.
//   AskingCaption   the caption's colour running orange -> the resting caption white -> orange.
//
// Shared rather than one animation per element, so every blinking thing on the bar keeps one rhythm, and a rebuild,
// which replaces every element, never restarts it. Per BAR rather than static because an animated brush cannot be
// frozen, and an unfrozen one belongs to the thread that made it (the tests build each bar on its own STA thread).
//
// Running only while some row is asking (SyncAsking, at the end of every rebuild): an animation clock ticks every
// frame whether or not anything draws with it, and the bar is on screen all day.
public partial class FloatingBar
{
    internal static readonly Color AskingOrange = Theme.Paint(Color.FromRgb(0xFF, 0xA7, 0x26));
    static readonly Duration AskingHalfCycle = new(TimeSpan.FromMilliseconds(600));

    SolidColorBrush? askingPulse, askingCaption;
    bool askingRunning;

    internal SolidColorBrush AskingPulse => askingPulse ??= new SolidColorBrush(AskingOrange);

    internal SolidColorBrush AskingCaption => askingCaption ??= new SolidColorBrush(AskingOrange);

    // Whether the animation is running, for the tests.
    internal bool AskingAnimated => askingRunning;

    // Whether a window's icon glows: its session asked for you, or its taskbar button flashed and you have not looked
    // at it since. Both clear when you activate the window.
    //
    // And the manager's window while the manager has a question open for you (task f171bca6, Petre picked "glow when it
    // asks"): the manager line on the bar and in the panel is the question, and its window's icon glows with it, as an
    // asking task's session does. Unlike a task's ask, activating the window does not clear it: the question is
    // answered by replying to it, which clears the line (ManagerQuestion.AfterPrompt), and the glow with it. The same line
    // carries the manager's unread answer to the user's message (task 2c5de076), and that one does go when the window is
    // activated (ManagerQuestion.Seen, wired in the App), since looking at the window is reading the answer.
    //
    // And a task window while its task waits on the user (task 65ddc874, Petre: "blink these windows as did vscode for a
    // question or waiting on me"): the board decides (TasksBoard.WindowGlow.cs, until the window is looked at or the task
    // stops waiting) and asks for a rebuild when its answer changes.
    internal bool Glows(WindowRow row) =>
        row.Asks || row.WantsAttention || (ManagerAsks?.Invoke() is not null && IsManagerWindow(row))
        || TaskWindowAsks?.Invoke(row.Window.Handle.Value) == true;

    /// <summary>
    /// Whether a window is a task window whose task waits on the user and has not been looked at since (task 65ddc874,
    /// TasksBoard.WindowAsks). None in the tests and before the board exists: no task window glows then.
    /// </summary>
    internal Func<nint, bool>? TaskWindowAsks { get; init; }

    // Whether a row is the manager's window (ManagerSession.IsWindow: the one rule the icon, ring, glow and pin share).
    internal static bool IsManagerWindow(WindowRow row) => ManagerSession.IsWindow(row.Window.ProcessPath, row.Window.Title);

    // Called with each fresh overview: start the two animations when the first row asks or icon glows, stop them when
    // the last one stops. Stopping leaves both brushes at their base values, which nothing draws with by then.
    //
    // Every window the bar can draw counts, pinned ones and those on unnamed desktops included, because a flashed
    // window can be any of them; a session's ask only ever lands on a workspace's row.
    void SyncAsking(Core.Overview.Overview overview) =>
        RunAsking(overview.Workspaces.Any(g => g.WantsAttention || g.Running.Any(Glows))
            || overview.Pinned.Any(Glows)
            || overview.OtherDesktops.Any(d => d.Windows.Any(Glows)));

    // Starts or stops the shared pulse; does nothing when it is already in the state asked for.
    void RunAsking(bool any)
    {
        if (any == askingRunning) return;
        askingRunning = any;

        if (any)
        {
            AskingPulse.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(1, 0.15, AskingHalfCycle)
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
            var resting = ((SolidColorBrush)RestingRowForeground).Color;
            AskingCaption.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(AskingOrange, resting, AskingHalfCycle)
                { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            AskingPulse.BeginAnimation(Brush.OpacityProperty, null);
            AskingCaption.BeginAnimation(SolidColorBrush.ColorProperty, null);
        }
    }

    // The orange layer over a row's rail, the same size and shape as the rail itself so it reads as the rail changing
    // colour. Not hit-testable: the rail is part of the row's click target and this must not take that away.
    UIElement AskingRail(FrameworkElement rail) => new System.Windows.Controls.Border
    {
        Width = rail.Width,
        Background = AskingPulse,
        HorizontalAlignment = rail.HorizontalAlignment,
        VerticalAlignment = rail.VerticalAlignment,
        Margin = rail.Margin,
        CornerRadius = rail is System.Windows.Controls.Border b ? b.CornerRadius : default,
        IsHitTestVisible = false,
    };
}
