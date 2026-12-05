using System.IO;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.QuickFind;
using Deskbar.Windows.Control;
using Deskbar.Windows.Processes;

namespace Deskbar.App;

// Where quick find's facts come from in the running app, handed to QuickFind as functions by the composition
// root. Kept out of App.xaml.cs, which is long enough.
public static class QuickFindSources
{
    // Every open window and tab, each placed the way the BAR places it: the bar's own overview sorts windows
    // into workspaces, unnamed desktops ("Desktop 1") and the pinned row, so quick find and the bar never
    // disagree about where something is.
    public static IReadOnlyList<FindResult> Open(WorkspaceManager manager, IBrowserTabs? tabs) =>
        manager.WindowsByWorkspace().Map(overview =>
        {
            var state = manager.State;
            var listed = overview.Workspaces
                .SelectMany(g => g.Running.Select(r => (Row: r, Place: Place(state, g.Workspace))))
                .Concat(overview.OtherDesktops.SelectMany(d => d.Windows.Select(r => (Row: r, Place: new FindPlace(null, d.Name)))))
                .Concat(overview.Pinned.Select(r => (Row: r, Place: new FindPlace(null, "all desktops"))))
                .ToList();

            // Every list above comes from one Overview, built in one pass, so a window moving between reads
            // cannot list it twice. What can: two workspaces bound to one DesktopId (a hand-edited
            // state.json), because OverviewBuilder emits OnDesktop(id) once per workspace. Keep the first.
            var rows = listed
                .DistinctBy(x => x.Row.Window.Handle)
                .ToList();
            var places = rows.ToDictionary(x => x.Row.Window.Handle, x => x.Place);
            var originals = rows.ToDictionary(x => x.Row.Window.Handle, x => x.Row.OriginalTitle);
            return OpenCatalog.Of(
                rows.Select(x => x.Row.Window).ToList(),
                handle => places[handle],
                handle => tabs?.NamesOf(handle) ?? [],
                BrowserTabs.IsBrowser,
                handle => originals[handle]);
        }).GetValueOrDefault([]);

    // The header colour of a place: its workspace's lane colour, or none for an unnamed desktop or the pinned
    // row, which the bar draws without one either.
    public static string? ColourOf(WorkspaceManager manager, FindPlace place) =>
        place.WorkspaceId is { } id && manager.State.Workspaces.TryFirst(w => w.Id == id) is { HasValue: true } found
            ? LaneColour.Of(manager.State, found.Value)
            : null;

    // The icon the bar would draw: by window when there is one, so a PWA shows its own and not the browser's.
    //
    // A bookmark row draws its chip's picture (`chipPicture`, the bar's BookmarkIcons): the favicon, the app's icon or the
    // letter tile Petre sees on the row, so the row and the chip look alike. Without one, or for a bookmark gone since the
    // catalogue was built, a program bookmark falls back to its exe's icon.
    public static ImageSource? IconOf(FindResult result, Func<Guid, Guid, ImageSource?>? chipPicture = null) =>
        result is { Kind: FindKind.Bookmark, BookmarkId: { } bookmark, Place.WorkspaceId: { } home } && chipPicture?.Invoke(home, bookmark) is { } picture
            ? picture
            : result.Window is { } window ? IconCache.For(window, result.IconPath, result.Title) : IconCache.For(result.IconPath);

    // EVERY WORKSPACE BOOKMARK QUICK FIND CAN OPEN (Deskbar task 147fc721): the ones whose chips the bar shows, read once
    // per catalogue build (`showing`, BookmarkOpener.ShowingNow), each placed on its workspace the way open windows on
    // it are. BookmarkCatalog decides the rows. With no opener (`showing` null) every bookmark is listed, as the bar
    // draws every chip then.
    public static IReadOnlyList<FindResult> Bookmarks(WorkspaceManager manager, Func<Workspace, IReadOnlyList<Core.Bookmarks.Bookmark>>? showing)
    {
        var state = manager.State;
        return BookmarkCatalog.Of(state.Workspaces, showing ?? (w => w.Bookmarks), w => Place(state, w));
    }

