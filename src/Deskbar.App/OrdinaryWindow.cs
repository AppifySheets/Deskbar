using System.Collections.Immutable;
using System.Runtime.InteropServices;
using Deskbar.Core.Persistence;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

// WHAT DESKBAR'S ORDINARY WINDOWS SHARE. Most of Deskbar's windows are furniture (the bar, the docked panels, dialogs). Two
// kinds are ordinary windows with a title bar, on the taskbar and in Alt+Tab: a task's own window (TaskDetailWindow) and an
// undocked project assistant (TasksWindow with Undocked, Deskbar task 1aae707f). Both tile like any app's window, wear the
// theme's title bar, and keep their place as WINDOWPLACEMENT has it. The steps they share are here.
static class OrdinaryWindow
{
    // A TILE, NOT A FLOATING WINDOW (task 4c746a42, Petre: "detail window should not hover on top, but be docked as
    // regular windows are"). The tiler keeps every window of this process out of the grid (TasksBoard.KeptFromTiling) but
    // these. It asks by handle, so each one is listed from the moment its handle exists until it is gone. An immutable set
    // swapped whole, so a reader on any thread sees one consistent set without a lock.
    static ImmutableHashSet<nint> handles = [];

    /// <summary>Whether the handle is one of Deskbar's ordinary windows, which the tiler may tile.</summary>
    internal static bool Is(nint hwnd) => handles.Contains(hwnd);

    /// <summary>A window's handle was just made: listed for the tiler, its title bar in the theme's light or dark.</summary>
    internal static void Made(nint hwnd)
    {
        ImmutableInterlocked.Update(ref handles, set => set.Add(hwnd));
        // DWMWA_USE_IMMERSIVE_DARK_MODE, Windows 11 and late Windows 10; light under Paper.
        var dark = Theme.IsPaper ? 0 : 1;
        _ = NativeMethods.DwmSetWindowAttribute(hwnd, DwmUseImmersiveDarkMode, ref dark, sizeof(int));
    }

    /// <summary>The window is gone. Windows may hand its handle to another window now.</summary>
    internal static void Gone(nint hwnd) => ImmutableInterlocked.Update(ref handles, set => set.Remove(hwnd));

    /// <summary>
    /// Puts the window at a saved place, moved down and right by <paramref name="offset"/> device pixels. Shown normal: a
    /// maximized window is maximized by the caller afterwards, so it still remembers the rectangle it restores to.
    /// </summary>
    internal static void PutAt(nint hwnd, TaskWindowState place, int offset)
    {
        var placement = new NativeMethods.WINDOWPLACEMENT
        {
            length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>(),
            showCmd = ShowNormal,
            rcNormalPosition = new NativeMethods.RECT
            {
                Left = place.Left + offset, Top = place.Top + offset, Right = place.Right + offset, Bottom = place.Bottom + offset,
            },
        };
        // SetWindowPlacement also pulls a rectangle no screen holds any more (a screen since unplugged) back onto one.
        NativeMethods.SetWindowPlacement(hwnd, ref placement);
    }

    /// <summary>
    /// Where the window is now, and whether it is minimized; null without a handle or while Windows reports an empty
    /// rectangle. Maximized reads true for a window minimized from maximized too (WPF_RESTORETOMAXIMIZED), since that is
    /// what it restores to.
    /// </summary>
    internal static (TaskWindowState Place, bool Minimized)? PlaceOf(nint hwnd)
    {
        if (hwnd == 0) return null;
        var placement = new NativeMethods.WINDOWPLACEMENT { length = Marshal.SizeOf<NativeMethods.WINDOWPLACEMENT>() };
        if (!NativeMethods.GetWindowPlacement(hwnd, ref placement)) return null;
        var rect = placement.rcNormalPosition;
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return null;
        var minimized = placement.showCmd == ShowMinimized;
        var maximized = placement.showCmd == ShowMaximized || (minimized && (placement.flags & RestoreToMaximized) != 0);
        return (new TaskWindowState(rect.Left, rect.Top, rect.Right, rect.Bottom, maximized), minimized);
    }

    /// <summary>Sent once as a move or resize by the title bar or an edge ends: the moment to save the place.</summary>
    internal const int WmExitSizeMove = 0x0232;

    const uint DwmUseImmersiveDarkMode = 20;
    const int ShowNormal = 1;
    const int ShowMinimized = 2;
    const int ShowMaximized = 3;
    const int RestoreToMaximized = 2;
}
