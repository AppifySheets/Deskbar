using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Rehydration;

namespace Deskbar.Core.Bookmarks;

// Which bookmark, if any, a window's menu can offer ("Bookmark this in <workspace>").
public static class BookmarkCandidates
{
    // An AppUserModelID can be started through shell:AppsFolder\<id> when it has the packaged form
    // "<family>!<app>". That takes in every PWA and Store app, and it leaves out the plain browsers without a
    // special case, because "MSEdge", "Chrome" and "Chrome.<profile>.<name>" have no "!" (probes note, decision a).
    // Windows Terminal's id has one and starts fine, so a terminal window offers an App bookmark.
    public static bool IsStartableAppId(string appId) =>
        !string.IsNullOrWhiteSpace(appId) && appId.Contains('!');

    // A CHROMIUM APP WINDOW THAT IS NOT PACKAGED (Deskbar-reports #15, "iam.ge doesn't get a bookmark in the context
    // menu"). Chrome installs a site as an app ("Install page as app") with a Start menu shortcut whose
    // AppUserModelID is `Chrome._crx_<id>`, and the app's window carries the same id. On the reporter's machine the
    // iam.ge window was such a window, its taskbar pin `appId=Chrome._crx_pkhifimbkgchaghhadejldkmnp` with
    // chrome_proxy.exe behind it. That id has no "!", so the rule above refused it and the menu had no Bookmark item;
    // on Petre's machine every PWA was an Edge one, packaged, which is why the probes never met it.
    //
    // shell:AppsFolder addresses a desktop shortcut by its AppUserModelID when the shortcut carries one (measured
    // 2026-12-01: "Chrome" parses to Google Chrome, "Anysphere.Cursor" to Cursor), so such an app starts the way
    // a packaged one does. Only an id Start actually lists counts (`listed`, NameOfApp answering): Chrome shortens
    // the id to fit a length limit, so it cannot be turned back into an `--app-id` command line, and an app
    // installed without a Start menu shortcut has nothing to start it by. Then the window offers nothing, as before.
    // The plain browser's own id ("Chrome", "Chrome.<profile>") has no `_crx_` and stays out, on purpose.
    public static bool IsChromiumAppId(string appId) =>
        !string.IsNullOrWhiteSpace(appId) && appId.Contains("._crx_", StringComparison.OrdinalIgnoreCase);

    // The App first (it covers a PWA that shares the browser's process, which has no roster identity), then a
    // Program for a window with a roster identity, else nothing: a plain browser window and the shell cannot say
    // what to start.
    //
    // An ELEVATED window (Deskbar-reports #16) has no ProcessPath, on purpose (WindowInfoFactory.TryPath), so the
    // Program rule asks the sources for its exe instead and judges the window as if it had that path: the same
    // packaged and roster-identity checks, so an elevated browser or shell window still offers nothing. Its command
    // line is usually unreadable as well, and then the bookmark starts the exe bare. That is wrong for a HOST, an exe
    // whose window is whatever its arguments say (Device Manager is mmc.exe with devmgmt.msc; a script runs in
    // pythonw.exe): bare, it opens an empty console or nothing. So an elevated host whose command line cannot be read
    // offers nothing, as before (review of the #16 fix).
    //
    // A PACKAGED program is never a Program bookmark (Deskbar task e7fb8e04, "no teams, why?"). New Teams' window
    // carries no AppUserModelID, so it used to fall through to a Program bookmark built from its process: the exe
    // in one version's WindowsApps folder, gone at the next update, and the command line Windows gave the
    // autostart at sign-in, "msteams:system-initiated", which tells Teams to stay in the tray. Clicking that chip
    // with Teams closed to the tray started nothing anyone could see. Such a window now takes its PROCESS's
    // AppUserModelID and becomes an App bookmark, started through the Start menu entry the way quick find starts
    // it, which brings a tray-hidden Teams back. A packaged process whose id cannot be read offers nothing.
    public static Maybe<Bookmark> FromWindow(WindowInfo window, string? appId, IBookmarkSources sources) =>
        StartableApp(window, appId, sources) is { } app
            ? new Bookmark(Guid.NewGuid(), app.Name ?? window.DisplayName, BookmarkKind.App, app.Id)
            : window.ProcessPath is null
                ? sources.ExeOfProcess(window.ProcessId) is { } exe && !(window.CommandLine is null && IsHost(exe))
                    ? ProgramOf(window with { ProcessPath = exe }, sources)
                    : Maybe<Bookmark>.None
                : ProgramOf(window, sources);

    // Exes that run what their arguments name, so starting one bare does not bring back the window it came from.
    static readonly IReadOnlySet<string> Hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "mmc.exe", "rundll32.exe", "dllhost.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe",
        "mshta.exe", "java.exe", "javaw.exe", "python.exe", "pythonw.exe", "py.exe", "pyw.exe", "node.exe", "dotnet.exe",
    };

    static bool IsHost(string exe) => Hosts.Contains(Path.GetFileName(exe));

    static Maybe<Bookmark> ProgramOf(WindowInfo window, IBookmarkSources sources) =>
        window.ProcessPath is { } path && !PackagedPaths.IsPackaged(path) && RosterIdentity.Of(window).HasValue
            ? new Bookmark(
                Guid.NewGuid(),
                sources.DescribeExe(path) ?? window.ProcessName,
                BookmarkKind.Program,
                path,
                CommandLines.ArgumentsOf(window.CommandLine, path) is { Length: > 0 } args ? args : null)
            : Maybe<Bookmark>.None;

    // The window's own id when it has a startable one (packaged, or a Chromium app Start lists), else, for a packaged
    // program only, its process's; with the name Start gives it, or null. NameOfApp is a shell parse on the UI thread
    // (the menu is being built), so a Chromium id's lookup doubles as its name and is not asked twice.
    static (string Id, string? Name)? StartableApp(WindowInfo window, string? appId, IBookmarkSources sources) =>
        !string.IsNullOrWhiteSpace(appId) && IsStartableAppId(appId)
            ? (appId, sources.NameOfApp(appId))
            : !string.IsNullOrWhiteSpace(appId) && IsChromiumAppId(appId) && sources.NameOfApp(appId) is { } listed
                ? (appId, listed)
                : window.ProcessPath is { } path && PackagedPaths.IsPackaged(path)
                    && sources.AppIdOfProcess(window.ProcessId) is { } own && IsStartableAppId(own)
                    ? (own, sources.NameOfApp(own))
                    : null;

    // HEALING a bookmark saved before the rule above: a Program bookmark on an exe in a WindowsApps folder. Its
    // package family is the one to look up (PackageToHeal, read by the app off the UI thread), and Healed turns it
    // into the App bookmark the window's menu would make now, keeping its id and name. A family that cannot be
    // resolved (uninstalled, or several apps in one package) leaves the bookmark as it was.
    public static string? PackageToHeal(Bookmark bookmark) =>
        bookmark.Kind == BookmarkKind.Program && PackagedPaths.IsPackaged(bookmark.Target)
            ? PackagedPaths.FamilyOf(bookmark.Target)
            : null;

    public static Bookmark Healed(Bookmark bookmark, Func<string, string?> appIdOfPackage) =>
        PackageToHeal(bookmark) is { } family && appIdOfPackage(family) is { } id && IsStartableAppId(id)
            ? bookmark with { Kind = BookmarkKind.App, Target = id, Arguments = null, WorkingDirectory = null }
            : bookmark;
}
