using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// WHICH SCREEN A NEW WINDOW GOES TO (task 33cb17a9, 2026-12-07, replacing the fewest-windows rule of task c32c28bc as the
// first answer; Tiler.ScreenFor). Petre: "new windows appear randomly and i can't follow what just happened". A window
// free to move goes to the screen of the tile used last on the workspace; with no tile used, to the screen it opened on;
// only when those cannot take it (a kept-clear screen, or a screen showing only a maximized window of the workspace)
// does the old rule decide, the screen with the fewest windows, the lowest number winning a tie. A window dropped on a
// screen, or restored from minimized, still never leaves its screen. Since 2026-12-09 (task e4c54e09) an EMPTY screen
// comes before all of that: a window free to move takes all of it, the screen it opened on first, then the lowest
// number. A window that goes to a screen with tiles lands in its landing column (TileLanding). The tests assert on the whole board through the arrival helpers (TilerTests.Arrival.cs).
public sealed partial class TilerTests
{
    static readonly WindowRect Area3 = new(3840, 0, 5760, 1040);

    // Task e4c54e09, Petre: "another screen is empty, this is crammed and browser opened in this". Screen 2 is empty
    // and W1, the tile used last, is on screen 1: the window takes all of screen 2, and W1 keeps all of screen 1. (Until
    // 2026-12-09 this test said the opposite: the window went beside W1 and screen 2 stayed empty.)
    [Fact]
    public void A_new_window_goes_to_an_empty_screen_before_the_screen_of_the_tile_used_last()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Start();
        Uses(W(1));

        Opens(W(2), alpha, screen: 1);

