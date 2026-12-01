namespace Deskbar.Core.QuickFind;

// LAYOUT B: results under one header per place. Petre picked it from three mockups ("b"): rows grouped under
// the workspace's name in its lane colour, the way the bar groups windows into rows.
//
// The ranking (FindRanking) still decides what comes first. Groups appear in the order of their best-ranked
// result and rows keep their ranked order inside a group, so the first row on screen is always the top
// result, the one Enter takes when nothing has been moved.
//
// A place is its workspace when it has one and its label otherwise ("Desktop 1", "all desktops"). Things that
// would have to be started get a group of their own even on the same workspace, headed "<name>, would start
// here", so an open window and a program that is not running never sit under one header looking alike. A new
// window of a running program (FindKind.NewWindow) gets a third, "<name>, new window opens here": it can be
// the top result while the not-running programs of the same workspace sit at the bottom, and one header for
// both would pull those up with it. A workspace's bookmarks (FindKind.Bookmark) get a fourth, "<name>, bookmarks",
// since Enter on one opens it on that workspace, not where Petre is. Its program and app bookmarks rank with the open
// things and its links below them (FindRanking), so the two get a header each, or a link would be drawn up among the
// windows with the program bookmark above it.
public sealed record FindGroup(string Header, FindPlace Place, bool Open, IReadOnlyList<FindResult> Results);

public static class FindGrouping
{
    public static IReadOnlyList<FindGroup> Group(IReadOnlyList<FindResult> ranked) =>
        ranked.GroupBy(r => (Place: r.Place.WorkspaceId?.ToString() ?? r.Place.Label, r.IsOpen, NewWindow: r.Kind == FindKind.NewWindow,
                Bookmark: r.Kind == FindKind.Bookmark, r.RanksWithOpen))
            .Select(g => new FindGroup(
                g.Key.IsOpen ? g.First().Place.Label
                : g.Key.NewWindow ? $"{g.First().Place.Label}, new window opens here"
                : g.Key.Bookmark ? $"{g.First().Place.Label}, {(g.Key.RanksWithOpen ? "bookmarks" : "links")}"
                : $"{g.First().Place.Label}, would start here",
                g.First().Place,
                g.Key.IsOpen,
                g.ToList()))
            .ToList();
}
