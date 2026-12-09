using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// SEEING WHAT A NEW WINDOW DID, AND TAKING IT BACK (Tiler.Float.cs, task 33cb17a9): the arrival notice the app draws its
// flash from, and SetFloating, which Undo on the label and "Float this window" call.
public sealed partial class TilerTests
{
    // Undo: floating the newcomer takes it off its screen and puts the layout from before its arrival back, exactly.
    [Fact]
    public void Floating_a_newcomer_gives_the_screen_its_layout_back()
    {
        StartUnevenPairAndSplit();

        Assert.True(tiler.SetFloating(W(3), true).IsSuccess);

        AssertArranged([W(1), W(2)], TwoUneven);
        Same(TwoUneven, StoredOnAlpha().GetValueOrThrow());
        Assert.True(tiler.IsFloating(W(3)));
        Assert.Equal(Maybe<bool>.From(true), tiler.FloatOf(W(3)));
    }

    // A floating window stays out: an evaluate later (another window opening) does not bring it back.
    [Fact]
    public void A_floating_window_is_not_tiled_again_by_a_later_arrival()
    {
        StartUnevenPairAndSplit();
        tiler.SetFloating(W(3), true);

        Opens(W(4), alpha);

        Assert.False(tiler.Board.ScreenOf(W(3)).HasValue);
        Assert.True(tiler.Board.ScreenOf(W(4)).HasValue);
    }

    // A floated window sent to another workspace and brought back stays floating: the move's own path (OnWindowMoved,
    // which asks Eligible) must not place it, or it flaps in and out of a tile (review of task 33cb17a9).
    [Fact]
    public void A_floating_window_brought_back_from_another_workspace_stays_floating()
    {
        StartUnevenPairAndSplit();
        tiler.SetFloating(W(3), true);

        Assert.True(manager.MoveToDesktop(W(3), beta.DesktopId!.Value).IsSuccess);
        Assert.True(manager.MoveToDesktop(W(3), alpha.DesktopId!.Value).IsSuccess);

        Assert.False(tiler.Board.ScreenOf(W(3)).HasValue);
        AssertArranged([W(1), W(2)], TwoUneven);
    }

    // Tiling it again lets it arrive like a new window.
    [Fact]
    public void A_window_tiled_again_arrives_like_a_new_window()
    {
        StartUnevenPairAndSplit();
        tiler.SetFloating(W(3), true);

        Assert.True(tiler.SetFloating(W(3), false).IsSuccess);

        Assert.True(tiler.Board.ScreenOf(W(3)).HasValue);
        Assert.Equal(Maybe<bool>.From(false), tiler.FloatOf(W(3)));
    }

    // The pipe cannot float a window that never tiled; un-floating is always fine.
    [Fact]
    public void Floating_a_window_that_is_not_a_tile_is_refused()
    {
        StartUnevenPairAndSplit();

        Assert.True(tiler.SetFloating(W(42), true).IsFailure);
        Assert.True(tiler.SetFloating(W(42), false).IsSuccess);
        Assert.Equal(Maybe<bool>.None, tiler.FloatOf(W(42)));
    }

    // A window that closes stops floating, so a recycled handle does not come back floating.
    [Fact]
    public void A_closed_window_forgets_that_it_floated()
    {
        StartUnevenPairAndSplit();
        tiler.SetFloating(W(3), true);

        Closes(W(3));

        Assert.False(tiler.IsFloating(W(3)));
    }

    // The notice for a newcomer: its screen, the tiles before (without it) and after (with it), and the tile it moved.
    // W3 stacks below W2, so W2 is the one tile that changed, and W1 did not move.
    [Fact]
    public void An_arrival_is_announced_with_the_tiles_it_moved()
    {
        var notices = new List<TileArrivalNotice>();
        Exists(W(1), alpha);
        Exists(W(2), alpha);
        Start(layouts: [new ScreenTileLayout(AreaKey, TwoUneven)]);
        using var _ = tiler.Arrivals.Subscribe(notices.Add);
        Uses(W(1));

        Opens(W(3), alpha);

        var notice = Assert.Single(notices);
        Assert.Equal(W(3), notice.Window);
        Assert.Equal(1, notice.Screen);
        Assert.Equal(alpha.Id, notice.Workspace);
        Assert.Equal(new HashSet<WindowHandle> { W(1), W(2) }, notice.Before.Keys.ToHashSet());
        Assert.Equal(new HashSet<WindowHandle> { W(1), W(2), W(3) }, notice.After.Keys.ToHashSet());
        var moved = Assert.Single(notice.Moved);
        Assert.Equal(W(2), moved.Window);
        Assert.True(moved.To.Bottom < moved.From.Bottom);
        Assert.Equal(moved.From.Top, moved.To.Top);
    }

