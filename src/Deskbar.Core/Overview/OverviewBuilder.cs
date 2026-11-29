using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;
using Deskbar.Core.Rehydration;
using Deskbar.Core.Rules;

namespace Deskbar.Core.Overview;

// Pure: all OS facts (pin states, desktop-of, desktop list, current) arrive as data,
// so every grouping rule is unit-testable without a single COM call.
public static class OverviewBuilder
{
    public static Core.Overview.Overview Build(
        AppState state,
        IReadOnlyList<WindowInfo> windows,
        Func<WindowHandle, Maybe<string>> originalTitleOf,
        ISet<WindowHandle> pinned,
        IReadOnlyDictionary<WindowHandle, Guid> desktopOf,
        IReadOnlyList<DesktopInfo> desktops,
        Guid currentDesktopId,
        // Optional and last so every pre-existing caller and test compiles unchanged; None
        // simply means "nothing is highlighted".
        Maybe<WindowHandle> activeWindow = default,
        // Which window each desktop will restore focus to when you land on it (see
        // WorkspaceManager.RestoreLastActive). Optional and last, same reason as activeWindow:
        // null means "mark nothing", and every pre-existing caller and test keeps compiling.
        IReadOnlyDictionary<Guid, WindowHandle>? lastActiveByDesktop = null,
        // Monitor, minimised state and z-order, gathered in one pass by IScreenLayout. Null
        // means "no screen facts available" -- compatibility mode, and every test written
        // before this existed -- and leaves ordering and rendering exactly as they were.
        ScreenFacts? screen = null,
        // Windows whose taskbar button has flashed and that the user has not looked at since.
        IReadOnlySet<WindowHandle>? wantsAttention = null,
        // What each window is DRAWN with, as an opaque key (#105). Optional and last, as everything
        // here is; null means "nobody can tell me", and the grouping falls back to the exe path. Only
        // the ordinal colour band uses it, and it is a Func rather than a dictionary because the app's
        // icon cache fills in as icons arrive, so the answer is better a moment later than it was a
        // moment ago.
        Func<WindowInfo, Maybe<string>>? artworkOf = null)
    {
        var facts = screen ?? ScreenFacts.Empty;
        var attention = wantsAttention ?? new HashSet<WindowHandle>();

        // `desktopId` is null for rows that belong to no single desktop -- pinned windows, and
        // the "Unplaced" catch-all below -- which is exactly the set that can never carry a
        // landing marker.
        WindowRow Row(WindowInfo w, Guid? desktopId = null, Maybe<bool> frontmost = default, Maybe<int> ordinal = default) =>
            new(w,
                originalTitleOf(w.Handle),
                activeWindow.Map(active => active == w.Handle).GetValueOrDefault(false),
                WillActivate(w, desktopId),
                MonitorOf(w),
                facts.Minimized.Contains(w.Handle),
                frontmost,
                ordinal,
                attention.Contains(w.Handle),
                RankOf(w));

        // Petre: "when there are multiple similar icons, multiple edges, i want them numbered,
        // arbitrarily, if i'm selecting the second browser, i can see that the other, first got
        // demoted in the bar" -- and "no numbers for one-instance apps".
        //
        // So: within one group, number the windows of any process that has MORE THAN ONE of
        // them, and leave everything else unnumbered. Three Edge windows become 1, 2, 3; the
        // lone editor beside them stays bare.
        //
        // Ordered by HANDLE, which is the load-bearing choice. The number exists to survive
        // exactly the thing that prompted it: icons re-sort by z-order as Petre works, and a
        // number that re-sorted with them could not show him that the window he left has been
        // demoted -- it would just relabel whatever is now in front. A handle is fixed for a
        // window's lifetime, so the number is too. Which window gets 1 is arbitrary, as asked.
        //
        // Numbers are per GROUP rather than global, so they stay small and start at 1 in every
        // row. The cost is that closing a window renumbers the ones after it -- acceptable
        // because it happens on close, never on focus, which is the moment that had to stay
        // stable.
        Dictionary<WindowHandle, int> Ordinals(IReadOnlyList<WindowInfo> group) =>
            group
                .GroupBy(SameArtwork)
                .Where(sameApp => sameApp.Count() > 1)
                .SelectMany(sameApp => sameApp
                    .OrderBy(w => w.Handle.Value)
                    .Select((w, index) => (w.Handle, Ordinal: index + 1)))
                .ToDictionary(x => x.Handle, x => x.Ordinal);

        static Maybe<int> OrdinalOf(IReadOnlyDictionary<WindowHandle, int> ordinals, WindowInfo w) =>
            ordinals.TryGetValue(w.Handle, out var ordinal) ? ordinal : Maybe<int>.None;

        // What the ordinal groups by. #105: "the YouTube Music icon in the Personal row shows the
        // underline colour band, but there is only one YouTube Music window." It was grouped by
        // ProcessName, and a Chromium PWA runs as the browser's own exe, so YouTube Music and the
        // browser window beside it counted as two windows of one app and both earned a band.
        //
        // Two keys, and the order matters.
        //
        // The ARTWORK ITSELF when the caller can identify it, which is the only key that answers the
        // question the band actually asks -- "do these two look the same?" -- rather than a proxy for
        // it. Every proxy has now been measured wrong on Petre's machine; IconCache.ArtworkKeyOf
        // carries the list, and it is worth reading before replacing this with something cheaper.
        //
        // The path-and-app-id key below is the fallback, for a window whose icon has not resolved yet
        // (they arrive asynchronously) and for compatibility mode and every test predating this. It is
        // still better than the process name alone: it separates a PWA that DID get its own process,
        // which is what happens when the browser was not already running.
        string SameArtwork(WindowInfo w) =>
            (artworkOf?.Invoke(w) ?? Maybe<string>.None).GetValueOrDefault(() =>
                (w.ProcessPath?.ToLowerInvariant() ?? w.ProcessName.ToLowerInvariant())
                + BrowserProfile.AppFromCommandLine(w.CommandLine).Map(app => $"|app:{app}").GetValueOrDefault(""));

        Maybe<int> MonitorOf(WindowInfo w) =>
            facts.MonitorOf.TryGetValue(w.Handle, out var number) ? number : Maybe<int>.None;

        // Displays in the order Petre's eye crosses them -- left to right, then down (see
        // MonitorArrangement). A display's position in this list is its lane on every bar row, and
        // the leading lane starts at the row's edge with no gap before it.
        //
        // That those are now one list rather than two is the point. Grouping used to follow the
        // display NUMBER while silence followed which display was PRIMARY, and the two disagree
        // on any machine whose primary is not its leftmost screen -- Petre's included. The
        // unmarked group then landed in the MIDDLE of the row, where "no mark" cannot be read as
        // a boundary, so his two monitor groups ran together with a single stray hairline opening
        // the row: "i only see hairlines at the beginning of every workspace".
        //
        // Ranked over EVERY display attached, including one with no windows on it. This used to rank
        // only the displays holding windows, from the days when a rank was a count of hairline strokes
        // and an idle screen would have pushed its neighbours' counts up. Those strokes are gone: a
        // rank is now the screen's lane on every bar row (FloatingBar.LineOf), and ranking only the
        // busy screens broke exactly that. With every window on the RIGHT screen, the right screen
        // became rank 0, the bar drew one lane, and its icons started at the row's LEFT edge. Petre:
        // "beeper is on the right screen, workspace shows on the left". Every attached screen keeps
        // its rank, so its lane stays where it is whether or not anything is on it.
        //
        // With no geometry -- compatibility mode, and every test predating it -- this degrades to
        // the previous behaviour: the displays holding windows, primary first if known, otherwise
        // plain ascending, so display 1 goes silent exactly as it used to.
        var withWindows = facts.MonitorOf.Values.Distinct().ToHashSet();
        var ranked = (facts.MonitorPlacement is { Count: > 0 } placement
                ? MonitorArrangement.ReadingOrder(placement)
                    // A display holding windows but missing from the geometry cannot happen from
                    // one ScreenLayout sweep, but dropping it would silently un-rank its icons,
                    // so it lands after the ones we can place rather than nowhere.
                    .Concat(withWindows.Except(placement.Keys).OrderBy(m => m))
                : withWindows
                    .OrderBy(m => facts.PrimaryMonitor.Map(p => p == m ? 0 : 1).GetValueOrDefault(1))
                    .ThenBy(m => m))
            .Select((m, rank) => (Monitor: m, Rank: rank))
            .ToDictionary(x => x.Monitor, x => x.Rank);

        Maybe<int> RankOf(WindowInfo w) =>
            MonitorOf(w).Bind(m => ranked.TryGetValue(m, out var rank) ? rank : Maybe<int>.None);

        // Suppressed on the CURRENT desktop, and not as a detail: the map is stamped on the way
        // OUT, so while you are standing on a desktop its entry still names whatever you were
        // looking at when you last LEFT. Rendering that would put a "you will land here" marker
        // on one icon while a different icon on the same row wears the live IsActive highlight
        // -- two contradictory claims about one row. There is also nothing to predict about the
        // desktop you are already on.
        bool WillActivate(WindowInfo w, Guid? desktopId) =>
            desktopId is { } d
            && d != currentDesktopId
            && lastActiveByDesktop is not null
            && lastActiveByDesktop.TryGetValue(d, out var last)
            && last == w.Handle;

        var pinnedWindows = windows.Where(w => pinned.Contains(w.Handle)).ToList();
        var pinnedOrdinals = Ordinals(pinnedWindows);
        var pinnedRows = pinnedWindows.Select(w => Row(w, ordinal: OrdinalOf(pinnedOrdinals, w))).ToList();

        // Petre: "sort icons in workspaces by monitors, first icons from monitor1, then
        // monitor2, etc."
        //
        // OrderBy is a STABLE sort, and that is doing real work here rather than being an
        // incidental property: windows on the same monitor keep the relative order they already
        // had, so the sort regroups the row without reshuffling within a group. Icons stay where
        // Petre's hand expects them.
        //
        // A window whose monitor could not be resolved sorts last rather than being dropped --
        // same principle as the "Unplaced" group below. int.MaxValue because there is no monitor
        // number that could collide with it.
        //
        // ...and within a monitor, in the order `windows` arrives in, which is the manager's own
        // order: first seen, rearranged only when Petre drags an icon (WorkspaceManager.Know and
        // MoveWindowInOrder).
        //
        // This USED to sort by z-order, front-most first ("let's also sort those icons by z-index").
        // The objection recorded against it then is what ended it: z-order changes on every click, so
        // the row you were looking at reshuffled as you worked and a position stopped being a click
        // target. Petre, later: "rearranging icons when i activate a program makes no sense at this
        // point; ring / square the active program without changing its position." The active window
        // already wears its own highlight (WindowRow.IsActive), and front-most still dims the windows
        // behind it (IsFrontmostOnMonitor below); neither moves anything.
        List<WindowRow> OnDesktop(Guid desktopId)
        {
            var here = windows
                .Where(w => !pinned.Contains(w.Handle) && desktopOf.TryGetValue(w.Handle, out var d) && d == desktopId)
                // By RANK, not by display number: rank is the physical left-to-right-then-down
                // order (see `ranked` above), which is what Petre navigates by. Display numbers
                // come from enumeration order and can put the right-hand screen first.
                .OrderBy(w => RankOf(w).GetValueOrDefault(int.MaxValue))
                .ToList();

            // "On top" is per MONITOR, not per row: with two monitors there are two front-most
            // windows on screen at once, and marking only one of them would be a lie about the
            // other.
            var frontmost = here
                .Where(w => facts.ZOrder.ContainsKey(w.Handle) && MonitorOf(w).HasValue)
                .GroupBy(w => MonitorOf(w).Value)
                .Select(monitor => monitor.MinBy(w => facts.ZOrder[w.Handle])!.Handle)
                .ToHashSet();

            // Whether this desktop can answer the question AT ALL, asked once for the group
            // rather than per window. A desktop whose windows the sweep did not return has no
            // z-order (it was once believed every desktop but the current one was such a desktop;
            // measured 2026-10-29, it is not: see WindowRow) -- and "no window here is known to
            // be in front" must not be reported as "every
            // window here is behind". Petre dims the ones that are behind; that distinction is
            // the difference between one dimmed icon per monitor and an entire workspace
            // rendering greyed out.
            var known = here.Any(w => facts.ZOrder.ContainsKey(w.Handle));
            var ordinals = Ordinals(here);

            return here
                .Select(w => Row(
                    w,
                    desktopId,
                    known ? frontmost.Contains(w.Handle) : Maybe<bool>.None,
                    OrdinalOf(ordinals, w)))
                .ToList();
        }

        var workspaceGroups = state.Workspaces
            .Select(ws => new WorkspaceGroup(
                ws,
                ws.DesktopId == currentDesktopId,
                ws.DesktopId is { } id ? OnDesktop(id) : [],
                state.Inventory.GetValueOrDefault(ws.Id, []).Where(e => !RosterIdentity.IsRunning(e, windows)).ToList()))
            .ToList();

        // BUG FIX (Task 10, Petre: "i don't think i see windows in the non-workspace
        // section, default workspace"): two real gaps found under investigation, evidence
        // in task-10-report.md --
        //
        // (a) A desktop the user never manually renamed (Windows' Task View labels it
        //     "Desktop 2" etc. in the shell UI, but that label is NOT the COM object's
        //     Name property, which stays "") rendered as a blank/unrecognizable group
        //     header. Not reproduced on Petre's own machine today (all 3 of his desktops
        //     happen to be named), but the gap is real and matches the spec's own
        //     component description ("labeled with that desktop's actual name... 'Desktop
        //     1', etc.") -- the ORIGINAL implementation never actually applied this
        //     fallback. `index` = position in `desktops` (GetDesktops order), computed
        //     over the FULL list before filtering to unclaimed desktops, so numbering
        //     stays stable regardless of which desktops are workspaces.
        var desktopNames = desktops
            .Select((d, index) => (d.Id, Name: string.IsNullOrEmpty(d.Name) ? $"Desktop {index + 1}" : d.Name))
            .ToDictionary(x => x.Id, x => x.Name);

        var claimed = state.Workspaces.Where(w => w.DesktopId is not null).Select(w => w.DesktopId!.Value).ToHashSet();
        var otherDesktops = desktops
            .Where(d => !claimed.Contains(d.Id))
            .Select(d => new DesktopGroup(d.Id, desktopNames[d.Id], d.Id == currentDesktopId, OnDesktop(d.Id)))
            .Where(g => g.Windows.Count > 0) // an empty unbound desktop is noise, not information
            .ToList();

        // (b) CONFIRMED on Petre's machine (real window "Windows Input Experience",
        //     hwnd present in TopLevelWindows.Enumerate, not pinned): DesktopOf can fail
        //     for a real, visible, taskbar-candidate window (VirtualDesktop.FromHwnd
        //     returned null for it -- a shell-owned window the virtual-desktop API simply
        //     doesn't track). WorkspaceManager.WindowsByWorkspace() silently drops these
        //     from `desktopOf` (`.Where(x => x.Desktop.IsSuccess)`), so such a window
        //     never appeared ANYWHERE in the panel -- not Pinned, not a workspace, not
        //     OtherDesktops. A window absent from both `pinned` and `desktopOf` here IS
        //     exactly that case (every non-pinned known window gets queried; only
        //     failures are missing from the dictionary) -- group it under a catch-all
        //     instead of disappearing.
        var unplaced = windows
            .Where(w => !pinned.Contains(w.Handle) && !desktopOf.ContainsKey(w.Handle))
            .ToList();
        var unplacedOrdinals = Ordinals(unplaced);
        var unplacedRows = unplaced.Select(w => Row(w, ordinal: OrdinalOf(unplacedOrdinals, w))).ToList();
        if (unplacedRows.Count > 0)
            otherDesktops = [.. otherDesktops, new DesktopGroup(Guid.Empty, "Unplaced", false, unplacedRows)];

        // The screens themselves go along with the rows, from the same sweep that numbered every row's Monitor, so a
        // surface can tie a screen's rectangle to its number without a second sweep that might disagree with this one.
        return new(pinnedRows, workspaceGroups, otherDesktops, facts.MonitorPlacement);
    }
}
