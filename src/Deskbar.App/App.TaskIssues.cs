using System.Windows;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;

namespace Deskbar.App;

// THE TASK ISSUE'S WRITER, WIRED IN (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "Which repository, and
// when the issue is opened" and "Keeping it current"). TaskIssueWriter in Core decides when each task's own GitHub issue
// is opened, edited, closed or reopened; this file hands it what only the app has:
//   - the gh calls, GitHubCli's (Deskbar.Windows), one method group each in the order TaskIssuePorts names them; their
//     signatures match the ports exactly, so no adapter is needed;
//   - a session folder's GitHub origin (GitOrigin.OfFolder), behind the same reachability check the Claude inbox uses, so
//     a UNC path or a drive that is not ready is never touched on the UI thread;
//   - the user's per-owner and per-repository switches (AppState.TaskIssueSwitches, `deskbar task-issues`), read fresh on
//     every tick so a switch counts from the next minute;
//   - the UI scheduler, the click trace, and ClaudeTasksInEffect as the on switch, as the issue watch has them.
// Built always, beside the issue watch and the inbox; with sessions not keeping their tasks a tick asks nothing.
public partial class App
{
    Core.Tasks.TaskIssueWriter? taskIssueWriter;

    // Called once at start-up, right after the Claude inbox is built, on the UI thread. Disposed with the issue watch.
    void StartTaskIssues(WorkspaceManager workspaces, TaskService taskService, System.Reactive.Concurrency.IScheduler uiScheduler) =>
        taskIssueWriter = new Core.Tasks.TaskIssueWriter(taskService,
            new TaskIssuePorts(GitHubCli.Login, GitHubCli.Visibility, GitHubCli.CreateCompanion,
                GitHubCli.CreateIssue, GitHubCli.EditIssue, GitHubCli.SetIssueState,
                GitHubCli.IssuesCreatedBy, GitHubCli.ReadIssue),
            originOf: folder => InboxPlacement.Reachable(folder) ? GitOrigin.OfFolder(folder) : Maybe<string>.None,
            switches: () => workspaces.State.TaskIssueSwitches,
            scheduler: uiScheduler,
            trace: ClickTrace.On ? ClickTrace.Write : null,
            enabled: () => workspaces.State.ClaudeTasksInEffect);

    // THE "START A DESKBAR TASK" BUTTON, WIRED IN (spec "The button"; control command `task new-from`, RemoteControl.Tasks.cs).
    // TaskFromThread in Core opens the task that holds a thread or makes one; this file hands it what only the app has:
    //   - gh's reading of the thread (GitHubCli.Thread), which also learns this PC's gh login for the "assigned to me" test
    //     (learnt once, before the first read, so the very first click already has it for the "assigned to me" test);
    //   - the placement, the same one the inbox uses (InboxPlacement.Place over the workspaces and the board's session folders);
    //   - the task's window, opened from the UI thread when the work completes, and a message box when it fails: the click came
    //     from a browser, so nobody is watching a console.
    Core.Tasks.TaskFromThread? taskFromThread;
    string? ghLogin;

    // Built once at start-up, beside the writer. Not called before the board exists: the command reads taskFromThread when it
    // arrives, and a copy still starting up refuses.
    void StartTaskFromThread(WorkspaceManager workspaces, TaskService taskService) =>
        taskFromThread = new Core.Tasks.TaskFromThread(taskService,
            async link =>
            {
                // Learn the login once, before the first read (the unclaimed test needs it); after that no gh call is spent on it.
                // A failure leaves it unknown, which only means a thread assigned to this login is not recognised as free, and
                // the next click asks again.
                if (ghLogin is null) (await GitHubCli.Login()).Tap(login => ghLogin = login.ToLowerInvariant());
                return await GitHubCli.Thread(link);
            },
            () => ghLogin is { Length: > 0 } login ? login : Maybe<string>.None,
            repo => PlaceThread(workspaces, taskService, repo));

    // `task new-from <url>`: the reply is at once (a control command answers on the UI thread and the read takes a gh call), so
    // the work runs on and its outcome is shown here. The window opens on the UI thread, as `task open` does.
    Result OpenThreadTask(Core.Tasks.IssueLink thread)
    {
        if (taskFromThread is not { } fromThread) return Result.Failure("Deskbar is still starting up");
        _ = ShowThreadTask(fromThread, thread);
        return Result.Success();
    }

    async Task ShowThreadTask(Core.Tasks.TaskFromThread fromThread, Core.Tasks.IssueLink thread)
    {
        // Nobody awaits this (OpenThreadTask has already replied), so an exception must be caught here or the person sees
        // "Opening a task for ..." and then nothing: it is shown like any other failure and written to the click trace.
        try
        {
            var opened = await fromThread.Open(thread);
            // Back on the UI thread whatever context the gh call left us on: the window and the message box belong to it.
            await Dispatcher.InvokeAsync(() => opened
                .Bind(id => tasksBoard?.OpenWindow(id) ?? Result.Failure(Core.Control.RemoteControl.TaskWindowUnavailable))
                .TapError(error => MessageBox.Show(error, "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning)));
        }
        catch (Exception e)
        {
            ClickTrace.Write($"task new-from {thread.Label}: {e}");
            await Dispatcher.InvokeAsync(() => MessageBox.Show($"Could not open a task for {thread.Label}: {e.Message}", "Deskbar", MessageBoxButton.OK, MessageBoxImage.Warning));
        }
    }
}
