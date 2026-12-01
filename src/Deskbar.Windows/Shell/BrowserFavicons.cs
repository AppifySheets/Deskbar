using System.Runtime.InteropServices;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Browsers;

namespace Deskbar.Windows.Shell;

// THE FAVICON OF THE PAGE A BROWSER WINDOW SHOWS, read from the browser's OWN favicon store on this machine, so the bar
// can draw a window by the site it is on instead of by Edge's or Chrome's icon (Petre, 2026-12-01: "instead of edge
// and chrome icons, show the favicon of the tab that's currently active").
//
// No network request is made, ever: every icon here is one the browser itself already fetched and saved. Each Chromium
// profile keeps them in "<User Data>\<profile>\Favicons", a SQLite file with two tables that matter:
//
//   icon_mapping      page_url -> icon_id      (indexed on page_url)
//   favicon_bitmaps   icon_id, width, image_data (a PNG), last_updated
//
// Measured on Petre's machine (Edge's file is 38 MB, 42,391 mapped pages): the file reads fine WHILE the browser runs,
// opened read-only with SQLite's "immutable" flag, which takes no lock and so can never block or slow the browser; one
// lookup, open to close, took 4 ms. The price of "immutable" is that SQLite does not notice a write landing under it,
// so a read can catch the file mid-write and fail. That is a Failure here, and the caller keeps the icon it had and
// asks again later; it is never taken for "no icon".
//
// SQLite itself is the copy Windows ships (winsqlite3.dll, in System32 since Windows 10), so this needs no package and
// no native file beside the single-file exe.
public static class BrowserFavicons
{
    // Where each browser keeps its profiles, under %LOCALAPPDATA%. Only browsers whose address bar BrowserTabs can read
    // (Chromium's own "OmniboxViewViews"): Edge and Chrome were measured; Brave is the same Chromium shell and the same
    // file format, unmeasured. Vivaldi and Opera draw their own address bars, so they keep their icons.
    static readonly IReadOnlyDictionary<string, string> UserData = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["msedge"] = @"Microsoft\Edge\User Data",
        ["chrome"] = @"Google\Chrome\User Data",
        ["brave"] = @"BraveSoftware\Brave-Browser\User Data",
    };

    public static bool Knows(string processName) => UserData.ContainsKey(processName);

    // Every profile's store for this browser ("Default", "Profile 1", ...). A window does not say which profile it
    // belongs to (the process's command line names only the first one started), so every profile is searched; a page
    // URL is specific enough that a hit in the wrong profile is the same site's icon anyway.
    public static IReadOnlyList<string> StoresOf(string processName, string? localAppData = null)
    {
        if (!UserData.TryGetValue(processName, out var relative)) return [];
        var root = Path.Combine(localAppData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), relative);
        try
        {
            return Directory.Exists(root)
                ? Directory.EnumerateDirectories(root).Select(d => Path.Combine(d, "Favicons")).Where(File.Exists).Order(StringComparer.Ordinal).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    // The PNG for this address: the page's own icon from any store first, then the most recently saved icon of any page
    // on the same site. Success(None) means no store has one (an internal page, or a site the browser has not filed
    // yet). Failure means a store could not be read this time, so the answer is unknown, not "none".
    public static Result<Maybe<byte[]>> Find(IReadOnlyList<string> stores, TabAddress address)
    {
        var failed = new List<string>();

        Maybe<byte[]> Ask(string store, string sql, params string[] values)
        {
            var answer = WinSqlite.Blob(store, sql, values);
            if (answer.IsFailure) failed.Add(answer.Error);
            // Chromium stores every favicon as a PNG. Anything else is a row read while the browser was rewriting it
            // (the price of "immutable"), and is not taken: hashed and kept, it would stand for this page until the
            // window moved on.
            return answer.IsSuccess && answer.Value.HasValue && IsPng(answer.Value.Value) ? answer.Value : Maybe<byte[]>.None;
        }

        // Lazy, so the first hit ends the search: every page key in every store, then every site in every store.
        var found = address.Pages.SelectMany(page => stores.Select(store => Ask(store, ExactSql, page)))
            .Concat(address.Origins.SelectMany(origin => stores.Select(store => Ask(store, OriginSql, origin, TabAddress.PastOrigin(origin)))))
            .FirstOrDefault(icon => icon.HasValue);
        return found.HasValue || failed.Count == 0 ? Result.Success(found) : Result.Failure<Maybe<byte[]>>(failed[0]);
    }

    static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    internal static bool IsPng(byte[] bytes) => bytes.AsSpan().StartsWith(PngSignature);

    // The bar draws a window's icon at 20 DIP, 30 px at 150 % scaling, so of the sizes a page has (16 and 32 nearly
    // always, sometimes larger) the one nearest 48 px is taken: 32 over 16, and 64 over 32 when both exist. Empty
    // image_data rows are placeholders Chromium keeps for icons it has not downloaded; they are skipped.
    const string Pick = "order by abs(b.width - 48), b.width desc limit 1";

    const string ExactSql =
        "select b.image_data from icon_mapping m join favicon_bitmaps b on b.icon_id = m.icon_id " +
        "where m.page_url = ?1 and length(b.image_data) > 0 " + Pick;

    // Any page of the site, the most recently updated icon first, through page_url's index as a range scan.
    const string OriginSql =
        "select b.image_data from favicon_bitmaps b where length(b.image_data) > 0 and b.icon_id = (" +
        "select m.icon_id from icon_mapping m join favicon_bitmaps x on x.icon_id = m.icon_id " +
        "where m.page_url >= ?1 and m.page_url < ?2 and length(x.image_data) > 0 " +
        "order by x.last_updated desc limit 1) " + Pick;
}