    // A window restored from minimized is not new (the user put it back), so it is not announced.
    [Fact]
    public void A_window_restored_from_minimized_is_not_announced()
    {
        StartUnevenPairAndSplit();
        Minimizes(W(3), true);
        var notices = new List<TileArrivalNotice>();
        using var _ = tiler.Arrivals.Subscribe(notices.Add);

        Minimizes(W(3), false);

        Assert.Empty(notices);
    }

    // --- a floated window docks again when it is let go by hand (Tiler.Float.cs, DockFloating) ------------------------
    //
    // Petre, after Undo: "it leaves the window for me to drag around but i can't dock it anymore". Any drag by hand of
    // a floated window docks it where it is let go, by the rules for a tile dragged in from another screen. Each test
    // starts from StartUnevenPairAndSplit with W3 floated by Undo, so the screen is W1 | W2 at 0.4 and 0.6 again.

    void StartWithW3Floated()
    {
        StartUnevenPairAndSplit();
        Assert.True(tiler.SetFloating(W(3), true).IsSuccess);
        AssertArranged([W(1), W(2)], TwoUneven);
    }

    // W1's tile as the screen shows it with W3 floating.
    static WindowRect W1Tile => GridLayout.Arrange(Area, 2, Gap, TwoUneven)[0];

    // The floated window is watched, so its drag is heard at all: without it there would be no Settled to dock on.
    [Fact]
    public void A_floated_window_is_watched_so_a_drag_can_dock_it()
    {
        StartWithW3Floated();

        Assert.Contains(W(3), surface.Watched.Last());
    }

    // (a) Let go by hand in W1's right zone: it goes beside W1 on the right, exactly as TileArrange.Drop makes it, and
    // it floats no more. It docks AIMED: no "opened here" notice and no landing column (it is no arrival).
    [Fact]
    public void A_floated_window_let_go_on_a_tiles_edge_docks_beside_it()
    {
        StartWithW3Floated();
        var notices = new List<TileArrivalNotice>();
        using var _ = tiler.Arrivals.Subscribe(notices.Add);
        // W3's own arrival, before it was floated, is in the trace already; only what the drop writes counts.
        traced.Clear();

        DroppedAt(W(3), W1Tile.Right - 40, (W1Tile.Top + W1Tile.Bottom) / 2, screen: 1);

        var (order, layout) = TileArrange.Drop([W(1), W(2)], TwoUneven, W(3), W(1), TileArrange.Zone.Right);
        AssertArranged(order, layout);
        Assert.Equal([W(1), W(3), W(2)], order);
        Assert.False(tiler.IsFloating(W(3)));
        Assert.Equal(Maybe<bool>.From(false), tiler.FloatOf(W(3)));
        Assert.Empty(notices);
        Assert.DoesNotContain(traced, line => line.Contains($"{W(3).Value:X} arrived"));
    }

    // (b) Moved without the mouse (the app moving itself, a keyboard snap): it stays floating and off the board, and
    // the screen is left exactly as it was, even with the pointer over a tile's edge.
    [Fact]
    public void A_floated_window_moved_without_the_mouse_stays_floating()
    {
        StartWithW3Floated();
        surface.PointerAt = (W1Tile.Right - 40, (W1Tile.Top + W1Tile.Bottom) / 2);
        var placed = surface.Placed.Count;

        Settles(W(3), new WindowRect(W1Tile.Right - 140, 300, W1Tile.Right + 500, 900));

        Assert.True(tiler.IsFloating(W(3)));
        Assert.False(tiler.Board.ScreenOf(W(3)).HasValue);
        AssertArranged([W(1), W(2)], TwoUneven);
        Assert.Equal(placed, surface.Placed.Count);
        Assert.Contains(traced, line => line.Contains("stays floating"));
    }

