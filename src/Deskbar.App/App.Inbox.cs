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

    // People's GitHub profile names (Deskbar task a9ade916), one cache for the inbox's takes and the Start a Deskbar task
    // button's (App.TaskIssues.cs), so a colleague's name is asked for once per run of the app.
    readonly Core.Tasks.PersonNames personNames = new(GitHubCli.NameOf);

    // Called once at start-up, right after the issue watch is built, on the UI thread. claudeActions is built a little
    // later in the same start-up, but the inbox queues its first look AFTER start-up (on the scheduler, behind the code
    // that is still running here), so there is no race with claudeActions: it is set before any take can run. Should it
    // ever be missing anyway, the task is still made and the trace says why nothing started. A refused start (see
    // StartInboxTask) leaves the task on the board for the person; nothing retries it.
    void StartClaudeInbox(WorkspaceManager workspaces, TaskService taskService, System.Reactive.Concurrency.IScheduler uiScheduler) =>
        claudeInbox = new Core.Tasks.ClaudeInbox(taskService,
            GitHubCli.Assigned, GitHubCli.Intake, GitHubCli.AssignedBy, GitHubCli.Issue, GitHubCli.PostComment,
            GitHubCli.DeleteComment, GitHubCli.AssignSelf, GitHubCli.UnassignSelf, GitHubCli.Login,
            workspaces.MachineId(), Environment.MachineName,
            intakeRepos: () => workspaces.State.TeamIntakeRepos,
            place: repo => PlaceThread(workspaces, taskService, repo),
            leftAlone: () => workspaces.State.InboxLeftAlone.ToHashSet(StringComparer.Ordinal),
            leaveAlone: workspaces.LeaveInboxThreadAlone,
            start: StartInboxTask,
            scheduler: uiScheduler,
            trace: ClickTrace.On ? ClickTrace.Write : null,
            // Off on a PC that runs sessions for another one with a client paired (AppState.ClaudeInboxInEffect says why):
            // the client takes. The paired clients are read only while the role is on, so a PC that serves nobody never
            // touches the link's secrets here.
            enabled: () => workspaces.State.ClaudeInboxInEffect(workspaces.State.RemoteServer && ServesAClient()),
            // Start's claim on a click-made task reads the thread again first (labels, assignees), with the same gh read
            // the Start a Deskbar task button uses (task issue spec, "The button" step 4; ClaudeInbox.ClaimForStart).
            read: GitHubCli.Thread,
            names: personNames);

    // Whether this PC, as a server, has a client paired: the link's stored client keys (the same store and folder the link
    // host is built with in App.xaml.cs, read the way LinkServer.Start reads them). Read on each inbox tick, once a minute,
    // so pairing or unpairing a client takes effect without a restart. A missing or undecryptable file reads as nobody
    // paired (ClientKeys.From), which keeps the inbox on: then this PC is the only one that could take a thread. A file
    // that cannot be READ right now (DpapiSecretStore.Load throws on a sharing violation or a permission error) counts as
    // paired, so that tick takes nothing; the next minute asks again. It must not throw here: this runs on the UI thread.
    static bool ServesAClient()
    {
        try
        {
            return Core.Remote.ClientKeys.From(new Remote.DpapiSecretStore(Path.Combine(AppPaths.NewStateDir, "remote"))).Clients.Count > 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            ClickTrace.Write($"claude inbox: the paired clients could not be read, this tick takes nothing: {e.Message}");
            return true;
        }
    }

    // Where a thread of a repository goes, for the inbox and for the "Start a Deskbar task" button alike (one helper, so the two
    // cannot drift): InboxPlacement over the workspaces as the misfiled-task offer sees them and the board's session folders.
    // Reachable first: a UNC path or a drive that is not ready is never touched on the UI thread.
    InboxPlace PlaceThread(WorkspaceManager workspaces, TaskService taskService, string repo) =>
        InboxPlacement.Place(repo, MoveOfferHomes(workspaces.State.Workspaces), taskService.Board,
            folder => InboxPlacement.Reachable(folder) ? GitOrigin.OfFolder(folder) : Maybe<string>.None,
            folder => InboxPlacement.Reachable(folder) && Directory.Exists(folder));

    // The capped, quiet start of a task the inbox made (see above). A refusal (the feature off since, the task closed in
    // the meantime, a batch subtask) or a missing claudeActions is traced, never shown: nobody clicked anything.
    void StartInboxTask(TaskItem task, string folder) =>
        (claudeActions?.Start(task, folder, quiet: true, clicked: false) ?? Result.Failure("Deskbar is still starting up"))
            .TapError(error => ClickTrace.Write($"claude inbox: task {task.Id:N} not started in {folder}: {error}"));
}
