using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using WindowHandle = Deskbar.Core.Domain.WindowHandle;

namespace Deskbar.App;

// THE PROJECT ASSISTANTS IN THE APP (step 2 of the project assistant design, approved on 2026-12-16; plan
// docs/superpowers/plans/2026-12-16-project-assistants.md). The single manager is retired: each project
// (AppState.Projects, which since Deskbar task 715d31b6 are the bar's groups) gets its own assistant, a ManagerActions
// built for that project, kept in step with the list on every state change (a group made on the bar gets one, a group
// removed or emptied has its instance disposed; its record stays in AppState.Assistants under the group's id, read again
// if the group comes back). They sleep: each wakes itself only when its project's tasks newly need the user
// (ManagerActions.AssistantTick), or when he writes to it from its page or the project line's actions.
//
// UNDOCKED (Deskbar task 1aae707f): an assistant can have a window of its own beside the dock, any number at once
// (TasksBoard.Assistants.cs). Those windows name their assistant in every call (AssistantSeams, SeamsForBoard).
//
// THE ONE SHOWN: the manager page and its dock show one assistant at a time, the one last opened there from a project's line
// (shownAssistant). Every seam that used to name "the manager" (the page's send, Compact, Clear, Inspect and Claude
// buttons, the pipe's `task manager`, the page's chat and messages) goes to that one. A project's line shows its own
// assistant's question and answer whatever is shown (TasksBoard.Inbox).
//
// RETIRING THE SINGLE MANAGER: its job, if one still runs in the manager folder itself, is stopped once at start
// (RetireManager), so yesterday's manager does not stay on the phone and keep writing AppState.Manager.
public partial class App
{
    // The assistants by project id, and how one is made (wired with the rest of the Claude machinery). UI thread only.
    readonly Dictionary<Guid, ManagerActions> assistants = [];
    Func<Guid, ManagerActions>? makeAssistant;
    IDisposable? assistantsFollow;

    // The assistant whose page is open, or was last opened (see the header).
    Maybe<Guid> shownAssistant;

    // The shown assistant, when there is one and its project still exists.
    ManagerActions? ShownAssistant => shownAssistant.HasValue && assistants.TryGetValue(shownAssistant.Value, out var shown) ? shown : null;

    // The shown assistant's day record, for the page.
    ManagerRecord? ShownAssistantRecord =>
        shownAssistant.HasValue ? manager?.State.Assistants?.GetValueOrDefault(shownAssistant.Value) : null;

    const string NoAssistantShown = "Open a project's assistant from its line at the top of the Inbox first.";

    // Builds the assistants for the projects there are and follows the list from then on.
    void StartAssistants(Func<Guid, ManagerActions> make)
    {
        makeAssistant = make;
        SyncAssistants();
        // State changes can come from the pipe's thread; the instances live on the UI thread.
        assistantsFollow = manager?.StateChanged.Subscribe(_ => Dispatcher.BeginInvoke(SyncAssistants));
    }

    // One instance per project, no more: new projects get one, removed ones are disposed.
    void SyncAssistants()
    {
        if (manager is null || makeAssistant is null) return;
        var ids = manager.State.Projects.Select(p => p.Id).ToHashSet();
        assistants.Keys.Where(id => !ids.Contains(id)).ToList().ForEach(id =>
        {
            assistants[id].Dispose();
            assistants.Remove(id);
        });
        ids.Where(id => !assistants.ContainsKey(id)).ToList().ForEach(id => assistants[id] = makeAssistant(id));
        if (shownAssistant.HasValue && !ids.Contains(shownAssistant.Value)) shownAssistant = Maybe<Guid>.None;
        tasksBoard?.KeepAssistantWindows(ids);
    }

    // One assistant by its project, or the refusal its page shows when there is none.
    Result WithAssistant(Guid project, Func<ManagerActions, Result> act) =>
        assistants.TryGetValue(project, out var assistant) ? act(assistant) : Result.Failure(ClaudeActionsNotReady);

