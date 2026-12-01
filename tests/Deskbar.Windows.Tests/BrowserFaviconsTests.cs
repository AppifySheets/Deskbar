using System.IO;
using Deskbar.Core.Browsers;
using Deskbar.Windows.Shell;

namespace Deskbar.Windows.Tests;

// The favicon lookup against a store shaped like Chromium's "Favicons" file (the two tables it reads, with the columns
// it reads), built with the same winsqlite3 the app uses. The image bytes stand in for PNGs: the lookup never decodes.
public sealed class BrowserFaviconsTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-favicons-" + Guid.NewGuid().ToString("N"));

    public BrowserFaviconsTests() => Directory.CreateDirectory(folder);

    public void Dispose()
    {
        try { Directory.Delete(folder, recursive: true); }
        catch (IOException) { }
    }

    // A profile folder with a store holding these pages, each (page, icon id, width, bytes, last updated).
    string Store(string profile, params (string Page, int Icon, int Width, string Hex, long Updated)[] rows)
    {
        var path = Path.Combine(folder, profile, "Favicons");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var sql = "create table icon_mapping (id integer primary key, page_url longvarchar not null, icon_id integer);" +
                  "create index icon_mapping_page_url_idx on icon_mapping(page_url);" +
                  "create table favicon_bitmaps (id integer primary key, icon_id integer not null, last_updated integer default 0, image_data blob, width integer default 0);" +
                  string.Concat(rows.Select(r =>
                      $"insert into icon_mapping (page_url, icon_id) values ('{r.Page}', {r.Icon});" +
                      $"insert into favicon_bitmaps (icon_id, last_updated, image_data, width) values ({r.Icon}, {r.Updated}, {(r.Hex.Length == 0 ? "X''" : $"X'{Signature}{r.Hex}'")}, {r.Width});"));
        var made = WinSqlite.Execute(path, sql);
        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        return path;
    }

    static TabAddress Address(string text) => TabAddress.Parse(text).Value;

    // Every stand-in image starts with PNG's signature, as Chromium's do; the lookup refuses anything else.
    const string Signature = "89504E470D0A1A0A";

    static byte[] Png(params byte[] body) => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. body];

    [Fact]
    public void The_pages_own_icon_is_found_at_the_size_nearest_the_bars()
    {
        var store = Store("Default",
            ("https://github.com/AppifySheets/Deskbar/pull/865", 1, 16, "1616", 5),
            ("https://github.com/AppifySheets/Deskbar/pull/865", 1, 32, "3232", 5));

        var found = BrowserFavicons.Find([store], Address("https://github.com/AppifySheets/Deskbar/pull/865"));

        Assert.Equal(Png(0x32, 0x32), found.Value.Value);
    }

    [Fact]
    public void A_page_not_filed_yet_takes_its_sites_most_recent_icon()
    {
        var store = Store("Default",
            ("https://github.com/old", 1, 32, "0101", 1),
            ("https://github.com/new", 2, 32, "0202", 9),
            ("https://github.com.evil.io/", 3, 32, "0303", 99));

        var found = BrowserFavicons.Find([store], Address("https://github.com/AppifySheets/brand-new-page"));

        Assert.Equal(Png(0x02, 0x02), found.Value.Value);
    }

    [Fact]
    public void Bytes_that_are_not_a_png_are_no_icon()
    {
        var path = Path.Combine(folder, "Torn", "Favicons");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var made = WinSqlite.Execute(path,
            "create table icon_mapping (id integer primary key, page_url longvarchar not null, icon_id integer);" +
            "create table favicon_bitmaps (id integer primary key, icon_id integer not null, last_updated integer default 0, image_data blob, width integer default 0);" +
            "insert into icon_mapping (page_url, icon_id) values ('https://github.com/', 1);" +
            "insert into favicon_bitmaps (icon_id, last_updated, image_data, width) values (1, 1, X'DEADBEEF', 32);");
        Assert.True(made.IsSuccess);

        var found = BrowserFavicons.Find([path], Address("https://github.com/"));

        Assert.True(found.IsSuccess);
        Assert.True(found.Value.HasNoValue);
    }

    [Fact]
    public void Every_profile_is_searched()
    {
        var empty = Store("Default");
        var work = Store("Profile 1", ("https://mail.google.com/mail/u/0/#inbox", 7, 16, "0707", 3));

        var found = BrowserFavicons.Find([empty, work], Address("https://mail.google.com/mail/u/0/#inbox"));

        Assert.Equal(Png(0x07, 0x07), found.Value.Value);
    }

    [Fact]
    public void A_site_with_no_icon_anywhere_is_none_not_a_failure()
    {
        var store = Store("Default", ("https://github.com/x", 1, 32, "0101", 1), ("https://example.com/", 2, 32, "", 1));

        var found = BrowserFavicons.Find([store], Address("https://example.com/"));

        Assert.True(found.IsSuccess);
        Assert.True(found.Value.HasNoValue);
    }

    [Fact]
    public void A_store_that_cannot_be_read_is_a_failure_so_the_last_icon_stays()
    {
        var broken = Path.Combine(folder, "Broken", "Favicons");
        Directory.CreateDirectory(Path.GetDirectoryName(broken)!);
        File.WriteAllText(broken, "this is not a database");

        var found = BrowserFavicons.Find([broken], Address("https://github.com/"));

        Assert.True(found.IsFailure);
    }

    [Fact]
    public void A_hit_in_one_profile_wins_over_another_profiles_unreadable_store()
    {
        var broken = Path.Combine(folder, "Broken", "Favicons");
        Directory.CreateDirectory(Path.GetDirectoryName(broken)!);
        File.WriteAllText(broken, "this is not a database");
        var store = Store("Default", ("https://github.com/", 1, 32, "0101", 1));

        var found = BrowserFavicons.Find([broken, store], Address("https://github.com/"));

        Assert.Equal(Png(0x01, 0x01), found.Value.Value);
    }

    [Fact]
    public void Stores_are_found_per_profile_under_the_browsers_user_data()
    {
        var local = Path.Combine(folder, "Local");
        Directory.CreateDirectory(Path.Combine(local, @"Microsoft\Edge\User Data\Default"));
        Directory.CreateDirectory(Path.Combine(local, @"Microsoft\Edge\User Data\Profile 1"));
        Directory.CreateDirectory(Path.Combine(local, @"Microsoft\Edge\User Data\Crashpad"));
        File.WriteAllText(Path.Combine(local, @"Microsoft\Edge\User Data\Default\Favicons"), "");
        File.WriteAllText(Path.Combine(local, @"Microsoft\Edge\User Data\Profile 1\Favicons"), "");

        Assert.Equal(2, BrowserFavicons.StoresOf("msedge", local).Count);
        Assert.Empty(BrowserFavicons.StoresOf("chrome", local));
        Assert.Empty(BrowserFavicons.StoresOf("firefox", local));
    }

    [Fact]
    public void A_path_with_uri_characters_is_escaped_for_sqlite() =>
        Assert.Equal("file:///C:/a%25b/c%3fd/e%23f/User Data/Favicons?immutable=1", WinSqlite.ImmutableUri(@"C:\a%b\c?d\e#f\User Data\Favicons"));
}
