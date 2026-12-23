using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

/// <summary>
/// The project assistants as the board reaches them, each by its project's id (the App, App.Assistants.cs). The board's
/// older seams (SendToManager, ManagerChat and the rest) mean the one assistant shown in the dock; an undocked window has
/// to name its own.
/// </summary>
internal sealed record AssistantSeams
{
    /// <summary>The assistant the dock shows, or showed last.</summary>
    public required Func<Maybe<Guid>> Shown { get; init; }
    /// <summary>Makes this assistant the one the dock shows; the board opens the dock itself.</summary>
    public required Action<Guid> Show { get; init; }
    /// <summary>"iam.ge assistant", or none once the project is gone.</summary>
    public required Func<Guid, string?> Name { get; init; }
    public required Func<Guid, ManagerRecord?> Record { get; init; }
    public required Func<Guid, IReadOnlyList<ManagerMessage>> Pending { get; init; }
    public required Func<Guid, ChatSource> Chat { get; init; }
    public required Func<Guid, string, Maybe<TaskItem>, Result> Send { get; init; }
    public required Func<Guid, Result> Terminal { get; init; }
    public required Func<Guid, Result> Compact { get; init; }
    public required Func<Guid, Result> Clear { get; init; }
    public required Func<Guid, Result> Inspect { get; init; }
    public required Func<Guid, CommandToRun, Result> Run { get; init; }
    /// <summary>The user looked at this assistant: its answer is no longer unread.</summary>
    public required Action<Guid> Seen { get; init; }
}

// THE UNDOCKED ASSISTANTS (Deskbar task 1aae707f: "make it possible to undock the iam.ge and other assistants so i can open
// multiple assistants as well"). The dock (TasksBoard.ManagerDock.cs) holds one assistant's page at a time. The Undock button
// on that page moves the assistant to an ordinary window of its own (TasksWindow.Undocked.cs) and closes the dock, which is
// then free for another project's. Any number can be undocked at once.
//
// UNDOCKED IS REMEMBERED PER ASSISTANT. AppState.AssistantWindows has an entry for each undocked assistant. While it is
// there, the project line's Assistant button opens that window, or brings it forward, instead of the dock, closed in
// between or not, each at its own last place. The window's Dock button removes the entry and opens the page in the dock.
// The windows open when the app was left open again at the next start, quietly, as the task windows do.
//
// WHERE ONE OPENS. On the desktop in front, and a click on the project's line brings it to the desktop in front: the docked
// page is on every desktop, so an assistant asked for comes to the user rather than taking them to another desktop.
//
// THE UNSENT MESSAGE BELONGS TO THE ASSISTANT IT WAS WRITTEN TO. It moves with the page when it is undocked or docked, a
// closed window's waits for the next open, and the dock keeps one per assistant (DraftsFollow): with several assistants in
// use, words written to one must never be in the box of another.
public sealed partial class TasksBoard
{
    /// <summary>The project assistants (the App). None (most tests): the page has no Undock button.</summary>
    internal AssistantSeams? Assistants { get; init; }

    /// <summary>Makes an undocked assistant's window; the tests hand one of their own.</summary>
    internal Func<TasksWindow> NewAssistantWindow { get; init; } = () => new TasksWindow { ManagerOnly = true, Undocked = true };

    // The undocked windows on screen, by project, and the unsent messages of the closed ones.
    readonly Dictionary<Guid, TasksWindow> assistantWindows = [];
    readonly Dictionary<Guid, TasksWindow.Draft> closedDrafts = [];

    // Set while a start reopens the windows (RestoreAssistantWindows), so the list is not rewritten one by one.
    bool restoringAssistants;

    // Whose unsent message the dock's box holds (DraftsFollow).
    Guid? dockDraftOf;

    const string AssistantsNotReady = "The assistant is not available.";
    internal const string NoAssistantToUndock = "Open a project's assistant from its line at the top of the Inbox first.";
    internal const string VoiceNoteWaits = "Send the voice note or throw it away first: it cannot move to another window.";
    internal const string VoiceNoteStops = "Send the voice note or throw it away first: closing the window would lose it.";
    internal const string DockVoiceNoteWaits = "Send the voice note in the docked assistant or throw it away first: it belongs to that assistant.";

    /// <summary>For the tests: an undocked assistant's window, when it is open.</summary>
    internal TasksWindow? AssistantWindowOf(Guid project) => assistantWindows.GetValueOrDefault(project);

