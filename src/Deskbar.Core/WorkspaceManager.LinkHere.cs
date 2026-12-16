using CSharpFunctionalExtensions;
using Deskbar.Core.Bookmarks;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// What OpenLinkHere needs from the app, which starts programs and reads the shell (LinkWorkspaceOpen has the same
// split, and the same meaning for each field).
//
//   Link          the address clicked: a web link, or a file link that only OpenAsUsual knows how to open.
//   BrowserExe    the exe the user's https association opens (DefaultBrowser.Exe), or nothing when it cannot be read.
//   Launch        starts a program (ProgramStarter.Start).
//   IsAppWindow   whether a browser window is a PWA's rather than a plain browser window (LinkWindowWatch.IsAppWindow
//                 with the window's AppUserModelID): a PWA never takes a link the shell hands to the browser.
//   OpenAsUsual   the plain open through the shell (MarkdownBlocks.Open).
//   FileOpensIn   for a file link, the exe the shell would open it with (its type's open command), or nothing when the
//                 click would not open it (a folder, a revealed file, FileLink.Plan) or the program cannot be read.
//                 Left out, no file link is taken for a browser's (A FILE LINK A BROWSER OPENS, below).
public sealed record LinkHereOpen(
    Uri Link,
    Maybe<string> BrowserExe,
    Func<ProgramLaunch, Result<int?>> Launch,
    Func<WindowInfo, bool> IsAppWindow,
    Func<Uri, Result> OpenAsUsual,
    Func<Uri, Maybe<string>>? FileOpensIn = null);

