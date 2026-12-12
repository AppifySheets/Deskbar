using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// LOCKED TILES (docs/superpowers/specs/2026-11-22-tile-lock-and-other-screens-design.md). Petre: "i want to pin the
// window so that it's not moving". Since the landing column (TileLanding, task 33cb17a9) a locked tile is one of the
// windows a newcomer keeps clear of: it never sends the window to another screen, and a column that holds a locked tile
// is not the one the newcomer stacks into; with a locked tile in both edge columns, or only one column, a new column
// opens beside them. The lock covers being stacked under and nothing else (spec, non-goals). These tests drive the
// whole Tiler through the shared harness (TilerTests.cs) and the arrival helpers (TilerTests.Arrival.cs).
public sealed partial class TilerTests
{
    // W1 | W2, W1 used and locked: the right-hand column holds nothing to keep, so W3 stacks below W2 and W1 keeps its
    // whole column.
    [Fact]
    public void A_locked_tile_last_used_in_the_left_hand_column_leaves_the_right_hand_one_to_the_newcomer()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        Uses(W(1));
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);

        Opens(W(3), alpha);

        AssertArranged([W(1), W(2), W(3)], Columns([0.5, 0.5], [1.0], [0.5, 0.5]));
    }

    // W1 | W2 with W2 locked and nothing used: the right-hand column holds a locked tile, so the newcomer goes to the
    // left-hand column, below W1, and W2 keeps its whole column.
    [Fact]
    public void A_locked_tile_in_the_right_hand_column_sends_the_newcomer_to_the_left_hand_column()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        Assert.True(tiler.SetTileLocked(W(2), true).IsSuccess);

        Opens(W(3), alpha);

        AssertArranged([W(1), W(3), W(2)], Columns([0.5, 0.5], [0.5, 0.5], [1.0]));
    }

    // W1 | W2, both locked: both edge columns hold a tile to keep, so a new column opens at the right edge. Since the
    // lock became a PIN (task 124d6d06, Tiler.Lock.cs) the pinned tiles keep their size as far as there is room: W1 keeps
    // its half, and holding W2's half as well would leave W3 a sliver (TilePin.HeldAll), so W2 is not held in this fit
    // and shares the right half with W3.
    [Fact]
    public void Locked_tiles_in_both_edge_columns_open_a_new_column()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);
        Assert.True(tiler.SetTileLocked(W(2), true).IsSuccess);

        Opens(W(3), alpha);

        AssertArranged([W(1), W(2), W(3)], Columns([0.5, 0.25, 0.25], [1.0], [1.0], [1.0]));
    }

    // Screen 1 has only a locked tile, screen 2 an unlocked one. The window still goes to screen 1, where the tile last
    // used is (the lock never sends a window to another screen), and gets a new third-wide column beside the locked W1.
    [Fact]
    public void A_locked_tile_does_not_send_the_window_to_another_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        Start();
        Uses(W(1));
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);

        Opens(W(3), alpha, screen: 1);

        AssertArranged([W(1), W(3)], NewColumn);
        AssertArranged([W(2)], TileLayout.Automatic(1), Area2, screen: 2);
    }

    // Final review, M2. Screen 1 holds a locked W1 and W2, a maximized window the Tiler is un-maximizing itself (tiling
    // was just turned on and the restore has not landed), which keeps its slot but must not be landed beside. Both
    // columns on screen 1 hold a tile to keep, and W1 was used last there, so the new window opens a new third-wide
    // column on screen 1 rather than going to screen 2, where W3 and W5 are. W1 is pinned (task 124d6d06), so it keeps
    // its half and the other two share the rest.
    [Fact]
    public void A_screen_of_locked_and_restoring_tiles_gets_a_new_column_for_the_window()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.RestoreLandsLater = true;
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 1);
        Exists(W(3), alpha, screen: 2);
        Exists(W(5), alpha, screen: 2);
        surface.Maximized.Add(W(2));
        Start(alphaTiled: false);
        Assert.True(manager.SetWorkspaceTiled(alpha.Id, true).IsSuccess);
        Assert.Contains(W(2), surface.Restored);
        Assert.Equal(2, tiler.Board.On(1).Count);
        Uses(W(1));
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);

        Opens(W(4), alpha, screen: 1);

        Assert.Equal([W(1), W(2), W(4)], tiler.Board.On(1));
        Assert.Equal([W(3), W(5)], tiler.Board.On(2));
        Same(Tree(Across(C(L, 0.5), C(L, 0.25), C(L, 0.25))), StoredOnAlpha().GetValueOrThrow());
    }

    // Nothing anywhere is unlocked: a window still has to go somewhere. One locked window is one column, so the newcomer
    // opens a new third-wide column beside it, and the locked tile keeps the other two thirds: its pinned span is the
    // whole screen, and holding it would leave the newcomer nothing (TilePin.HeldAll).
    [Fact]
    public void When_every_tile_is_locked_the_newcomer_opens_a_new_column_beside_them()
    {
        Exists(W(1), alpha);
        Start();
        Uses(W(1));
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);

        Opens(W(2), alpha);

        AssertArranged([W(1), W(2)], NewColumn);
    }

    // Review focus 4. A window dropped on a screen stays there ("let's respect which monitor i put it to"), even when
    // every tile on that screen is locked and another screen has an unlocked one: it opens a new column beside the
    // locked W1.
    [Fact]
    public void A_window_dropped_on_a_screen_of_locked_tiles_stays_there()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        Exists(W(3), beta, screen: 2);
        Start();
        Uses(W(1));
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);

        manager.AssignWindow(W(3), alpha.Id, monitor: 1);

        AssertArranged([W(1), W(3)], NewColumn);
        AssertArranged([W(2)], TileLayout.Automatic(1), Area2, screen: 2);
    }

    // Only a tile can be locked. The menu offers the item only on tiles, and the pipe gets the reason.
    [Fact]
    public void Locking_a_window_that_is_not_a_tile_is_refused()
    {
        Exists(W(1), alpha);
        Start();

        var result = tiler.SetTileLocked(W(9), true);

        Assert.True(result.IsFailure);
        Assert.Equal("That window is not in a tile.", result.Error);
        Assert.True(tiler.TileLockOf(W(9)).HasNoValue);
    }

    // Review focus 3. Windows reuses handles, so a closed window's lock must go with it: a new window that happens
    // to get the same handle starts unlocked.
    [Fact]
    public void A_closed_window_is_forgotten_so_a_reused_handle_comes_back_unlocked()
    {
        Exists(W(1), alpha);
        Start();
        Assert.True(tiler.SetTileLocked(W(1), true).IsSuccess);
        Assert.Equal(Maybe.From(true), tiler.TileLockOf(W(1)));

        Closes(W(1));
        monitor.Dead.Remove(W(1));
        Opens(W(1), alpha);

        Assert.Equal(Maybe.From(false), tiler.TileLockOf(W(1)));
    }
}
