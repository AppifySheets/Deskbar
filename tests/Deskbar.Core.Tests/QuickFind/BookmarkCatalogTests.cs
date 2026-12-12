using Deskbar.Core.Bookmarks;
using Deskbar.Core.Domain;
using Deskbar.Core.QuickFind;

namespace Deskbar.Core.Tests.QuickFind;

// Workspace bookmarks in quick find (Deskbar task 147fc721). Petre had a RustDesk bookmark on his Rustdesk workspace,
// typed "rustdesk", and was offered only an Edge window that sat on that workspace. The rows, their ranking against
// open windows and their group header, with the shapes from his state.json.
[Trait("Category", "WindowsOnly")]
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
    public void Only_the_bookmarks_handed_in_as_showing_are_listed()
    {
        // The app hands in BookmarkOpener.ShowingNow, which hides a running program's bookmark as the bar hides its chip
        // (BookmarkRunning, tested on its own). The catalogue must not add any back.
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

    [Fact]
    public void Program_and_app_bookmarks_rank_with_open_things_and_links_do_not() =>
        Assert.Equal([true, true, false, true], Catalog().Select(r => r.RanksWithOpen));

    [Theory]
    [InlineData("rustdesk", "RustDesk Remote Desktop")]   // its name
    [InlineData("rust remote", "RustDesk Remote Desktop")]
    [InlineData("anydesk (12)", "AnyDesk")]               // its exe
    [InlineData("100.65", "Portainer")]                   // a link's host
    public void It_is_found_by_its_name_and_what_it_opens(string typed, string title) =>
        Assert.Equal([title], FindRanking.Rank(FindQuery.Parse(typed), Catalog(), []).Select(r => r.Title));

    // A review of the first version: the word "bookmark" and the workspace's name were in the search text, so "mark" or
    // "ma" listed every bookmark, and typing a workspace's name listed bookmarks that only sat there.
    [Theory]
    [InlineData("mark")]
    [InlineData("gph")]
    public void Neither_the_word_bookmark_nor_the_workspace_finds_a_bookmark(string typed) =>
        Assert.Empty(FindRanking.Rank(FindQuery.Parse(typed), Catalog(), []));

    // The screenshot: "rustdesk" found the bookmark and an Edge window that matched only through the workspace's name,
    // and the window came first. A program bookmark ranks with the open things, and its title starting with what was
    // typed puts it on top, where Enter takes it.
    [Fact]
    public void A_program_bookmark_named_by_the_query_comes_before_a_window_found_only_by_its_workspace()
    {
        var edge = new FindResult("w:1", FindKind.Window, "Antarctica Day", PlaceOf(Rustdesk), "Antarctica Day Rustdesk");

        var ranked = FindRanking.Rank(FindQuery.Parse("rustdesk"), [edge, .. Catalog()], [Rustdesk.Id]);

        Assert.Equal(["RustDesk Remote Desktop", "Antarctica Day"], ranked.Select(r => r.Title));
    }

    // A review of the first version: a link bookmark named like an open tab won the top row, and Enter opened the page a
    // second time. Its chip shows while the page is open, so it ranks below everything open.
    [Fact]
    public void A_link_bookmark_ranks_below_its_open_tab_and_above_programs_not_running()
    {
        var tab = new FindResult("t:1:0:Portainer | Home", FindKind.Tab, "Portainer | Home", PlaceOf(Rustdesk), "Portainer | Home");
        var program = new FindResult("s:x", FindKind.StartMenu, "Portainer tool", new FindPlace(null, "this desktop"), "Portainer tool");

        var ranked = FindRanking.Rank(FindQuery.Parse("portainer"), [program, .. Catalog(), tab], [Gph.Id, Rustdesk.Id]);

        Assert.Equal(["Portainer | Home", "Portainer", "Portainer tool"], ranked.Select(r => r.Title));
    }

    [Fact]
    public void Program_bookmarks_and_links_get_headers_of_their_own()
    {
        var window = new FindResult("w:1", FindKind.Window, "RustDesk", PlaceOf(Gph), "RustDesk GPH");
        var rows = Catalog();

        var groups = FindGrouping.Group([window, rows.Single(r => r.Title == "Teams"), rows.Single(r => r.Title == "Portainer")]);

        Assert.Equal(["GPH", "GPH, bookmarks", "GPH, links"], groups.Select(g => g.Header));
        Assert.All(groups.Skip(1), g => Assert.False(g.Open));
    }
}
