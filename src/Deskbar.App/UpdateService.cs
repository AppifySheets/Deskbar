using System.IO;
using System.Net.Http;
using System.Reflection;
using CSharpFunctionalExtensions;
using Deskbar.Core.Updates;

namespace Deskbar.App;

// The network half of "check for updates" (#71). Everything that DECIDES anything is in
// Deskbar.Core.UpdateCheck, which is why this file has almost no branching in it: fetch text,
// hand it over, compare. That split is what makes the awkward cases testable -- a malformed tag, a
// release with no exe, a hostile URL -- without a network anywhere near a test.
//
// Petre's ground rules, and they shape every line below: fail silently offline, never block the UI,
// and never self-replace. This class can therefore only ever return an answer or nothing; it has no
// way to report a problem, on purpose.
public static class UpdateService
{
    // The releases/latest endpoint of this repo, which is also the RepositoryUrl in
    // Directory.Build.props. Hard-coded rather than read from the assembly: this is the one place
    // the app talks to the internet, and where it talks to should be visible in the source rather
    // than assembled at runtime from metadata a build could change.
    //
    // The repository was renamed to Deskbar on GitHub before 2.0 shipped. GitHub redirects the old
    // URL too, which is how the 1.x checkers still find 2.0; this one asks the new name directly.
    const string LatestRelease = "https://api.github.com/repos/AppifySheets/Deskbar/releases/latest";

    // Where to send someone when the API cannot be reached at all (#110's manual check): the same
    // repo, its human-readable half. A separate constant beside the endpoint rather than derived from
    // it, because deriving one URL from another by string surgery is how a browser ends up opening
    // api.github.com.
    public const string ReleasesPage = "https://github.com/AppifySheets/Deskbar/releases/latest";

    // The repository's web address, which the github.com fallback (WebFallback, Deskbar task 49b68e43)
    // asks when the API refuses: its releases/latest redirect names the tag, and its releases/download
    // URLs say whether the exe is attached. The same repo as the two constants above.
    const string Repository = "https://github.com/AppifySheets/Deskbar";

    // The Microsoft Store listing's product id, from Partner Center. It stayed EMPTY until the listing
    // went live (2026-11-03): the update notice shows its "Also on the Microsoft Store" line and button
    // only when this is filled in, and a button to a listing that is not public yet opens a Store page
    // that says the product cannot be found. A constant rather than a redirect on the web site, so where
    // the app sends people stays visible in the source. Emptying it again takes the line back out.
    public const string StoreProductId = "9PJX26NGFPNF";

    // The Store app's own deep link to the listing, opened through the shell like any other URL.
    public static string StoreLink => $"ms-windows-store://pdp/?productid={StoreProductId}";

    // One client for the process. HttpClient is designed to be shared -- a new one per call leaks
    // sockets in TIME_WAIT -- and this one is used at most once a day.
    //
    // The User-Agent is REQUIRED, not politeness: GitHub's API answers 403 to a request without
    // one, so its absence would look exactly like "no update available, for ever".
    //
    // The timeout is short because nothing waits on this. A check that takes ten seconds and one
    // that fails are the same event to a user who is not looking.
    static readonly HttpClient Client = Build();

