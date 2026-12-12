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
}
