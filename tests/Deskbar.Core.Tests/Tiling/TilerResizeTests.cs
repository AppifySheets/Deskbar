using System.Reactive;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tiling;
using static Deskbar.Core.Tests.Tiling.Trees;

namespace Deskbar.Core.Tests.Tiling;

// The Tiler's half of resizable tiles (docs/superpowers/specs/2026-11-08-tile-resize-design.md). Petre: "i want
// to be able to resize tiles by dragging the separation" and "keep my sizes". Built like TilerTests: a started
// WorkspaceManager over the fakes and a FakeTileSurface, with FakeTileSurface.MovedByHand standing for "a mouse
// button was down during the change".
//
// The numbers, worked once so every test can use them. The work area is 1920x1040 and the gap 8, so the inner
// area (inside the outer gap) is 8,8 to 1912,1032: 1904 wide and 1024 high, and each side of a shared edge
// takes 4 px of the gap. Two equal tiles are 8..956 and 964..1912. Dragging the left tile's right edge to 1337
// puts the split at 1341 (the edge plus half the gap), a column fraction of 1333/1904, so the right tile then
// starts at 1345: exactly one gap further on.
public sealed class TilerResizeTests : IDisposable
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly FakeTileSurface surface = new();
    readonly List<string> traced = [];

    readonly Workspace alpha = new(Guid.NewGuid(), "Alpha", Guid.NewGuid());
    readonly Workspace beta = new(Guid.NewGuid(), "Beta", Guid.NewGuid());

    // The windows whose drop on a bar row is pending, as the bar would report them.
    readonly HashSet<WindowHandle> dropping = [];

    // How many of surface.Placed have already come back as their own Settled (see Echo).
    int echoed;

    // The Tiler's clock, moved by hand for the grace period of a returning screen.
    DateTimeOffset time = new(2026, 11, 8, 12, 0, 0, TimeSpan.Zero);

    WorkspaceManager manager = null!;
    Tiler tiler = null!;

    static readonly WindowRect Area = new(0, 0, 1920, 1040);
    static readonly WindowRect Area2 = new(1920, 0, 3840, 1040);

    // The screen keys sizes are stored by: the monitor's bounds as "L,T,R,B". A fake screen's bounds are its
    // work area.
    const string AreaKey = "0,0,1920,1040";
    const string Area2Key = "1920,0,3840,1040";
    const int Gap = AppState.DefaultTileGap;

    public void Dispose() => tiler?.Dispose();

    // --- building the world (as TilerTests does) ---------------------------------------------------------

    static WindowHandle W(int n) => new(n);

    static WindowInfo Info(WindowHandle h) => new(h, 1000 + (int)h.Value, "app", null, $"window {h.Value}", null);

    void Exists(WindowHandle h, Workspace workspace, int screen = 1)
    {
        monitor.InitialWindows.Add(Info(h));
        desktops.WindowPlacements[h] = workspace.DesktopId!.Value;
        surface.ScreenOfWindow[h] = screen;
        var left = (screen == 1 ? Area.Left : Area2.Left) + 50 * (int)h.Value;
        surface.Frames[h] = new WindowRect(left, 30, left + 300, 330);
    }

    void Opens(WindowHandle h, Workspace workspace, int screen = 1)
    {
        Exists(h, workspace, screen);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, Info(h)));
    }

    void Closes(WindowHandle h)
    {
        monitor.InitialWindows.RemoveAll(w => w.Handle == h);
        monitor.Dead.Add(h);
        desktops.WindowPlacements.Remove(h);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Disappeared, Info(h)));
    }

    void Minimizes(WindowHandle h, bool minimized)
    {
        if (minimized) surface.Minimized.Add(h); else surface.Minimized.Remove(h);
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.MinimizeChanged, Info(h)));
    }

    void Settles(WindowHandle h, WindowRect frame, int screen = 1)
    {
        surface.Frames[h] = frame;
        surface.ScreenOfWindow[h] = screen;
        surface.SettledSubject.OnNext(h);
    }

    // The user dragged an edge of the window (a button was down) and let go at `frame`. The surface's by-hand
    // answer lasts until the window's next change starts, which the fake stands for by taking it away after.
    void ResizedByHand(WindowHandle h, WindowRect frame, int screen = 1)
    {
        surface.MovedByHand.Add(h);
        Settles(h, frame, screen);
        surface.MovedByHand.Remove(h);
    }

    // Every Place comes back as that window's own Settled once it has been still for the quiet interval (its own
    // LOCATIONCHANGE), at the frame it was given. On Windows that always happens; the fake has to be told.
    void Echo()
    {
        var placed = surface.Placed.Skip(echoed).Select(p => p.Window).Distinct().ToList();
        echoed = surface.Placed.Count;
        placed.ForEach(w => surface.SettledSubject.OnNext(w));
    }

    // Whether this copy may tile, as the Tiler asks it. A test turns it off (and calls Refresh, as the App does
    // after a licence refresh) to stand tiling down without touching Alpha's Tiled flag or its sizes.
    bool pro = true;

    // Alpha current and tiled (unless `tiled` says otherwise), Pro on, `sizes` already stored on Alpha. The
    // Places of the first tidy-up are echoed, so the tests start from a grid at rest.
    void Start(bool tiled = true, ValueList<ScreenTileLayout>? layouts = null)
    {
        new[] { alpha, beta }.ToList().ForEach(w => desktops.Desktops.Add(new DesktopInfo(w.DesktopId!.Value, w.Name)));
        desktops.CurrentDesktopId = alpha.DesktopId!.Value;
        store.Stored = AppState.Empty with
        {
            Workspaces = [alpha with { Tiled = tiled, TileLayouts = layouts ?? [] }, beta],
        };
        manager = new WorkspaceManager(desktops, monitor, titles, store);
        Assert.True(manager.Start().IsSuccess);
        tiler = new Tiler(manager, desktops, monitor, surface, () => pro, traced.Add, () => time, dropping.Contains);
        tiler.Start();
        Echo();
    }

    // Two windows side by side, at rest.
    void StartTwo()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        Assert.Equal(GridLayout.Arrange(Area, 2, Gap), new[] { W(1), W(2) }.Select(w => surface.Frames[w]).ToList());
    }

    ValueList<ScreenTileLayout> StoredLayouts => manager.State.Workspaces.Single(w => w.Id == alpha.Id).TileLayouts;

    TileLayout Stored(string key) => StoredLayouts.Single(s => s.Screen == key).Layout;

    IReadOnlyList<WindowRect> FramesOf(IEnumerable<WindowHandle> windows) => windows.Select(w => surface.Frames[w]).ToList();

    // --- moving a split ----------------------------------------------------------------------------------

    // LIVE (Tiler.Drag.cs). Petre: "can you resize, or show me how it would end up on the screen, before i let it
    // go?" While the separation is still being dragged, the tile beside it follows at once, laid out from the same
    // arithmetic the drop uses; nothing is stored until the drop, and the drop then moves nothing more.
    [Fact]
    public void While_a_separation_is_dragged_the_neighbour_follows_live_and_the_drop_stores_it()
    {
        StartTwo();
        surface.Placed.Clear();

        // Mid-drag: the button is still down (Settling), the left tile's right edge at 1337.
        surface.Settling.Add(W(1));
        surface.Frames[W(1)] = new WindowRect(8, 8, 1337, 1032);
        surface.MovingSubject.OnNext(W(1));

        Assert.Equal([(W(2), new WindowRect(1345, 8, 1912, 1032))], surface.Placed);
        Assert.Empty(StoredLayouts);

        // The neighbour's echo arrives before the dragged window settles: it waits, and is not put back.
        surface.SettledSubject.OnNext(W(2));
        Assert.Single(surface.Placed);

        // Let go where it is: the split is stored, and nothing moves again.
        surface.Settling.Remove(W(1));
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));
        Assert.Single(surface.Placed);
        Assert.Equal(1333.0 / 1904, Stored(AreaKey).Root.ShareAt(0), 9);
    }

    // The dragged window itself is never placed during the drag: it is under the pointer.
    [Fact]
    public void A_live_resize_never_places_the_window_being_dragged()
    {
        StartTwo();
        surface.Placed.Clear();

        surface.Settling.Add(W(2));
        surface.Frames[W(2)] = new WindowRect(700, 8, 1912, 1032);
        surface.MovingSubject.OnNext(W(2));

        Assert.DoesNotContain(W(2), surface.Placed.Select(p => p.Window));
        Assert.Equal(new WindowRect(8, 8, 692, 1032), surface.Frames[W(1)]);
    }

    [Fact]
    public void A_hand_resize_of_a_separation_moves_the_split_and_retiles()
    {
        StartTwo();

        // The left window's right edge (the separation) dragged to 1337, about 0.7 of the width.
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));

        // Both sides of the separation take the new split, exactly one gap apart, and the sizes are stored.
        Assert.Equal(new WindowRect(8, 8, 1337, 1032), surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(1345, 8, 1912, 1032), surface.Frames[W(2)]);
        Assert.Equal(1333.0 / 1904, Stored(AreaKey).Root.ShareAt(0), 9);
        Assert.Equal(GridLayout.Arrange(Area, 2, Gap, Stored(AreaKey)), FramesOf([W(1), W(2)]));
    }

    // --- half a line at a crossing (docs/superpowers/specs/2026-11-23-tile-local-split-design.md) --------------

    // Four windows at rest in the automatic 2x2, which is two columns: W1 top-left, W2 bottom-left, W3 top-right,
    // W4 bottom-right. The column split sits at 960 (956 | 964), the row splits at 520 (516 | 524).
    void StartFour()
    {
        new[] { 1, 2, 3, 4 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        Assert.Equal(new WindowRect(8, 8, 956, 516), surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(964, 524, 1912, 1032), surface.Frames[W(4)]);
    }

    // Petre: "the split could be between a and c, which keeps b and d as they are". Dragging the top-left tile's right
    // edge moves only the top piece of the column line; the bottom row stays where it was, to the pixel, and the
    // screen's order follows the regrouped tree (rows now: W1 W3 on top, W2 W4 underneath).
    [Fact]
    public void Dragging_the_top_separation_at_a_crossing_leaves_the_bottom_row_alone()
    {
        StartFour();

        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 516));

        Assert.Equal(new WindowRect(8, 8, 1337, 516), surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(1345, 8, 1912, 516), surface.Frames[W(3)]);
        Assert.Equal(new WindowRect(8, 524, 956, 1032), surface.Frames[W(2)]);
        Assert.Equal(new WindowRect(964, 524, 1912, 1032), surface.Frames[W(4)]);
        Assert.Equal([W(1), W(3), W(2), W(4)], tiler.Board.On(1));
        Assert.Equal(GridLayout.Arrange(Area, 4, Gap, Stored(AreaKey)), FramesOf([W(1), W(3), W(2), W(4)]));
    }

    // Live, the same rule: only the tile beside the dragged piece follows, and the drop then moves nothing more.
    [Fact]
    public void Live_resize_at_a_crossing_moves_only_the_neighbour_in_the_piece()
    {
        StartFour();
        surface.Placed.Clear();

        surface.Settling.Add(W(1));
        surface.Frames[W(1)] = new WindowRect(8, 8, 1337, 516);
        surface.MovingSubject.OnNext(W(1));

        Assert.Equal([(W(3), new WindowRect(1345, 8, 1912, 516))], surface.Placed);
        Assert.Empty(StoredLayouts);

        surface.SettledSubject.OnNext(W(3));
        surface.Settling.Remove(W(1));
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 516));
        Assert.Single(surface.Placed);
    }

    // A window that will not shrink (#398) stretches its tile past the layout's line, so the tiles that look like a
    // "+" in the layout do not meet in one on screen. A regroup would then hand the stretch to the other column and
    // move B and D by hundreds of pixels (final review, Important 1), so the drag moves the whole line as before:
    // B and D keep their heights and the order stays.
    [Fact]
    public void A_stretched_tile_turns_the_crossing_off()
    {
        new[] { 1, 2, 3, 4 }.ToList().ForEach(n => Exists(W(n), alpha));
        surface.MinimumSize[W(1)] = (900, 700);
        Start();
        Echo();
        var (b, d) = (surface.Frames[W(3)], surface.Frames[W(4)]);

        ResizedByHand(W(1), surface.Frames[W(1)] with { Right = 1337 });

        Assert.Equal((b.Top, b.Bottom), (surface.Frames[W(3)].Top, surface.Frames[W(3)].Bottom));
        Assert.Equal((d.Top, d.Bottom), (surface.Frames[W(4)].Top, surface.Frames[W(4)].Bottom));
        Assert.Equal(1345, surface.Frames[W(4)].Left);
        Assert.Equal([W(1), W(2), W(3), W(4)], tiler.Board.On(1));
    }

    // After the half-line drag the column lines are offset (1341 on top, 960 below), so the row line now ends against
    // them on both sides: a T, and it moves whole. All four heights change, nothing throws, the order stays.
    [Fact]
    public void After_a_half_line_drag_the_offset_line_moves_whole()
    {
        StartFour();
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 516));
        Echo();

        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 700));

        Assert.Equal(new WindowRect(1345, 8, 1912, 700), surface.Frames[W(3)]);
        Assert.Equal(708, surface.Frames[W(2)].Top);
        Assert.Equal(708, surface.Frames[W(4)].Top);
        Assert.Equal([W(1), W(3), W(2), W(4)], tiler.Board.On(1));
    }

    // The stored sizes are in the Tiler's state key (ruling 3), so "Even out tiles" re-tiles. The Tiler's OWN store
    // must not pay for that with a second full evaluate, which asks WorkspaceOf (COM) of every known window: after
    // its own SetTileLayout the Tiler takes the new key as seen, so its own pulse compares equal (final review, item
    // 2). OnSettled asks CanTile once, of the window that settled; a full evaluate would ask of both windows again.
    // The same holds for a refit when a window joins: one evaluate (the Appeared one), not a second for the store.
    [Fact]
    public void A_split_move_does_not_re_evaluate_every_window()
    {
        StartTwo();
        surface.Placed.Clear();
        echoed = 0;
        var asked = surface.CanTileCalls;

        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));

        // W(1) is already where its new slot is, so only W(2) moves, and only once.
        Assert.Equal([(W(2), new WindowRect(1345, 8, 1912, 1032))], surface.Placed);
        Assert.Equal(1, surface.CanTileCalls - asked);

        // W(2)'s own echo, and a refresh, move nothing either.
        Echo();
        tiler.Refresh();
        Assert.Single(surface.Placed);

        // A third window stacks below W(2) in the right-hand column (the landing column, TileLanding) and stores the new
        // shape: still two columns, the right one gaining a row (it used to refit to three windows the same way).
        // The Appeared evaluate asks of the three windows once; the store's pulse asks nothing more.
        asked = surface.CanTileCalls;
        Opens(W(3), alpha);
        Assert.Equal(2, ((TileBranch)Stored(AreaKey).Root).Children.Count);
        Assert.Equal(0.5, Stored(AreaKey).Root.ShareAt(1, 0), 9);
        Assert.Equal(3, surface.CanTileCalls - asked);
    }

    // A drag held against the 10% clamp ends at the split that is already stored: nothing new is stored (final
    // review, item 3), and the screen is still re-tiled, which puts the dragged window back on the clamped split.
    [Fact]
    public void A_drag_that_ends_at_the_same_split_stores_nothing()
    {
        StartTwo();
        ResizedByHand(W(1), new WindowRect(8, 8, 100, 1032));
        Echo();
        Assert.Equal(0.1, Stored(AreaKey).Root.ShareAt(0), 9);
        var slot = GridLayout.Arrange(Area, 2, Gap, Stored(AreaKey))[0];
        Assert.Equal(slot, surface.Frames[W(1)]);
        var saves = store.SaveCount;
        surface.Placed.Clear();

        ResizedByHand(W(1), slot with { Right = 60 });

        Assert.Equal(saves, store.SaveCount);
        Assert.Equal([(W(1), slot)], surface.Placed);
    }

    [Fact]
    public void A_corner_resize_moves_both_splits_and_retiles()
    {
        new[] { 1, 2, 3 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        // One column on the left, two rows on the right.
        Assert.Equal(new WindowRect(964, 8, 1912, 516), surface.Frames[W(2)]);

        // W(2)'s bottom-left corner dragged: the column split and the right column's row split both move.
        ResizedByHand(W(2), new WindowRect(1300, 8, 1912, 700));

        Assert.Equal(new WindowRect(8, 8, 1292, 1032), surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(1300, 8, 1912, 700), surface.Frames[W(2)]);
        Assert.Equal(new WindowRect(1300, 708, 1912, 1032), surface.Frames[W(3)]);
        var sizes = Stored(AreaKey);
        Assert.Equal(1288.0 / 1904, sizes.Root.ShareAt(0), 9);
        Assert.Equal(696.0 / 1024, sizes.Root.ShareAt(1, 0), 9);
    }

    // A corner with one INNER edge and one OUTER edge does both halves: the inner edge moves its split, and the outer
    // edge leaves an opening as it would on its own. Petre: "resizing a tiled window with the corner doesn't currently
    // change height or width of the window; it should". Measured in his trace: a full-height tile's top-right corner
    // dragged down and right moved the column split, but the top edge was dropped and the tile went back to full height.
    // Here the left tile's top-right corner goes to (1300, 400): the right edge puts the split at 1304 (one half gap
    // beyond it), the top edge leaves 392 of the 1024 px inner height open above the tile.
    [Fact]
    public void A_corner_with_an_outer_edge_moves_the_split_and_leaves_an_opening()
    {
        StartTwo();
        var left = GridLayout.Arrange(Area, 2, Gap)[0];

        ResizedByHand(W(1), left with { Top = 400, Right = 1300 });
        Echo();

        var sizes = Stored(AreaKey);
        Assert.Equal(1296.0 / 1904, sizes.Root.ShareAt(0), 9);
        Assert.Equal(0, sizes.Opening);
        Assert.Equal(392.0 / 1024, sizes.Root.ShareAt(0, 0), 9);
        Assert.Equal(new WindowRect(8, 404, 1300, 1032), surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(1308, 8, 1912, 1032), surface.Frames[W(2)]);
    }

    // The same corner with the outer edge only nudged: the split moves and the nudge snaps back, as before.
    [Fact]
    public void A_corner_with_an_outer_edge_nudge_only_moves_the_split()
    {
        StartTwo();
        var left = GridLayout.Arrange(Area, 2, Gap)[0];

        ResizedByHand(W(1), left with { Top = 40, Right = 1300 });
        Echo();

        var sizes = Stored(AreaKey);
        Assert.Equal(1296.0 / 1904, sizes.Root.ShareAt(0), 9);
        Assert.Null(sizes.Opening);
        Assert.Equal(new WindowRect(8, 8, 1300, 1032), surface.Frames[W(1)]);
    }

    [Fact]
    public void An_app_resizing_itself_snaps_back_and_moves_no_split()
    {
        StartTwo();
        surface.Placed.Clear();
        var slot = GridLayout.Arrange(Area, 2, Gap)[0];

        // The same edge change as a drag, but no button was down: the app grew itself.
        Settles(W(1), slot with { Right = 1337 });

        Assert.Equal([(W(1), slot)], surface.Placed);
        Assert.Empty(StoredLayouts);
    }

    // A small pull on an outer edge is a nudge: it snaps back as outer edges always did, and nothing is stored.
    [Fact]
    public void An_outer_edge_nudge_snaps_back()
    {
        StartTwo();
        surface.Placed.Clear();
        var slot = GridLayout.Arrange(Area, 2, Gap)[0];

        // The left window's LEFT edge is on the screen side of the grid: there is no split behind it. 52 px of a
        // 1904 px inner width is under the 10% an opening needs.
        ResizedByHand(W(1), slot with { Left = 60 });

        Assert.Equal([(W(1), slot)], surface.Placed);
        Assert.Empty(StoredLayouts);
    }

    // --- openings: room kept for the next window ---------------------------------------------------------

    // Petre: "if i resize a window in a tiled setting, i want to keep the opening for the new window to jump into".
    // Measured first: the right tile's top edge pulled down to y 911 and 735 snapped back to the top both times.
    // Now the room stays open, and the next window to open goes into it. Pulling the right tile's top edge to 400
    // leaves 392 of the 1024 px inner height open above it (a row share of 392/1024), so the tile starts one half
    // gap below the opening's row, at 404, and the window that opens next fills 8..396.
    [Fact]
    public void Pulling_an_outer_edge_in_leaves_an_opening_the_next_window_takes()
    {
        StartTwo();
        var right = GridLayout.Arrange(Area, 2, Gap)[1];

        ResizedByHand(W(2), right with { Top = 400 });
        Echo();

        var opened = Stored(AreaKey);
        Assert.Equal(1, opened.Opening);
        Assert.Equal(392.0 / 1024, opened.Root.ShareAt(1, 0), 9);
        Assert.Equal(right with { Top = 404 }, surface.Frames[W(2)]);
        Assert.Equal(GridLayout.Arrange(Area, 2, Gap)[0], surface.Frames[W(1)]);

        Opens(W(3), alpha);
        Echo();

        Assert.Equal(right with { Bottom = 396 }, surface.Frames[W(3)]);
        Assert.Equal(right with { Top = 404 }, surface.Frames[W(2)]);
        Assert.Equal(GridLayout.Arrange(Area, 2, Gap)[0], surface.Frames[W(1)]);
        Assert.Null(Stored(AreaKey).Opening);
        Assert.Contains(traced, l => l.Contains("took the opening"));
    }

    // Pulling the edge back over most of the opening gives the room back: the opening closes and, the sizes being
    // even again, the stored entry goes.
    [Fact]
    public void Pulling_the_edge_back_over_the_opening_closes_it()
    {
        StartTwo();
        var right = GridLayout.Arrange(Area, 2, Gap)[1];
        ResizedByHand(W(2), right with { Top = 400 });
        Echo();

        ResizedByHand(W(2), right with { Top = 60 });
        Echo();

        Assert.Empty(StoredLayouts);
        Assert.Equal(right, surface.Frames[W(2)]);
    }

    // A tile of the same screen dragged into the opening moves there, and the place it left closes up: the left tile
    // dropped into the opening above the right one leaves one column, itself on top where the opening was.
    [Fact]
    public void A_tile_dragged_into_the_opening_moves_there()
    {
        StartTwo();
        var right = GridLayout.Arrange(Area, 2, Gap)[1];
        ResizedByHand(W(2), right with { Top = 400 });
        Echo();

        surface.PointerAt = (1400, 200);
        ResizedByHand(W(1), new WindowRect(1100, 100, 1700, 500));
        Echo();

        Assert.Equal(new WindowRect(8, 8, 1912, 396), surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(8, 404, 1912, 1032), surface.Frames[W(2)]);
        Assert.Null(Stored(AreaKey).Opening);
    }

    // Another tile closing keeps the opening: only the leaver's cell goes, so the next window still has its room.
    [Fact]
    public void A_window_closing_keeps_the_opening()
    {
        StartTwo();
        var right = GridLayout.Arrange(Area, 2, Gap)[1];
        ResizedByHand(W(2), right with { Top = 400 });
        Echo();

        Closes(W(1));
        Echo();

        // One column now, the opening still above the tile.
        var sizes = Stored(AreaKey);
        Assert.Equal(0, sizes.Opening);
        Assert.True(sizes.SameShapeAs(Columns([1.0], [0.5, 0.5])));
        Assert.Equal(new WindowRect(8, 404, 1912, 1032), surface.Frames[W(2)]);

        Opens(W(3), alpha);
        Echo();

        Assert.Equal(new WindowRect(8, 8, 1912, 396), surface.Frames[W(3)]);
    }

    // Ruling 2: Deskbar placed the window and the app then adjusted itself within the same change, while a mouse
    // button happened to be down for something else. The surface says "by hand", but the change began with
    // Deskbar's own Place, so it is not a drag: it is put back and no split moves.
    [Fact]
    public void A_settle_that_follows_our_own_place_is_never_a_hand_resize()
    {
        StartTwo();
        Opens(W(3), alpha);
        // W(2) was placed into the top right slot; before its echo arrives the app shrinks its own bottom edge.
        var slot = GridLayout.Arrange(Area, 3, Gap)[1];
        Assert.Equal(slot, surface.Frames[W(2)]);
        surface.Placed.Clear();

        ResizedByHand(W(2), slot with { Bottom = slot.Bottom - 150 });

        Assert.Equal([(W(2), slot)], surface.Placed);
        Assert.Empty(StoredLayouts);
    }

    // --- keeping sizes -----------------------------------------------------------------------------------

    [Fact]
    public void A_new_window_keeps_the_column_widths()
    {
        StartTwo();
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));
        Echo();

        // W(1) is the tile last used, so W(3) stacks below W(2) in the right-hand column (TileLanding; it used to join the
        // end). Had W(2) been the tile last used, W(3) would have gone below W(1) in the left-hand column.
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Activated, Info(W(1)), 1000));
        Opens(W(3), alpha);

        // The left column keeps its width; the right column splits into two equal rows.
        Assert.Equal(new WindowRect(8, 8, 1337, 1032), surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(1345, 8, 1912, 516), surface.Frames[W(2)]);
        Assert.Equal(new WindowRect(1345, 524, 1912, 1032), surface.Frames[W(3)]);
        var sizes = Stored(AreaKey);
        Assert.Equal(1333.0 / 1904, sizes.Root.ShareAt(0), 9);
        Assert.Equal(0.5, sizes.Root.ShareAt(1, 0), 9);
        Assert.Equal(0.5, sizes.Root.ShareAt(1, 1), 9);
    }

    // The most common layout there is: two windows, the split moved to about 0.7. One of them is minimized, so the
    // screen holds one window and its fit is "equal". An equal fit is laid out but never stored (final review, item
    // 1): storing it would REMOVE the entry, and the restored window would come back at 50/50. Petre: "keep my
    // sizes". The entry stays exactly as the drag left it, before, during and after.
    [Fact]
    public void Minimizing_one_of_two_tiles_keeps_the_split()
    {
        StartTwo();
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));
        Echo();
        var split = Stored(AreaKey);

        Minimizes(W(2), true);
        Echo();

        Assert.Equal(GridLayout.Arrange(Area, 1, Gap).Single(), surface.Frames[W(1)]);
        Assert.Equal(split, Stored(AreaKey));

        Minimizes(W(2), false);
        Echo();

        Assert.Equal(split, Stored(AreaKey));
        Assert.Equal(new WindowRect(8, 8, 1337, 1032), surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(1345, 8, 1912, 1032), surface.Frames[W(2)]);
    }

    // --- a tile closing on a screen sized by hand ----------------------------------------------------------
    //
    // Petre: "when i resize windows in the tiled setup, and then i close one of the windows, keep the opening, don't
    // increase the size of the smaller window automatically". The workspace's keep-the-space switch is off in all of
    // these (ScreenTileLayout.HandSized).

    // Two tiles, the left one dragged to about 0.7, the left one closed: the small tile stays small, and the next window
    // opens into the room.
    [Fact]
    public void Closing_a_tile_after_a_hand_resize_keeps_its_space_for_the_next_window()
    {
        StartTwo();
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));
        Echo();
        var split = Stored(AreaKey);

        Closes(W(1));
        Echo();

        Assert.Equal(new WindowRect(1345, 8, 1912, 1032), surface.Frames[W(2)]);
        Assert.Equal(split with { Opening = 0 }, Stored(AreaKey));

        Opens(W(3), alpha);
        Echo();

        Assert.Equal([W(3), W(2)], tiler.Board.On(1));
        Assert.Equal(new WindowRect(8, 8, 1337, 1032), surface.Frames[W(3)]);
        Assert.Equal(new WindowRect(1345, 8, 1912, 1032), surface.Frames[W(2)]);
        Assert.Equal(split, Stored(AreaKey));

        // Still the user's sizes once the space is filled: the next close keeps its space as well.
        Closes(W(3));
        Assert.Equal(new WindowRect(1345, 8, 1912, 1032), surface.Frames[W(2)]);
    }

    // Uneven is not enough: these sizes were stored by something other than a drag, so the neighbours grow as always.
    [Fact]
    public void Closing_a_tile_on_an_uneven_screen_nobody_resized_closes_up()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        Start(layouts: [new ScreenTileLayout(AreaKey, Tree(Across(C(L, .7), C(L, .3))))]);

        Closes(W(1));

        Assert.Equal(GridLayout.Arrange(Area, 1, Gap).Single(), surface.Frames[W(2)]);
    }

    // Even out takes the user's sizes away, and the kept space's rule with them.
    [Fact]
    public void After_evening_out_a_closing_tile_closes_up_again()
    {
        StartFour();
        ResizedByHand(W(1), surface.Frames[W(1)] with { Bottom = 700 });
        Echo();
        Assert.True(StoredLayouts.Single().HandSized);
        Assert.True(manager.EvenOutTiles(alpha.Id).IsSuccess);
        Echo();
        var right = surface.Frames[W(3)].Right;

        Closes(W(4));

        Assert.All(StoredLayouts, l => Assert.Null(l.Layout.Opening));
        Assert.Equal(new WindowRect(964, 8, right, 1032), surface.Frames[W(3)]);
    }

    // The mark comes back with the sizes after a minimize. W1 over W2 beside W3 with the rows dragged: minimizing W1
    // leaves two equal columns, which is stored as no entry at all, so the mark has to travel with the minimized tile.
    [Fact]
    public void A_minimize_and_restore_in_between_still_keeps_the_space_of_a_closing_tile()
    {
        Enumerable.Range(1, 3).ToList().ForEach(n => Exists(W(n), alpha));
        var shape = Tree(Across(C(Down(C(L, .5), C(L, .5)), .5), C(L, .5)));
        GridLayout.Arrange(Area, 3, Gap, shape).Select((cell, i) => (cell, i)).ToList()
            .ForEach(c => surface.Frames[W(c.i + 1)] = c.cell);
        Start(layouts: [new ScreenTileLayout(AreaKey, shape)]);
        ResizedByHand(W(1), surface.Frames[W(1)] with { Bottom = 700 });
        Echo();
        var others = FramesOf([W(2), W(3)]);
        Minimizes(W(1), true);
        Echo();
        Assert.Empty(StoredLayouts);
        Minimizes(W(1), false);
        Echo();
        Assert.Equal(others, FramesOf([W(2), W(3)]));

        Closes(W(1));

        Assert.Equal(others, FramesOf([W(2), W(3)]));
        Assert.Equal(0, Stored(AreaKey).Opening);
    }

    // The same when the screen changed while the tile was away, so it comes back beside its old neighbour: W1 over W2
    // beside W3 over W4, the left rows dragged, W1 minimized (plain, so the entry goes), W4 closed, W1 restored.
    [Fact]
    public void A_resized_tile_back_on_a_changed_screen_still_keeps_the_space_of_a_closing_tile()
    {
        StartFour();
        ResizedByHand(W(1), surface.Frames[W(1)] with { Bottom = 300 });
        Echo();
        Minimizes(W(1), true);
        Echo();
        Closes(W(4));
        Echo();
        Minimizes(W(1), false);
        Echo();
        var left = FramesOf([W(1), W(2)]);

        Closes(W(3));

        Assert.Equal(left, FramesOf([W(1), W(2)]));
        Assert.True(Stored(AreaKey).HasOpeningFor(2));
    }

    // Restoring a tile can put back a layout from before the drag. Those sizes are nobody's drag, so neither is the mark.
    [Fact]
    public void A_restore_that_undoes_the_drag_takes_the_mark_with_it()
    {
        Enumerable.Range(1, 3).ToList().ForEach(n => Exists(W(n), alpha));
        var shape = Tree(Across(C(L, .4), C(L, .3), C(L, .3)));
        GridLayout.Arrange(Area, 3, Gap, shape).Select((cell, i) => (cell, i)).ToList()
            .ForEach(c => surface.Frames[W(c.i + 1)] = c.cell);
        Start(layouts: [new ScreenTileLayout(AreaKey, shape)]);
        Minimizes(W(3), true);
        Echo();
        ResizedByHand(W(1), surface.Frames[W(1)] with { Right = 600 });
        Echo();
        Assert.True(StoredLayouts.Single().HandSized);

        Minimizes(W(3), false);

        Assert.Equal(shape, Stored(AreaKey));
        Assert.False(StoredLayouts.Single().HandSized);
    }

    // Minimizing is not closing: the other tile takes the room, as Minimizing_one_of_two_tiles_keeps_the_split pins.
    //
    // A window that opened after the resize and closes with nothing changed since gives the user's sizes back
    // (Tiler.Rejoin.cs), rather than leaving a hole in the tile it had halved.
    [Fact]
    public void A_window_that_came_and_went_gives_the_hand_made_sizes_back()
    {
        StartTwo();
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));
        Echo();
        var split = Stored(AreaKey);
        Opens(W(3), alpha);
        Echo();

        Closes(W(3));

        Assert.Equal(split, Stored(AreaKey));
        Assert.Equal([new WindowRect(8, 8, 1337, 1032), new WindowRect(1345, 8, 1912, 1032)], FramesOf([W(1), W(2)]));
    }

    // A second tile closing right beside the kept space makes the space bigger: both tiles of the right-hand column
    // close, the whole column stays open, and W1 never moves. The next window has the whole column.
    [Fact]
    public void A_second_close_beside_the_kept_space_joins_it()
    {
        Enumerable.Range(1, 3).ToList().ForEach(n => Exists(W(n), alpha));
        Start();
        ResizedByHand(W(1), surface.Frames[W(1)] with { Right = 600 });
        Echo();
        var narrow = surface.Frames[W(1)];
        Assert.Equal(600, narrow.Right);

        Closes(W(3));
        Closes(W(2));

        Assert.Equal(narrow, surface.Frames[W(1)]);
        Assert.Equal(1, Stored(AreaKey).Opening);

        Opens(W(4), alpha);

        Assert.Equal(narrow, surface.Frames[W(1)]);
        Assert.Equal(new WindowRect(608, 8, 1912, 1032), surface.Frames[W(4)]);
    }

    // The mark is stored: after a restart the same close keeps the space.
    [Fact]
    public void The_kept_space_rule_survives_a_restart()
    {
        new[] { 1, 2 }.ToList().ForEach(n => Exists(W(n), alpha));
        var split = Tree(Across(C(L, .7), C(L, .3)));
        GridLayout.Arrange(Area, 2, Gap, split).Select((cell, i) => (cell, i)).ToList()
            .ForEach(c => surface.Frames[W(c.i + 1)] = c.cell);
        Start(layouts: [new ScreenTileLayout(AreaKey, split, HandSized: true)]);
        var small = surface.Frames[W(2)];

        Closes(W(1));

        Assert.Equal(small, surface.Frames[W(2)]);
        Assert.Equal(0, Stored(AreaKey).Opening);
    }

    // Eight windows: columns of 2, 3 and 3. W(4) holds the middle row of the middle column, whose rows are
    // 0.5, 0.2 and 0.3. When it closes, that column has two rows and they keep their 5:3 proportion (0.625 and
    // 0.375); without knowing which row left, the bottom row would have gone instead. The other columns and the
    // column widths do not change.
    //
    // The windows start in their cells. CHANGED on purpose (task 6): the first fill matches windows to a stored
    // layout's cells by position (TileBoard.FirstFill), so windows left at the test's made-up places would be matched
    // by overlap, not taken in W1..W8 order; a restart finds them where they were tiled.
    [Fact]
    public void Closing_a_middle_window_keeps_the_other_rows_proportions()
    {
        Enumerable.Range(1, 8).ToList().ForEach(n => Exists(W(n), alpha));
        var before = Columns([0.3, 0.35, 0.35], [0.5, 0.5], [0.5, 0.2, 0.3], [0.2, 0.3, 0.5]);
        GridLayout.Arrange(Area, 8, Gap, before).Select((cell, i) => (cell, i)).ToList()
            .ForEach(c => surface.Frames[W(c.i + 1)] = c.cell);
        Start(layouts: [new ScreenTileLayout(AreaKey, before)]);
        Assert.Equal(GridLayout.Arrange(Area, 8, Gap, before), FramesOf(Enumerable.Range(1, 8).Select(W)));

        Closes(W(4));

        var after = Stored(AreaKey);
        Assert.Equal(0.625, after.Root.ShareAt(1, 0), 9);
        Assert.Equal(0.375, after.Root.ShareAt(1, 1), 9);
        Assert.Equal(Text(Columns([0.3, 0.35, 0.35], [0.5, 0.5], [0.625, 0.375], [0.2, 0.3, 0.5])), Text(after));
        var order = new[] { 1, 2, 3, 5, 6, 7, 8 }.Select(W).ToList();
        Assert.Equal(order, tiler.Board.On(1));
        Assert.Equal(GridLayout.Arrange(Area, 7, Gap, after), FramesOf(order));
    }

    // Sizes are kept by the screen's bounds, never its number, and ScreensChanged never deletes them. The screen
    // drops out for a moment (a dock reconnecting): while it is gone the surface knows no screen for its windows
    // (TileSurface.ScreenOf answers 0 for a monitor that is not among the numbered ones). It comes back under
    // another number with the same bounds, its windows somewhere else on it, and they are tiled with the sizes
    // they had.
    [Fact]
    public void A_screen_that_returns_with_the_same_bounds_gets_its_sizes_back()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha);
        Exists(W(2), alpha, screen: 2);
        Exists(W(3), alpha, screen: 2);
        Start();
        ResizedByHand(W(2), new WindowRect(1928, 8, 3257, 1032), screen: 2);
        Echo();
        Assert.Equal(new WindowRect(3265, 8, 3832, 1032), surface.Frames[W(3)]);
        var sizes = Stored(Area2Key);

        surface.ScreenList.RemoveAll(s => s.Number == 2);
        new[] { W(2), W(3) }.ToList().ForEach(w => surface.ScreenOfWindow[w] = 0);
        surface.ScreensChangedSubject.OnNext(Unit.Default);
        Assert.Equal(sizes, Stored(Area2Key));

        surface.ScreenList.Add(FakeTileSurface.Screen(3, Area2));
        new[] { W(2), W(3) }.ToList().ForEach(w => surface.ScreenOfWindow[w] = 3);
        surface.Frames[W(2)] = new WindowRect(2000, 100, 2600, 700);
        surface.Frames[W(3)] = new WindowRect(2700, 100, 3300, 700);
        surface.ScreensChangedSubject.OnNext(Unit.Default);

        Assert.Equal([W(2), W(3)], tiler.Board.On(3));
        Assert.Equal(new WindowRect(1928, 8, 3257, 1032), surface.Frames[W(2)]);
        Assert.Equal(new WindowRect(3265, 8, 3832, 1032), surface.Frames[W(3)]);
        Assert.Equal(sizes, Stored(Area2Key));
    }

    // Screen 2 holds five windows in three columns (1 + 2 + 2) with sizes stored for it; screen 1 holds W(1).
    // The screen drops out and Windows moves its windows onto screen 1; then it comes back with the same bounds
    // and Windows moves them back ONE AT A TIME, each arriving as its own Settled 200 ms after the last. In
    // between, each re-tile of screen 2 lays out a smaller grid (1, 2, 3, 4 windows), and storing those fits would
    // lose columns and rows (at one window, the whole entry). Controller ruling: for 3 seconds after a screen key
    // appears, its fits are laid out but not stored.
    static readonly TileLayout ThreeColumns = Columns([0.5, 0.3, 0.2], [1.0], [0.6, 0.4], [0.3, 0.7]);
    static readonly IReadOnlyList<WindowHandle> Returning = new[] { 2, 3, 4, 5, 6 }.Select(W).ToList();

    void ScreenDropsOutAndItsWindowsComeBackOneByOne()
    {
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        Exists(W(1), alpha);
        Returning.ToList().ForEach(w => Exists(w, alpha, screen: 2));
        Start(layouts: [new ScreenTileLayout(Area2Key, ThreeColumns)]);
        Assert.Equal(GridLayout.Arrange(Area2, 5, Gap, ThreeColumns), FramesOf(Returning));

        surface.ScreenList.RemoveAll(s => s.Number == 2);
        Returning.ToList().ForEach(w => surface.ScreenOfWindow[w] = 1);
        surface.ScreensChangedSubject.OnNext(Unit.Default);
        Echo();
        Assert.Equal(6, tiler.Board.On(1).Count);

        time += TimeSpan.FromMinutes(1);
        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.ScreensChangedSubject.OnNext(Unit.Default);
        Returning.ToList().ForEach(w =>
        {
            time += TimeSpan.FromMilliseconds(200);
            Settles(w, new WindowRect(2000, 100, 2600, 700), screen: 2);
            Echo();
            Assert.Equal(ThreeColumns, Stored(Area2Key));
        });
    }

    [Fact]
    public void A_screen_that_returns_window_by_window_keeps_its_sizes()
    {
        ScreenDropsOutAndItsWindowsComeBackOneByOne();

        Assert.Equal(ThreeColumns, Stored(Area2Key));
        Assert.Equal(Returning, tiler.Board.On(2));
        Assert.Equal(GridLayout.Arrange(Area2, 5, Gap, ThreeColumns), FramesOf(Returning));
    }

    // Pins that the grace period ENDS: once it is over, a refit is stored again. (Which row's share goes is
    // TileLayout.Remove's business and is pinned by Closing_a_middle_window_keeps_the_other_rows_proportions; here the
    // expected value only uses the same leaver so the two agree.)
    [Fact]
    public void After_the_grace_period_a_closing_window_reshapes_the_stored_sizes_again()
    {
        ScreenDropsOutAndItsWindowsComeBackOneByOne();
        time += TimeSpan.FromSeconds(3.1);

        // W(4) is slot 2 of 1 + 2 + 2: leaf 2, the bottom of the middle column.
        Closes(W(4));

        // Only W4's leaf goes (tiling-predictable-placement, change 1): ThreeColumns is the automatic 1 + 2 + 2 shape
        // with uneven sizes; its middle column collapses to W3's leaf, leaving 1 + 1 + 2.
        Assert.Equal(Text(ThreeColumns.Remove(2)), Text(Stored(Area2Key)));
        var order = new[] { 2, 3, 5, 6 }.Select(W).ToList();
        Assert.Equal(GridLayout.Arrange(Area2, 4, Gap, Stored(Area2Key)), FramesOf(order));
    }

    // A split moved by hand while the screen is still in its grace period is the user's own change and is stored
    // at once. It is worked out from the layout the user sees: the screen's sizes are fitted ONCE per Settled and
    // the same fit lays out the slots and moves the split (final review, item 4), so a fit with side effects (it
    // takes a pending leaver) is never asked twice with two different answers.
    //
    // ThreeColumns on screen 2: the inner area is 1928..3832 (1904 wide), so column 0 (0.5) ends at the split
    // 2880 and W(2)'s right edge is at 2876. Dragged to 2700, the split goes to 2704: column 0 takes 776/1904 and
    // column 1 the rest of the pair's 0.8. Column 2 and every row keep what they had.
    [Fact]
    public void A_hand_split_move_during_grace_is_stored()
    {
        ScreenDropsOutAndItsWindowsComeBackOneByOne();
        Assert.Equal(new WindowRect(1928, 8, 2876, 1032), surface.Frames[W(2)]);

        time += TimeSpan.FromMilliseconds(200);
        ResizedByHand(W(2), new WindowRect(1928, 8, 2700, 1032), screen: 2);

        var stored = Stored(Area2Key);
        Assert.Equal(776.0 / 1904, stored.Root.ShareAt(0), 9);
        Assert.Equal(0.8 - 776.0 / 1904, stored.Root.ShareAt(1), 9);
        Assert.Equal(0.2, stored.Root.ShareAt(2), 9);
        Assert.Equal(((TileBranch)ThreeColumns.Root).Children.Select(c => c.Node), ((TileBranch)stored.Root).Children.Select(c => c.Node));
        Assert.Equal(GridLayout.Arrange(Area2, 5, Gap, stored), FramesOf(Returning));
    }

    // "Even out tiles" only changes state and pulses StateChanged; the sizes in the Tiler's state key make that
    // pulse re-tile the screen.
    [Fact]
    public void Evening_out_retiles_to_equal()
    {
        StartTwo();
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));
        Echo();
        Assert.NotEmpty(StoredLayouts);

        Assert.True(manager.EvenOutTiles(alpha.Id).IsSuccess);

        Assert.Empty(StoredLayouts);
        Assert.Equal(GridLayout.Arrange(Area, 2, Gap), FramesOf([W(1), W(2)]));
    }

    // The spec asks for one trace line per reset (final review, item 7). A split moved by hand writes its own line,
    // not this one.
    [Fact]
    public void Evening_out_writes_one_trace_line()
    {
        StartTwo();
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));
        Echo();
        Assert.DoesNotContain(traced, l => l.Contains("evened out"));

        Assert.True(manager.EvenOutTiles(alpha.Id).IsSuccess);

        Assert.Single(traced, l => l.Contains("evened out"));
        Assert.Contains("tile: Alpha sizes evened out", traced);
    }

    // The other half of OnStateChanged's trace (EvenedOut): an Even out that KEEPS a hand-made shape. The layout is
    // still stored afterwards, so "something to nothing" does not fire; "some split uneven, now every split even" does.
    // A | C over B with the top pair split 0.3 / 0.7 and the rows 0.6 / 0.4, evened to halves everywhere: the screen is
    // re-tiled to the evened shape, and one line says so.
    [Fact]
    public void Evening_out_a_hand_made_shape_keeps_it_traces_once_and_retiles()
    {
        new[] { 1, 2, 3 }.ToList().ForEach(n => Exists(W(n), alpha));
        var shape = Tree(Down(C(Across(C(L, 0.3), C(L, 0.7)), 0.6), C(L, 0.4)));
        Start(layouts: [new ScreenTileLayout(AreaKey, shape)]);
        Assert.Equal(GridLayout.Arrange(Area, 3, Gap, shape), FramesOf([W(1), W(2), W(3)]));
        Assert.DoesNotContain(traced, l => l.Contains("evened out"));

        Assert.True(manager.EvenOutTiles(alpha.Id).IsSuccess);

        var evened = shape.Evened();
        Assert.Equal(Text(evened), Text(Stored(AreaKey)));
        Assert.Single(traced, l => l.Contains("evened out"));
        Assert.Contains("tile: Alpha sizes evened out", traced);
        Assert.Equal(GridLayout.Arrange(Area, 3, Gap, evened), FramesOf([W(1), W(2), W(3)]));
    }

    // --- the guards --------------------------------------------------------------------------------------

    [Fact]
    public void Nothing_moves_a_split_while_tiling_stands_down()
    {
        StartTwo();
        pro = false;
        tiler.Refresh();
        surface.Placed.Clear();

        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));

        Assert.Empty(surface.Placed);
        Assert.Empty(StoredLayouts);
        Assert.Equal(new WindowRect(964, 8, 1912, 1032), surface.Frames[W(2)]);
    }

    // Tiling standing down forgets the echo marks too (final review, item 5). It used to be switched off with
    // Manage's "Tiling (experimental)" box, gone since 2026-11-19; Pro lapsing is the same stand-down today.
    // W(2) and W(3) are placed when W(3) opens, and tiling goes off before their echoes come back (the hook goes with it, so they never will). When
    // tiling comes back every window is already in its slot, so nothing is placed and no new mark is set; a stale
    // mark would then swallow the first real drag as an echo and snap it back.
    [Fact]
    public void A_drag_after_tiling_is_switched_off_and_on_moves_the_split()
    {
        StartTwo();
        Opens(W(3), alpha);
        var slot = GridLayout.Arrange(Area, 3, Gap)[1];
        Assert.Equal(slot, surface.Frames[W(2)]);

        pro = false;
        tiler.Refresh();
        pro = true;
        tiler.Refresh();
        Assert.Equal(GridLayout.Arrange(Area, 3, Gap), FramesOf(tiler.Board.On(1)));

        // W(2)'s bottom edge (the row split in the right column) dragged down to 700: the split goes to 704.
        ResizedByHand(W(2), slot with { Bottom = 700 });

        Assert.Equal(696.0 / 1024, Stored(AreaKey).Root.ShareAt(1, 0), 9);
        Assert.Equal(slot with { Bottom = 700 }, surface.Frames[W(2)]);
        Assert.Equal(new WindowRect(964, 708, 1912, 1032), surface.Frames[W(3)]);
    }

    // A screen plugged in while Alpha is not tiled: nothing is tiled, so the trace says nothing about refitting
    // (final review, item 6). The bookkeeping still happens, quietly.
    [Fact]
    public void A_screen_appearing_while_nothing_is_tiled_writes_no_trace()
    {
        Exists(W(1), alpha);
        Start(tiled: false);

        surface.ScreenList.Add(FakeTileSurface.Screen(2, Area2));
        surface.ScreensChangedSubject.OnNext(Unit.Default);

        Assert.DoesNotContain(traced, l => l.Contains("appeared"));
    }

    [Fact]
    public void A_drop_pending_window_does_not_move_a_split()
    {
        StartTwo();
        surface.Placed.Clear();

        dropping.Add(W(1));
        ResizedByHand(W(1), new WindowRect(8, 8, 1337, 1032));

        Assert.Empty(surface.Placed);
        Assert.Empty(StoredLayouts);
    }
}
