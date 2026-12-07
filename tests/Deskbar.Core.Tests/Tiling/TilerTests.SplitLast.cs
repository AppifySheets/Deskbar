using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// RECENT WINDOWS OF A "SPLIT LAST" APP (docs/superpowers/specs/2026-11-23-split-recent-app-windows-last-design.md).
// Petre: "i think what i need is that the vscode windows are not affected, or at least not the current one when
// oepning a new browser or other window", "so i don't get interrupted", "maybe the last few vscode windows that were
// active, last 3". Since the landing column (TileLanding, task 33cb17a9) the three latest windows of an app marked
// "split last" are windows the newcomer keeps clear of, like the tile used last and the locked ones: a column that holds
// one is not the one the newcomer stacks into. The left-hand column takes it when only the right-hand one holds one, and
// a new third-wide column opens when both edge columns do (or there is only one column). A protected tile never sends a
// window to another screen. These tests drive the whole Tiler through the shared harness (TilerTests.cs,
// TilerTests.Arrival.cs).
//
// The harness's windows all belong to "app"; a window numbered 100 or more belongs to "Code" (TilerTests.Info), so
// Code(n) is a VS Code window. The board is ordered by each window's left edge, so a Code window sits to the right of
// every plain one.
public sealed partial class TilerTests
{
    static WindowHandle Code(int n) => new(100 + n);

    void SplitLast(WindowHandle window) => Assert.True(manager.SetSplitLast(window, true).IsSuccess);

    // Three equal columns, the shape a new column makes of two (each narrowed by two thirds of its share).
    static readonly TileLayout ThreeColumns = Columns([1 / 3.0, 1 / 3.0, 1 / 3.0], [1.0], [1.0], [1.0]);

    // The heart of it: you are in VS Code (the right-hand column), you open a browser from it, and VS Code keeps its
    // size: the browser goes to the left-hand column, below W2.
    [Fact]
    public void A_window_opened_from_a_recent_code_window_lands_away_from_it()
    {
        Exists(Code(1), alpha);
        Exists(W(2), alpha);
        Start();
        SplitLast(Code(1));
        Uses(W(2));
        Uses(Code(1));

        Opens(W(3), alpha);

        AssertArranged([W(2), W(3), Code(1)], Columns([0.5, 0.5], [0.5, 0.5], [1.0]));
    }

    // A window opened from a browser: the browser (W2, left) is the tile used last and the VS Code window (right) is
    // protected, so both edge columns hold a tile to keep and a new column opens at the right edge. Neither is split.
    [Fact]
    public void A_window_opened_from_a_browser_opens_a_new_column_while_the_code_window_is_protected()
    {
        Exists(Code(1), alpha);
        Exists(W(2), alpha);
        Start();
        SplitLast(Code(1));
        Uses(Code(1));
        Uses(W(2));

        Opens(W(3), alpha);

        AssertArranged([W(2), Code(1), W(3)], ThreeColumns);
    }

    // Without the setting, VS Code is a tile like any other: it was used before W2, so the right-hand column holds
    // nothing to keep and W3 stacks below it. (With the setting, the test above opens a new column instead.)
    [Fact]
    public void An_app_without_the_setting_is_not_protected()
    {
        Exists(Code(1), alpha);
        Exists(W(2), alpha);
        Start();
        Uses(Code(1));
        Uses(W(2));

        Opens(W(3), alpha);

        AssertArranged([W(2), Code(1), W(3)], Columns([0.5, 0.5], [1.0], [0.5, 0.5]));
    }

    // Four VS Code windows, used oldest first C4, C3, C2, C1: the three latest are protected, the fourth is free. C4 is
    // alone in the right-hand column and the other three are stacked on the left, so the newcomer stacks below C4: the
    // fourth window back is not protected. Had it been, a new column would have opened.
    [Fact]
    public void The_fourth_code_window_back_is_not_protected()
    {
        new[] { 1, 2, 3, 4 }.ToList().ForEach(n => Exists(Code(n), alpha));
        Start();
        Assert.True(manager.SetTileLayout(alpha.Id, AreaKey, Columns([0.5, 0.5], [1 / 3.0, 1 / 3.0, 1 / 3.0], [1.0])).IsSuccess);
        SplitLast(Code(1));
        new[] { 4, 3, 2, 1 }.ToList().ForEach(n => Uses(Code(n)));

        Opens(W(9), alpha);

        AssertArranged([Code(1), Code(2), Code(3), Code(4), W(9)],
            Columns([0.5, 0.5], [1 / 3.0, 1 / 3.0, 1 / 3.0], [0.5, 0.5]));
    }

    // Plan review focus 2: only protected tiles anywhere. Both edge columns hold one, so a new column opens at the right
    // edge, and nothing is split.
    [Fact]
    public void With_only_protected_tiles_a_new_column_opens()
    {
        Exists(Code(1), alpha);
        Exists(Code(2), alpha);
        Start();
        SplitLast(Code(1));
        Uses(Code(2));
        Uses(Code(1));

        Opens(W(9), alpha);

        AssertArranged([Code(1), Code(2), W(9)], ThreeColumns);
    }

