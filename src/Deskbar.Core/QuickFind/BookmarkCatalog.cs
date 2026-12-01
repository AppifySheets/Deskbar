using Deskbar.Core.Bookmarks;
using Deskbar.Core.Domain;

namespace Deskbar.Core.QuickFind;

// WORKSPACE BOOKMARKS IN QUICK FIND (Deskbar task 147fc721, Petre: "rustdesk missing when it's bookmarked in rustdesk;
// should show me the bookmark and start it in the correct workspace"). He had a RustDesk bookmark on his Rustdesk
// workspace's row, typed "rustdesk", and quick find offered only an Edge window that happened to sit on that workspace:
// the box read open windows, tabs and the Start menu, never the bookmarks.
//
// One row per bookmark whose chip the bar shows (BookmarkOpener.Showing): a program or an app that is already running
// has its chip hidden on the bar, and here its window is listed instead, so Enter never starts a second copy. A link
// shows either way, as its chip does.
//
// The row says the bookmark's workspace, because that is where Enter opens it: QuickFindSources.Go hands the row to
// BookmarkOpener.Open, the same call a click on the chip makes, which switches to the workspace and starts the bookmark
// there (and on its remembered screen, in its own browser window for a link, and so on: whatever the chip does).
//
// Matching: the bookmark's name and what it opens (the exe's name, the link's host), nothing else. Not the word
// "bookmark" on the row (a review found "mark", "ma" or "o" then pulled every bookmark up and filled the cap on rows
// that would start something), and not the workspace's name: a bookmark found only through its workspace shared a
// header with one found by name and was drawn above open windows with it.
//
// Ranking (FindRanking): a PROGRAM or APP bookmark found by its name ranks with the open things (RanksWithOpen), since
// it is only listed while its program is not running. A LINK does not: its chip shows while its page is open, so a
// link named like an open tab would otherwise win the top row and Enter would open the page a second time.
public static class BookmarkCatalog
{
    //   workspaces  every named workspace, in the bar's order
    //   showing     the bookmarks of a workspace whose chips show (BookmarkOpener.ShowingNow, one reading per build)
    //   placeOf     the workspace as a row names it, the label open windows on it carry
    public static IReadOnlyList<FindResult> Of(IReadOnlyList<Workspace> workspaces, Func<Workspace, IReadOnlyList<Bookmark>> showing,
        Func<Workspace, FindPlace> placeOf) =>
        workspaces
            .SelectMany(workspace => showing(workspace).Select(bookmark => Row(bookmark, placeOf(workspace))))
            .ToList();

    static FindResult Row(Bookmark bookmark, FindPlace place)
    {
        return new FindResult(
            $"b:{bookmark.Id}",
            FindKind.Bookmark,
            bookmark.Name,
            place,
            $"{bookmark.Name} {Opens(bookmark)}".Trim(),
            Detail: Detail(bookmark),
            // The exe gives a program bookmark an icon even before the bar's own chip picture is asked for; the app
            // draws the chip's picture when it has one (QuickFindSources.IconOf).
            IconPath: bookmark.Kind == BookmarkKind.Program ? bookmark.Target : null,
            BookmarkId: bookmark.Id,
            RanksWithOpen: bookmark.Kind != BookmarkKind.Link);
    }

    // The line beside the title: that it is a bookmark, and what it opens.
    public static string Detail(Bookmark bookmark) =>
        Opens(bookmark) is { Length: > 0 } opens ? $"bookmark, {opens}" : "bookmark";

    // What it opens, short: a link's host rather than its whole address, which would crowd the row; the exe's file name
    // rather than its folder (the row shows it with ".exe", a search matches it either way). Empty for an app.
    static string Opens(Bookmark bookmark) => bookmark.Kind switch
    {
        BookmarkKind.Link => Uri.TryCreate(bookmark.Target, UriKind.Absolute, out var uri) ? uri.Host : "",
        BookmarkKind.Program => Path.GetFileName(bookmark.Target),
        _ => "",
    };
}
