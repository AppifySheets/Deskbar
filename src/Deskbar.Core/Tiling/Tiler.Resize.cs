using System.Globalization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tiling;

// Resizable tiles: the Tiler's wiring for docs/superpowers/specs/2026-11-08-tile-resize-design.md. Petre: "i want
// to be able to resize tiles by dragging the separation", "keep my sizes", and sizes belong to "places", not to
// windows. The layout is a split tree (TileLayout; docs/superpowers/specs/2026-11-19-tiling-split-tree-design.md),
// and the arithmetic lives in pure classes (TileArrange.Refit, SettledResize, SplitMove, GridLayout.Arrange on the
// tree); this file only decides when to ask them and what to do with the answer. Tiler.cs calls in from four places:
//   - SlotsOf asks LayoutOn for a screen's layout, fitted to the number of windows it now holds;
//   - Keep calls NoteLeavers before it replaces a board, so the next fit knows which leaf a leaving window held;
//   - OnSettled asks MovedASplit before the move rules, and EchoOfOurPlace first of all;
//   - PlaceIfNeeded calls AwaitEcho after a Place, so the Settled that Place causes is never read as a drag.
//
// Everything here runs inside the Tiler's serialised Run, under the same gate as the rest (OnSettled reaches
// MovedASplit only while TilingGate acts, the window is on the board and no bar drop is pending). Storing a layout
// goes through StoreLayout, which calls WorkspaceManager.SetTileLayout (that pulses StateChanged) and then takes the
// new layouts into the Tiler's StateKey as already seen. The layouts are in the key so that "Even out tiles",
// "Reset to grid", untile and the pipe's `even` and `reset-grid` re-tile; the Tiler's own store must not, because
// the re-tile it would cause is a full evaluate (WorkspaceOf, a COM call, for every known window) that places
// nothing (final review, item 2).
//
// "Sizes" in the comments and the trace below is the stored layout: the word predates the tree, and the trace keeps
// it so a log read across the change still reads the same.
public sealed partial class Tiler
{
    // The leaf (in the layout as it was BEFORE) of a window that left a screen's grid, per workspace and screen
    // number: TileArrange.Refit removes that leaf and gives its share to its siblings, where without it the last leaf
    // would go. Used by the next fit of that screen and then forgotten (LayoutOn takes it).
    //
    // `Closed` says the leaver CLOSED (its window disappeared or went to the tray) where a closed tile's space is kept: on
    // a workspace with the switch on (Workspace.TileKeepsSpace), or on a screen sized by hand
    // (ScreenTileLayout.HandSized) unless the leaver only came and went (NoteLeavers). LayoutOn then keeps the
    // leaf as the screen's opening instead of removing it (tiling-predictable-placement design, change 3). False for every other way of leaving: a minimize, a move to
    // another workspace or screen, a window that stopped qualifying, or any leave where the space is not kept.
    //
    // `OldCount` is how many windows the screen held when the leaf was read (final review, C1). A screen can lose a
    // window and gain another in one change (a cross-screen swap), and then its count, and so its layout, is what it
    // was: the leaf is no leaver for the fit at all. And with nothing stored, the layout the leaf was read from is the
    // automatic layout of OldCount windows, not of "one more than now" (TileArrange.FitStart).
    //
    // `Back` is the layout to put back instead, when the leaver was the last window to join the screen and nothing
    // changed there since (Tiler.Rejoin.cs): the screen goes back to what it was before that window appeared.
    readonly Dictionary<(Guid Workspace, int Screen), Leaver> leavers = [];

    // One screen's pending leaver: its leaf in the layout as it was, whether it closed with the switch on, how many
    // windows that layout held, and the layout from before it joined when that is to come back (see `leavers`).
    sealed record Leaver(int Leaf, bool Closed, int OldCount, Maybe<TileLayout> Back);

    // Windows that are closing right now where a closed tile's space is kept (KeepsSpaceOf). OnWindowEvent adds one on
    // Disappeared or Hidden of a window on the board, before the evaluate that takes it off; NoteLeavers reads it
    // into the leaver entry and then clears it, so it never outlives the one board change it was noted for, and
    // OnWindowEvent clears it again when its event is done, for an evaluate that threw or changed no board. Never
    // filled for a minimize: minimizing is not a close (the design says so, and a minimized tile comes back to its
    // own place through Tiler.Minimize.cs, not into an opening).
    readonly HashSet<WindowHandle> closing = [];