// OPEN A TASK'S LINK ON THE DESKTOP IN FRONT (Deskbar task 18f7e775, Petre: "clicking the mockup takes me to iam.ge
// workspace").
//
// MEASURED (the click trace, 2026-12-09 10:04:53): a mockup link clicked in a Deskbar task's window, Petre standing in
// Deskbar, "no switch" from Deskbar. 86 ms later Windows "arrived iam.ge" with the foreground on Edge's window 0x3611060:
// the Deskbar workspace held only Deskbar's own task windows and no Edge window, so Edge put the link as a tab in its
// last active window, which was on iam.ge, and Windows followed that window to its desktop. TasksBoard.OpenLink assumed
// a Chromium browser "opens a new one there when that desktop has none"; Edge does not. Two minutes earlier the same
// kind of click stayed in Deskbar, because an Edge window was on Deskbar then.
//
// So, the rule BookmarkOpener's StartLink already follows for a bookmark's link, applied to the desktop in front:
//
//   the default browser has a plain window somewhere, none here    a NEW window of the default browser, started with
//                                                                  --new-window, which opens on the desktop in front
//   a plain window of it is here                                   the usual open: the link becomes a tab in it, and
//                                                                  a new window per click would be the wrong answer
//   the browser is not running                                     the usual open: it starts cold on the desktop in
//                                                                  front, so the link lands here anyway
//   not a web link, a browser that does not take --new-window      the usual open
//   (not Chromium or Firefox), no readable default browser or
//   desktop in front
//
// "Here" is the desktop in front as the placement cache knows it, which a switch made by this app updates at once
// (PlacementCache.Switch), so TasksBoard.OpenLink's switch-then-open reads the task's desktop. A window pinned to every
// desktop does not count: Edge does not treat it as the current desktop's. When the desktop in front is a workspace, the
// new window is also expected there (StartInNewBrowserWindow), so a browser slow to show it cannot put it elsewhere.
//
// A window of the browser on this desktop whose PROFILE is not the one the link opens in still counts as here, and the
// link may then go to that profile's window elsewhere. Not seen on Petre's machine, where every Edge window is one
// profile ("Work"); the trace line says which way each click went, so such a case would show.
//
// A FILE LINK A BROWSER OPENS (Deskbar task d0c4530a, Petre: "opening a link in this llc workspace opens a browser in
// another workspace"). His screenshot: a session's file:///E:/.../DIGY-signed.pdf link clicked in a task window on LLC.
// The rule above was for web links only, so the PDF took the usual open, the shell handed it to Edge (the PDF type's
// program), and Edge did what it does with a web link: a tab in its last active window, on another desktop, with
// Windows following it there. So a file link whose type opens in a browser (FileOpensIn names one LinkWindowWatch
// knows) goes the same way as a web link, with that browser rather than the https default: a PDF may open in Edge
// while the default browser is Chrome. The browser is started with --new-window and the file:/// address, which
// Chromium and Firefox both take. Any other program (an image viewer, an editor) opens the file on the desktop in
// front by itself and keeps the usual open.
//
// The answer says which way it went, for the click trace.
public sealed partial class WorkspaceManager
{
    public Result<string> OpenLinkHere(LinkHereOpen open)
    {
        static bool IsBrowser(string exe) => LinkWindowWatch.IsBrowser(Path.GetFileNameWithoutExtension(exe));
        var web = ControlArguments.IsWeb(open.Link.OriginalString);
        // A web link goes to the default browser; a file link to the browser its type opens in, when it is one (A FILE
        // LINK A BROWSER OPENS above). Only a file:/// link on a drive is asked about: anything else stays as usual.
        var fileBrowser = !web && open.Link is { IsAbsoluteUri: true, IsFile: true } && open.FileOpensIn is { } opensIn
            ? opensIn(open.Link).Where(IsBrowser)
            : Maybe<string>.None;
        var browser = web ? open.BrowserExe.Where(IsBrowser) : fileBrowser;
        // The desktop in front from the placement cache, which a switch made by this app has already updated. Not
        // CurrentWorkspaceId: that follows Windows' change notice, which arrives after TasksBoard.OpenLink's switch
        // has returned, so right after a switch it still names the workspace Petre just left, and an expectation
        // made for it pulled the new window back there (review of this change).
        var here = desktops.CurrentDesktop();
        var reason =
            !web && !fileBrowser.HasValue ? "not a web link, nor a file a browser opens"
            : !browser.HasValue ? "no default browser that takes --new-window"
            : here.IsFailure ? "the desktop in front cannot be read"
            : NoBrowserWindowNeedsOne(browser.Value, open.IsAppWindow, here.Value);
        if (reason is not null) return open.OpenAsUsual(open.Link).Map(() => $"as usual: {reason}");

        var workspaceHere = State.Workspaces.TryFirst(w => w.DesktopId == here.Value).Map(w => w.Id);
        return StartInNewBrowserWindow(browser.Value, open.Link, open.Launch, open.IsAppWindow, workspaceHere)
            .Map(() => $"new {Path.GetFileNameWithoutExtension(browser.Value)} window here");
    }

    // Why the usual open is right for a web link, or null when it would leave the desktop in front (see the header).
    // The process name is checked first, so the app-id read is asked only of the browser's windows, and the desktop
    // lookups (cross-process COM, cached by the placement cache) only of its plain ones. KnownWindows is a copy, so a
    // message pumped during either call cannot change what is being walked.
    string? NoBrowserWindowNeedsOne(string browserExe, Func<WindowInfo, bool> isAppWindow, Guid here)
    {
        var processName = Path.GetFileNameWithoutExtension(browserExe);
        var plain = KnownWindows
            .Where(w => string.Equals(w.ProcessName, processName, StringComparison.OrdinalIgnoreCase))
            .Where(w => !isAppWindow(w))
            .ToList();
        if (plain.Count == 0) return $"{processName} has no window, it starts here";
        var onHere = plain.Any(w => !desktops.IsPinned(w.Handle).GetValueOrDefault(false)
                                    && desktops.DesktopOf(w.Handle).Map(d => d == here).GetValueOrDefault(false));
        return onHere ? $"a {processName} window is here" : null;
    }
}