    // Enter on an open result: go to its window as clicking its icon on the bar does (JumpTo switches only when
    // the window is on another desktop). A window that has closed fails here, and QuickFind drops its row.
    //
    // For a TAB, the tab is selected as well, on the tab reader's pool thread, started before the jump so it is
    // usually done by the time the window is in front (selection takes 23 to 36 ms, and works on another
    // desktop and while minimised, per the probes). A failed selection leaves Petre on the window, on its old
    // tab, and goes to the trace; the jump itself already succeeded, so it is not reported as a failure.
    //
    // A BOOKMARK is opened by `openBookmark`, the app's one BookmarkOpener.Open (Deskbar task 147fc721): the same call a
    // click on its chip makes, so it switches to the bookmark's workspace and starts it there exactly as the chip would.
    // Null (a copy with no opener) makes the row an ordinary failure, and QuickFind drops it.
    public static Result Go(WorkspaceManager manager, IWindowActivator activator, IBrowserTabs? tabs, FindResult result,
        Func<Guid, Guid, Result>? openBookmark = null)
    {
        if (result is { Kind: FindKind.Bookmark, BookmarkId: { } bookmark, Place.WorkspaceId: { } home })
            return openBookmark?.Invoke(home, bookmark) ?? Result.Failure("This copy of Deskbar cannot open bookmarks.");
        if (result.Launch is not null) return Launch(manager, result);
        if (result.Window is not { } window) return Result.Failure("Nothing to go to.");
        if (tabs is not null && TabToSelect(result, h => manager.KnownWindows.FirstOrDefault(w => w.Handle == h)?.ProcessName) is { } tab)
            tabs.Select(tab.Window, tab.Code, tab.Index, tab.Title)
                .ContinueWith(t => t.Result.TapError(error => ClickTrace.Write($"quick find: {error}")), TaskScheduler.Default);
        return manager.JumpTo(window, activator);
    }

    // What to select for a row: nothing for a window, the listed tab for a tab, by VS Code's rule when the
    // window belongs to VS Code (its editor tabs are found by class, not by the browser rule).
    internal static (WindowHandle Window, bool Code, int Index, string Title)? TabToSelect(FindResult result, Func<WindowHandle, string?> processOf) =>
        result is { Kind: FindKind.Tab, Window: { } window, TabIndex: { } index }
            ? (window, string.Equals(processOf(window), "Code", StringComparison.OrdinalIgnoreCase), index, result.Title)
            : null;

    public static IReadOnlyList<Guid> Recent(WorkspaceManager manager) =>
        manager.ByRecentUse().Ordered.Select(w => w.Id).ToList();

    // EVERYTHING QUICK FIND COULD START (pull request C of the plan): the roster and the Start menu, minus
    // whatever is running, each with the workspace it would open in. LaunchCatalog decides the rows;
    // this hands it the app's facts.
    //
    // `openAppIds` are the AppUserModelIDs of open windows, from the bar's cache (read off the UI thread there):
    // only they say a PWA or a framed app is open, since its window belongs to another process.
    public static IReadOnlyList<FindResult> Launchable(WorkspaceManager manager, IReadOnlyList<StartMenuApp> startMenu,
        Func<string, bool> pathExists, IReadOnlySet<string> openAppIds) =>
        LaunchCatalog.Of(new LaunchFacts(
            manager.State.Inventory.Values.SelectMany(entries => entries)
                .Concat(manager.State.PinnedApps).Concat(manager.State.DetachedApps).ToList(),
            startMenu,
            manager.KnownWindows,
            openAppIds,
            manager.AwaitedProcesses,
            pathExists,
            (program, commandLine) => Destination(manager, manager.LaunchPlacement(program, commandLine)),
            // Where a new window of a running program opens: with nothing remembered asked for, Destination
            // answers the workspace Petre is on, or "this desktop" on an unnamed one.
            Destination(manager, null),
            IsDeskbar));

    // Deskbar's own Start menu entry, Store package or loose exe (final review, M7): starting the Store package
    // on a machine running another copy performs its autostart takeover.
    static bool IsDeskbar(StartMenuApp app) =>
        app.ParsingName.StartsWith("Petre.Deskbar_", StringComparison.OrdinalIgnoreCase)
        || (app.TargetPath is { } target && Path.GetFileName(target).StartsWith("Deskbar", StringComparison.OrdinalIgnoreCase));

    // The workspace Petre is on, or null on an unnamed desktop.
    static Guid? Current(WorkspaceManager manager) =>
        manager.CurrentWorkspaceId.HasValue ? manager.CurrentWorkspaceId.Value : null;

    // Where a start lands, as its row says it. A remembered workspace or a rule names one. A PINNED app opens on
    // every desktop and a DETACHED one wherever Petre is, and both rows carry no workspace, so Enter neither
    // switches nor registers an expectation, and placement memory re-applies the pin when the window appears
    // (final review, I1: the expectation used to outrank memory and land Beeper unpinned). Nothing known means
    // the workspace Petre is on; on an unnamed desktop, "this desktop".
    static FindPlace Destination(WorkspaceManager manager, Core.Rehydration.Placement? placement) => placement switch
    {
        { Kind: Core.Rehydration.PlacementKind.Pinned } => new FindPlace(null, "all desktops"),
        { Kind: Core.Rehydration.PlacementKind.Detached } => new FindPlace(null, "this desktop"),
        _ => (placement?.WorkspaceId ?? Current(manager)) is { } id && manager.State.Workspaces.TryFirst(w => w.Id == id) is { HasValue: true } found
            ? Place(manager.State, found.Value)
            : new FindPlace(null, "this desktop"),
    };