    static HttpClient Build()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Add("User-Agent", $"Deskbar/{RunningVersion}");
        client.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        return client;
    }

    // The github.com fallback's client: redirects NOT followed, because for those two requests the
    // redirect is the answer (see LatestFromWebAsync). Same User-Agent and timeout as the API client, and
    // no API Accept header, since these are web pages rather than the API.
    static readonly HttpClient Web = BuildWeb();

    static HttpClient BuildWeb()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Add("User-Agent", $"Deskbar/{RunningVersion}");
        return client;
    }

    // What this build calls itself. InformationalVersion rather than AssemblyVersion, because
    // AssemblyVersion is deliberately pinned at the major version, x.0.0.0 (2.0.0.0 now), so
    // servicing releases never break a reference (see Directory.Build.props) -- reading it would
    // compare every release against 2.0.0.0 and announce an update for ever.
    //
    // It can carry a "+commit" suffix when built from source; UpdateCheck.Parse drops that.
    public static string RunningVersion =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? Assembly.GetEntryAssembly()?.GetName().Version?.ToString()
        ?? "0.0.0";

    // The same answer, fit to show someone (#82). Reading it from the assembly rather than from a
    // constant is the point of the issue: with portable versioned exes sitting side by side, the
    // window has to report the build it is actually running in, not the one the source last named.
    public static string DisplayVersion => UpdateCheck.ForDisplay(RunningVersion);

    // The newer release, or nothing at all.
    //
    // Result<Maybe<T>> rather than Result<T?> or an exception: "the check failed" and "the check
    // succeeded and you are up to date" are genuinely different outcomes, and only the second one
    // should stop anything retrying tomorrow. Both are silent to the user either way.
    //
    // Asks the API first and github.com's own pages second (Deskbar task 49b68e43). The API's limit is
    // sixty unauthenticated requests an hour per IP address, and on a corporate network a whole office
    // shares one, so there the API answers 403 for most of every hour: the background check still found
    // updates on a lucky tick while "Check for updates" asked by hand got "release check returned 403".
    // The github.com route (WebFallback's header has the two requests) does not count against that limit.
    // Only when both fail is the check a failure, and then the message names both reasons.
    public static async Task<Result<Maybe<ReleaseInfo>>> NewerThanRunningAsync(CancellationToken cancel = default)
    {
        var latest = await LatestFromApiAsync(cancel).ConfigureAwait(false);

        // Not retried a second way when the CALLER gave up (the app shutting down): that is not a
        // refusal by GitHub, and a second request would only delay the shutdown.
        if (latest.IsFailure && !cancel.IsCancellationRequested)
        {
            ClickTrace.Write($"update check: the API failed ({latest.Error}), asking github.com instead");
            var fromWeb = await LatestFromWebAsync(cancel).ConfigureAwait(false);
            latest = fromWeb.IsSuccess
                ? fromWeb
                : Result.Failure<ReleaseInfo>($"{latest.Error}, and github.com: {fromWeb.Error}");
        }

        return latest.Map(release => UpdateCheck.IsNewer(RunningVersion, release.Version)
            ? Maybe<ReleaseInfo>.From(release)
            : Maybe<ReleaseInfo>.None);
    }

    // The API's answer: the latest release with its real asset list.
    internal static Task<Result<ReleaseInfo>> LatestFromApiAsync(CancellationToken cancel) =>
        Guarded(async () =>
        {
            using var response = await Client.GetAsync(LatestRelease, cancel).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Result.Failure<ReleaseInfo>($"release check returned {(int)response.StatusCode}");

            var payload = await response.Content.ReadAsStringAsync(cancel).ConfigureAwait(false);

            // false: this build is the portable exe, so it must never be offered the installer. An
            // installed build will pass true.
            return UpdateCheck.ReadRelease(payload, preferSetup: false);
        });

    // github.com's answer, for when the API refused (WebFallback has the reasoning and the two requests).
    // Both are HEADs on a client that does NOT follow redirects, because the redirect itself is the answer:
    // where releases/latest points names the tag, and whether the download URL redirects says the exe is on
    // the release. Following them would fetch a release page and then 190 MB of exe to learn the same two
    // facts.
    internal static Task<Result<ReleaseInfo>> LatestFromWebAsync(CancellationToken cancel) =>
        Guarded(async () =>
        {
            var latestUrl = new Uri($"{Repository}/releases/latest");
            using var latest = await Web.SendAsync(new HttpRequestMessage(HttpMethod.Head, latestUrl), cancel)
                .ConfigureAwait(false);

            var tag = WebFallback.TagFrom(Repository, RedirectTarget(latest, latestUrl));
            if (tag.IsFailure) return Result.Failure<ReleaseInfo>(tag.Error);

            var assetUrl = new Uri(WebFallback.DownloadUrl(Repository, tag.Value));
            using var asset = await Web.SendAsync(new HttpRequestMessage(HttpMethod.Head, assetUrl), cancel)
                .ConfigureAwait(false);

            return WebFallback.AssetPublished((int)asset.StatusCode, RedirectTarget(asset, assetUrl))
                .Map(published => WebFallback.Release(Repository, tag.Value, published));
        });

    // Where a response redirects to, as an absolute URL, or null when it does not redirect. A Location can in
    // principle be relative, so it is resolved against the URL that was asked for (as a browser would) before
    // WebFallback compares it with an absolute one.
    static string? RedirectTarget(HttpResponseMessage response, Uri requested) =>
        response.Headers.Location is { } to
            ? (to.IsAbsoluteUri ? to : new Uri(requested, to)).AbsoluteUri
            : null;

    // Every one of these is "no answer today", which is not a problem worth telling anyone
    // about: no network, a proxy in the way, DNS down, the machine asleep mid-request, or the
    // app shutting down while the call was in flight. Petre: "fail silently offline."
    static async Task<Result<ReleaseInfo>> Guarded(Func<Task<Result<ReleaseInfo>>> check)
    {
        try
        {
            return await check().ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return Result.Failure<ReleaseInfo>(e.Message);
        }
    }

    // Petre: "it needs to download the new release next to the current executable... if i do, then
    // it should download the new one and restart to the new one."
    //
    // NEXT TO the running exe, never over it. The app is portable and updating it means gaining a
    // second file, not losing the first: the running exe cannot be replaced while it is running
    // anyway, and a user who dislikes the new version still has the old one sitting beside it. (The new
    // version removes the exes older than that one when it starts, OldVersionCleanup, so the previous
    // one is kept and a folder does not collect every release ever downloaded.)
    //
    // Returns the path of the downloaded file.
    /// <param name="onProgress">
    /// Bytes so far and the total, or zero for the total when the server did not say. Called on the
    /// thread the copy happens on, so a UI caller has to marshal (see App.DownloadAndRestart).
    /// </param>
    public static async Task<Result<string>> DownloadAsync(
        ReleaseInfo release, Action<long, long>? onProgress = null, CancellationToken cancel = default)
    {
        if (release.AssetName is null || !UpdateCheck.IsDownloadable(release.AssetUrl))
            return Result.Failure<string>("this release has no downloadable executable");

        // Re-checked here rather than trusted because it came from ReadRelease. The value has
        // travelled through a UI layer to get here, and the cost of being wrong is running a
        // binary from wherever the payload said.
        if (Path.GetDirectoryName(Environment.ProcessPath) is not { } folder)
            return Result.Failure<string>("cannot work out where this executable lives");

        var target = Path.Combine(folder, release.AssetName);

        // Downloaded to a PART FILE and moved into place only once it is complete. A half-written
        // exe left by a dropped connection would otherwise sit there looking exactly like a
        // finished one, and the next thing this flow does is execute it.
        var partial = target + ".part";

        try
        {
            using (var response = await Client.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead, cancel).ConfigureAwait(false))
            {
                if (!response.IsSuccessStatusCode)
                    return Result.Failure<string>($"download returned {(int)response.StatusCode}");

                // Streamed rather than buffered: the asset is ~190 MB, and ReadAsByteArrayAsync
                // would hold all of it in memory before a byte reaches disk.
                await using var source = await response.Content.ReadAsStreamAsync(cancel).ConfigureAwait(false);
                await using var file = File.Create(partial);
                await CopyWithProgress(source, file, response.Content.Headers.ContentLength ?? 0, onProgress, cancel).ConfigureAwait(false);
            }

            // Overwrites a previous download of the same version -- someone who declined the
            // restart last time should not accumulate a folder of identical exes.
            File.Move(partial, target, overwrite: true);
            return target;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
        {
            // The portable case is a user folder and writable; the read-only case is an exe in
            // Program Files, where this is the expected outcome rather than a fault. Either way the
            // caller falls back to the release page.
            Cleanup(partial);
            return Result.Failure<string>(e.Message);
        }
    }

    // The copy, reporting as it goes. Petre: "show download progress, not just a random bar". The bar was
    // indeterminate for the whole download because this used Stream.CopyToAsync, which reports nothing, so the
    // progress callback the window was built around was never once called.
    //
    // Reported about ten times a second rather than on every 80 KB chunk, which for a 190 MB file would be a
    // thousand dispatcher calls, and always once at the end so the bar reaches the full width.
    internal static async Task CopyWithProgress(Stream source, Stream target, long total, Action<long, long>? onProgress, CancellationToken cancel)
    {
        var buffer = new byte[81920];
        var copied = 0L;
        var lastReport = Environment.TickCount64 - 1000;
        int read;
        while ((read = await source.ReadAsync(buffer, cancel).ConfigureAwait(false)) > 0)
        {
            await target.WriteAsync(buffer.AsMemory(0, read), cancel).ConfigureAwait(false);
            copied += read;
            if (Environment.TickCount64 - lastReport < 100) continue;
            lastReport = Environment.TickCount64;
            onProgress?.Invoke(copied, total);
        }
        onProgress?.Invoke(copied, total);
    }

    static void Cleanup(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { /* a leftover .part is untidy, not harmful, and never executed */ }
        catch (UnauthorizedAccessException) { }
    }
}
