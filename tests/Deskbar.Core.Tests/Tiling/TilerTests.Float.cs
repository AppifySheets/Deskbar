using CSharpFunctionalExtensions;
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
}