    // Does the tile of `window` leave its space open if it closes now? With the workspace's switch on, or when the user
    // sized its screen by hand (ScreenTileLayout.HandSized has Petre's words). False for a window that is not a tile.
    bool KeepsSpaceOf(WindowHandle window) =>
        Acting().TryGetValue(out var workspace)
        && Board.ScreenOf(window).TryGetValue(out var number)
        && (workspace.TileKeepsSpace
            || surface.Screens().TryFirst(s => s.Number == number)
                .Map(s => HandSizedOn(workspace.Id, KeyOf(s))).GetValueOrDefault(false));

    // Whether the layout stored for a screen carries sizes the user dragged. Read from the manager's current state.
    bool HandSizedOn(Guid workspace, string key) =>
        manager.State.Workspaces.TryFirst(w => w.Id == workspace)
            .Bind(w => w.TileLayouts.TryFirst(s => s.Screen == key))
            .Map(s => s.HandSized)
            .GetValueOrDefault(false);

    // Windows the Tiler has placed whose own Settled has not come back yet (controller ruling 2). That Settled
    // ends a change that Deskbar's SetWindowPos began, so even when the surface says a button was down during it
    // (ByHand reads the global mouse state, and a button can be held for something else entirely, while the app
    // adjusts itself after our Place) it is not a drag and never moves a split. Set by AwaitEcho, taken by the
    // window's next Settled whatever that Settled turns out to be, and dropped when the window leaves every grid.
    readonly HashSet<WindowHandle> awaitingEcho = [];

    // A screen that comes back (or appears) gets its windows back ONE AT A TIME: Windows moves them, and each
    // joins by its own Settled. Each re-tile in between lays out a smaller grid, and storing that fit would lose
    // leaves for good (at one window, the whole entry), breaking the spec's promise that a screen with
    // the same bounds gets its sizes back. So for this long after ScreensChanged shows a screen key that was not
    // there before, fits for that key are laid out but not stored (controller ruling). A split moved by hand in
    // that time is still stored: that is the user's own change.
    static readonly TimeSpan ReturningScreenGrace = TimeSpan.FromSeconds(3);

    // The screen keys the last look at the screens found; null until RememberScreens first runs (Start).
    IReadOnlySet<string>? screenKeys;

    // Until when each newly seen screen key is in its grace period.
    readonly Dictionary<string, DateTimeOffset> graceUntil = [];

    // Called on Start (to know what was there) and on every ScreensChanged. A key not seen at the last look starts
    // its grace period; on Start nothing is new, since nothing was there to come back.
    //
    // The bookkeeping runs whether or not anything is tiled (tiling can be switched on inside the grace period),
    // but the trace line only while tiling acts here: with nothing tiled it would claim, on every dock and
    // undock, that sizes are being held back when nothing is being tiled at all (final review, item 6).
    void RememberScreens()
    {
        var keys = surface.Screens().Select(KeyOf).ToHashSet();
        var at = now();
        var tiling = Acting().HasValue;
        if (screenKeys is not null)
            keys.Where(k => !screenKeys.Contains(k)).ToList().ForEach(k =>
            {
                graceUntil[k] = at + ReturningScreenGrace;
                if (tiling)
                    trace?.Invoke($"tile: screen {k} appeared, its sizes are not refitted until {ReturningScreenGrace.TotalSeconds:0}s have passed");
            });
        graceUntil.Keys.Where(k => graceUntil[k] <= at).ToList().ForEach(k => graceUntil.Remove(k));
        screenKeys = keys;
    }

    bool InGrace(string key) => graceUntil.TryGetValue(key, out var until) && now() < until;

    // The key a screen's layout is stored under: its monitor bounds as "L,T,R,B". The bounds rather than the
    // number, so a renumbering after a screen is plugged in never hands one screen's sizes to another. Invariant
    // culture, because a screen left of the main one has negative coordinates and some cultures write the minus
    // sign as another character, which would change the key with the user's regional settings.
    static string KeyOf(TileScreen screen) =>
        string.Create(CultureInfo.InvariantCulture,
            $"{screen.Bounds.Left},{screen.Bounds.Top},{screen.Bounds.Right},{screen.Bounds.Bottom}");

