using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// A NEW WINDOW GOES TO THE SCREEN WITH THE FEWEST WINDOWS (task c32c28bc, 2026-12-04, replacing steps 3 to 5 of spec
// 2026-11-22-tile-lock-and-other-screens). Petre: "when opening a new window in a tiled workspace, it should go to the
// screen with the least amount of windows", and of the two answers for a kept opening he picked B: the count always
// decides, and an opening on a busier screen waits. A tie goes to the screen of the tile last used, then the screen the
// window opened on. An empty screen holds no window, so it still wins. A window dropped on a screen, or restored from
// minimized, still never leaves its screen.
public sealed partial class TilerTests
{
    static readonly WindowRect Area3 = new(3840, 0, 5760, 1040);

    [Fact]
    public void A_new_window_takes_an_empty_screen_before_splitting_a_tile()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Start();
        Uses(W(1));

        Opens(W(2), alpha, screen: 1);

        AssertArranged([W(1)], TileLayout.Automatic(1));
        AssertArranged([W(2)], TileLayout.Automatic(1), Area2, screen: 2);
    }

    // Screens 2 and 3 are both empty and the window opened on 3: its own screen comes first, so it stays on 3.
    [Fact]
    public void Its_own_empty_screen_comes_before_another_empty_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.ScreenList.Add(FakeTileSurface.Screen(3, Area3));
        Exists(W(1), alpha, screen: 1);
        Start();
        Uses(W(1));

        Opens(W(2), alpha, screen: 3);

        Assert.Equal([W(2)], tiler.Board.On(3));
        Assert.Empty(tiler.Board.On(2));
        Assert.Equal([W(1)], tiler.Board.On(1));
    }

    [Fact]
    public void Of_several_other_empty_screens_the_lowest_numbered_is_taken()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.ScreenList.Add(FakeTileSurface.Screen(3, Area3));
        Exists(W(1), alpha, screen: 1);
        Start();
        Uses(W(1));

        Opens(W(2), alpha, screen: 1);

        Assert.Equal([W(2)], tiler.Board.On(2));
        Assert.Empty(tiler.Board.On(3));
    }

    // Review focus 2. W2 is maximized on screen 2, so it is set aside and off the board, and the board says screen 2
    // is empty. It is not: a tile there would sit under or over W2. W3 splits W1 instead.
    [Fact]
    public void A_screen_showing_a_maximized_window_of_the_workspace_is_not_empty()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        surface.Maximized.Add(W(2));
        Start();
        Uses(W(1));

        Opens(W(3), alpha, screen: 1);

        AssertArranged([W(1), W(3)], Columns([0.5, 0.5], [1.0], [1.0]));
        Assert.Empty(tiler.Board.On(2));
    }

    // Screen 1 holds W1 and W2, screen 2 holds W3. W1 was used last and W4 opens on screen 1, but screen 2 has fewer
    // windows, so W4 goes there and splits W3, the only tile on it.
    [Fact]
    public void A_new_window_goes_to_the_screen_with_the_fewest_windows()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 1));
        Exists(W(3), alpha, screen: 2);
        Start();
        Uses(W(1));

        Opens(W(4), alpha, screen: 1);

        Assert.Equal([W(1), W(2)], tiler.Board.On(1));
        AssertArranged([W(3), W(4)], Columns([0.5, 0.5], [1.0], [1.0]), Area2, screen: 2);
    }

    // On the screen with the fewest windows the tile last used THERE is split. Screen 2: W3 | W4, W3 used last on it.
    // Screen 1: W1, W2, W5. W6 opens and halves W3, the left one: the largest-tile rule alone would have picked W4, the
    // later of two equal tiles, so this tells the two rules apart.
    [Fact]
    public void On_the_screen_with_the_fewest_windows_the_tile_last_used_there_is_split()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        new[] { 1, 2, 5 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 1));
        new[] { 3, 4 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        Start();
        Uses(W(3));
        Uses(W(1));

        Opens(W(6), alpha, screen: 1);

        Assert.Equal(3, tiler.Board.On(1).Count);
        AssertArranged([W(3), W(6), W(4)], Columns([0.5, 0.5], [0.5, 0.5], [1.0]), Area2, screen: 2);
    }

    // Screen 2: W2 | W3 with keep-space on. W3 closes and its half stays open, so screen 2 has one window and an
    // opening. Screen 1 has W1 and W5. W4 goes to screen 2, the one with fewer windows, and fills the opening there.
    [Fact]
    public void An_opening_on_the_screen_with_the_fewest_windows_is_filled()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        new[] { 1, 5 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 1));
        new[] { 2, 3 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        Start();
        Assert.True(manager.SetTileKeepsSpace(alpha.Id, true).IsSuccess);
        Closes(W(3));
        Uses(W(1));

        Opens(W(4), alpha, screen: 1);

        Assert.Equal([W(1), W(5)], tiler.Board.On(1));
        AssertArranged([W(2), W(4)], Columns([0.5, 0.5], [1.0], [1.0]), Area2, screen: 2);
        // A split of W2 would give the same shape, so the trace says which it was.
        Assert.Single(traced, line => line.Contains($"{W(4).Value:X} arrived on screen 2, took the opening"));
    }

    // A maximized window of the workspace counts as a window of its screen. Screen 1: W1 and W2. Screen 2: W3 and W5,
    // W5 maximized (set aside, off the board). Two each, so the tie goes to screen 1, where W1 was used last. Without
    // W5 counted, screen 2 would have looked emptier.
    [Fact]
    public void A_maximized_window_counts_as_a_window_of_its_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 1));
        new[] { 3, 5 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        surface.Maximized.Add(W(5));
        Start();
        Uses(W(1));

        Opens(W(4), alpha, screen: 2);

        Assert.Equal(3, tiler.Board.On(1).Count);
        Assert.Contains(W(4), tiler.Board.On(1));
        Assert.Equal([W(3)], tiler.Board.On(2));
    }

    // Petre's option B. Screen 2: W2, W3, W5 with keep-space on; W5 closes, leaving two windows and an opening. Screen 1
    // has one window, so W4 goes there and splits W1, even though it opened on screen 2 next to the opening. The
    // opening stays for a later window.
    [Fact]
    public void An_opening_on_a_screen_with_more_windows_waits()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        new[] { 2, 3, 5 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        Start();
        Assert.True(manager.SetTileKeepsSpace(alpha.Id, true).IsSuccess);
        Closes(W(5));
        Uses(W(2));

        Opens(W(4), alpha, screen: 2);

        AssertArranged([W(1), W(4)], Columns([0.5, 0.5], [1.0], [1.0]));
        Assert.Equal([W(2), W(3)], tiler.Board.On(2));
    }

    // Two windows that arrive in one evaluate spread out: screens 1 and 2 hold one window each. W3 takes screen 1 (the
    // tie goes to the screen of W1, used last), which then holds two, so W4 goes to screen 2.
    [Fact]
    public void Two_windows_in_one_evaluate_spread_over_the_screens()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        Start();
        Uses(W(1));

        SwitchTo(beta);
        Opens(W(3), alpha, screen: 2);
        Opens(W(4), alpha, screen: 2);
        SwitchTo(alpha);

        Assert.Equal([W(1), W(3)], tiler.Board.On(1));
        Assert.Equal([W(2), W(4)], tiler.Board.On(2));
    }

    // Final review, I1 (a). No tile used yet (right after a restart), so the window's target is the screen it opened on,
    // screen 2, which shows only a maximized window of the workspace. It must not join that screen alone under the
    // maximized window: it splits a tile on screen 1.
    [Fact]
    public void A_window_opening_on_a_screen_with_only_a_maximized_window_splits_a_tile_elsewhere()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        surface.Maximized.Add(W(2));
        Start();

        Opens(W(3), alpha, screen: 2);

        AssertArranged([W(1), W(3)], Columns([0.5, 0.5], [1.0], [1.0]));
        Assert.Empty(tiler.Board.On(2));
    }

    // Final review, I1 (b). The second arrival of one evaluate is offered no tile last used, so its target is its own
    // screen, the maximized one. It goes to screen 1 like the first.
    [Fact]
    public void The_second_arrival_does_not_join_a_screen_with_only_a_maximized_window()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        surface.Maximized.Add(W(2));
        Start();
        Uses(W(1));

        SwitchTo(beta);
        Opens(W(3), alpha, screen: 2);
        Opens(W(4), alpha, screen: 2);
        SwitchTo(alpha);

        Assert.Empty(tiler.Board.On(2));
        Assert.Equal(3, tiler.Board.On(1).Count);
        Assert.Contains(W(4), tiler.Board.On(1));
    }

    // "let's respect which monitor i put it to": a window dropped on screen 1 stays there with screen 2 empty.
    [Fact]
    public void A_window_dropped_on_a_screen_does_not_go_to_an_empty_one()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(3), beta, screen: 1);
        Start();
        Uses(W(1));

        manager.AssignWindow(W(3), alpha.Id, monitor: 1);

        AssertArranged([W(1), W(3)], Columns([0.5, 0.5], [1.0], [1.0]));
        Assert.Empty(tiler.Board.On(2));
    }

    // A window restored from minimized with no remembered place keeps the screen Windows restored it to, as the
    // existing A_window_restored_with_no_remembered_place_stays_on_its_screen says, here with screen 2 empty.
    [Fact]
    public void A_window_restored_from_minimized_does_not_go_to_an_empty_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(3), alpha, screen: 1);
        surface.Minimized.Add(W(3));
        Start();
        Assert.False(tiler.Board.ScreenOf(W(3)).HasValue);
        Uses(W(1));

        Minimizes(W(3), minimized: false);

        AssertArranged([W(1), W(3)], Columns([0.5, 0.5], [1.0], [1.0]));
        Assert.Empty(tiler.Board.On(2));
    }

    // Review focus 1. Both open while the user is away, so they arrive in one evaluate on the way back. W2 takes the
    // empty screen 2; W3 then finds no empty screen and splits the largest tile of its own screen, W1.
    [Fact]
    public void Two_windows_in_one_evaluate_do_not_both_take_one_empty_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Start();
        Uses(W(1));

        SwitchTo(beta);
        Opens(W(2), alpha, screen: 1);
        Opens(W(3), alpha, screen: 1);
        SwitchTo(alpha);

        AssertArranged([W(1), W(3)], Columns([0.5, 0.5], [1.0], [1.0]));
        AssertArranged([W(2)], TileLayout.Automatic(1), Area2, screen: 2);
    }

    // KEPT-CLEAR SCREENS (task c32c28bc, WorkspaceManager.KeptClear.cs). The manager gets monitor identities for screens 1
    // and 2 and no placement, so only the Tiler acts on the arrival here; the manager's own move is tested in
    // KeptClearScreenTests.
    FakeScreenLayout KeptClearLayout()
    {
        var layout = new FakeScreenLayout();
        layout.Ids[1] = @"\\?\DISPLAY#DELD107#a#{g}";
        layout.Ids[2] = @"\\?\DISPLAY#SPD0001#b#{g}";
        return layout;
    }

    // Screen 2 is empty, so the fewest-windows rule would pick it, but it is kept clear: W2 splits W1 on screen 1.
    [Fact]
    public void A_new_window_never_goes_to_a_kept_clear_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Start(layout: KeptClearLayout());
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);
        Uses(W(1));

        Opens(W(2), alpha, screen: 2);

        AssertArranged([W(1), W(2)], Columns([0.5, 0.5], [1.0], [1.0]));
        Assert.Empty(tiler.Board.On(2));
    }

    // A window whose app is allowed on the kept-clear screen keeps it: the teleprompter opening on its own screen.
    [Fact]
    public void A_window_whose_app_is_allowed_stays_on_the_kept_clear_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Start(layout: KeptClearLayout());
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);
        Assert.True(manager.SetAllowedOnScreen(2, "Code", true).IsSuccess);
        Uses(W(1));

        Opens(W(100), alpha, screen: 2);

        Assert.Equal([W(1)], tiler.Board.On(1));
        Assert.Equal([W(100)], tiler.Board.On(2));
    }
}