        Assert.Equal([W(1)], tiler.Board.On(1));
        Assert.Equal([W(2)], tiler.Board.On(2));
    }

    // Petre's screen as it was: five tiles on screen 1 and nothing on screen 2. Edge opening on the crowded screen goes
    // to the empty one, and the five keep their places.
    [Fact]
    public void A_window_opening_on_a_crowded_screen_goes_to_the_empty_one()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Enumerable.Range(1, 5).ToList().ForEach(i => Exists(W(i), alpha, screen: 1));
        Start();
        Uses(W(5));
        var before = Enumerable.Range(1, 5).Select(i => surface.Frames[W(i)]).ToList();

        Opens(W(6), alpha, screen: 1);

        Assert.Equal([W(6)], tiler.Board.On(2));
        Assert.Equal(before, Enumerable.Range(1, 5).Select(i => surface.Frames[W(i)]).ToList());
    }

    // Of two empty screens, the one the window opened on wins over the lower number.
    [Fact]
    public void Of_two_empty_screens_the_one_the_window_opened_on_is_taken()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.ScreenList.Add(FakeTileSurface.Screen(3, Area3));
        Exists(W(1), alpha, screen: 1);
        Start();
        Uses(W(1));

        Opens(W(2), alpha, screen: 3);

        Assert.Equal([W(2)], tiler.Board.On(3));
        Assert.Empty(tiler.Board.On(2));
    }

    // Screens 2 and 3 are both empty and the window opened on 3, with no tile used yet: it stays on the screen it opened
    // on, and takes all of it.
    [Fact]
    public void With_no_tile_used_a_window_stays_on_the_empty_screen_it_opened_on()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.ScreenList.Add(FakeTileSurface.Screen(3, Area3));
        Exists(W(1), alpha, screen: 1);
        Start();

        Opens(W(2), alpha, screen: 3);

        Assert.Equal([W(2)], tiler.Board.On(3));
        Assert.Empty(tiler.Board.On(2));
        Assert.Equal([W(1)], tiler.Board.On(1));
    }

    // Screen 1 shows only a maximized window (set aside, off the board), so a window opening there with no tile used
    // cannot stay on it. The empty-screen rule decides: screens 2 and 3 are both empty, and the lowest number is taken.
    [Fact]
    public void Of_several_other_empty_screens_the_lowest_numbered_is_taken()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.ScreenList.Add(FakeTileSurface.Screen(3, Area3));
        Exists(W(1), alpha, screen: 1);
        surface.Maximized.Add(W(1));
        Start();

        Opens(W(2), alpha, screen: 1);

        Assert.Equal([W(2)], tiler.Board.On(2));
        Assert.Empty(tiler.Board.On(3));
        Assert.Empty(tiler.Board.On(1));
    }

    // Review focus 2. W2 is maximized on screen 2, so it is set aside and off the board, and the board says screen 2
    // is empty. It is not: a tile there would sit under or over W2. W3 opens on screen 1, where W1 was used, and lands
    // beside W1; nothing is laid on screen 2.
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

        AssertArranged([W(1), W(3)], NewColumn);
        Assert.Empty(tiler.Board.On(2));
    }

    // Screen 1 holds W1 and W2, screen 2 holds W3. W1 was used last and W4 opens on screen 1: screen 2 has fewer windows,
    // but the count no longer decides, so W4 stays on screen 1 and stacks below W2 in the right-hand column.
    [Fact]
    public void A_new_window_goes_to_the_screen_of_the_tile_used_last_even_when_another_screen_has_fewer_windows()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 1));
        Exists(W(3), alpha, screen: 2);
        Start();
        Uses(W(1));

        Opens(W(4), alpha, screen: 1);

        AssertArranged([W(1), W(2), W(4)], Columns([0.5, 0.5], [1.0], [0.5, 0.5]));
        AssertArranged([W(3)], TileLayout.Automatic(1), Area2, screen: 2);
    }

    // The tile used LAST decides, not the screen the window opened on. Screen 1: W1, W2, W5. Screen 2: W3 | W4. W1 was
    // used first and W3 after it, and W6 opens on screen 1: it goes to screen 2 and stacks below W4 in the right-hand
    // column (W3, the tile used there, keeps its column).
    [Fact]
    public void The_screen_of_the_tile_used_last_wins_over_the_screen_the_window_opened_on()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        new[] { 1, 2, 5 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 1));
        new[] { 3, 4 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        Start();
        Uses(W(1));
        Uses(W(3));

        Opens(W(6), alpha, screen: 1);

        Assert.Equal([W(1), W(2), W(5)], tiler.Board.On(1));
        AssertArranged([W(3), W(4), W(6)], Columns([0.5, 0.5], [1.0], [0.5, 0.5]), Area2, screen: 2);
    }

    // Screen 2: W2 | W3 with keep-space on. W3 closes and its half stays open, so screen 2 has one window and an
    // opening. Screen 1 has W1 and W5. W2, on screen 2, was used last, so W4 goes to screen 2 and fills the opening there.
    [Fact]
    public void An_opening_on_the_screen_of_the_tile_used_last_is_filled()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        new[] { 1, 5 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 1));
        new[] { 2, 3 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        Start();
        Assert.True(manager.SetTileKeepsSpace(alpha.Id, true).IsSuccess);
        Closes(W(3));
        Uses(W(2));

        Opens(W(4), alpha, screen: 1);

        Assert.Equal([W(1), W(5)], tiler.Board.On(1));
        AssertArranged([W(2), W(4)], Columns([0.5, 0.5], [1.0], [1.0]), Area2, screen: 2);
        // A landing beside W2 would give the same shape, so the trace says which it was.
        Assert.Single(traced, line => line.Contains($"{W(4).Value:X} arrived on screen 2, took the opening"));
    }

    // A window that opens beside a maximized window of the workspace (W5, set aside on screen 2) still goes to the screen
    // of the tile used last: W1, on screen 1. Screen 2 is left as it was.
    [Fact]
    public void A_window_opening_beside_a_maximized_window_goes_to_the_screen_of_the_tile_used_last()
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

    // The fewest-windows rule is still the last resort, and a maximized window of the workspace counts as a window of its
    // screen. Screen 1 is kept clear and nothing is used, so the window cannot stay on it. Screen 2 holds W3 and W5 (W5
    // maximized, set aside off the board: two windows) and screen 3 holds W6: screen 3 has fewer, so it wins. Without W5
    // counted the two screens would tie and the lowest number, screen 2, would take it.
    [Fact]
    public void Fewest_windows_counts_a_maximized_window_when_the_screen_it_opened_on_is_kept_clear()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.ScreenList.Add(FakeTileSurface.Screen(3, Area3));
        new[] { 3, 5 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        Exists(W(6), alpha, screen: 3);
        surface.Maximized.Add(W(5));
        Start(layout: KeptClearLayout());
        Assert.True(manager.SetKeptClear(1, true).IsSuccess);

        Opens(W(4), alpha, screen: 1);

        Assert.Equal([W(3)], tiler.Board.On(2));
        AssertArranged([W(6), W(4)], NewColumn, Area3, screen: 3);
        Assert.Empty(tiler.Board.On(1));
    }

    // The fewest-windows rule also decides when the screen of the tile used last is kept clear. W1 is used on screen 1,
    // which is kept clear, so the window goes to screen 2, the one with the fewest windows, and opens a new column beside W2.
    [Fact]
    public void Fewest_windows_decides_when_the_screen_of_the_tile_used_last_is_kept_clear()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        Start(layout: KeptClearLayout());
        Assert.True(manager.SetKeptClear(1, true).IsSuccess);
        Uses(W(1));

        Opens(W(3), alpha, screen: 1);

        Assert.Equal([W(1)], tiler.Board.On(1));
        AssertArranged([W(2), W(3)], NewColumn, Area2, screen: 2);
    }

    // Petre's option B, as it stands now. Screen 2: W2, W3, W5 with keep-space on; W5 closes, leaving two windows and an
    // opening. Screen 1 has one window. W1, on screen 1, was used last, so W4 goes there and opens a new column beside W1,
    // even though it opened on screen 2 next to the opening. The opening stays for a later window.
    [Fact]
    public void An_opening_on_a_screen_other_than_the_one_used_last_waits()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        new[] { 2, 3, 5 }.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        Start();
        Assert.True(manager.SetTileKeepsSpace(alpha.Id, true).IsSuccess);
        Closes(W(5));
        Uses(W(1));

        Opens(W(4), alpha, screen: 2);

        AssertArranged([W(1), W(4)], NewColumn);
        Assert.Equal([W(2), W(3)], tiler.Board.On(2));
    }

    // Two windows that arrive in one evaluate both go to the screen of the tile used last, which is fixed for the
    // evaluate: screens 1 and 2 hold one window each and W1, on screen 1, was used last. W3 opens a new column beside W1
    // and W4 stacks below it; screen 2 is left alone.
    [Fact]
    public void Two_windows_in_one_evaluate_both_go_to_the_screen_of_the_tile_used_last()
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

        AssertArranged([W(1), W(3), W(4)],
            Tree(Across(C(L, 1 - TileLanding.ColumnShare), C(Down(C(L, .5), C(L, .5)), TileLanding.ColumnShare))));
        Assert.Equal([W(2)], tiler.Board.On(2));
    }

    // Final review, I1 (a). No tile used yet (right after a restart), so the window's target is the screen it opened on,
    // screen 2, which shows only a maximized window of the workspace. It must not join that screen alone under the
    // maximized window: the fewest-windows rule sends it to screen 1, where it opens a new column beside W1.
    [Fact]
    public void A_window_opening_on_a_screen_with_only_a_maximized_window_lands_on_another_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        surface.Maximized.Add(W(2));
        Start();

        Opens(W(3), alpha, screen: 2);

        AssertArranged([W(1), W(3)], NewColumn);
        Assert.Empty(tiler.Board.On(2));
    }

    // Final review, I1 (b). Both arrivals of one evaluate go to screen 1, where W1 was used, like the first; neither joins
    // the screen that shows only a maximized window.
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

    // "let's respect which monitor i put it to": a window dropped on screen 1 stays there with screen 2 empty, in a new
    // column beside W1.
    [Fact]
    public void A_window_dropped_on_a_screen_does_not_go_to_an_empty_one()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(3), beta, screen: 1);
        Start();
        Uses(W(1));

        manager.AssignWindow(W(3), alpha.Id, monitor: 1);

        AssertArranged([W(1), W(3)], NewColumn);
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

        AssertArranged([W(1), W(3)], NewColumn);
        Assert.Empty(tiler.Board.On(2));
    }

    // Review focus 1, as it stands since task e4c54e09. Both open while the user is away, so they arrive in one evaluate
    // on the way back. The first takes the empty screen 2; screen 2 is then no longer empty, so the second goes to the
    // screen of W1, used last, and opens a new column beside it. Only one newcomer takes an empty screen.
    [Fact]
    public void Of_two_windows_in_one_evaluate_only_the_first_takes_the_empty_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Start();
        Uses(W(1));

        SwitchTo(beta);
        Opens(W(2), alpha, screen: 1);
        Opens(W(3), alpha, screen: 1);
        SwitchTo(alpha);

        AssertArranged([W(1), W(3)], NewColumn);
        Assert.Equal([W(2)], tiler.Board.On(2));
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

    // Screen 2 is empty and the window opened on it, but it is kept clear: W2 goes to screen 1, where W1 was used, and
    // opens a new column beside it.
    [Fact]
    public void A_new_window_never_goes_to_a_kept_clear_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Start(layout: KeptClearLayout());
        Assert.True(manager.SetKeptClear(2, true).IsSuccess);
        Uses(W(1));

        Opens(W(2), alpha, screen: 2);

        AssertArranged([W(1), W(2)], NewColumn);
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

    // WHAT IS NOT AN EMPTY SCREEN (review of task e4c54e09).

    // A screen whose tiles are all minimized is theirs: W2 and W3 on screen 2 are minimized, W4 opens and goes beside
    // W1 on screen 1, and the two come back to screen 2 as they were, with no newcomer in their way.
    [Fact]
    public void A_screen_whose_tiles_are_minimized_is_not_empty()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        Exists(W(3), alpha, screen: 2);
        Start();
        var shape = surface.Frames[W(2)];
        Minimizes(W(2), minimized: true);
        Minimizes(W(3), minimized: true);
        Uses(W(1));

        Opens(W(4), alpha, screen: 1);

        AssertArranged([W(1), W(4)], NewColumn);
        Assert.Empty(tiler.Board.On(2));

        Minimizes(W(2), minimized: false);
        Minimizes(W(3), minimized: false);

        Assert.Equal([W(2), W(3)], tiler.Board.On(2).OrderBy(w => w.Value).ToList());
        Assert.Equal(shape, surface.Frames[W(2)]);
    }

    // A minimized tile that has since moved to another workspace no longer holds its old screen: W2, minimized on screen
    // 2, now lives on beta, so screen 2 is empty for alpha again and W3 takes it.
    [Fact]
    public void A_minimized_tile_moved_to_another_workspace_no_longer_holds_its_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        Start();
        Minimizes(W(2), minimized: true);
        Uses(W(1));
        desktops.WindowPlacements[W(2)] = beta.DesktopId!.Value;

        Opens(W(3), alpha, screen: 1);

        Assert.Equal([W(3)], tiler.Board.On(2));
        Assert.Equal([W(1)], tiler.Board.On(1));
    }

    // Undo on the arrival label floats a newcomer that took the empty screen; it is still there, full size. The next
    // new window does not fill that screen again under it: it goes beside W1.
    [Fact]
    public void A_screen_showing_a_floated_window_of_the_workspace_is_not_empty()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Start();
        Uses(W(1));
        Opens(W(2), alpha, screen: 1);
        Assert.Equal([W(2)], tiler.Board.On(2));
        surface.ScreenOfWindow[W(2)] = 2;

        Assert.True(tiler.SetFloating(W(2), true).IsSuccess);
        Opens(W(3), alpha, screen: 1);

        AssertArranged([W(1), W(3)], NewColumn);
        Assert.Empty(tiler.Board.On(2));
    }

    // Task d5bcab67, Petre: "why was the window opened in the busy screen? another was free". Screen 2's only window of
    // the workspace was a Run box crushed to 4 px wide, which nobody can see. It does not hold the screen: the new window
    // takes it.
    [Fact]
    public void A_window_too_thin_to_see_does_not_hold_a_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        surface.CannotTile.Add(W(2));
        surface.Frames[W(2)] = new WindowRect(Area2.Left + 11, 600, Area2.Left + 15, 900);
        Start();
        Uses(W(1));

        Opens(W(3), alpha, screen: 1);

        Assert.Equal([W(3)], tiler.Board.On(2));
        Assert.Equal([W(1)], tiler.Board.On(1));
    }

    // The same Run box at its real size does hold the screen: the new window goes beside W1, as before.
    [Fact]
    public void A_visible_untileable_window_still_holds_its_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 2);
        surface.CannotTile.Add(W(2));
        surface.Frames[W(2)] = new WindowRect(Area2.Left + 11, 600, Area2.Left + 890, 900);
        Start();
        Uses(W(1));

        Opens(W(3), alpha, screen: 1);

        Assert.Empty(tiler.Board.On(2));
        Assert.Equal([W(1), W(3)], tiler.Board.On(1).OrderBy(w => w.Value).ToList());
    }

    // Tiling a floated window again is not a new window opening: it goes to the screen used last, not the empty one.
    [Fact]
    public void A_window_tiled_again_does_not_take_the_empty_screen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha, screen: 1);
        Exists(W(2), alpha, screen: 1);
        Start();
        Assert.True(tiler.SetFloating(W(2), true).IsSuccess);
        Uses(W(1));

        Assert.True(tiler.SetFloating(W(2), false).IsSuccess);

        Assert.Equal([W(1), W(2)], tiler.Board.On(1).OrderBy(w => w.Value).ToList());
        Assert.Empty(tiler.Board.On(2));
    }

    // Of two empty screens, neither of them the one the window opened on, the lower number is taken.
    [Fact]
    public void Of_two_empty_screens_the_lower_number_is_taken()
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
}