    // The layout a screen of `count` windows is laid out with. A screen with nothing stored is laid out on the
    // automatic layout for the count (TileLayout.Automatic, the equal grid exactly). A stored layout is fitted to the
    // count now, using the screen's pending leaver; when that changed it (a window joined or left since it was stored)
    // the fitted one is stored, so the next change starts from it.
    //
    // A REFIT NEVER REMOVES AN ENTRY (final review, item 1). A layout that fits to a plain one (a screen down to one
    // window, the most common case being two tiles and one minimized or closed) is laid out but not stored, because
    // SetTileLayout removes the entry for a plain layout and the user's split would be gone when the second window
    // came back. Petre: "keep my sizes". The entry keeps its last real shape, and only "Reset to grid", "Even out tiles"
    // on the automatic shape (evened, it is plain), untile, deleting the workspace or a hand drag back to exactly equal
    // (MovedASplit) ever remove it.
    //
    // A fit that is NOT plain is stored, stored layout or not. With nothing stored and two windows gone at once the
    // fit drops the last leaves of the automatic layout (TileArrange.Refit), which is a custom shape (four down to
    // two leaves W1 over W2, not two columns); not stored, the next re-tile would start from nothing and flip the
    // screen to the automatic layout (task 3's review; Two_tiles_leaving_at_once_keep_the_fitted_shape_on_the_next_retile).
    //
    // Zero windows is answered with no fit at all, without touching the stored layout or the pending leaver: there is
    // no grid to lay out (OnSettled asks about the screen a window settled on, which may hold no tiles). Nor is a fit
    // stored while the screen is in its grace period after coming back (see ReturningScreenGrace): it is laid out
    // from the stored layout, which stays as it was.
    //
    // It has side effects (it takes the pending leaver, and may store), so a caller asks it once per layout and
    // passes the answer on rather than asking again (see OnSettled).
    //
    // PINNED TILES (Tiler.Lock.cs): the fit is then held, every pinned tile among `windows` brought back to its span
    // (PinsHeld, TilePin.Held), and a held layout that differs from the fit is stored as well (not in a returning
    // screen's grace period, as above), so whatever reads the stored layout later (a drop, an arrival, a minimized
    // tile's spot) reads what the screen shows. `windows` is the screen's order, which says which leaf is whose.
    TileLayout LayoutOn(Workspace workspace, TileScreen screen, IReadOnlyList<WindowHandle> windows)
    {
        var fitted = FittedOn(workspace, screen, windows.Count);
        var held = PinsHeld(fitted, windows);
        if (held.Near(fitted)) return fitted;
        if (!InGrace(KeyOf(screen)))
            StoreLayout(workspace, KeyOf(screen), held)
                .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: pinned tiles held, sizes {Show(held)}"))
                .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: storing the held pins failed: {error}"));
        return held;
    }

