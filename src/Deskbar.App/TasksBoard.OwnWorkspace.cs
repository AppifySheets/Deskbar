using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A TASK'S OWN WORKSPACE, the board's half (Deskbar task 683b662c; the rules are in Core, Tasks/OwnWorkspace.cs, and the
// close's half is App.OwnWorkspaces.cs). Petre picked B from the mockup: "Own workspace" on a task's line menu and
// `task own-workspace <id>` make it at once, and the bar line offers it once the task has OwnWorkspace.OfferAt windows of
// its own.
//
// What "Own workspace" does, in order:
//   1. A task that already has one that still exists is taken there: its page opens there (OpenWindow prefers it) and
//      Petre goes with it. Nothing is made twice.
//   2. Otherwise WorkspaceManager.NewThrowawayBelow makes a throwaway workspace right below the TASK'S workspace (not the
//      one in front, which is where "Open in a new workspace" goes, task fdbc8832), in its group, named after the task,
//      with its settings. A task on no workspace gets one below the workspace in front.
//   3. It is recorded on the task (TaskItem.OwnWorkspace), so later opens of the page and a session's `deskbar move`
//      land there (OwnWorkspace.Redirect in RemoteControl.Move).
//   4. The task's own windows other than its page move in through AssignWindow, the by-hand door, without following
//      them: its sessions' VS Code windows (only those on a folder no other open task's live session uses and that is
//      not the workspace's own folder, so the project's main VS Code window, shared by every task started in the main
//      checkout, stays put) and the windows its sessions moved (WorkspaceManager.TaskWindowsOf).
//   5. The page opens there, or the one already open moves there, and Petre goes with it (OpenWindow with `into`, the
//      path "Open in a new workspace" takes).
// The two items stay apart because Petre decided differently for each: "Open in a new workspace" takes only the page
// (his pick on task fdbc8832), while this one takes the task's windows and keeps them until the task closes.
public sealed partial class TasksBoard
{
    /// <summary>
    /// Every VS Code window with each title it is known by (the App's EditorTitles: the title now and the one before a
    /// rename). Unset (the tests that do not ask about it), no editor window counts as a task's own.
    /// </summary>
    internal Func<IEnumerable<(WindowHandle Window, IEnumerable<string> Titles)>>? EditorTitles { get; init; }

    /// <summary>
    /// "Own workspace" on a task (see the header above): the task's own workspace, made right below its workspace when it
    /// has none, its windows moved in, and Petre taken there with its page. Fails for an unknown or closed task, or when
    /// the workspace cannot be made; the refusal shows on the task's line.
    /// </summary>
    public Result MakeOwnWorkspace(Guid id)
    {
        if (shutDown) return Result.Failure("Deskbar is closing");
        var found = tasks.Board.Tasks.TryFirst(t => t.Id == id);
        if (found.HasNoValue) return Report(Result.Failure($"No task with id {id}"));
        var task = found.Value;
        if (!task.IsOpen) return Report(Result.Failure("The task is closed: it has no windows to gather."), id);
        // Step 1: one already there is gone to, not made again.
        if (OwnWorkspaceOf(task) is { HasValue: true } existing)
        {
            ClickTrace.Write($"own workspace: task {id.ToString()[..8]} goes to the one it has");
            return Report(OpenWindow(id, activate: true, restore: null, into: existing), id);
        }
        // Read before the workspace is made, so the windows are the ones the task had when Petre asked.
        var windows = OtherOwnWindows(task, Scene());
        ClickTrace.Write($"own workspace: task {id.ToString()[..8]}, {windows.Count} window(s) besides its page");
        return Report(
            // Step 2. Guid.Empty names no workspace, so a task on none falls back to below the one in front.
            manager.NewThrowawayBelow(task.WorkspaceId.GetValueOrDefault(Guid.Empty), task.Title)
                .Map(workspace => workspace.Id)
                // Step 3.
                .Bind(workspace => tasks.SetOwnWorkspace(id, workspace).Map(() => workspace))
                // Step 4: a window that will not move stays where it is; the trace says which.
                .Tap(workspace => windows.ToList().ForEach(window =>
                    manager.AssignWindow(new WindowHandle(window), workspace, allowFollow: false)
                        .TapError(error => ClickTrace.Write($"own workspace: window {window:X} not moved: {error}"))))
                // Step 5.
                .Bind(workspace => OpenWindow(id, activate: true, restore: null, into: Maybe.From(workspace))), id);
    }

    /// <summary>
    /// The bar line offers (OwnWorkspace.Offers): each task offered a workspace of its own, with the windows counted.
    /// Asked ONCE per paint of the bar (review of this change): the editor windows and the folders in use are read once
    /// here for every task, not once per line.
    /// <para>
    /// A window waiting on a Parked workspace is not counted (Deskbar task 56053a5c, OwnWorkspace.Counted).
    /// <paramref name="parked"/> is the bar's answer for any window, read from the overview it last drew, so a paint asks
    /// Windows nothing more: WorkspaceOfWindow is a virtual-desktop COM call that pumps messages, and the bar's rebuild
    /// must not be re-entered mid-paint. The board's own record of a page it parked (parkedFrom) is NOT used here: it
    /// outlives the page's stay on Parked (Return keeps it until a pass finds the page off Parked, and no pass looks at
    /// the desktop in front), so it would hide the offer on the very workspace the page crowds again (review of this
    /// change). A parking move rebuilds the bar, so the overview catches up within a redraw. Unset (the tests that do
    /// not ask about it), nothing counts as parked.
    /// </para>
    /// </summary>
    public IReadOnlyDictionary<Guid, int> OwnWorkspaceOffers(Func<nint, bool>? parked = null)
    {
        var candidates = tasks.Board.Tasks.Where(t => t.IsOpen && !t.OwnWorkspaceOfferHidden && t.OwnWorkspace.HasNoValue).ToList();
        if (candidates.Count == 0) return new Dictionary<Guid, int>();
        var scene = Scene();
        var onParked = parked ?? (_ => false);
        return candidates
            .Select(t => (t.Id, Task: t, Count: CountedOwnWindows(t, scene, onParked)))
            .Where(x => OwnWorkspace.Offers(x.Task, x.Count, WorkspaceExists))
            .ToDictionary(x => x.Id, x => x.Count);
    }

    // The task's own windows that count toward the offer (OwnWorkspaceOffers): its page and OtherOwnWindows, less those
    // the bar saw on a Parked workspace.
    int CountedOwnWindows(TaskItem task, OwnWindowScene scene, Func<nint, bool> parked)
    {
        var pages = taskWindows.TryGetValue(task.Id, out var shown) ? new[] { shown.EnsureHandle() } : [];
        return OwnWorkspace.Counted(pages.Concat(OtherOwnWindows(task, scene)), parked);
    }

    // The task's own workspace while it still exists (OwnWorkspace.Live).
    Maybe<Guid> OwnWorkspaceOf(TaskItem task) => OwnWorkspace.Live(task, WorkspaceExists);

    bool WorkspaceExists(Guid id) => manager.State.Workspaces.Any(w => w.Id == id);

    // What finding a task's own editor windows reads, once: every VS Code window by the folder name its title shows,
    // how many open tasks have a live session in a folder of each name, and the names of the workspaces' own folders.
    sealed record OwnWindowScene(ILookup<string, nint> EditorsByFolder, IReadOnlyDictionary<string, int> TasksByFolder,
        IReadOnlySet<string> WorkspaceFolders);

    OwnWindowScene Scene() =>
        new((EditorTitles?.Invoke() ?? [])
                .SelectMany(e => e.Titles.Select(EditorFolder.Of).Where(f => f.HasValue).Select(f => f.Value).Distinct()
                    .Select(folder => (Folder: folder.ToLowerInvariant(), Window: e.Window.Value)))
                .Distinct()
                .ToLookup(e => e.Folder, e => e.Window),
            tasks.Board.Tasks
                .Where(t => t.IsOpen)
                .SelectMany(t => t.Sessions.Where(s => s.IsLive).Select(s => (t.Id, Folder: FolderName(s.Folder))).Distinct())
                .GroupBy(x => x.Folder)
                .ToDictionary(g => g.Key, g => g.Count()),
            manager.State.Workspaces
                .Where(w => !string.IsNullOrWhiteSpace(w.Folder))
                .Select(w => FolderName(w.Folder!))
                .ToHashSet());

    // The task's own windows other than its page, by handle (see step 4 of the header): the VS Code window of each of its
    // live sessions whose folder is its alone, then the windows its sessions moved, each once.
    //
    // A session's editor window is taken only when it is certain (review of this change): the folder's NAME (what a VS
    // Code title shows) is used by no other open task's live session and is not a workspace's own folder, and exactly
    // one VS Code window shows exactly that name. EditorFolder.Best, which the bar's icon uses, also accepts a window on
    // a parent folder, and would have taken the project's main window for a worktree with no window of its own.
    IReadOnlyList<nint> OtherOwnWindows(TaskItem task, OwnWindowScene scene)
    {
        var page = taskWindows.TryGetValue(task.Id, out var shown) ? shown.EnsureHandle() : 0;
        var editors = task.Sessions
            .Where(s => s.IsLive)
            .Select(s => FolderName(s.Folder))
            .Distinct()
            .Where(name => name.Length > 0 && scene.TasksByFolder.GetValueOrDefault(name) == 1 && !scene.WorkspaceFolders.Contains(name))
            .Select(name => scene.EditorsByFolder[name].ToList())
            .Where(windows => windows.Count == 1)
            .Select(windows => windows[0]);
        return editors
            .Concat(manager.TaskWindowsOf(task.Id).Select(w => w.Value))
            .Where(w => w != 0 && w != page)
            .Distinct()
            .ToList();
    }

    // A folder's last segment, as a VS Code title shows it, in lower case.
    static string FolderName(string folder) =>
        System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(folder.Trim().Replace('/', '\\'))).ToLowerInvariant();
}
