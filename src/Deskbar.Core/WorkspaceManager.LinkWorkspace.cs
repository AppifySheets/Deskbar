using CSharpFunctionalExtensions;
using Deskbar.Core.Bookmarks;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// What OpenLinkInNewWorkspace needs from the app, which starts programs and reads the shell. Core starts nothing by
// itself (BookmarkStarts has the same split).
//
//   Name          the name wanted for the new workspace: the task's title. Cut and made free here (BreakOutName).
//   Companion     the task's own window, moved in beside the link. None when it could not be had; the link still opens.
//   Link          the web address to open.
//   BrowserExe    the exe the user's https association opens (DefaultBrowser.Exe), or nothing when it cannot be read.
//   Launch        starts a program (ProgramStarter.Start).
//   IsAppWindow   whether a browser window is a PWA's rather than a plain browser window (LinkWindowWatch.IsAppWindow
//                 with the window's AppUserModelID), so a PWA opening in the same breath is not taken for the link's.
//   OpenAsUsual   the plain open through the shell, for a browser that does not take --new-window.
public sealed record LinkWorkspaceOpen(
    string Name,
    Maybe<WindowHandle> Companion,
    Uri Link,
    Maybe<string> BrowserExe,
    Func<ProgramLaunch, Result<int?>> Launch,
    Func<WindowInfo, bool> IsAppWindow,
    Func<Uri, Result> OpenAsUsual);

// OPEN A CHAT LINK IN ITS OWN WORKSPACE (Deskbar task 05724df6). Petre: on a task's chat, hovering a link offers "Open
// in a new workspace": Deskbar makes a new workspace, opens the link there in a new window, moves the task's window in
// beside it, and switches to it. Only those two windows are in the new workspace.
//
// Decided on the task (2026-12-07): a hover button on the link, web links only (a file's program often reuses a window
// it already has, so there may be no new window to catch), and the workspace named after the task.
//
// What the move does, in order:
//   1. Makes a workspace right below the one in front, in the same group, as a break-out does (parent task 5cdf68d4).
//   2. Moves the task's window there through AssignWindow without following it, so placement memory hears a by-hand
//      move, then switches into the new workspace landing in that window (SwitchInto).
//   3. Starts the default browser with --new-window and the link, AFTER the switch, so a browser that opens its window
//      on the desktop in front opens it here. While the browser already has a plain window somewhere, an expectation
//      also takes its first NEW plain window into this workspace, whatever desktop it appears on (BookmarkOpener's
//      StartInNewWindow has the reasoning, and why it is never tied to the started process's id). A browser that is
//      not running starts cold on the desktop in front, which is this one by then, and the expectation is left out so
//      the windows a cold start restores are not herded.
//   A browser that does not take --new-window (not Chromium or Firefox), or one that cannot be read, gets the plain
//   open: it lands where the browser puts it, which after the switch is usually here.
//
// A step that fails does not undo the ones before it: a workspace with the task's window and no link is still what was
// asked for, minus the link, and the reply names what failed.
public sealed partial class WorkspaceManager
{
    public Result<Workspace> OpenLinkInNewWorkspace(LinkWorkspaceOpen open)
    {
        // Placed and named as a break-out's workspace is (WorkspaceManager.BreakOut.cs): right below the one in front, in
        // its group, and the task's title cut and made free. A blank title gives "Link".
        var (index, group, _) = BesideCurrent();
        // Read before the new workspace exists: the throwaway records it as where it came from (task 81f2c1ae).
        var front = WorkspaceInFront();
        var name = BreakOutName.For(open.Name, "Link", State.Workspaces.Select(w => w.Name));
        trace?.Invoke($"link workspace: '{name}' for {open.Link.Host}, companion {open.Companion.Map(c => $"0x{c.Value:X}").GetValueOrDefault("none")}");
        // Marked a throwaway at once, as a task page's workspace is (MarkThrowaway, task e8344117): Petre counts it as one
        // ("throwaway workspaces ... claude-to-claude questions.. is such"), so it goes once both windows have closed or
        // moved out, and renaming it keeps it. The 30s grace holds it even once the task window is in: the browser's
        // window may take that long to appear, and the task window leaving first must not take the workspace with it.
        // A group of one it joins is noted, so its removal puts that group back (as NewThrowawayBesideCurrent does).
        return InsertWorkspace(name, index, group)
            .Map(workspace => MarkThrowaway(workspace, front, holdsThroughGrace: true))
            .Tap(workspace =>
            {
                if (group is { } joined && State.Workspaces.Count(w => w.GroupId == joined) == 2)
                    keepsGroupOfOne[workspace.Id] = joined;
            })
            .Bind(workspace =>
            GoInto(workspace, open.Companion)
                .Bind(() => StartLink(workspace, open))
                .Map(() => workspace));
    }

    // Step 2: the companion moved in and the switch made into it; a plain switch when there is no companion or it could
    // not be moved (it closed meanwhile, say), so the link still opens in the new workspace.
    Result GoInto(Workspace workspace, Maybe<WindowHandle> companion)
    {
        var moved = companion.Map(window => AssignWindow(window, workspace.Id, allowFollow: false).Map(() => window));
        // Not a failure of the whole move (see the header), but the trace says why the task's window stayed behind.
        moved.Where(m => m.IsFailure).Tap(m => trace?.Invoke($"link workspace: task window not moved: {m.Error}"));
        return moved.HasValue && moved.Value.IsSuccess
            ? SwitchInto(moved.Value.Value, workspace.Id)
            : Switch(workspace.Id);
    }

    // Step 3 (see the header).
    Result StartLink(Workspace workspace, LinkWorkspaceOpen open)
    {
        var browser = open.BrowserExe.Where(exe => LinkWindowWatch.IsBrowser(Path.GetFileNameWithoutExtension(exe)));
        return browser.HasValue
            ? StartInNewBrowserWindow(browser.Value, open.Link, open.Launch, open.IsAppWindow, workspace.Id)
            : open.OpenAsUsual(open.Link);
    }

    // The default browser started with --new-window and the link, shared with OpenLinkHere (WorkspaceManager.LinkHere.cs).
    // While the browser already has a plain window somewhere, an expectation also takes its first NEW plain window into
    // `expectInto`, whatever desktop it appears on (BookmarkOpener's StartInNewWindow has the reasoning, and why it is
    // never tied to the started process's id). A browser that is not running starts cold on the desktop in front, and the
    // expectation is left out so the windows a cold start restores are not herded. No `expectInto` (an unnamed desktop
    // in front): no expectation, the window opens on the desktop in front.
    Result StartInNewBrowserWindow(string exe, Uri link, Func<ProgramLaunch, Result<int?>> launch, Func<WindowInfo, bool> isAppWindow,
        Maybe<Guid> expectInto)
    {
        var processName = Path.GetFileNameWithoutExtension(exe);
        bool IsPlainBrowserWindow(WindowInfo window) =>
            string.Equals(window.ProcessName, processName, StringComparison.OrdinalIgnoreCase) && !isAppWindow(window);

        // Read before the start, so the browser's own new window cannot count as "already running".
        var running = KnownWindows.Any(IsPlainBrowserWindow);
        var expectation = running
            ? expectInto.Map(workspaceId => ExpectAppWindow($"{processName} new window for a link", IsPlainBrowserWindow, workspaceId))
            : Maybe<Guid>.None;
        return launch(new ProgramLaunch(exe, ["--new-window", link.AbsoluteUri], null))
            .Bind(_ => Result.Success())
            .TapError(_ => expectation.Tap(CancelExpectation));
    }
}