    // What the board's undocked windows reach their assistants through. Each is read when it is used, since the windows a
    // start reopens can be there before the assistants are.
    AssistantSeams SeamsForBoard(Core.WorkspaceManager owner) => new()
    {
        Shown = () => shownAssistant,
        Show = project => shownAssistant = project,
        Name = project => owner.State.Projects.FirstOrDefault(p => p.Id == project) is { } found ? $"{found.Name} assistant" : null,
        Record = project => owner.State.Assistants?.GetValueOrDefault(project),
        Pending = project => assistants.TryGetValue(project, out var assistant) ? assistant.PendingPosts : [],
        Chat = AssistantChatSource,
        Send = (project, text, task) => WithAssistant(project, a => a.Send(text, task)),
        Terminal = project => WithAssistant(project, a => a.Open()),
        Compact = project => WithAssistant(project, a => a.Compact()),
        Clear = project => WithAssistant(project, a => a.Clear()),
        Inspect = project => WithAssistant(project, a => a.Inspect()),
        Run = RunOnAssistant,
        // As a click that opens it does (ManagerActions.Open): what a wake brought and its answer are read; a question stays.
        Seen = project =>
        {
            if (owner.State.Assistants?.GetValueOrDefault(project) is { Unread: true } unread)
                owner.SetAssistant(project, unread with { Unread = false });
            ManagerQuestion.Seen(Maybe.From(owner.State.Assistants?.GetValueOrDefault(project)))
                .Tap(record => owner.SetAssistant(project, record));
        },
    };

    void DisposeAssistants()
    {
        assistantsFollow?.Dispose();
        assistants.Values.ToList().ForEach(a => a.Dispose());
        assistants.Clear();
    }

    /// <summary>
    /// A project's assistant opened from its line: its page in the manager's dock, or its own window while it is undocked
    /// (Deskbar task 1aae707f), and today's assistant made sure of
    /// without a window (Open with attach false: attached to, resumed, started or claimed, as the Manager button did).
    /// </summary>
    Result OpenAssistant(Guid project)
    {
        if (!assistants.TryGetValue(project, out var assistant)) return Result.Failure(ClaudeActionsNotReady);
        if (tasksBoard?.ShowUndocked(project) == true)
        {
            // The dock keeps the assistant it shows. With the dock closed, `task manager compact` and its like mean this one.
            if (!tasksBoard.ManagerDockOpen) shownAssistant = project;
        }
        else
        {
            // The dock may hold a voice note recorded for the assistant it shows, which must not end up in this one's box.
            if (tasksBoard?.DockIsFreeFor(project) is { IsFailure: true } busy) return busy;
            shownAssistant = project;
            tasksBoard?.ShowManager();
        }
        return assistant.Open(attach: false);
    }

    /// <summary>
    /// "What else do I need to do here" on a project's line: the question goes to the project's assistant as the user's
    /// message (it wakes or starts it), and its answer's first line shows on the project's line when its turn ends
    /// (ManagerQuestion.AfterStop). The page is not opened: the answer comes to the line.
    /// </summary>
    Result AskAssistant(Guid project) =>
        assistants.TryGetValue(project, out var assistant)
            ? assistant.Send(WhatElseMessage, Maybe<TaskItem>.None)
            : Result.Failure(ClaudeActionsNotReady);

    /// <summary>
    /// Deskbar task e9aff00f: the project line's Merge loop. The project's assistant opens (OpenAssistant) with Deskbar's
    /// card on its page: MergeLoop.Message over the repositories the project owns (its tasks have the most pull requests in), written here
    /// with no model turn (ManagerActions.Post), its bash block drawn with Run here alone (TasksWindow.RunnerOf).
    /// </summary>
    Result MergeLoop(Guid project)
    {
        if (!assistants.TryGetValue(project, out var assistant) || tasks is not { } service || manager is null)
            return Result.Failure(ClaudeActionsNotReady);
        if (manager.State.Projects.FirstOrDefault(p => p.Id == project) is not { } found) return Result.Failure("That project is gone.");
        // Only the repositories this project owns (Deskbar task 20813a7f): one its tasks merely visited stays with the
        // project that works in it, so the iam.ge loop no longer merges Deskbar's pull requests.
        var repositories = Core.Tasks.MergeLoop.Repositories(service.Board, manager.State.Projects, found);
        if (repositories.Count == 0) return Result.Failure(Core.Tasks.MergeLoop.NoRepositories(found.Name));
        // The card first, so the page OpenAssistant shows already has it.
        return assistant.Post(Core.Tasks.MergeLoop.Message(found.Name, repositories)).Bind(() => OpenAssistant(project));
    }

