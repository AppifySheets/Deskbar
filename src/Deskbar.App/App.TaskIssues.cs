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
    Core.Tasks.PullRequestButtons? pullRequestButtons;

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
            repo => PlaceThread(workspaces, taskService, repo),
            personNames);

    // `task new-from <url>`: the reply is at once (a control command answers on the UI thread and the read takes a gh call), so
    // the work runs on and its outcome is shown here. The window opens on the UI thread, as `task open` does.
    Result OpenThreadTask(Core.Tasks.IssueLink thread)
    {
        // The link client reads this answer and asks again until the maker is built (TaskLinkCommandLine.Settled).
        if (taskFromThread is not { } fromThread) return Result.Failure(Core.Control.RemoteControl.StillStartingUp);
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
            // The task may be made before the task windows exist (a click that arrived while Deskbar was starting): wait for
            // them, so the person gets the task's window rather than "Task windows are not available" for a task that was made.
            await TasksBoardReady();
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

    // WAITING FOR THE TASK WINDOWS (final review of PR 2, M5). tasksBoard is built late in OnStartup, after the button's
    // task maker, and only where the bar exists (not in compatibility mode). The App's own mark for "start-up is over" is
    // startupFinished, set at ApplicationIdle once OnStartup has run (see its comment), so this waits, polling every 250 ms
    // on the UI thread, until the board exists or start-up is over, bounded by 30 seconds like the link client's own wait.
    // A board still missing after that is a copy without task windows, and the caller says so as before.
    async Task TasksBoardReady()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (await Dispatcher.InvokeAsync(() => tasksBoard is null && !startupFinished) && waited.Elapsed < TimeSpan.FromSeconds(30))
            await Task.Delay(250);
    }

    // THE BUTTON ATOP A RECORDED PULL REQUEST (spec "The button"; PullRequestButtons in Core). Built beside the writer.
    // gh's reads and its edit run on the thread pool (the `background` scheduler), the login is the one the thread button
    // learnt (ghLogin, so only pull requests this login opened are touched, never a colleague's), and nothing is
    // marshalled to the board. ghLogin may still be unknown early on; the button then leaves the pull request alone and
    // traces it, and it is learnt first here to make that rare.
    void StartPullRequestButtons(System.Reactive.Concurrency.IScheduler uiScheduler) =>
        pullRequestButtons = new Core.Tasks.PullRequestButtons(
            GitHubCli.ReadBody, GitHubCli.EditBody,
            () => ghLogin is { Length: > 0 } login ? login : Maybe<string>.None,
            uiScheduler, System.Reactive.Concurrency.TaskPoolScheduler.Default,
            ClickTrace.On ? ClickTrace.Write : null);

    // Called by the control pipe for each pull request newly put on a task (RemoteControl's pullRequestRecorded). Learns the
    // login first when it is not known yet (a gh call, off the UI thread inside the button), and links the task's own
    // Briefing issue beside the button only when it lives in the pull request's own repository: an issue in a private
    // companion would show the companion's name in a public pull request (spec "The button").
    void PullRequestRecorded(Core.Tasks.IssueLink pullRequest, Guid taskId)
    {
        if (pullRequestButtons is not { } buttons) return;
        var briefing = tasks?.Board.Tasks.FirstOrDefault(t => t.Id == taskId)?.Issues
            .Where(i => i.Side == Core.Tasks.IssueSide.Briefing)
            .Select(i => Maybe.From(i.Link))
            .FirstOrDefault(Maybe<Core.Tasks.IssueLink>.None) ?? Maybe<Core.Tasks.IssueLink>.None;
        // The same-repository rule lives in Core (PullRequestButtons.TaskIssueFor), where it is tested.
        var issue = Core.Tasks.PullRequestButtons.TaskIssueFor(pullRequest, briefing);
        // The task's own link goes on the button's line too (task 137c3233): many sessions leave it out of the
        // description, and without it nothing on the pull request leads back to the task.
        _ = LearnLoginThen(() => buttons.Recorded(pullRequest, issue, taskId));
    }

    async Task LearnLoginThen(Action then)
    {
        try
        {
            if (ghLogin is null) (await GitHubCli.Login()).Tap(login => ghLogin = login.ToLowerInvariant());
        }
        catch (Exception e)
        {
            ClickTrace.Write($"pull request button: could not learn the gh login: {e.Message}");
        }
        // `then` runs unobserved (the caller discards this Task), so a throw is traced here rather than lost.
        try { then(); }
        catch (Exception e)
        {
            ClickTrace.Write($"pull request button: {e}");
        }
    }
}