    // Plan review focus 3: the protected three are counted at each arrival, so a closed one hands its place to the
    // next VS Code window back. Five windows: W5, C1, C2, C3 stacked on the left and C4 alone on the right. C1 closes;
    // C2, C3 and C4 are now the three latest, so C4, the only tile on the right, is protected where it was not before,
    // and C2 (used last) is on the left: both edge columns hold a tile to keep, and a new column opens.
    [Fact]
    public void A_protected_window_closing_protects_the_next_one()
    {
        new[] { 1, 2, 3, 4 }.ToList().ForEach(n => Exists(Code(n), alpha));
        Exists(W(5), alpha);
        Start();
        Assert.True(manager.SetTileLayout(alpha.Id, AreaKey, Columns([0.5, 0.5], [0.25, 0.25, 0.25, 0.25], [1.0])).IsSuccess);
        SplitLast(Code(1));
        Uses(W(5));
        new[] { 4, 3, 2, 1 }.ToList().ForEach(n => Uses(Code(n)));

        Closes(Code(1), Later());
        Opens(W(9), alpha);

        AssertArranged([W(5), Code(2), Code(3), Code(4), W(9)],
            Columns([1 / 3.0, 1 / 3.0, 1 / 3.0], [1 / 3.0, 1 / 3.0, 1 / 3.0], [1.0], [1.0]));
    }

    // Plan review focus 1: two windows arriving in one evaluate (opened while the user was elsewhere). C1, the tile last
    // used and protected, is on the right, so both go to the left-hand column, below W2, one after the other, and C1 is
    // never moved or resized.
    [Fact]
    public void Two_windows_opening_together_leave_protected_tiles_alone()
    {
        Exists(Code(1), alpha);
        Exists(W(2), alpha);
        Start();
        SplitLast(Code(1));
        Uses(W(2));
        Uses(Code(1));
        var c1Was = surface.Frames[Code(1)];

        SwitchTo(beta);
        Opens(W(3), alpha);
        Opens(W(4), alpha);
        SwitchTo(alpha);

        AssertArranged([W(2), W(3), W(4), Code(1)], Columns([0.5, 0.5], [1 / 3.0, 1 / 3.0, 1 / 3.0], [1.0]));
        Assert.Equal(c1Was, surface.Frames[Code(1)]);
    }

    // Screen 1 holds only a protected VS Code window, and it is the tile used last: the window stays on screen 1 and
    // opens a new column beside it, rather than going to screen 2's free tile (a protected tile no longer sends a window
    // to another screen).
    [Fact]
    public void A_protected_tile_alone_on_the_screen_gets_a_new_column_not_another_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(Code(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        Start();
        SplitLast(Code(1));
        Uses(W(2));
        Uses(Code(1));

        Opens(W(3), alpha, screen: 1);

        AssertArranged([Code(1), W(3)], NewColumn);
        AssertArranged([W(2)], TileLayout.Automatic(1), Area2, screen: 2);
    }

    // A window dropped on a screen keeps that screen ("let's respect which monitor i put it to"), even when every tile
    // there is protected: both edge columns hold one, so it opens a new column there.
    [Fact]
    public void A_window_dropped_on_a_screen_of_protected_tiles_stays_there()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(Code(1), alpha, screen: 1);
        Exists(Code(2), alpha, screen: 1);
        Exists(W(3), alpha, screen: 2);
        Exists(W(4), beta, screen: 1);
        Start();
        SplitLast(Code(1));
        Uses(Code(2));
        Uses(Code(1));

        manager.AssignWindow(W(4), alpha.Id, monitor: 1);

        AssertArranged([Code(1), Code(2), W(4)], ThreeColumns);
        AssertArranged([W(3)], TileLayout.Automatic(1), Area2, screen: 2);
    }

    // Final review, I1, as it stands now: screen 1 is all locked and the tile used last is there, screen 2 holds only a
    // protected VS Code window. The window stays on screen 1 (the screen of the tile used last) and opens a new column
    // beside the locked tile; neither the locked nor the protected tile sends it to the other screen.
    [Fact]
    public void A_locked_screen_keeps_the_window_even_when_another_screen_holds_a_protected_tile()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(Code(2), alpha, screen: 2);
        Start();
        SplitLast(Code(2));
        Uses(Code(2));
        Uses(W(1));
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);

        Opens(W(3), alpha, screen: 1);

        AssertArranged([W(1), W(3)], NewColumn);
        AssertArranged([Code(2)], TileLayout.Automatic(1), Area2, screen: 2);
    }

    // Final review, minor 3 raised: Deskbar restarts several times a day (every merge releases and updates), and
    // nothing has been activated since. The window in front when tiling starts counts as used, so the VS Code window
    // being worked in (on the right) is kept clear of from the first new window on: W3 goes to the left-hand column.
    // Without it nothing would be in use and W3 would stack below the VS Code window.
    [Fact]
    public void The_window_in_front_when_tiling_starts_counts_as_used()
    {
        Exists(W(2), alpha);
        Exists(Code(1), alpha);
        monitor.ForegroundWindow = Code(1);
        Start();
        SplitLast(Code(1));

        Opens(W(3), alpha);

        AssertArranged([W(2), W(3), Code(1)], Columns([0.5, 0.5], [0.5, 0.5], [1.0]));
    }

    [Fact]
    public void The_setting_survives_a_restart()
    {
        Exists(Code(1), alpha);
        Start();

        SplitLast(Code(1));

        Assert.Contains("Code", store.Stored.SplitLastApps);
        Assert.True(manager.SplitsLast("code"));
    }
}
