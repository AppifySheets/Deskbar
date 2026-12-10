using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;

namespace Deskbar.App;

// THE CLAUDE INBOX, WIRED IN (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
// "The flow" steps 6 to 9; plan docs/superpowers/plans/2026-12-10-pr-comment-inbox.md, Task 4). ClaudeInbox in Core
// decides when to ask GitHub and walks each thread through the take; this file hands it what only the app has:
//   - the gh calls, GitHubCli's (Deskbar.Windows), one delegate each, in the order ClaudeInbox's constructor names them;
//   - this PC's id and name for its claim comments (WorkspaceManager.MachineId, Environment.MachineName);
//   - the team intake setting and the threads left alone after a lost claim, both on AppState (WorkspaceManager.Inbox.cs),
//     read fresh on every call so a change in Manage or through `intake add` counts from the next tick;
//   - where a taken thread goes (InboxPlacement in Core, over the workspaces as the misfiled-task offer sees them and the
//     board's session folders);
//   - the start: a quiet, capped ClaudeTaskActions.Start in the folder the placement found (InboxPlace.Folder, passed
//     through by ClaudeInbox rather than looked up again, so the session runs where the placement said). Quiet, because
//     nobody clicked: no terminal, no setup offer. Capped (clicked: false), because Deskbar started it on its own, so it
//     waits its turn under the session cap, usage pacing and the machine-busy hold like a resume (spec step 8).
// Built always, beside the issue watch; with sessions not keeping their tasks (ClaudeTasksInEffect off) a tick asks nothing.
public partial class App
{
    Core.Tasks.ClaudeInbox? claudeInbox;

    // Called once at start-up, right after the issue watch is built, on the UI thread. claudeActions is built a little
    // later in the same start-up; the inbox's first take needs gh answers first (its calls run on the thread pool and come
    // back through the dispatcher), so by then it is there. If it ever is not, the task is still made and the line in the
    // trace says why nothing started; the person sees the task on their board.
    void StartClaudeInbox(WorkspaceManager workspaces, TaskService taskService, System.Reactive.Concurrency.IScheduler uiScheduler) =>
        claudeInbox = new Core.Tasks.ClaudeInbox(taskService,
            GitHubCli.Assigned, GitHubCli.Intake, GitHubCli.AssignedBy, GitHubCli.Issue, GitHubCli.PostComment,
            GitHubCli.DeleteComment, GitHubCli.AssignSelf, GitHubCli.UnassignSelf, GitHubCli.Login,
            workspaces.MachineId(), Environment.MachineName,
            intakeRepos: () => workspaces.State.TeamIntakeRepos,
            place: repo => InboxPlacement.Place(repo, MoveOfferHomes(workspaces.State.Workspaces), taskService.Board,
                GitOrigin.OfFolder, Directory.Exists),
            leftAlone: () => workspaces.State.InboxLeftAlone.ToHashSet(StringComparer.Ordinal),
            leaveAlone: workspaces.LeaveInboxThreadAlone,
            start: StartInboxTask,
            scheduler: uiScheduler,
            trace: ClickTrace.On ? ClickTrace.Write : null,
            enabled: () => workspaces.State.ClaudeTasksInEffect);

    // The capped, quiet start of a task the inbox made (see above). A refusal (the feature off since, the task closed in
    // the meantime, a batch subtask) or a missing claudeActions is traced, never shown: nobody clicked anything.
    void StartInboxTask(TaskItem task, string folder) =>
        (claudeActions?.Start(task, folder, quiet: true, clicked: false) ?? Result.Failure("Deskbar is still starting up"))
            .TapError(error => ClickTrace.Write($"claude inbox: task {task.Id:N} not started in {folder}: {error}"));
}