    // LayoutOn before the pins are held: the stored layout fitted to `count` windows, with the side effects above.
    TileLayout FittedOn(Workspace workspace, TileScreen screen, int count)
    {
        if (count == 0) return TileLayout.Automatic(0);

        var pending = leavers.Remove((workspace.Id, screen.Number), out var leaver)
            ? Maybe.From(leaver)
            : Maybe<Leaver>.None;
        var key = KeyOf(screen);
        // Read from the manager, not from `workspace`: that record was taken when the event arrived, and a split
        // moved in this same handler has to be laid out with the layout it just stored.
        var stored = StoredOn(workspace.Id, key);
        // Nothing stored means the automatic layout. With a leaver pending, that is the automatic layout of the count
        // the leaver's leaf was read from, and it loses only the leaver's leaf (Petre: "on closing, i sometimes want
        // not to move other windows"), the same rule Refit applies to a stored layout. A leaver whose screen's count did
        // not drop (a cross-screen swap) is no leaver at all (final review, C1). TileArrange.FitStart has the rule.
        var (start, leaving) = TileArrange.FitStart(stored, count, pending.Map(l => l.Leaf),
            pending.Map(l => l.OldCount).GetValueOrDefault(count));

        // KEEP THE SPACE (change 3): a tile that CLOSED where the space is kept (Leaver.Closed) leaves its leaf as the
        // screen's opening, and no other tile moves. Only when exactly that one window left (final review, M1: with two
        // gone at once the start is a layout nobody saw with this count) and the start describes exactly the layout
        // before the close (one leaf per window then, no opening yet), which is the layout the leaver's leaf was read
        // from. On a screen that already has its one opening, a tile closing right beside it adds its room to the opening
        // (TileLayout.RemoveIntoOpening) and again nothing else moves; anywhere else it closes up as in change 1, where
        // Refit's `count + 2` branch takes only the second leaver's leaf and the first opening stays.
        // Not in a returning screen's grace period, where nothing LayoutOn makes is stored: an opening laid out but not stored would vanish at the next re-tile, so the
        // close takes the change 1 path there, as it would have before the switch existed.
        if (pending.TryGetValue(out var left) && left.Closed && left.OldCount == count + 1 && !InGrace(key)
            && SpaceKept(start, left.Leaf, count).TryGetValue(out var kept))
        {
            StoreLayout(workspace, key, kept)
                .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: a tile closed, its space kept at slot {kept.Opening}, sizes {Show(kept)}"))
                .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: storing the kept space failed: {error}"));
            return kept;
        }

        // THE LAST WINDOW TO JOIN LEFT, AND NOTHING ELSE CHANGED (Tiler.Rejoin.cs): the layout from before it joined comes
        // back, rather than its leaf's share being spread over its siblings. After the kept space above, which is what
        // that switch asks for on a close. Only for exactly one window gone, and not in a returning screen's grace
        // period, where nothing is stored. Stored as it is, a plain one too: SetTileLayout then removes the entry, which
        // is what "nothing stored before the join" means. Fitted to the count for laying out, which leaves it as it is
        // (it was shown for exactly these windows) unless something unexpected happened.
        if (pending.TryGetValue(out var back) && back.Back.TryGetValue(out var before) && back.OldCount == count + 1
            && !InGrace(key))
        {
            StoreLayout(workspace, key, before)
                .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: the last window to join left, the layout from before it is back, sizes {Show(before)}"))
                .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: putting the layout from before back failed: {error}"));
            return TileArrange.Refit(before, count, Maybe<int>.None);
        }

        // Refit keeps a shape while windows leave (the leaver's leaf, else the last leaves) and while they join (the
        // last leaf split at the bottom). Stored unless plain: even splits on the automatic shape are what nothing
        // stored means already, but even splits on a custom shape are not.
        //
        // A PLAIN FIT IS STORED TOO WHEN SKIPPING IT WOULD MOVE THE TILES ON THE NEXT RE-TILE (Petre, 2026-11-23:
        // "when i minimize tiles and maximize them, it seems their position may change"). Not storing a plain fit
        // leaves the old entry, and the next re-tile (switching to another desktop and back is one) fits that entry
        // again with no leaver, which drops its LAST leaf, not the leaver's. A over B beside C, A minimized: laid out as
        // B beside C (plain, two columns), and then, on the next re-tile, B over C. Every reader of ShownLayout (a
        // minimized tile's spot, a drop, an arrival) saw B over C all along. So the plain fit is stored, which removes
        // the entry, whenever what would be shown without it differs from what is laid out now. A screen down to one
        // window is the case the rule above protects ("keep my sizes"), and one leaf is one leaf whatever the entry
        // holds, so it never drifts and its entry stays.
        var fitted = TileArrange.Refit(start, count, leaving);
        var drifts = !stored.Map(s => TileArrange.Refit(s, count, Maybe<int>.None)).GetValueOrDefault(TileLayout.Automatic(count)).Near(fitted);
        if (fitted != start && (!TileArrange.IsPlain(fitted) || drifts) && !InGrace(key))
            StoreLayout(workspace, key, fitted)
                .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: sizes refitted to {count} windows, {Show(fitted)}"))
                .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: storing refitted sizes failed: {error}"));
        return fitted;
    }

    // `start`, the layout before the tile in `leaf` closed, with that tile's room kept open for `count` windows: its leaf
    // is the opening, or joins the opening it touches. None when neither can be done.
    static Maybe<TileLayout> SpaceKept(TileLayout start, int leaf, int count) =>
        (start.Opening is null
            ? start.Count == count + 1 ? Maybe.From(TileArrange.KeptOpen(start, leaf)) : Maybe<TileLayout>.None
            : start.HasOpeningFor(count + 1) && leaf >= 0 && leaf < start.Count ? start.RemoveIntoOpening(leaf) : Maybe<TileLayout>.None)
        .Where(kept => kept.HasOpeningFor(count));

    // Every store the Tiler makes itself goes through here. SetTileLayout persists and pulses StateChanged, and the
    // stored layouts are in the Tiler's StateKey, so without the second step that pulse would run a full evaluate
    // (a COM WorkspaceOf for every known window) that places nothing (final review, item 2). So after a successful
    // store the key's Layouts are brought up to date, and the pulse compares equal and returns early.
    //
    // Only the Layouts part of the key is refreshed, not the whole key: any OTHER fact that moved (tiling switched
    // off, the gap changed, while a placement pumped messages) must still make its own pulse evaluate. A key that
    // is None (a handler threw, see Guarded) stays None, so the next pulse still repairs everything.
    //
    // `handSized`: true for the user's own drag (MovedASplit), and what a remembered layout was when a minimized tile
    // puts it back (Tiler.Minimize.cs). Null keeps whatever mark the entry has (SetTileLayout).
    Result StoreLayout(Workspace workspace, string key, TileLayout layout, bool? handSized = null) =>
        manager.SetTileLayout(workspace.Id, key, layout, handSized)
            .Tap(() => stateKey = stateKey.Map(k => k with { Layouts = CurrentStateKey().Layouts }));

