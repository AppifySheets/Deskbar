using Deskbar.Core.Bookmarks;
using Deskbar.Core.Domain;
using Deskbar.Core.QuickFind;

namespace Deskbar.Core.Tests.QuickFind;

// Workspace bookmarks in quick find (Deskbar task 147fc721). Petre had a RustDesk bookmark on his Rustdesk workspace,
// typed "rustdesk", and was offered only an Edge window that sat on that workspace. The rows, their ranking against
// open windows and their group header, with the shapes from his state.json.
public class BookmarkCatalogTests
{
    static readonly Bookmark RustDesk = new(Guid.NewGuid(), "RustDesk Remote Desktop", BookmarkKind.Program, @"C:\program files\RustDesk\RustDesk.exe");
    static readonly Bookmark AnyDesk = new(Guid.NewGuid(), "AnyDesk", BookmarkKind.Program, @"D:\Downloads\AnyDesk (12).exe");
    static readonly Bookmark Portainer = new(Guid.NewGuid(), "Portainer", BookmarkKind.Link, "http://100.65.0.8:9000/#!/home");
    static readonly Bookmark Teams = new(Guid.NewGuid(), "Teams", BookmarkKind.App, "MSTeams_8wekyb3d8bbwe!MSTeams");

    static readonly Workspace Rustdesk = new Workspace(Guid.NewGuid(), "Rustdesk", null) { Bookmarks = [RustDesk, AnyDesk] };
    static readonly Workspace Gph = new Workspace(Guid.NewGuid(), "GPH", null) { Bookmarks = [Portainer, Teams] };

    static FindPlace PlaceOf(Workspace workspace) => new(workspace.Id, workspace.Name);

    static IReadOnlyList<FindResult> Catalog(Func<Workspace, IReadOnlyList<Bookmark>>? showing = null) =>
        BookmarkCatalog.Of([Rustdesk, Gph], showing ?? (w => w.Bookmarks), PlaceOf);

    [Fact]
    public void Every_bookmark_is_a_row_on_its_own_workspace()
    {
        var rows = Catalog();

        Assert.Equal(["RustDesk Remote Desktop", "AnyDesk", "Portainer", "Teams"], rows.Select(r => r.Title));
        Assert.All(rows, r => Assert.Equal(FindKind.Bookmark, r.Kind));
        var rustdesk = rows[0];
        Assert.Equal($"b:{RustDesk.Id}", rustdesk.Key);
        Assert.Equal(RustDesk.Id, rustdesk.BookmarkId);
        Assert.Equal(new FindPlace(Rustdesk.Id, "Rustdesk"), rustdesk.Place);
        Assert.False(rustdesk.IsOpen);
    }

    [Fact]
    public void Only_bookmarks_whose_chips_show_are_listed()
    {
        // A running program's chip hides on the bar, and its window is listed instead: no second copy by accident.
        var rows = Catalog(w => w.Bookmarks.Where(b => b != AnyDesk).ToList());

        Assert.DoesNotContain(rows, r => r.Title == "AnyDesk");
    }

    [Fact]
    public void The_detail_says_bookmark_and_what_it_opens()
    {
        Assert.Equal("bookmark, RustDesk.exe", BookmarkCatalog.Detail(RustDesk));
        Assert.Equal("bookmark, 100.65.0.8", BookmarkCatalog.Detail(Portainer));
        Assert.Equal("bookmark", BookmarkCatalog.Detail(Teams));
        Assert.Equal("bookmark", BookmarkCatalog.Detail(Portainer with { Target = "not a url" }));
    }

    [Fact]
    public void A_program_bookmark_carries_its_exe_for_an_icon_and_others_none()
    {
        var rows = Catalog();
        Assert.Equal(RustDesk.Target, rows.Single(r => r.Title == "RustDesk Remote Desktop").IconPath);
        Assert.Null(rows.Single(r => r.Title == "Portainer").IconPath);
    }

    [Theory]
    [InlineData("rustdesk")]   // its name
    [InlineData("100.65")]     // a link's host
    [InlineData("rust remote")]
    public void It_is_found_by_its_name_and_what_it_opens(string typed) =>
        Assert.NotEmpty(FindRanking.Rank(FindQuery.Parse(typed), Catalog(), []));

    [Fact]
    public void Typing_a_workspace_name_lists_its_bookmarks() =>
        Assert.Equal(["AnyDesk", "RustDesk Remote Desktop"],
            FindRanking.Rank(FindQuery.Parse("rustdesk"), Catalog(), []).Where(r => r.Place.WorkspaceId == Rustdesk.Id).Select(r => r.Title).Order());

    // The screenshot: "rustdesk" found the bookmark and an Edge window that matched only through the workspace's name,
    // and the window came first. A bookmark found by its own name now ranks with the open things, and its title
    // starting with what was typed puts it on top, where Enter takes it.
    [Fact]
    public void A_bookmark_named_by_the_query_comes_before_a_window_found_only_by_its_workspace()
    {
        var edge = new FindResult("w:1", FindKind.Window, "Antarctica Day", PlaceOf(Rustdesk), "Antarctica Day Rustdesk");

        var ranked = FindRanking.Rank(FindQuery.Parse("rustdesk"), [edge, .. Catalog()], [Rustdesk.Id]);

        Assert.Equal("RustDesk Remote Desktop", ranked[0].Title);
        Assert.Equal("Antarctica Day", ranked[1].Title);
        // AnyDesk matched only through its workspace: below everything open.
        Assert.Equal("AnyDesk", ranked[2].Title);
    }

    [Fact]
    public void A_bookmark_found_only_by_its_workspace_sits_below_open_windows_and_above_programs_not_running()
    {
        var window = new FindResult("w:1", FindKind.Window, "Notes", PlaceOf(Gph), "Notes GPH");
        var program = new FindResult("s:x", FindKind.StartMenu, "GPH tool", new FindPlace(null, "this desktop"), "GPH tool");

        var ranked = FindRanking.Rank(FindQuery.Parse("gph"), [program, .. Catalog(), window], [Gph.Id]);

        Assert.Equal(["Notes", "Portainer", "Teams", "GPH tool"], ranked.Select(r => r.Title));
    }

    [Fact]
    public void Bookmarks_get_a_header_of_their_own()
    {
        var window = new FindResult("w:1", FindKind.Window, "RustDesk", PlaceOf(Rustdesk), "RustDesk Rustdesk");
        var launch = new FindResult("s:x", FindKind.StartMenu, "RustDesk tools", PlaceOf(Rustdesk), "RustDesk tools");

        var groups = FindGrouping.Group([window, .. Catalog().Take(1), launch]);

        Assert.Equal(["Rustdesk", "Rustdesk, bookmarks", "Rustdesk, would start here"], groups.Select(g => g.Header));
        Assert.False(groups[1].Open);
    }
}