    // (c) The MIDDLE of a tile: a floated window has no slot to swap into, so it splits the tile across its longer
    // side (SettledMove.DecideFloating). W1 is taller than wide, so above its centre W3 stacks on top of it.
    [Fact]
    public void A_floated_window_let_go_on_the_middle_of_a_tile_splits_it()
    {
        StartWithW3Floated();

        DroppedAt(W(3), (W1Tile.Left + W1Tile.Right) / 2, (W1Tile.Top + W1Tile.Bottom) / 2 - 60, screen: 1);

        var (order, layout) = TileArrange.Drop([W(1), W(2)], TwoUneven, W(3), W(1), TileArrange.Zone.Top);
        AssertArranged(order, layout);
        Assert.Equal([W(3), W(1), W(2)], order);
        Assert.False(tiler.IsFloating(W(3)));
    }

    // (c) In the screen's left band, as for a tile dragged in from another screen: a full-height column on the left.
    [Fact]
    public void A_floated_window_let_go_in_a_screen_band_becomes_a_column()
    {
        StartWithW3Floated();

        DroppedAt(W(3), 20, 500, screen: 1);

        var (order, layout) = TileArrange.DropAtEdge([W(1), W(2)], TwoUneven, W(3), TileArrange.Zone.Left);
        AssertArranged(order, layout);
        Assert.Equal(W(3), order[0]);
        Assert.False(tiler.IsFloating(W(3)));
    }

    // A floated window that cannot take a tile (maximized: Windows maximizes a window dragged to the top of the screen)
    // stays floating, even let go by hand.
    [Fact]
    public void A_floated_window_let_go_maximized_stays_floating()
    {
        StartWithW3Floated();
        surface.Maximized.Add(W(3));

        DroppedAt(W(3), W1Tile.Right - 40, 500, screen: 1);

        Assert.True(tiler.IsFloating(W(3)));
        AssertArranged([W(1), W(2)], TwoUneven);
    }

    // The preview while it is dragged is where the drop puts it, and letting go hides it.
    [Fact]
    public void Dragging_a_floated_window_previews_where_it_docks_and_the_drop_lands_there()
    {
        StartWithW3Floated();
        var (order, layout) = TileArrange.Drop([W(1), W(2)], TwoUneven, W(3), W(1), TileArrange.Zone.Right);
        var landing = GridLayout.Arrange(Area, 3, Gap, layout)[order.ToList().IndexOf(W(3))];

        surface.Settling.Add(W(3));
        surface.PointerAt = (W1Tile.Right - 40, (W1Tile.Top + W1Tile.Bottom) / 2);
        surface.Frames[W(3)] = new WindowRect(W1Tile.Right - 140, 300, W1Tile.Right + 500, 900);
        surface.MovingSubject.OnNext(W(3));

        Assert.Equal([new TilePreview(landing, Dragged: true)], surface.Previews.Last());

        surface.Settling.Remove(W(3));
        DroppedAt(W(3), W1Tile.Right - 40, (W1Tile.Top + W1Tile.Bottom) / 2, screen: 1);

        Assert.Empty(surface.Previews.Last());
        Assert.Equal(landing, surface.Frames[W(3)]);
    }

    // --- half of an empty screen (SettledMove's IntoHalf, TileArrange.HalfOfEmpty) ---------------------------------
    //
    // Petre: "let's also do docking on a half of the screen when the screen is empty". Screen 2 holds no tile; W1 and
    // W2 are on screen 1.

    const string Area2Key = "1920,0,3840,1040";

    void StartWithEmptySecondScreen()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        new[] { 1, 2, 3 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
    }

    Maybe<TileLayout> StoredOnScreen2() =>
        manager.State.Workspaces.First(w => w.Id == alpha.Id).TileLayouts
            .TryFirst(s => s.Screen == Area2Key)
            .Map(s => s.Layout);