    // Called by Keep just before `after` replaces the workspace's board. For each screen of the old board that
    // lost a window and still has some, the first leaver's leaf (by its slot in the old order) becomes that
    // screen's pending leaver. Refit can use one leaver per change; when several windows go at once the last leaves
    // go instead, which is Refit's documented fallback. A screen left empty forgets its leaver,
    // because no fit follows (RetileScreen skips an empty screen) and a stale one must not meet a later grid. It
    // loses its stored opening too, for the same reason (CloseOpeningOfEmptied).
    // A brand-new board (none before: first fill, or tiling turned back on) starts with no leavers at all.
    //
    // The entry also says whether that first leaver was closing where the space is kept (in `closing`). With the switch
    // off, so only because the screen was sized by hand, a last join undone comes first (`Back`, Tiler.Rejoin.cs): a
    // window that only came and went gives the user's sizes back rather than leaving a hole in them (not a minimized tile
    // that came back: it was among the tiles the user sized). `closing` is cleared here, whichever way this board
    // change went. The entry also carries the screen's count before the change, so a screen that lost one window and gained another (a cross-screen swap) is not fitted as if it
    // had shrunk (final review, C1).
    //
    // It also forgets the pending echo of a window that is on no grid any more, so a stale one cannot swallow a
    // drag after the window comes back without being placed.
    void NoteLeavers(Guid workspace, TileBoard after)
    {
        var switchedOn = manager.State.Workspaces.Any(w => w.Id == workspace && w.TileKeepsSpace);
        if (boards.TryGetValue(workspace, out var before))
            before.Screens.ToList().ForEach(s =>
            {
                var staying = after.On(s.Key);
                var gone = s.Value.Select((w, slot) => (Window: w, Slot: slot)).Where(p => !staying.Contains(p.Window)).ToList();
                if (staying.Count == 0)
                {
                    leavers.Remove((workspace, s.Key));
                    if (gone.Count > 0) CloseOpeningOfEmptied(workspace, s.Key);
                }
                else if (gone.Count > 0)
                {
                    // One window gone and none come: maybe the last join undone (Tiler.Rejoin.cs).
                    var back = gone.Count == 1 && staying.Count == s.Value.Count - 1
                        ? Back(workspace, s.Key, gone[0].Window, staying, s.Value.Count)
                        : Maybe<TileLayout>.None;
                    var cameAndWent = back.HasValue && !joined[gone[0].Window].Returned;
                    leavers[(workspace, s.Key)] = new Leaver(LeafOn(workspace, s.Key, gone[0].Slot, s.Value.Count),
                        closing.Contains(gone[0].Window) && (switchedOn || !cameAndWent), s.Value.Count, back);
                }
            });
        else
            leavers.Keys.Where(k => k.Workspace == workspace).ToList().ForEach(k => leavers.Remove(k));
        // Read once, by this board change, whatever it turned out to be (see `closing`).
        closing.Clear();

        var gridded = boards.Where(b => b.Key != workspace).Select(b => b.Value).Append(after)
            .SelectMany(b => b.Screens.Values).SelectMany(w => w).ToHashSet();
        awaitingEcho.RemoveWhere(w => !gridded.Contains(w));
    }

    // Fits every screen of `stayed` that has a leaver pending, so the leave is settled (its leaf gone, or kept as the
    // screen's opening) and stored BEFORE anything arrives. Evaluate calls it when windows left and arrived in one
    // change (final review, C2); the arrivals then read this layout (ShownLayout, the opening) as the grid the user
    // sees. The fits themselves are dropped: LayoutOn stores what it made, and the re-tile after the arrivals lays out
    // whatever is stored then. A screen the surface no longer reports, or one left empty, has nothing to fit.
    void SettleLeaves(Workspace workspace, TileBoard stayed)
    {
        var screens = surface.Screens().ToDictionary(s => s.Number);
        leavers.Keys.Where(k => k.Workspace == workspace.Id).Select(k => k.Screen).ToList()
            .Where(n => screens.ContainsKey(n) && stayed.On(n).Count > 0)
            .ToList()
            .ForEach(n => LayoutOn(workspace, screens[n], stayed.On(n)));
    }