    /// <summary>Whether the user is in this assistant's own window, so its answer is read as it arrives.</summary>
    internal bool AssistantWindowInFront(Guid project) => assistantWindows.GetValueOrDefault(project) is { IsActive: true };

    /// <summary>
    /// The page's Undock button and `task manager undock`: the assistant's page in a window of its own, the one the dock
    /// shows when none is named. One undocked already has its window brought forward.
    /// </summary>
    public Result UndockAssistant(Maybe<Guid> named = default)
    {
        if (shutDown || Assistants is not { } seams) return Result.Failure(AssistantsNotReady);
        var wanted = named.HasValue ? named : seams.Shown();
        if (wanted.HasNoValue || seams.Name(wanted.Value) is null) return Result.Failure(NoAssistantToUndock);
        var project = wanted.Value;
        if (ShowUndocked(project)) return Result.Success();
        var inDock = dockDraftOf == project;
        if (inDock && managerWindow?.HoldsVoiceNote(ManagerSession.PageId) == true) return Result.Failure(VoiceNoteWaits);
        if (managerWindow is { } dock)
        {
            var draft = dock.TakeDraft(inDock ? ManagerSession.PageId : project);
            if (draft.Any) closedDrafts[project] = draft;
        }
        // The dock goes first, so the page is never in both places, and only when it is this assistant's.
        if (ManagerDockOpen && seams.Shown() == wanted) HideManager();
        _ = manager.SaveAssistantWindows([.. manager.State.AssistantWindows, new AssistantWindow(project, null, null, Minimized: false, Open: true)]);
        Bring(OpenAssistantWindow(seams, project, activate: true));
        return Result.Success();
    }

    /// <summary>
    /// The undocked window's Dock button and `task manager dock`: the page back in the dock, in place of any other
    /// assistant's there. With none named, the only undocked one, else the one the dock showed last.
    /// </summary>
    public Result DockAssistant(Maybe<Guid> named = default)
    {
        if (shutDown || Assistants is not { } seams) return Result.Failure(AssistantsNotReady);
        var undocked = manager.State.AssistantWindows.Select(w => w.Project).Where(p => seams.Name(p) is not null).ToList();
        var wanted = named.HasValue ? named : undocked.Count == 1 ? undocked[0] : seams.Shown();
        if (wanted.HasNoValue || !undocked.Contains(wanted.Value))
            return Result.Failure(undocked.Count == 0 ? "No assistant is undocked." : "Name the project whose assistant to dock.");
        var project = wanted.Value;
        var shown = assistantWindows.GetValueOrDefault(project);
        if (shown?.HoldsVoiceNote(ManagerSession.PageId) == true) return Result.Failure(VoiceNoteWaits);
        if (DockIsFreeFor(project) is { IsFailure: true } busy) return busy;
        var draft = shown?.TakeDraft(ManagerSession.PageId) ?? closedDrafts.GetValueOrDefault(project);
        assistantWindows.Remove(project);
        closedDrafts.Remove(project);
        _ = manager.SaveAssistantWindows(manager.State.AssistantWindows.Where(w => w.Project != project).ToList());
        // Once the click that asked for it is over: its release is still being routed through the window (CloseTaskWindow).
        shown?.Dispatcher.BeginInvoke(shown.CloseForGood, System.Windows.Threading.DispatcherPriority.Input);
        seams.Show(project);
        ShowManager();
        if (draft is { Any: true }) managerWindow?.GiveDraft(ManagerSession.PageId, draft);
        return Result.Success();
    }

    /// <summary>
    /// An undocked assistant's window opened or brought forward (App.OpenAssistant asks this before it uses the dock).
    /// False for an assistant that is docked.
    /// </summary>
    public bool ShowUndocked(Guid project)
    {
        if (shutDown || Assistants is not { } seams || manager.State.AssistantWindows.All(w => w.Project != project)) return false;
        if (assistantWindows.GetValueOrDefault(project) is { } open)
        {
            // Drawn as it is now: a card posted just before this (App.MergeLoop) is in no state the board redraws for.
            open.Present(lastView ??= View());
            Bring(open);
        }
        else Bring(OpenAssistantWindow(seams, project, activate: true));
        return true;
    }

    /// <summary>
    /// Whether the dock can show this assistant now. Not while its box holds a voice note for another one: the note cannot
    /// be put away as the words are (DraftsFollow), and would be sent to the wrong assistant.
    /// </summary>
    public Result DockIsFreeFor(Guid project) =>
        dockDraftOf is { } holder && holder != project && managerWindow?.HoldsVoiceNote(ManagerSession.PageId) == true
            ? Result.Failure(DockVoiceNoteWaits)
            : Result.Success();

