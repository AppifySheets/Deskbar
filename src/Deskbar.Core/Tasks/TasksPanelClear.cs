using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// WHERE A WINDOW UNDER THE TASKS PANEL GOES (task cafaae24, "tasks should reclaim space from other windows").
//
// The panel registers an app bar, and the shell resizes MAXIMIZED windows to the new work area, but it leaves a restored
// window exactly where it was, with its edge under the panel: the strip set measured the same for its top band
// (StripPlan.Clear, probe notes 2026-11-19, section 1), and Petre's screenshot showed a terminal's lines cut off by the
// panel. So the panel moves such windows out of its strip itself, once, when it takes the strip (TasksPanel.Dock).
//
// THE RULE. A window counts when its centre is on the panel's screen (a window centred on another screen is that screen's
// business), it overlaps the panel's strip vertically, and it reaches under the strip by more than `tolerancePx`, which is
// there for Windows' invisible resize border: a window placed flush against the panel reaches a few pixels under it
// without anything of it being covered. Such a window moves sideways, away from the panel, by exactly what was under it,
// size kept, because shrinking a window is a bigger change than moving it. Only when the far edge of the work area stops
// it (a window as wide as the screen, like the screenshot's terminal) does it stop there and end at the panel's edge,
// narrower. A window whose far edge already reaches past the work area's (its own invisible border, or placed there by
// hand) keeps that edge; it is never pulled further in than the panel requires.
//
// All in physical pixels, like the shell's rectangles. `workArea` supplies only the FAR edge, the side away from the
// panel, which the panel's own registration does not move, so a work area read a moment before the shell has caught up
// still answers it right; an empty one (the screen cannot be read right now) falls back to the screen's edge.
//
// TWO THINGS IT NEVER DOES (task d5bcab67). On 2026-12-19 at 22:53 the shell granted the panel, for one dock, a strip at
// -686..992 on a screen spanning 0..3840: partly OFF its screen. Cleared against that strip, ten windows were "moved" to
// rectangles whose right edge (-686) lay left of their left edge (0); Windows clamped each to its minimum, and an
// Explorer Run box was left 4 px wide on the screen. The next morning that invisible sliver kept the screen from
// counting as empty, and a new Edge window went beside a tile on the other screen. So:
//   - a strip that does not lie inside its screen is the shell's mistake, and nothing is cleared for it;
//   - a window is never NARROWED below MinimumWidthPx: when that is all the room left, it stays where it is. A window
//     already narrower than that still slides off whole, since sliding keeps its width (review: a 150 px tool window).
//
// StripOnScreen is public so TasksPanel.ClearUnder can refuse the strip BEFORE it records it as cleared: otherwise, for
// a left-edge panel, a bad strip such as -686..992 would contain the right one (0..690) that follows, and the windows
// under the right one would never be cleared.
//
// Which windows to ask about at all (restored: not minimized, maximized, snapped or in a tile) is the caller's, for the
// reasons ScreenStrips.ClearUnder gives.
public static class TasksPanelClear
{
    // The narrowest a window is made; below this the window is left under the panel instead (see above).
    public const int MinimumWidthPx = 200;

    public static WindowRect? Clear(WindowRect window, PanelEdge edge, WindowRect screen, WindowRect strip, WindowRect workArea, int tolerancePx)
    {
        if (!StripOnScreen(screen, strip)) return null;

        var centreX = window.Left + window.Width / 2;
        var centreY = window.Top + window.Height / 2;
        var onScreen = centreX >= screen.Left && centreX < screen.Right && centreY >= screen.Top && centreY < screen.Bottom;
        var besideVertically = window.Bottom > strip.Top && window.Top < strip.Bottom;
        if (!onScreen || !besideVertically) return null;

        var readable = workArea.Width > 0 && workArea.Height > 0;
        var to = edge == PanelEdge.Right
            ? FromRight(window, strip, readable ? workArea.Left : screen.Left, tolerancePx)
            : FromLeft(window, strip, readable ? workArea.Right : screen.Right, tolerancePx);
        return to is { } moved && moved.Width < Math.Min(MinimumWidthPx, window.Width) ? null : to;
    }

    // The strip lies inside its screen, left to right, and has width: anything else is the shell's mistake (see above).
    public static bool StripOnScreen(WindowRect screen, WindowRect strip) =>
        strip.Left >= screen.Left && strip.Right <= screen.Right && strip.Width > 0;

    // Panel on the right edge: the window moves left, at most to `farLeft`, and ends at the strip's left edge.
    static WindowRect? FromRight(WindowRect window, WindowRect strip, int farLeft, int tolerancePx)
    {
        var under = window.Right - strip.Left;
        if (under <= tolerancePx || window.Left >= strip.Right) return null;
        var left = Math.Max(Math.Min(window.Left, farLeft), window.Left - under);
        return window with { Left = left, Right = strip.Left };
    }

    // Panel on the left edge: the mirror image, the window moves right, at most to `farRight`.
    static WindowRect? FromLeft(WindowRect window, WindowRect strip, int farRight, int tolerancePx)
    {
        var under = strip.Right - window.Left;
        if (under <= tolerancePx || window.Right <= strip.Left) return null;
        var right = Math.Min(Math.Max(window.Right, farRight), window.Right + under);
        return window with { Left = strip.Right, Right = right };
    }
}