    // A screen whose last tile just left keeps no opening (review finding on change 3; the design: "the last tile on
    // a screen closing leaves nothing to keep"). An opening is room kept beside OTHER tiles. On an empty screen
    // nothing can fill it: IntoOpenings and Arrived look for an opening for the windows that stayed, which is
    // HasOpeningFor(0) and false for any opening with tiles around it. The next window then joins, and Refit keeps
    // the stored layout as it is, because it does have an opening for one window. So it would be laid out beside
    // an empty leaf. This happens where the space is kept (two tiles, both close, the first keeps its space) and with an
    // opening pulled open by hand (TileArrange.Open) when the screen's last tile leaves.
    //
    // Only the opening goes (TileArrange.Closed): any split dragged on that screen stays for the windows that come
    // back. Stored through StoreLayout like every store the Tiler makes. If what is left is plain, SetTileLayout
    // removes the entry. Not during a returning screen's grace period, where nothing is stored (see
    // ReturningScreenGrace), and not for a screen the surface no longer reports: a screen that was unplugged keeps
    // its layout for when it comes back.
    void CloseOpeningOfEmptied(Guid id, int number)
    {
        if (!manager.State.Workspaces.TryFirst(w => w.Id == id).TryGetValue(out var workspace)
            || !surface.Screens().TryFirst(s => s.Number == number).TryGetValue(out var screen))
            return;
        var key = KeyOf(screen);
        if (InGrace(key) || !StoredOn(id, key).TryGetValue(out var stored) || stored.Opening is null) return;
        var closed = TileArrange.Closed(stored);
        StoreLayout(workspace, key, closed)
            .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {number}: emptied, its opening closed, sizes {Show(closed)}"))
            .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {number}: storing the emptied screen's closed opening failed: {error}"));
    }

    // Called by PlaceIfNeeded after a successful Place. The Place raises LOCATIONCHANGE, so a Settled for this
    // window follows, and that one is ours. A Place that moved nothing (the window refused it outright and its
    // frame is what it was) raises no LOCATIONCHANGE and has no echo to wait for.
    void AwaitEcho(WindowHandle window, Maybe<WindowRect> before, WindowRect accepted)
    {
        if (before.HasValue && before.Value == accepted) return;
        awaitingEcho.Add(window);
    }

    // Is this Settled the echo of our own Place? Asked once, first thing in OnSettled, and the answer is taken.
    bool EchoOfOurPlace(WindowHandle window) => awaitingEcho.Remove(window);

    // Whether every tile on this screen sits exactly where the layout alone puts it, with no learned minimum (#398,
    // Tiler.Minimums.cs) stretching one. Crossings are found on the layout (SplitMove), and a stretched tile pushes a
    // line off the place the layout gives it: what is a "+" in the layout is then two T's on screen, and regrouping
    // there hands the stretch to the other side, moving tiles the drag should have left alone (final review of the
    // crossing work, Important 1: B and D jumped 196 px). So a stretched screen keeps the whole-line move. A slot list
    // that does not fit (empty) counts as stretched.
    // The layout a split drag starts from: the layout itself on an unstretched screen, otherwise its shares rewritten to
    // the sizes the learned minimums and maximums give the tiles on screen (GridLayout.AsShown).
    TileLayout DragBasis(TileScreen screen, IReadOnlyList<WindowHandle> windows, TileLayout layout, bool unstretched) =>
        unstretched
            ? layout
            : GridLayout.AsShown(screen.WorkArea, windows.Count, GapOn(screen), layout, MinimumsOn(screen, windows), MaximumsOn(screen, windows));

    bool Unstretched(TileScreen screen, IReadOnlyList<WindowHandle> windows, TileLayout layout)
    {
        var slots = SlotsOf(screen, windows, layout);
        return slots.Count == windows.Count
            && windows.Select(w => slots[w]).SequenceEqual(GridLayout.Arrange(screen.WorkArea, windows.Count, GapOn(screen), layout));
    }