    /// <summary>
    /// The start's reopen of the undocked windows left open, each where it was, without the keyboard. Returns how many, for
    /// the held Tiler (App.ReleaseTilingAfterRestore).
    /// </summary>
    public int RestoreAssistantWindows()
    {
        if (Assistants is not { } seams) return 0;
        var left = manager.State.AssistantWindows.Where(w => w.Open && seams.Name(w.Project) is not null).ToList();
        restoringAssistants = true;
        try
        {
            left.ForEach(w =>
            {
                // Opened first, on a line of its own: inside the ?. call it would not open at all without the seam.
                var hwnd = OpenAssistantWindow(seams, w.Project, activate: false).EnsureHandle();
                PutTaskWindowBack?.Invoke(hwnd, w.Workspace is { } on ? on : Maybe<Guid>.None);
            });
        }
        finally
        {
            restoringAssistants = false;
        }
        return left.Count;
    }

    /// <summary>The projects changed (App.SyncAssistants): the window of an assistant whose project is gone closes.</summary>
    internal void KeepAssistantWindows(IReadOnlySet<Guid> projects) =>
        assistantWindows.Where(pair => !projects.Contains(pair.Key)).Select(pair => pair.Value).ToList().ForEach(w => w.CloseForGood());

    // The window made, filled and shown for the first time, listed before it shows, since showing can pump a second open.
    TasksWindow OpenAssistantWindow(AssistantSeams seams, Guid project, bool activate)
    {
        var saved = manager.State.AssistantWindows.FirstOrDefault(w => w.Project == project);
        // One with no place of its own yet opens a step down and right of another that is open, not exactly over it.
        var beside = saved?.Place is null ? assistantWindows.Values.LastOrDefault()?.Place()?.Place : null;
        var shown = NewAssistantWindow();
        shown.Actions = AssistantActions(seams, project, shown);
        shown.Title = seams.Name(project) ?? "Assistant";
        shown.PlaceChanged = RememberAssistantWindows;
        shown.Leaving = () => AssistantWindowClosed(project, shown);
        // Posted: a click on the bar's icon activates the window inside that click, and the state change would rebuild the
        // bar's rows under it (GlowingWindowsChanged in App.xaml.cs has the same care).
        shown.Activated += (_, _) => shown.Dispatcher.BeginInvoke(() => seams.Seen(project));
        assistantWindows[project] = shown;
        shown.Open();
        if (closedDrafts.Remove(project, out var draft)) shown.GiveDraft(ManagerSession.PageId, draft);
        shown.Present(lastView ??= View());
        shown.ShowAt(saved?.Place ?? beside, beside is null ? 0 : TaskDetailWindow.CascadeStep, activate, saved?.Minimized ?? false);
        RememberAssistantWindows();
        // And once more when the App has put it on its desktop (RememberAfterPlacing has why).
        _ = undoTimer(RememberAfterPlacing, RememberAssistantWindows);
        return shown;
    }

    void AssistantWindowClosed(Guid project, TasksWindow shown)
    {
        // Docked meanwhile, or reopened: this window is no longer the assistant's.
        if (assistantWindows.GetValueOrDefault(project) != shown) return;
        assistantWindows.Remove(project);
        if (shown.TakeDraft(ManagerSession.PageId) is { Any: true } draft) closedDrafts[project] = draft;
        RememberAssistantWindows();
    }

    // Onto the desktop in front and active, the way a task's window on no workspace comes (BringTaskWindowForward). Its box
    // takes the keyboard as the window is activated (TasksWindow.PageFocus.cs).
    void Bring(TasksWindow shown)
    {
        if (BringTaskWindowForward is { } bring) bring(shown.EnsureHandle(), Maybe<Guid>.None);
        else shown.ActivateHere();
    }