    // (d) A tile dragged into the left zone of the empty screen takes its left half; the right half is kept open.
    [Fact]
    public void A_tile_let_go_near_the_left_edge_of_an_empty_screen_takes_its_left_half()
    {
        StartWithEmptySecondScreen();

        DroppedAt(W(1), Area2.Left + 100, 500, screen: 2);

        Assert.Equal([W(2), W(3)], tiler.Board.On(1));
        AssertArranged([W(1)], TileArrange.HalfOfEmpty(TileArrange.Zone.Left), Area2, screen: 2);
        Assert.Equal("A[L 0.5, L 0.5] open 1", Text(StoredOnScreen2().GetValueOrThrow()));
        Assert.True(surface.Frames[W(1)].Right < (Area2.Left + Area2.Right) / 2);
    }

    // (d) The middle of the empty screen still takes all of it, as before the halves.
    [Fact]
    public void A_tile_let_go_in_the_middle_of_an_empty_screen_takes_all_of_it()
    {
        StartWithEmptySecondScreen();

        DroppedAt(W(1), (Area2.Left + Area2.Right) / 2, 520, screen: 2);

        AssertTiled([W(1)], Area2, screen: 2);
        Assert.Equal(Maybe<TileLayout>.None, StoredOnScreen2());
    }

    // (d) A floated window let go near the right edge of the empty screen takes the right half; the left is kept open,
    // and the next window that arrives there fills it.
    [Fact]
    public void A_floated_window_let_go_near_the_right_edge_of_an_empty_screen_takes_its_right_half()
    {
        StartWithEmptySecondScreen();
        Assert.True(tiler.SetFloating(W(3), true).IsSuccess);

        DroppedAt(W(3), Area2.Right - 100, 500, screen: 2);

        Assert.False(tiler.IsFloating(W(3)));
        AssertArranged([W(3)], TileArrange.HalfOfEmpty(TileArrange.Zone.Right), Area2, screen: 2);

        Opens(W(5), alpha, screen: 2);

        Assert.Equal([W(5), W(3)], tiler.Board.On(2));
        Assert.Equal(GridLayout.Arrange(Area2, 2, Gap, Tree(Across(C(L, 0.5), C(L, 0.5)))), FramesOf(5, 3));
    }

    // While a tile is dragged over the empty screen, the preview is the half it will take, and in the middle the whole
    // screen.
    [Fact]
    public void Dragging_a_tile_over_an_empty_screen_previews_the_half_or_the_whole()
    {
        StartWithEmptySecondScreen();
        surface.Settling.Add(W(1));
        surface.ScreenOfWindow[W(1)] = 2;
        surface.Frames[W(1)] = new WindowRect(Area2.Left + 50, 400, Area2.Left + 650, 800);

        surface.PointerAt = (Area2.Left + 100, 500);
        surface.MovingSubject.OnNext(W(1));
        var half = GridLayout.Arrange(Area2, 1, Gap, TileArrange.HalfOfEmpty(TileArrange.Zone.Left))[0];
        Assert.Equal([new TilePreview(half, Dragged: true)], surface.Previews.Last());

        surface.PointerAt = ((Area2.Left + Area2.Right) / 2, 520);
        surface.MovingSubject.OnNext(W(1));
        Assert.Equal([new TilePreview(Grid(1, Area2)[0], Dragged: true)], surface.Previews.Last());
    }

    // --- a resize is not a dock (review of this change; Tiler.Float.cs, MovedAfloat) ----------------------------------

    // Dragging a floated window's LEFT border by hand, with the pointer over W1's right zone: a resize (one edge moved,
    // the opposite one held), so no preview while it goes on and no dock when it ends. Floating to size a window freely
    // keeps working.
    [Fact]
    public void Resizing_a_floated_window_by_hand_neither_previews_nor_docks_it()
    {
        StartWithW3Floated();
        var was = surface.Frames[W(3)];
        var resized = was with { Left = W1Tile.Right - 60 };
        var previews = surface.Previews.Count;

        surface.Settling.Add(W(3));
        surface.PointerAt = (W1Tile.Right - 60, (was.Top + was.Bottom) / 2);
        surface.Frames[W(3)] = resized;
        surface.MovingSubject.OnNext(W(3));
        Assert.Equal(previews, surface.Previews.Count);

        surface.Settling.Remove(W(3));
        surface.MovedByHand.Add(W(3));
        Settles(W(3), resized);
        surface.MovedByHand.Remove(W(3));

        Assert.True(tiler.IsFloating(W(3)));
        Assert.Equal(resized, surface.Frames[W(3)]);
        AssertArranged([W(1), W(2)], TwoUneven);
        Assert.Contains(traced, line => line.Contains("resized or restored from maximized"));
    }

