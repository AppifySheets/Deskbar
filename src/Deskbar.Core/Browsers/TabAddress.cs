using CSharpFunctionalExtensions;

namespace Deskbar.Core.Browsers;

// WHICH PAGE A BROWSER WINDOW IS SHOWING, read from the text in its address bar, turned into the keys the browser's own
// favicon store files icons under (Petre, 2026-12-01: "instead of edge and chrome icons, show the favicon of the tab
// that's currently active").
//
// A Chromium browser keeps every favicon it has drawn in a SQLite file per profile, "Favicons", whose icon_mapping table
// maps a page's full URL to its icon. Measured on Petre's machine the same day: the address bar's text of seven Edge
// windows (github.com, mail.google.com/#inbox, a Portainer URL with "#!/3/docker/..." in it, gemini.google.com) was in
// that table EXACTLY, every one, fragment and query included. So the first keys are the text itself.
//
//   Pages    the full URLs to look up as they are, most likely first. Edge shows the whole URL; Chrome may hide the
//            "https://" and a "www." while the bar is not being edited, so text without a scheme is tried as https and
//            then http, each with and without "www.".
//   Origins  the site's own prefix ("https://github.com/"), for when the page itself has no icon filed yet: Chromium
//            writes the store every few seconds, so a page opened a moment ago is often missing while the site's
//            other pages are there, and a site nearly always uses one icon throughout.
//
// Anything that is not a web page (edge://newtab, chrome://settings, file:///, about:blank) or is not an address at all
// (a search being typed) has no favicon here, and the window keeps its browser's own icon.
public sealed record TabAddress(IReadOnlyList<string> Pages, IReadOnlyList<string> Origins)
{
    public static Maybe<TabAddress> Parse(string? text)
    {
        var trimmed = text?.Trim() ?? "";
        // Empty, or with a space inside: words typed into the bar, not a URL (Chromium shows a URL's spaces as %20).
        if (trimmed.Length == 0 || trimmed.Any(char.IsWhiteSpace)) return Maybe<TabAddress>.None;

        // A scheme written out: only http and https pages have a favicon in the store.
        if (trimmed.Contains("://", StringComparison.Ordinal))
            return Web(trimmed) is { } uri ? Of([trimmed], [uri]) : Maybe<TabAddress>.None;

        // No scheme: Chrome's shortened form ("github.com/AppifySheets"). Anything else with a colon before the first
        // slash is another scheme's address ("about:blank", "mailto:x"), unless what follows the colon is a port.
        var head = trimmed.Split('/', 2)[0];
        if (head.Contains(':') && !IsHostAndPort(head)) return Maybe<TabAddress>.None;
        // Chrome's shortened form also drops a leading "www." (https://www.google.com shows as google.com), so a host
        // without one is tried with it too, after the host as shown.
        var www = head.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? [] : new[] { "www." + trimmed };
        var tried = new[] { trimmed }.Concat(www).ToList();
        var uris = new[] { "https://", "http://" }.SelectMany(scheme => tried.Select(t => Web(scheme + t))).ToList();
        return uris.Any(u => u is null) ? Maybe<TabAddress>.None : Of([], uris.OfType<Uri>().ToList());
    }

    static Uri? Web(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length > 0 ? uri : null;

    static bool IsHostAndPort(string head) =>
        head.Split(':') is [var host, var port] && host.Length > 0 && port.Length > 0 && port.All(char.IsAsciiDigit);

    // The keys, in the order they are tried. Beside the text as the bar showed it, each URL's canonical spelling, the
    // way Chromium files it: an origin gets its trailing slash, a non-ASCII path is percent-escaped and a non-ASCII host
    // is written in punycode (IdnHost), because the bar shows both decoded.
    static TabAddress Of(IReadOnlyList<string> asShown, IReadOnlyList<Uri> uris) =>
        new(
            asShown.Concat(uris.SelectMany(uri => new[] { uri.AbsoluteUri, Canonical(uri).AbsoluteUri })).Distinct().ToList(),
            uris.Select(uri => $"{uri.Scheme}://{Authority(uri)}/").Distinct().ToList());

    static Uri Canonical(Uri uri) => new UriBuilder(uri) { Host = uri.IdnHost }.Uri;

    // An IPv6 host keeps its brackets, which IdnHost drops.
    static string Authority(Uri uri) =>
        uri.HostNameType == UriHostNameType.IPv6 ? uri.Authority
        : uri.IsDefaultPort ? uri.IdnHost
        : $"{uri.IdnHost}:{uri.Port}";

    // The upper bound of an origin's pages in the store's sorted page_url index: every URL that starts with
    // "https://github.com/" sorts at or after it and before "https://github.com0", since '0' follows '/'.
    public static string PastOrigin(string origin) => origin[..^1] + "0";
}