    // The board's actions with everything the page asks "the manager" going to this window's own assistant, and each
    // refusal on this window's problem line.
    TasksWindowActions AssistantActions(AssistantSeams seams, Guid project, TasksWindow shown) => actions with
    {
        SendToManager = (text, from) => ReportOn(shown, seams.Send(project, text, TaskForManager(from))),
        // The window stays: the terminal docks in the dock's place, not in this one's.
        OpenManagerTerminal = () => ReportOn(shown, seams.Terminal(project)),
        CompactManager = () => ReportOn(shown, seams.Compact(project)),
        ClearManager = () => ReportOn(shown, seams.Clear(project)),
        InspectManager = () => ReportOn(shown, seams.Inspect(project)),
        ManagerMessages = () => MessagesOf(seams.Record(project), seams.Pending(project)),
        ManagerName = () => seams.Name(project),
        ManagerRunsPage = () => project,
        RunOnAssistant = run => ReportOn(shown, seams.Run(project, run)),
        TranscriptOf = actions.TranscriptOf is null ? null : id => id == ManagerSession.PageId ? seams.Chat(project) : ChatSourceOf(id),
        PermissionsOf = id => id == ManagerSession.PageId ? AssistantPermissions(seams.Record(project)) : PermissionsOf(id),
        // A link opens on the desktop this window is on, as from a task's own window (WindowActions).
        OpenLink = (id, uri) => OpenLink(id, uri, Maybe.From(new WindowHandle(shown.EnsureHandle()))),
        ManagerMakesRoom = null,
        SetManagerMakesRoom = null,
        UndockManager = null,
        DockManager = () => ReportOn(shown, DockAssistant(project)),
        // The tasks panel's own watch on the pointer; this window is not the panel.
        PointerLeft = null,
    };

    Result ReportOn(TasksWindow shown, Result result)
    {
        Report(result);
        shown.ShowProblem(result.IsFailure ? result.Error : null);
        return result;
    }

    // Each redraw of the board reaches the undocked windows too, as it does the dock; a renamed project renames its window.
    void RefreshAssistantWindows() => assistantWindows.ToList().ForEach(pair =>
    {
        if (Assistants?.Name(pair.Key) is { } name && pair.Value.Title != name) pair.Value.Title = name;
        pair.Value.Present(lastView ??= View());
    });

    // The undocked windows as they are now, saved (AppState.AssistantWindows): place, workspace, minimized, and open or not.
    // The workspace is a COM call that pumps messages, so every window is asked first and the list is then built and saved
    // in one go from what is open by then. On a workspace the tiler acts on, the place is the grid's and not kept. Nor as
    // the app shuts down (`leaving`): the tiler is gone by then, so a tile could not be told from a place the user chose,
    // and every move has been saved as it ended. A window whose handle is not made yet is not asked.
    void RememberAssistantWindows() => RememberAssistantWindows(leaving: false);

    void RememberAssistantWindows(bool leaving)
    {
        if (shutDown || restoringAssistants) return;
        var read = assistantWindows.ToList().Select(pair => (pair.Key, Hwnd: pair.Value.UndockedHandle)).Where(at => at.Hwnd != 0)
            .ToDictionary(at => at.Key, at => (Workspace: WorkspaceOfWindow?.Invoke(at.Hwnd) ?? Maybe<Guid>.None, Tiled: leaving || OnTiledWorkspace(at.Hwnd)));
        if (shutDown || restoringAssistants) return;
        _ = manager.SaveAssistantWindows(manager.State.AssistantWindows.Select(was =>
        {
            if (!assistantWindows.TryGetValue(was.Project, out var shown)) return was with { Open = false };
            var (workspace, tiled) = read.GetValueOrDefault(was.Project);
            var now = shown.Place();
            return was with
            {
                Open = true,
                Place = tiled && was.Place is not null ? was.Place : now?.Place ?? was.Place,
                Minimized = now?.Minimized ?? was.Minimized,
                Workspace = workspace.HasValue ? workspace.Value : was.Workspace,
            };
        }).ToList());
    }

    // The dock shows another assistant than before: the unsent message in its box is put away under the assistant it was
    // written to, and the new one's, if any, comes back. Kept in the docked window, under the project's id.
    void DraftsFollow(TasksWindow dock)
    {
        var now = Assistants?.Shown() is { HasValue: true } shown ? shown.Value : (Guid?)null;
        if (now is not { } project || dockDraftOf == project) return;
        if (dockDraftOf is { } before) dock.GiveDraft(before, dock.TakeDraft(ManagerSession.PageId));
        dockDraftOf = project;
        if (dock.TakeDraft(project) is { Any: true } kept) dock.GiveDraft(ManagerSession.PageId, kept);
    }

    // The app is going (Shutdown, once the list above is saved).
    void ShutdownAssistantWindows() => assistantWindows.Values.ToList().ForEach(w => w.CloseForGood());
}