    // The resize is remembered as the window's new frame, so moving it afterwards docks it as usual.
    [Fact]
    public void A_floated_window_moved_after_a_resize_still_docks()
    {
        StartWithW3Floated();
        var resized = surface.Frames[W(3)] with { Left = W1Tile.Right - 60 };
        surface.PointerAt = (W1Tile.Right - 60, 700);
        surface.MovedByHand.Add(W(3));
        Settles(W(3), resized);
        surface.MovedByHand.Remove(W(3));
        Assert.True(tiler.IsFloating(W(3)));

        DroppedAt(W(3), W1Tile.Right - 40, (W1Tile.Top + W1Tile.Bottom) / 2, screen: 1);

        Assert.False(tiler.IsFloating(W(3)));
        Assert.Equal([W(1), W(3), W(2)], tiler.Board.On(1));
    }

    // A floating window maximized, then restored by double-clicking its title bar: the second click is a button down
    // (ByHand) and the pointer sits in the screen's top band, but it was maximized at its last Settled, so this is a
    // restore and it stays floating. The next real drag docks it.
    [Fact]
    public void A_floated_window_restored_from_maximized_by_hand_stays_floating()
    {
        StartWithW3Floated();
        var restoredTo = surface.Frames[W(3)];
        surface.Maximized.Add(W(3));
        surface.PointerAt = (900, 10);
        surface.MovedByHand.Add(W(3));
        Settles(W(3), Area);
        Assert.True(tiler.IsFloating(W(3)));

        surface.Maximized.Remove(W(3));
        Settles(W(3), restoredTo);
        surface.MovedByHand.Remove(W(3));

        Assert.True(tiler.IsFloating(W(3)));
        AssertArranged([W(1), W(2)], TwoUneven);

        DroppedAt(W(3), W1Tile.Right - 40, (W1Tile.Top + W1Tile.Bottom) / 2, screen: 1);
        Assert.False(tiler.IsFloating(W(3)));
    }

    // --- a lone window in one half, dragged into the other (TileArrange.IntoOpening) ---------------------------------

    // W1 alone in the left half of its screen, the right half kept open (HalfOfEmpty), dragged into the right half: it
    // moves there and the left half becomes the opening. The preview drew the right half, and the drop lands there; it
    // used to take the whole screen (the opening was filled after the window's own leaf was removed, leaving one leaf).
    [Fact]
    public void A_lone_window_dragged_into_the_other_half_moves_there_and_leaves_its_half_open()
    {
        Exists(W(1), alpha);
        Start(layouts: [new ScreenTileLayout(AreaKey, TileArrange.HalfOfEmpty(TileArrange.Zone.Left))]);
        AssertArranged([W(1)], TileArrange.HalfOfEmpty(TileArrange.Zone.Left));
        var right = GridLayout.Arrange(Area, 1, Gap, TileArrange.HalfOfEmpty(TileArrange.Zone.Right))[0];

        surface.Settling.Add(W(1));
        surface.PointerAt = (1500, 500);
        surface.Frames[W(1)] = new WindowRect(1300, 400, 2000, 900);
        surface.MovingSubject.OnNext(W(1));
        Assert.Equal([new TilePreview(right, Dragged: true)], surface.Previews.Last());

        surface.Settling.Remove(W(1));
        DroppedAt(W(1), 1500, 500, screen: 1);

        Assert.Equal(right, surface.Frames[W(1)]);
        Assert.Equal("A[L 0.5, L 0.5] open 0", Text(StoredOnAlpha().GetValueOrThrow()));
    }
}