// The few calls into Windows' own SQLite that the lookup above needs. Strings go in as UTF-8 with their terminating
// zero, the form sqlite3's "char*" parameters take. DllImport's default calling convention is stdcall on x86, which is
// what winsqlite3's exports use there (WINSQLITE_API), and the only one on x64 and arm64.
internal static class WinSqlite
{
    const int Ok = 0, Row = 100, Done = 101;
    const int ReadOnly = 0x01, ReadWrite = 0x02, Create = 0x04, Uri = 0x40;
    static readonly nint Transient = -1; // SQLITE_TRANSIENT: sqlite copies a bound value before the call returns

    // A favicon is a few KB. Anything past this is not something the bar would draw, and is not copied.
    const int MaxBlob = 262144;

    // The first row's first column as bytes, or None when the query has no row. The store is opened read-only and
    // immutable (see BrowserFavicons) and closed again before this returns.
    public static Result<Maybe<byte[]>> Blob(string path, string sql, params string[] parameters)
    {
        var db = nint.Zero;
        var statement = nint.Zero;
        try
        {
            var opened = sqlite3_open_v2(Utf8(ImmutableUri(path)), out db, ReadOnly | Uri, nint.Zero);
            if (opened != Ok) return Result.Failure<Maybe<byte[]>>($"open {opened}: {Path.GetFileName(Path.GetDirectoryName(path))}");
            var prepared = sqlite3_prepare_v2(db, Utf8(sql), -1, out statement, nint.Zero);
            if (prepared != Ok) return Result.Failure<Maybe<byte[]>>($"prepare {prepared}: {Message(db)}");
            for (var i = 0; i < parameters.Length; i++)
            {
                var text = Encoding.UTF8.GetBytes(parameters[i]);
                sqlite3_bind_text(statement, i + 1, text, text.Length, Transient);
            }
            var step = sqlite3_step(statement);
            if (step == Done) return Maybe<byte[]>.None;
            if (step != Row) return Result.Failure<Maybe<byte[]>>($"step {step}: {Message(db)}");
            // The pointer first, then its length, the order SQLite documents.
            var blob = sqlite3_column_blob(statement, 0);
            var length = sqlite3_column_bytes(statement, 0);
            if (blob == nint.Zero || length <= 0 || length > MaxBlob) return Maybe<byte[]>.None;
            var bytes = new byte[length];
            Marshal.Copy(blob, bytes, 0, length);
            return Maybe.From(bytes);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
        {
            return Result.Failure<Maybe<byte[]>>($"winsqlite3 unavailable: {e.Message}");
        }
        finally
        {
            if (statement != nint.Zero) sqlite3_finalize(statement);
            // Closed even when the open failed: sqlite hands back a handle to release in that case too.
            if (db != nint.Zero) sqlite3_close_v2(db);
        }
    }

    // TESTS ONLY: run statements against a new or existing file, to build a store shaped like Chromium's.
    internal static Result Execute(string path, string sql)
    {
        var db = nint.Zero;
        try
        {
            var opened = sqlite3_open_v2(Utf8(path), out db, ReadWrite | Create, nint.Zero);
            if (opened != Ok) return Result.Failure($"open {opened}");
            var ran = sqlite3_exec(db, Utf8(sql), nint.Zero, nint.Zero, out var error);
            if (error != nint.Zero) sqlite3_free(error);
            return ran == Ok ? Result.Success() : Result.Failure($"exec {ran}: {Message(db)}");
        }
        finally
        {
            if (db != nint.Zero) sqlite3_close_v2(db);
        }
    }

    // "file:///C:/Users/.../User Data/Default/Favicons?immutable=1". Within a URI filename SQLite decodes %XX, and '?'
    // and '#' end the path, so those three are escaped; a space is taken as it is (measured: "User Data" opens).
    internal static string ImmutableUri(string path) =>
        "file:///" + path.Replace('\\', '/').Replace("%", "%25").Replace("?", "%3f").Replace("#", "%23") + "?immutable=1";

    static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text + "\0");

    static string Message(nint db) => Marshal.PtrToStringUTF8(sqlite3_errmsg(db)) ?? "";

    [DllImport("winsqlite3.dll")] static extern int sqlite3_open_v2(byte[] filename, out nint db, int flags, nint vfs);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_prepare_v2(nint db, byte[] sql, int bytes, out nint statement, nint tail);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_bind_text(nint statement, int index, byte[] text, int bytes, nint destructor);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_step(nint statement);
    [DllImport("winsqlite3.dll")] static extern nint sqlite3_column_blob(nint statement, int column);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_column_bytes(nint statement, int column);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_finalize(nint statement);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_close_v2(nint db);
    [DllImport("winsqlite3.dll")] static extern nint sqlite3_errmsg(nint db);
    [DllImport("winsqlite3.dll")] static extern int sqlite3_exec(nint db, byte[] sql, nint callback, nint argument, out nint error);
    [DllImport("winsqlite3.dll")] static extern void sqlite3_free(nint pointer);
}
