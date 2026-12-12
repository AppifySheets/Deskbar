using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// WHERE A NEW WINDOW LANDS ON A TILED SCREEN: ONE COLUMN AT THE EDGE AWAY FROM YOU (task 33cb17a9, 2026-12-07).
//
// Petre: "i find it's uncomfortable new windows appear randomly and i can't follow what just happened". Measured on his
// trace that morning: of 31 windows tiled as they opened, 14 went to a screen he was not working on (the fewest-windows
// rule) and the other 17 halved the tile he was using. From the options he picked "D": a fixed landing place (this file)
// plus a flash that shows what changed, with an Undo (TileArrivalNotice, drawn by the app). The mockup he approved:
// https://claude.ai/artifact/AR8nmykiwBx2XQEXxc1RLo
//
// The rule, on the screen the Tiler already chose (Tiler.Arrival.cs picks the screen, and fills an empty screen or a
// kept opening before it gets here):
//
//   COLUMNS are the children of the root when the root splits Across; any other root is ONE column (a lone window, or
//   a stack running the full width).
//
//   1. With two columns or more, newcomers stack in the RIGHT-hand column, at its bottom, its rows evened: a column of
//      k rows gives the newcomer 1/(k+1) and keeps k/(k+1) of every row's share (TileLayout.InsertBeside merging into
//      the column's Down split). No other column moves.
//   2. When the right-hand column holds a window to KEEP (the tile you used last on this screen, a locked tile, one of
//      the latest windows of a split-last app, or a tile still being restored from maximized), the LEFT-hand column
//      takes the newcomer instead, the same way. Petre's "the tile you work in never shrinks".
//   3. When both edge columns hold one, or there is only one column, a NEW column opens at the right edge, a third of
//      the screen wide (ColumnShare), and every other column narrows in proportion. With one window that is the
//      mockup's first picture: the window you work in goes to two thirds, once; later newcomers stack in the new column.
//      EXCEPT beside a PINNED tile (Tiler.Lock.cs, task 124d6d06): when the right-hand column holds a pinned tile and
//      the left-hand one does not, the new column opens at the LEFT edge instead. A new column beyond a pinned tile at
//      the right edge would leave the Tiler's hold no way to keep that tile's rectangle (the newcomer would sit between
//      it and the screen's edge), so the pinned tile shrank anyway; at the left edge, the hold gives it its width back
//      and the other columns make the room.
//
// No floor: a column keeps stacking past four rows (the mockup says so), and the Tiler's own minimum-size handling
// (Tiler.Minimums.cs) still keeps a window that will not shrink from overlapping its neighbours.
//
// Pure, like TileArrange: the Tiler calls it, and the tests reach every case without Windows.
public static class TileLanding
{
    // The width of a column opened by rule 3, as a share of the screen's inner width.
    public const double ColumnShare = 1.0 / 3;

    // Which rule placed the newcomer, for the trace and the tests.
    public enum Where { RightColumn, LeftColumn, NewColumn, NewLeftColumn }

    // `newcomer` placed on a screen holding `order` (at least one window), laid out as `layout`. An opening the layout
    // keeps for these windows is closed first: the Tiler fills a kept opening BEFORE it gets here, so one still present
    // means nothing wanted it. A layout that does not describe these windows is read as the automatic one for the
    // count, as TileArrival did. Returns the new order (the newcomer at its leaf's slot), the new layout, and the rule.
    // `pinned` are the pinned tiles among `keep` (rule 3's exception); none when left out.
    public static (IReadOnlyList<WindowHandle> Order, TileLayout Layout, Where Where) Land(
        IReadOnlyList<WindowHandle> order, TileLayout layout, WindowHandle newcomer, IReadOnlySet<WindowHandle> keep,
        IReadOnlySet<WindowHandle>? pinned = null)
    {
        if (order.Count == 0) throw new ArgumentException("A landing needs a screen with at least one window.", nameof(order));
        var open = layout.HasOpeningFor(order.Count) ? TileArrange.Closed(layout) : layout;
        var read = open.Count == order.Count ? open : TileLayout.Automatic(order.Count);

        var columns = ColumnsOf(read);
        bool Holds((int First, int Leaves) column) =>
            order.Skip(column.First).Take(column.Leaves).Any(keep.Contains);
        bool HoldsPinned((int First, int Leaves) column) =>
            pinned is not null && order.Skip(column.First).Take(column.Leaves).Any(pinned.Contains);

        var (layoutAfter, leaf, where) = columns.Count >= 2 && !Holds(columns[^1]) ? Stack(read, columns[^1], Where.RightColumn)
            : columns.Count >= 2 && !Holds(columns[0]) ? Stack(read, columns[0], Where.LeftColumn)
            : columns.Count >= 2 && HoldsPinned(columns[^1]) && !HoldsPinned(columns[0]) ? NewColumn(read, TileArrange.Zone.Left)
            : NewColumn(read, TileArrange.Zone.Right);

        var next = order.ToList();
        next.Insert(leaf, newcomer);
        return (next, layoutAfter, where);
    }

    // The columns as leaf ranges (first leaf, how many), left to right. A root that does not split Across is one column.
    static IReadOnlyList<(int First, int Leaves)> ColumnsOf(TileLayout layout) =>
        layout.Root is TileBranch { Axis: Axis.Across } across
            ? across.Children
                .Select(c => TileLayout.LeafCount(c.Node))
                .Aggregate(new List<(int First, int Leaves)>(), (list, leaves) =>
                {
                    list.Add((list.Count == 0 ? 0 : list[^1].First + list[^1].Leaves, leaves));
                    return list;
                })
            : [(0, layout.Count)];

    // Rules 1 and 2: a new bottom row of `column`, taking 1/(k+1) of it for a column of k rows. In normal form a child
    // of an Across root is a leaf or a Down split, so k is that split's child count, or 1 for a leaf.
    static (TileLayout Layout, int Leaf, Where Where) Stack(TileLayout layout, (int First, int Leaves) column, Where where)
    {
        var rows = layout.Root is TileBranch across
            ? across.Children
                .Select(c => c.Node)
                .Where((node, i) => across.Children.Take(i).Sum(c => TileLayout.LeafCount(c.Node)) == column.First)
                .Select(node => node is TileBranch { Axis: Axis.Down } down ? down.Children.Count : 1)
                .First()
            : 1;
        var (next, leaf) = layout.InsertBeside(column.First, column.Leaves, TileArrange.Zone.Bottom, 1.0 / (rows + 1));
        return (next, leaf, where);
    }

    // Rule 3: a new column of ColumnShare beside the whole layout, on `side` (Right, or Left beside a pinned right-hand
    // column). Wrapping the root and letting Normal merge an Across root into it scales every old column by
    // 1 - ColumnShare.
    static (TileLayout Layout, int Leaf, Where Where) NewColumn(TileLayout layout, TileArrange.Zone side)
    {
        var (next, leaf) = layout.InsertBeside(0, layout.Count, side, ColumnShare);
        return (next, leaf, side == TileArrange.Zone.Left ? Where.NewLeftColumn : Where.NewColumn);
    }
}
