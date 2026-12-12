using System.Windows.Media;
using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

// WHEN THE TILE OPTIONS PILL SHOWS (task 44994962; the pill is TileOptionsPill, the moves Tiler.Options.cs). Petre, after
// a drop near the top of an empty screen left his window in the top half: "i can't make it occupy both halves and i
// want to be able to do that. can you bring out a menu, similar to break out and undo, when i'm at the top".
//
//   * SHOWS when the pointer has rested on the TITLE STRIP of a tile for RestFor: the top CaptionDip of the window's
//     visible frame, away from its caption buttons on the right (CaptionButtonsDip) and its left edge. Resting, not
//     passing: the pointer may move along the strip, but it has to stay on that window's strip the whole time, so
//     crossing a title bar on the way somewhere does not pop it up. Never while a mouse button is down (a drag or a
//     click in progress), never for a window whose arrival label is up (the two would sit on each other).
//   * SITS centred just below the title strip (PillTopDip), so it does not cover the title bar you grab to drag.
//   * STAYS while the pointer is on the pill or on the top of the window down to the pill (ReachDip), so the pointer can
//     travel from the title bar down to it. Leaves LeaveAfter after the pointer has gone, at once when a window drag
//     starts (OnWindowDragStarted) or a button is clicked.
//
// Read by POLLING the cursor (Poll, every PollEvery), because the app keeps no mouse hook: low-level hooks were
// rejected on purpose (IInputActivity's header). A GetCursorPos and a WindowFromPoint a few times a second cost nothing
// measurable. Only tiles of the workspace being looked at count (IsTileHere), so with tiling off nothing ever shows.
public partial class FloatingBar
{
    static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(120);
    static readonly TimeSpan RestFor = TimeSpan.FromMilliseconds(500), LeaveAfter = TimeSpan.FromMilliseconds(400);

    // In DIPs at the window's screen's scale. CaptionDip covers the title bars of Edge, Chrome, VS Code and Explorer
    // (32 to 40 DIP); the caption buttons are three of 46 DIP each on Windows 11.
    const int CaptionDip = 40, CaptionButtonsDip = 140, PillTopDip = 44, ReachDip = 90;

    // App hands these in, reading the Tiler when asked (it is built after the bar): whether a window is a tile of the
    // workspace being looked at, where it sits now, and the move.
    internal Func<WindowHandle, bool> IsTileHere { get; init; } = _ => false;

    internal Func<WindowHandle, Maybe<TilePlace>> PlaceOfTile { get; init; } = _ => Maybe<TilePlace>.None;

    internal Func<WindowHandle, TilePlace, Result<TilePlaced>> PlaceTile { get; init; } =
        (_, _) => Result.Failure<TilePlaced>("Tiling is not running.");

    DispatcherTimer? tileOptionsPoll;
    TileOptionsPill? tileOptionsPill;
    Maybe<WindowHandle> tileOptionsWindow = Maybe<WindowHandle>.None;

    // The window whose title strip the pointer rests on, and since when; None while it rests on none.
    (WindowHandle Window, DateTime Since)? resting;

    // When a mouse button was last seen down. No rest starts until QuietAfterButton after it.
    DateTime lastButton = DateTime.MinValue;

    static readonly TimeSpan QuietAfterButton = TimeSpan.FromSeconds(1);

    // When the pointer left the pill's area, while the pill is up; null while it is inside.
    DateTime? tileOptionsLeft;

    // Starts watching title bars. Called once by App, after the Tiler exists.
    internal void WatchTileTitleBars()
    {
        if (tileOptionsPoll is not null) return;
        tileOptionsPoll = new DispatcherTimer(DispatcherPriority.Background) { Interval = PollEvery };
        tileOptionsPoll.Tick += (_, _) =>
        {
            // Never throws out of the tick: a window that dies between two calls, or a failed window creation
            // ("Not enough memory resources", docs/claude/traps.md), costs one tick, and the pill is closed.
            try { Poll(); }
            catch (Exception ex)
            {
                EndTileOptions();
                if (ClickTrace.On) ClickTrace.Write($"tile options poll failed: {ex.GetType().Name}: {ex.Message}");
            }
        };
        tileOptionsPoll.Start();
    }

    void Poll()
    {
        if (!NativeMethods.GetCursorPos(out var cursor)) return;
        var now = DateTime.UtcNow;
        // A button down: a drag or a click is under way. Leave the pill as it is until it is let go, and start any rest
        // afresh after it (review): a click on a title bar to focus it, or a drag let go by the title bar, leaves the
        // pointer on the strip, and that is no rest.
        if (ButtonDown())
        {
            resting = null;
            lastButton = now;
            return;
        }
        if (now - lastButton < QuietAfterButton) return;
        var under = NativeMethods.GetAncestor(NativeMethods.WindowFromPoint(cursor), NativeMethods.GA_ROOT);

        if (tileOptionsPill is { } pill && tileOptionsWindow.TryGetValue(out var shownFor))
        {
            var inside = under == pill.Handle || (under == (nint)shownFor.Value && InReach(under, cursor));
            if (inside) tileOptionsLeft = null;
            else if (tileOptionsLeft is null) tileOptionsLeft = now;
            else if (now - tileOptionsLeft.Value >= LeaveAfter) EndTileOptions();
            return;
        }

        var window = new WindowHandle(under);
        if (under == 0 || !OnTitleStrip(under, cursor) || !IsTileHere(window))
        {
            resting = null;
            return;
        }
        if (resting is not { } rest || rest.Window != window)
        {
            resting = (window, now);
            return;
        }
        if (now - rest.Since < RestFor) return;
        resting = null;
        if (arrivalWindow.HasValue && arrivalWindow.Value == window) return;
        ShowTileOptions(window);
    }

