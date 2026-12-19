using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// PINNED TILES, the arithmetic (the Tiler's side is Tiler.Lock.cs). Petre: "one option should be to pin that window
// there", "not let other windows resize it". A pinned tile keeps its exact rectangle: new windows and closing windows
// tile around it in the rest of its screen, and only the user's own hand moves its edges.
//
// The rectangle is kept as a PinSpan, the leaf's edges as fractions of the screen's inner area (0 is the left or top
// edge, 1 the right or bottom one), read off the layout when the pin is set (SpanOf). Fractions rather than pixels,
// so a work area that changes size (a taskbar moved, a DPI change) scales the pin with it instead of breaking it.
//
// HOLDING (Held). After any change to a layout the Tiler brings the pinned leaf back to its span by changing SHARES
// only, never the tree's shape: walking from the root down to the pinned leaf, every split on the way gives the
// child that holds the leaf the interval the pin needs on that split's axis, and the children before and after it
// share what is left on their side in the proportions they had. So:
//   - a new window that halved a neighbour (or added a column) leaves the pinned tile's size alone: the others in
//     its split shrink instead;
//   - a neighbour that closed hands its share to the pinned tile's OTHER siblings, not to the pinned tile;
//   - a separator moved by anything but the user's hand is pushed back to the pinned tile's edge. A drag by hand is not held: the
//     Tiler takes the pin off for it and pins the tile again where the drag left it (Tiler.Lock.cs, task ea5b8ab0).
// The deepest split along an axis on the leaf's path sets the leaf's interval on that axis exactly; a split higher up
// along the same axis only has to CONTAIN it (Across[Down[Across[P, X], Y], Z]: the outer column must hold P's
// width, but setting it to exactly P's width would squeeze X to nothing), so it keeps its interval when that already
// contains the pin's and grows only as far as needed.
//
// What cannot be held is left as close as the tree allows, never forced into a layout that cannot be laid out:
//   - a leaf that is the FIRST child of a split starts where the split starts, and the LAST child ends where it
//     ends. With nothing beside it on that side (its last neighbour on the right closed) it grows to the edge; the
//     next window to land beside it gives the space back, because the span is still the pin's.
//   - every other child keeps at least MinShareOfSpan of the split (or less on a split with very many children), so
//     a pin never squeezes a neighbour to nothing; the pinned tile gives way first.
// A layout the hold does not change comes back equal (shares within rounding), so holding a layout that already
// holds the pin stores nothing.
public static class TilePin
{
    // The smallest part of the inner area a neighbour of a pinned tile is left with on its axis, so holding a pin
    // never makes a tile too thin to use or lay out. 4% of a 2560 px screen is about 100 px.
    const double MinShareOfSpan = 0.04;

    // Where a pinned tile sits: its edges as fractions of the screen's inner area.
    public sealed record PinSpan(double Left, double Top, double Right, double Bottom);

    // The span of leaf number `leaf` (depth-first, as TileLayout numbers them) in `layout`. A leaf outside the layout
    // is a caller bug and throws, as TileLayout.ShareOf does.
    public static PinSpan SpanOf(TileLayout layout, int leaf) =>
        leaf >= 0 && leaf < layout.Count
            ? Path(layout.Root, leaf).Aggregate(new PinSpan(0, 0, 1, 1), (span, step) => Narrowed(span, step.Branch, ChildInterval(step.Branch, step.Child, Interval(span, step.Branch.Axis))))
            : throw new ArgumentOutOfRangeException(nameof(leaf), leaf, "There is no such leaf in this layout.");

    // `layout` with leaf number `leaf` brought back to `pin` as far as its shape allows (see the header). The shape
    // and the opening never change, only shares; a leaf outside the layout leaves it as it is.
    public static TileLayout Held(TileLayout layout, int leaf, PinSpan pin) =>
        leaf >= 0 && leaf < layout.Count
            ? TileLayout.Normal(HoldNode(layout.Root, leaf, new PinSpan(0, 0, 1, 1), pin), layout.Opening)
            : layout;

    // Several pins on one screen, each `(leaf, span)`, in the order they are to be honoured (the Tiler passes the
    // screen's slot order).
    //
    // Holding one can move a split another one sits in, so the pins are held in turn and then once more: a second pass
    // settles any pair that only disturbs each other along one shared split, which is the case two tiles pinned side by
    // side make.
    //
    // And holding every pin is not always possible without squeezing the tiles that are not pinned: two pinned halves
    // and a newcomer leave the newcomer nothing. So the pins are taken ONE AT A TIME, each kept only when, with it and
    // the pins kept before it held, every leaf that is not held still has room: at least MinTile of the screen on each
    // axis, or what it had in `layout` when that was less already. A pin that does not fit is not held in this fit
    // (its tile is laid out like any other); its span stays the pin's, so it is held again as soon as there is room,
    // for example when the newcomer closes. The previous answer, before this rule, was a 4% sliver for the newcomer.
    public static TileLayout HeldAll(TileLayout layout, IReadOnlyList<(int Leaf, PinSpan Pin)> pins) =>
        pins.Aggregate(
                (Layout: layout, Kept: (IReadOnlyList<(int Leaf, PinSpan Pin)>)[]),
                (acc, pin) => HeldTwice(layout, [.. acc.Kept, pin]) is var tried && Roomy(layout, tried, [.. acc.Kept, pin])
                    ? (tried, [.. acc.Kept, pin])
                    : acc)
            .Layout;