    // Enter on a not-running row: switch to the workspace the row named, then start the program there, held to
    // it by the same expectation `deskbar.cmd start` uses (StartIn). Switching FIRST is what makes a packaged
    // app land right: its window belongs to ApplicationFrameHost, which nothing can expect, so it simply opens
    // on the desktop in front (probes, decision c). With no workspace (an unnamed desktop) it starts here.
    public static Result Launch(WorkspaceManager manager, FindResult result) =>
        Launch(manager, result, ProgramStarter.Start);

    // The same with the start handed in, so Ctrl+Shift+Enter (GoAsAdmin) lands exactly where Enter would, only elevated.
    static Result Launch(WorkspaceManager manager, FindResult result, Func<Core.Control.ProgramLaunch, Result<int?>> starter)
    {
        if (result.Launch is not { } target) return Result.Failure("Nothing to start.");
        // A new window of a running program is simply started: it opens where Petre is, which is what its row
        // said, so there is no workspace to switch to and no window to expect.
        var started = result.Kind != FindKind.NewWindow && result.Place.WorkspaceId is { } workspace
            ? (Current(manager) == workspace ? Result.Success() : manager.Switch(workspace))
                .Bind(() => manager.StartIn(workspace, target, starter))
            : starter(target.Launch);
        return started.IsSuccess ? Result.Success() : Result.Failure(started.Error);
    }

    // CTRL+SHIFT+ENTER: the row's program, run as administrator (Deskbar task 293be41a). AdminStart decides what is
    // started; this puts it where Enter would have put it:
    //   a row that starts something (StartMenu, Remembered, NewWindow) keeps its own destination, so a not-running
    //   program still switches to the workspace its row names first, and is held there by name as Enter's start is;
    //   a WINDOW row starts a new elevated copy of the window's program where Petre is, as a new window row does: the
    //   window he searched for stays where it is.
    // The UAC prompt comes up on the secure desktop and the start runs off the UI thread
    // (DetachedLauncher.StartAsAdministrator); its failure goes to the trace, since the box has closed by then.
    // A row with nothing to run elevated (a tab, a bookmark, Deskbar's own window) answers AdminStart.NotPossible,
    // which QuickFind shows beside the box rather than dropping the row.
    public static Result GoAsAdmin(WorkspaceManager manager, IReadOnlyList<StartMenuApp> startMenu, FindResult result)
    {
        var known = result is { Kind: FindKind.Window, Window: { } window }
            ? manager.KnownWindows.FirstOrDefault(w => w.Handle == window)
            : null;
        if (AdminStart.Of(result, known?.ProcessPath, startMenu, known?.ProcessName) is not { } launch) return Result.Failure(AdminStart.NotPossible);
        // NO EXPECTATION for an elevated start (review finding 1): the start answers success before the UAC prompt is
        // even answered, so a "No" could never withdraw it, and for its 30 s the program's row would vanish from quick
        // find (AwaitedProcesses) and the next ordinary window of that exe would be claimed. The switch to the row's
        // workspace has already put Petre where the window should open, so nothing needs holding there.
        var elevated = result.Kind == FindKind.Window
            ? result with { Kind = FindKind.NewWindow, Launch = new LaunchTarget(launch, null) }
            : result with { Launch = new LaunchTarget(launch, null) };
        return Launch(manager, elevated, start => DetachedLauncher.StartAsAdministrator(start.Program, start.Arguments, start.WorkingDirectory,
            error => ClickTrace.Write($"quick find: {error}")));
    }

    // Whether a roster argument names a file or folder, asked only of LOCAL rooted paths: this runs on the UI
    // thread while the box refreshes, and a path on a network share can block for seconds when the share is
    // offline. Such a path simply makes no content row.
    // A mapped drive letter is a network share too (final review, M4), told apart by its drive type, which
    // Windows answers without touching the share.
    internal static bool LocalPathExists(string argument, Func<string, bool> exists, Func<string, bool>? isNetworkDrive = null) =>
        argument.Length > 2
        && Path.IsPathFullyQualified(argument)
        && !argument.StartsWith(@"\\", StringComparison.Ordinal)
        && !argument.StartsWith("//", StringComparison.Ordinal)
        && !(isNetworkDrive ?? IsNetworkDrive)(Path.GetPathRoot(argument) ?? "")
        && exists(argument);

    static bool IsNetworkDrive(string root)
    {
        try
        {
            return new DriveInfo(root).DriveType == DriveType.Network;
        }
        catch
        {
            return true; // a root Windows cannot describe is not checked
        }
    }

    static FindPlace Place(Core.Persistence.AppState state, Workspace workspace) =>
        new(workspace.Id, LaneColour.FullName(state, workspace));
}