    /// <summary>
    /// Deskbar task e9aff00f: Run here on the assistant's page. The command runs headless in the shown assistant's folder,
    /// its output on the page (ClaudeTaskActions.RunOnPage), and when it ends the reply goes to THAT assistant (the one
    /// shown at the click, even if another is shown by then), with MergeLoop.HandOff naming, for each pull request that
    /// failed, the task that owns it, so the assistant hands it there.
    /// </summary>
    Result RunOnAssistant(Core.Tasks.CommandToRun run) =>
        shownAssistant.HasValue ? RunOnAssistant(shownAssistant.Value, run) : Result.Failure(NoAssistantShown);

    // The same for one assistant, its output under its project's id, where that assistant's page looks for it.
    Result RunOnAssistant(Guid project, Core.Tasks.CommandToRun run)
    {
        if (!assistants.TryGetValue(project, out var assistant) || claudeActions is not { } actions) return Result.Failure(ClaudeActionsNotReady);
        actions.RunOnPage(project, assistant.Folder, run)
            .ObserveOn(new System.Windows.Threading.DispatcherSynchronizationContext(Dispatcher))
            .Subscribe(
                reply =>
                {
                    var owners = tasks is { } service ? service.Board.Tasks : [];
                    var handOff = Core.Tasks.MergeLoop.HandOff(reply, owners);
                    assistant.Send(handOff.Length == 0 ? reply : $"{reply}\n\n{handOff}", Maybe<TaskItem>.None, fromDeskbar: true)
                        .TapError(e => ClickTrace.Write($"assistant run: the reply did not reach the assistant: {e}"));
                },
                e => ClickTrace.Write($"assistant run ended without a reply: {e.Message}"));
        return Result.Success();
    }

    /// <summary>The words the project line's "What else do I need to do here" sends.</summary>
    public const string WhatElseMessage = "What else do I need to do here? Update the do-next list with task project-next -, then answer in one line.";

    // The window an assistant's answer is read in: its terminal in front marks its answer seen, as the manager's did.
    void AssistantWindowInFront(WindowHandle window)
    {
        if (manager is null) return;
        var known = manager.KnownWindows.FirstOrDefault(w => w.Handle == window);
        if (known is null) return;
        assistants.Values
            .Where(a => a.IsOwnWindow(known.ProcessPath, known.Title))
            .Select(a => a.Project).Where(p => p.HasValue).Select(p => p.Value).ToList()
            .ForEach(project => ManagerQuestion.Seen(Maybe.From(manager.State.Assistants?.GetValueOrDefault(project)))
                .Tap(record => manager.SetAssistant(project, record)));
    }

    // Whether that project's assistant's terminal is the foreground window (the Stop hook's "in front": an answer read
    // there is not left unread on the line).
    bool AssistantInFront(Maybe<Guid> project, IntPtr foreground) =>
        project.HasValue && assistants.TryGetValue(project.Value, out var assistant)
        && manager?.KnownWindows.FirstOrDefault(w => w.Handle.Value == foreground) is { } window
        && assistant.IsOwnWindow(window.ProcessPath, window.Title);

    // The tasks whose sessions wait on a permission question (PermissionDesk), for the assistants' wakes.
    IReadOnlyCollection<Guid> TasksAskingPermission() =>
        tasks is { } service
            ? service.Board.Tasks.Where(t => t.IsOpen && PermissionDesk.OfTask(service.Board, t.Id).Count > 0).Select(t => t.Id).ToList()
            : [];

    // The single manager's job stopped once (see the header): any session listed in the manager folder ITSELF, not in an
    // assistant's folder under it. Traced, never told: nobody asked for it, and a failure leaves only an idle session.
    async void RetireManager()
    {
        if (claudeSessions is not { } sessions) return;
        var root = ManagerSession.FolderIn(AppPaths.NewStateDir);
        var listed = await sessions.ListNow();
        if (listed.IsFailure) return;
        var managers = listed.Value
            .Where(agent => ManagerSession.IsManager(agent.Folder, root, Deskbar.Windows.Control.LongPath.Of)
                && ManagerSession.ProjectOf(agent.Folder, root, Deskbar.Windows.Control.LongPath.Of).HasNoValue)
            .ToList();
        foreach (var agent in managers)
        {
            var stopped = await sessions.StopNow(agent.ShortId.GetValueOrDefault(agent.SessionId[..Math.Min(8, agent.SessionId.Length)]));
            if (ClickTrace.On) ClickTrace.Write($"assistants: the single manager {agent.SessionId} {(stopped.IsSuccess ? "stopped" : $"not stopped: {stopped.Error}")}");
        }
    }
}