    // The smallest part of the screen, on each axis, that a tile which is not pinned keeps when pins are held (HeldAll):
    // a tenth, about 190 px of a 1920 px screen, so a newcomer beside two pinned tiles is still a usable window. It was
    // 0.15 at first; a pinned right half beside three narrow columns then lost its width to a newcomer although every
    // column would have kept 12.5% of the screen, which is narrow but usable, and keeping the pin is the point.
    const double MinTile = 0.10;

    // ---- internals -------------------------------------------------------------------------------------------

    // Every pin held in turn, twice over (HeldAll's header).
    static TileLayout HeldTwice(TileLayout layout, IReadOnlyList<(int Leaf, PinSpan Pin)> pins) =>
        Enumerable.Range(0, 2).Aggregate(layout, (held, _) => pins.Aggregate(held, (l, p) => Held(l, p.Leaf, p.Pin)));

    // True when every leaf of `held` that is not one of `pins` keeps room on both axes: MinTile of the screen, or its
    // size in `fitted` when that was smaller already. Both layouts have the same shape (holding changes shares only).
    static bool Roomy(TileLayout fitted, TileLayout held, IReadOnlyList<(int Leaf, PinSpan Pin)> pins) =>
        Enumerable.Range(0, held.Count)
            .Where(leaf => pins.All(p => p.Leaf != leaf))
            .All(leaf => SpanOf(fitted, leaf) is var was && SpanOf(held, leaf) is var now
                && Width(now) >= Math.Min(Width(was), MinTile) - 1e-9
                && Height(now) >= Math.Min(Height(was), MinTile) - 1e-9);

    static double Width(PinSpan span) => span.Right - span.Left;

    static double Height(PinSpan span) => span.Bottom - span.Top;

    // One split on the way down to a leaf: the branch and which of its children holds the leaf.
    sealed record Step(TileBranch Branch, int Child);

    // The splits from `node` down to its leaf number `leaf`, outermost first. Empty when `node` is that leaf.
    static IReadOnlyList<Step> Path(TileNode node, int leaf)
    {
        if (node is not TileBranch b) return [];
        var (index, before) = ChildHolding(b, leaf);
        return [new Step(b, index), .. Path(b.Children[index].Node, leaf - before)];
    }

    static TileNode HoldNode(TileNode node, int leaf, PinSpan region, PinSpan pin)
    {
        if (node is not TileBranch b) return node;
        var (k, before) = ChildHolding(b, leaf);
        var n = b.Children.Count;
        var (r0, r1) = Interval(region, b.Axis);
        var (t0, t1) = Interval(pin, b.Axis);
        var (cur0, cur1) = ChildInterval(b, k, (r0, r1));
        var span = r1 - r0;

        // The deepest split along this axis sets the leaf's interval; a higher one only has to contain it.
        var deeper = Path(b.Children[k].Node, leaf - before).Any(s => s.Branch.Axis == b.Axis);
        var (want0, want1) = deeper ? (Math.Min(cur0, t0), Math.Max(cur1, t1)) : (t0, t1);

        // The first child starts where the split starts and the last ends where it ends; every other child keeps its
        // floor, so the pinned child gives way first (header).
        var floor = Math.Min(MinShareOfSpan, span / (2.0 * n));
        var c0 = k == 0 ? r0 : Math.Clamp(want0, r0 + k * floor, r1);
        var c1 = k == n - 1 ? r1 : Math.Clamp(want1, r0, r1 - (n - 1 - k) * floor);
        if (c1 - c0 < floor) (c0, c1) = (cur0, cur1);

        // Shares: the pinned child its interval, the children on each side what is left there, in the proportions
        // they had among themselves.
        var beforeSum = b.Children.Take(k).Sum(c => c.Share);
        var afterSum = b.Children.Skip(k + 1).Sum(c => c.Share);
        var children = b.Children
            .Select((c, i) => i == k
                ? new TileChild(HoldNode(c.Node, leaf - before, Narrowed(region, b, (c0, c1)), pin), (c1 - c0) / span)
                : i < k
                    ? c with { Share = c.Share / beforeSum * (c0 - r0) / span }
                    : c with { Share = c.Share / afterSum * (r1 - c1) / span })
            .ToValueList();
        return b with { Children = children };
    }

    // The interval of a span on an axis: left to right for Across, top to bottom for Down.
    static (double From, double To) Interval(PinSpan span, Axis axis) =>
        axis == Axis.Across ? (span.Left, span.Right) : (span.Top, span.Bottom);

    // A span with its interval on the branch's axis replaced.
    static PinSpan Narrowed(PinSpan span, TileBranch b, (double From, double To) interval) =>
        b.Axis == Axis.Across ? span with { Left = interval.From, Right = interval.To } : span with { Top = interval.From, Bottom = interval.To };

    // Child number `k`'s interval inside the branch's interval `region`, from the shares before it and its own.
    static (double From, double To) ChildInterval(TileBranch b, int k, (double From, double To) region)
    {
        var span = region.To - region.From;
        var from = region.From + span * b.Children.Take(k).Sum(c => c.Share);
        return (from, from + span * b.Children[k].Share);
    }

    // The child of `b` holding leaf number `leaf` (counted inside b) and how many leaves come before that child.
    static (int Index, int Before) ChildHolding(TileBranch b, int leaf)
    {
        var counts = b.Children.Select(c => Leaves(c.Node)).ToList();
        var index = Enumerable.Range(0, counts.Count).First(i => leaf < counts.Take(i + 1).Sum());
        return (index, counts.Take(index).Sum());
    }

    static int Leaves(TileNode node) => node is TileBranch b ? b.Children.Sum(c => Leaves(c.Node)) : 1;
}