    // OnSettled's step 6. True when this Settled was a resize by hand and has been dealt with here: a split moved
    // and the screen re-tiled, or (no moved edge faces a neighbour) the window put back into its slot, through
    // PutBack so the backstop counts it. False for everything else, which goes on to the move rules unchanged:
    //   - the echo of our own Place (ruling 2), a window with no accepted frame yet, one off its own screen (a
    //     resize that crossed onto another screen is a move to that screen), or one still settling;
    //   - SettledResize.Classify finding a move rather than a resize, or no button down during the change.
    //
    // `layout` is the screen's fit that OnSettled already laid `slots` out with (None when the screen is unknown).
    // It is passed in, never asked for again (final review, item 4): LayoutOn takes the pending leaver, so a second
    // call could fit differently (dropping the last leaf instead of the leaver's) and the split would be moved on
    // a layout the user never saw.
    //
    // On the tree a dragged edge moves the split it belongs to (SplitMove: the nearest split of that edge's axis, up
    // from the tile's leaf, with a neighbour on that side). In Petre's A and C side by side over B, A's bottom edge
    // moves the boundary between the top pair and B, and C's bottom moves with it: they are one line on screen (a T).
    // At a "+" crossing only the piece beside the tile moves (docs/superpowers/specs/2026-11-23-tile-local-split-design.md),
    // which can regroup the tree and so change the order of its leaves; the screen's windows are reordered to match.
    bool MovedASplit(Workspace workspace, WindowHandle window, WindowRect frame, int screenNow,
        IReadOnlyDictionary<int, TileScreen> screens, TileBoard board,
        IReadOnlyDictionary<WindowHandle, WindowRect> slots, Maybe<TileLayout> layout, bool echo)
    {
        if (echo
            || surface.IsSettling(window)
            || !given.TryGetValue(window, out var last)
            || !slots.TryGetValue(window, out var slot)
            || !screens.TryGetValue(screenNow, out var screen)
            || !layout.TryGetValue(out var shown)
            || !board.ScreenOf(window).Map(home => home == screenNow).GetValueOrDefault(false))
            return false;

        var moved = SettledResize.Classify(last.Accepted, frame, surface.ByHand(window));
        if (moved == Edges.None) return false;

        var windows = board.On(screenNow);
        // The window's leaf: its slot, counted past the opening when the layout has one for these windows.
        var leaf = TileArrange.LeafOf(shown, windows.ToList().IndexOf(window), windows.Count);

        // Pulled back over the screen's opening: the room goes back to the tiles and the opening closes.
        if (TileArrange.Closes(shown, windows.Count, screen.WorkArea, GapOn(screen), leaf, moved, frame))
        {
            var closed = TileArrange.Closed(shown);
            StoreLayout(workspace, KeyOf(screen), closed)
                .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: {window.Value:X} pulled its {moved} edge back over the opening, closed, sizes {Show(closed)}"))
                .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: storing the closed opening failed: {error}"));
            Retile(workspace, [screenNow]);
            return true;
        }

        // Moved on the layout as the screen shows it (DragBasis): with learned limits the shares alone put the boundary
        // somewhere else. Only where a stretched screen keeps the whole-line move anyway, so a plain screen is unchanged.
        var unstretched = Unstretched(screen, windows, shown);
        var basis = DragBasis(screen, windows, shown, unstretched);
        SplitMove.Apply(basis, screen.WorkArea, GapOn(screen), leaf, moved, frame, unstretched).Match(
            result =>
            {
                // A regroup at a crossing put the leaves in a new order (SplitMoved.Order). The screen's windows are
                // in leaf order, so they are put in the new order FIRST: were the layout stored before the board, any
                // evaluate in between would lay the old order out on the new tree and windows would trade places.
                var split = result.Layout;
                var order = result.Windows(windows, shown);
                var regrouped = !order.SequenceEqual(windows);
                if (regrouped) Keep(workspace, board.Reordered(screenNow, order));

                // A CORNER can be half inner, half outer: the top-right corner of a full-height left tile moves the
                // column split with its right edge, while its top edge faces the screen's edge. SplitMove ignores
                // that outer edge, so on its own the tile went back to full height. Petre: "resizing a tiled window
                // with the corner doesn't currently change height or width of the window; it should". So the outer
                // edge is offered to TileArrange.Open on the moved split, as it would be had it moved alone: a pull
                // deep enough leaves an opening, a nudge (or a screen that has its opening already) changes nothing.
                // Open only ever acts on an edge that faces the screen's edge, so passing the whole `moved` is safe:
                // the inner edge SplitMove took is not reconsidered. A regroup can move the dragged tile's leaf, so
                // Open is given its leaf in the NEW tree (SplitMoved.LeafOf).
                var next = TileArrange.Open(split, windows.Count, screen.WorkArea, GapOn(screen), result.LeafOf(leaf), moved, frame)
                    .GetValueOrDefault(split);
                // A PINNED NEIGHBOUR WHOSE EDGE THIS DRAG MOVED (Tiler.Lock.cs, task ea5b8ab0). The split this window's
                // edge dragged is an edge of every tile along it, so a pinned tile there is being resized by the user's
                // own hand too. Petre: "pinned window should let me resize it in all directions". Without this the
                // re-tile below held the pin and pushed the separator straight back (the trace showed `resized by its
                // Left edge` and then `pinned tiles held` at the old shares), so the edge a pinned window shares with a
                // neighbour could not be moved from the neighbour's side. Only tiles whose span the move itself changed
                // (basis to split) are let go: a pinned tile elsewhere on the screen, or one a stretched screen's
                // DragBasis merely redrew, stays held. Each is pinned again where the drag left it, after the re-tile.
                var released = TakePins(PinnedAlongTheMove(windows, window, basis, result));
                // A drag held against the 10% clamp, or one that comes out at the split there already, changes
                // nothing: no store (final review, item 3). The re-tile below still runs and puts the window back.
                if (next == basis)
                    trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: {window.Value:X} resized by its {moved} edge, split unchanged");
                else
                    StoreLayout(workspace, KeyOf(screen), next, handSized: true)
                        .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: {window.Value:X} resized by its {moved} edge{(regrouped ? " at a crossing" : "")}, sizes {Show(next)}"))
                        .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: storing the moved split failed: {error}"));
                // One placement per window whose slot changed; the resized window is usually in its new slot already.
                Retile(workspace, [screenNow]);
                RepinnedAll(released);
            },
            // Only outer edges moved: there is no split behind them. The spec snapped the tile back; now the room it
            // gave up stays open for the next window (TileArrange.Open). Petre: "if i resize a window in a tiled
            // setting, i want to keep the opening for the new window to jump into". Measured first: pulling the top
            // edge of a full-height right tile down to y 911 and 735 snapped it back to the top both times.
            // A nudge, or a screen that already has its one opening, still snaps back. On the tree the opening is made
            // beside the pulled tile only, not as a whole new column (TileArrange.Open; the split tree design changes
            // that on purpose: "only the tile you touch changes").
            () => TileArrange.Open(shown, windows.Count, screen.WorkArea, GapOn(screen), leaf, moved, frame).Match(
                opened =>
                {
                    StoreLayout(workspace, KeyOf(screen), opened, handSized: true)
                        .Tap(() => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: {window.Value:X} pulled its {moved} edge in, opening at slot {opened.Opening}, sizes {Show(opened)}"))
                        .TapError(error => trace?.Invoke($"tile: {workspace.Name} screen {screen.Number}: storing the opening failed: {error}"));
                    Retile(workspace, [screenNow]);
                },
                () => PutBack(window, slot, frame)));
        return true;
    }

    // The pinned windows among `windows` (the screen's, in slot order for `basis`), other than the dragged `window`, whose
    // tile has a different span after the split move than before it: the tiles along the dragged split. A regroup at a
    // crossing renumbers the leaves, so each is looked up by its new leaf (SplitMoved.LeafOf).
    IReadOnlyList<WindowHandle> PinnedAlongTheMove(IReadOnlyList<WindowHandle> windows, WindowHandle window,
        TileLayout basis, SplitMoved result) =>
        windows
            .Select((w, slot) => (Window: w, Leaf: TileArrange.LeafOf(basis, slot, windows.Count)))
            .Where(p => p.Window != window && IsPinned(p.Window) && result.LeafOf(p.Leaf) >= 0)
            .Where(p => !SameSpan(TilePin.SpanOf(basis, p.Leaf), TilePin.SpanOf(result.Layout, result.LeafOf(p.Leaf))))
            .Select(p => p.Window)
            .ToList();

    static bool SameSpan(TilePin.PinSpan a, TilePin.PinSpan b) =>
        Math.Abs(a.Left - b.Left) < 1e-6 && Math.Abs(a.Top - b.Top) < 1e-6
        && Math.Abs(a.Right - b.Right) < 1e-6 && Math.Abs(a.Bottom - b.Bottom) < 1e-6;

    // A layout for the trace: the tree in the text form the tests use, "A[L 0.5, D[L 0.5, L 0.5] 0.5]" (A splits
    // across, D down, L is a leaf, each child followed by its share to three places), then the opening's leaf.
    static string Show(TileLayout layout) =>
        ShowNode(layout.Root) + (layout.Opening is { } open ? $" opening {open}" : "");

    static string ShowNode(TileNode node) =>
        node is TileBranch b
            ? $"{(b.Axis == Axis.Across ? "A" : "D")}[{string.Join(", ", b.Children.Select(c => $"{ShowNode(c.Node)} {c.Share.ToString("0.###", CultureInfo.InvariantCulture)}"))}]"
            : "L";
}