    static bool ButtonDown() =>
        (NativeMethods.GetAsyncKeyState(0x01) & 0x8000) != 0 || (NativeMethods.GetAsyncKeyState(0x02) & 0x8000) != 0;

    // The pointer is on the window's title strip: the top CaptionDip of its visible frame, clear of the left edge and
    // of the caption buttons on the right.
    static bool OnTitleStrip(nint window, NativeMethods.POINT cursor) =>
        WindowRings.VisibleFrame(window) is { } frame
        && cursor.Y >= frame.Top && cursor.Y < frame.Top + ScaledPixels(CaptionDip, window)
        && cursor.X > frame.Left + ScaledPixels(8, window) && cursor.X < frame.Right - ScaledPixels(CaptionButtonsDip, window);

    // The pointer is on the top of the window, from its title bar down to below the pill.
    static bool InReach(nint window, NativeMethods.POINT cursor) =>
        WindowRings.VisibleFrame(window) is { } frame
        && cursor.Y >= frame.Top && cursor.Y < frame.Top + ScaledPixels(ReachDip, window)
        && cursor.X >= frame.Left && cursor.X < frame.Right;

    void ShowTileOptions(WindowHandle window)
    {
        EndTileOptions();
        if (WindowRings.VisibleFrame((nint)window.Value) is not { } frame) return;
        var colour = ArrivalColourOf(WorkspaceOf(window));
        var place = PlaceOfTile(window);
        tileOptionsWindow = window;
        tileOptionsLeft = null;
        tileOptionsPill = new TileOptionsPill(AppNameOf(window), (Color)ColorConverter.ConvertFromString(colour), place,
            where => PlaceFromPill(window, where), () => BreakOutFromPill(window),
            TileLockOf(window).GetValueOrDefault(false), () => PinFromPill(window));
        tileOptionsPill.Show();
        tileOptionsPill.Place(frame, PillTopDip);
        if (ClickTrace.On)
            ClickTrace.Write($"tile options {window.Value:X}: shown, now {(place.HasValue ? place.Value.ToString() : "in no named place")}");
    }

    // A glyph on the pill: the Tiler moves the tile; Whole on a shared screen comes back as MaximizeInstead, and the
    // window is maximized (Tiler.Options.cs has why).
    void PlaceFromPill(WindowHandle window, TilePlace where)
    {
        EndTileOptions();
        var placed = PlaceTile(window, where);
        if (ClickTrace.On)
            ClickTrace.Write($"tile options {window.Value:X}: {where}, {(placed.IsSuccess ? placed.Value.ToString() : placed.Error)}");
        if (placed.IsSuccess && placed.Value == TilePlaced.MaximizeInstead)
            NativeMethods.ShowWindowAsync((nint)window.Value, NativeMethods.SW_MAXIMIZE);
        Report(placed);
    }

    // Pin here / Unpin on the pill (task 124d6d06): the same as the window icon menu's item (FloatingBar.Tiling.cs), read
    // at click time and flipped.
    void PinFromPill(WindowHandle window)
    {
        EndTileOptions();
        var on = !TileLockOf(window).GetValueOrDefault(false);
        if (ClickTrace.On) ClickTrace.Write($"tile options {window.Value:X}: {(on ? "pin" : "unpin")}");
        Report(SetTileLocked(window, on));
    }

    // Break out on the pill: the same move as on the arrival label and the window icon menu.
    void BreakOutFromPill(WindowHandle window)
    {
        EndTileOptions();
        if (ClickTrace.On) ClickTrace.Write($"tile options {window.Value:X}: break out");
        Report(manager.BreakOutWindow(window));
    }

    // A window drag started (FloatingBar.OnWindowDragStarted): the pill goes, and nothing rests any more.
    void EndTileOptionsForDrag()
    {
        resting = null;
        EndTileOptions();
    }

    void EndTileOptions()
    {
        tileOptionsPill?.Close();
        tileOptionsPill = null;
        tileOptionsWindow = Maybe<WindowHandle>.None;
        tileOptionsLeft = null;
    }

    // The workspace whose window list holds `window`, from the overview the bar last drew; Guid.Empty when none does,
    // which ArrivalColourOf answers with its fallback colour.
    Guid WorkspaceOf(WindowHandle window) =>
        lastOverview?.Workspaces.FirstOrDefault(w => w.Running.Any(r => r.Window.Handle == window))?.Workspace.Id ?? Guid.Empty;
}
