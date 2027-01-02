using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// JUMPING TO THE TILE BESIDE THE ACTIVE ONE (Tiler.Jump.cs, Deskbar task 5b3106be), through the shared harness. Four
// windows tile as a 2x2 grid in column order: W1 top left, W2 bottom left, W3 top right, W4 bottom right.
public sealed partial class TilerTests
{
    Maybe<WindowHandle> Jump(WindowHandle from, TileDirection direction)
    {
        monitor.ForegroundWindow = from;
        return tiler.TileBeside(direction).Value;
    }

    void InFront(WindowHandle h)
    {
        monitor.ForegroundWindow = h;
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Activated, Info(h)));
    }

    void StartWith(int first, params int[] second)
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Enumerable.Range(1, first).ToList().ForEach(n => Exists(W(n), alpha));
        second.ToList().ForEach(n => Exists(W(n), alpha, screen: 2));
        Start();
    }

    [Theory]
    [InlineData(1, TileDirection.Right, 3)]
    [InlineData(1, TileDirection.Down, 2)]
    [InlineData(4, TileDirection.Left, 2)]
    [InlineData(4, TileDirection.Up, 3)]
    public void A_jump_goes_to_the_tile_on_that_side(int from, TileDirection direction, int to)
    {
        StartWith(4);
        // Used last, and still not chosen over the tile in the same row.
        InFront(W(from == 1 ? 4 : 1));

        Assert.Equal(W(to), Jump(W(from), direction));
    }

    [Theory]
    [InlineData(TileDirection.Left)]
    [InlineData(TileDirection.Up)]
    public void With_nothing_that_way_there_is_no_jump(TileDirection direction)
    {
        StartWith(4);

        Assert.True(Jump(W(1), direction).HasNoValue);
    }

    // Three windows: W1 fills the left column, W2 over W3 on the right.
    [Fact]
    public void Beside_a_stack_the_jump_goes_to_the_one_used_last()
    {
        new[] { 1, 2, 3 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start(layouts: [new ScreenTileLayout(AreaKey, Columns([0.5, 0.5], [1.0], [0.6, 0.4]))]);

        Assert.Equal(W(2), Jump(W(1), TileDirection.Right));
        InFront(W(3));
        InFront(W(1));

        Assert.Equal(W(3), Jump(W(1), TileDirection.Right));
    }

    [Fact]
    public void At_an_edge_the_jump_crosses_to_the_near_side_of_the_next_screen()
    {
        StartWith(1, 5, 6);

        Assert.Equal(W(5), Jump(W(1), TileDirection.Right));
        Assert.Equal(W(1), Jump(W(5), TileDirection.Left));
        Assert.True(Jump(W(6), TileDirection.Right).HasNoValue);
    }

    // A maximized window alone on its screen is what that screen shows; one over other tiles is covered again as soon as
    // any tile is activated (RaiseTogether), so the jump goes to the tile.
    [Theory]
    [InlineData(false, 5)]
    [InlineData(true, 6)]
    public void A_maximized_window_is_a_target_only_on_a_screen_without_tiles(bool tileThereToo, int to)
    {
        surface.Maximized.Add(W(5));
        StartWith(1, tileThereToo ? [5, 6] : [5]);

        Assert.Equal(W(to), Jump(W(1), TileDirection.Right));
    }

    [Fact]
    public void From_a_maximized_window_the_jump_leaves_its_screen()
    {
        StartWith(2, 5);
        surface.Maximized.Add(W(1));
        Settles(W(1), Area);

        Assert.Equal(W(5), Jump(W(1), TileDirection.Right));
        Assert.True(Jump(W(1), TileDirection.Left).HasNoValue);
    }

    // A floating window over the left column: the right column is to its right, and the tile beneath it is where a jump
    // ends up when nothing else lies that way.
    [Fact]
    public void From_a_floating_window_the_jump_goes_by_its_middle()
    {
        StartWith(3);
        Assert.True(tiler.SetFloating(W(3), true).IsSuccess);
        surface.Frames[W(3)] = new WindowRect(100, 100, 500, 500);

        Assert.Equal(W(2), Jump(W(3), TileDirection.Right));
        Assert.Equal(W(1), Jump(W(3), TileDirection.Left));
    }

    [Fact]
    public void With_no_window_in_front_the_jump_goes_to_the_tile_used_last()
    {
        StartWith(3);
        InFront(W(2));
        monitor.ForegroundWindow = Maybe<WindowHandle>.None;

        Assert.Equal(W(2), tiler.TileBeside(TileDirection.Left).Value);
    }

    [Fact]
    public void An_untiled_workspace_refuses()
    {
        Exists(W(1), alpha);
        Start(alphaTiled: false);

        Assert.True(tiler.TileBeside(TileDirection.Left).IsFailure);
    }
}
