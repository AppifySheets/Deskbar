using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// THE PIPE'S SIDE OF THE PROJECT ASSISTANTS (step 2 of the project assistant design, approved on 2026-12-16; plan
// docs/superpowers/plans/2026-12-16-project-assistants.md). An assistant is the manager machinery limited to one project,
// running in a folder of its own under the manager folder (ManagerSession.AssistantFolderIn), so every rule that already
// asks "is the caller the manager" holds for it. What differs is answered here:
//   * whose record a caller's `task ask`, `task answered` and its hooks read and write: the project's assistant record
//     (AppState.Assistants) for a caller in a project's folder, the single manager's (AppState.Manager) in the root;
//   * `task overview`, read over the project's tasks only for an assistant (TaskProjects.Scope), or for anyone naming one
//     with --project;
//   * `task project-next -`, the project's do-next list the assistant writes for the project's line in the Inbox.
public sealed partial class RemoteControl
{
    // The project a caller in the manager folder speaks for (ManagerSession.ProjectOf); none in the root or outside it,
    // and none for a folder named for a project that no longer exists (see OrphanedAssistant, which refuses that one).
    Maybe<Guid> AssistantOf(string? folder) =>
        ManagerSession.ProjectOf(folder, taskSessions?.ManagerFolder ?? "", LongPath).Bind(id => ProjectById(id).Map(p => p.Id));

    // An assistant whose project was removed while it ran (review of the plan): its folder still names a project id, but
    // no project has it. It must not fall back to the single manager's record and the whole board, as a caller in the
    // root does, so its record-touching forms are refused with this.
    bool OrphanedAssistant(string? folder) =>
        ManagerSession.ProjectOf(folder, taskSessions?.ManagerFolder ?? "", LongPath).Map(id => ProjectById(id).HasNoValue).GetValueOrDefault(false);

    const string OrphanedRefusal = "Your project no longer exists, so there is nothing for you to coordinate. Ask the user.";

    Maybe<TaskProject> ProjectById(Guid id) => manager.State.Projects.TryFirst(p => p.Id == id);

    // A command about one project's assistant, the project named as `project list` names it.
    ControlReply ForProject(string named, Func<Guid, Result> act, Func<string, object> describe) =>
        TaskProjects.Named(manager.State.Projects, named)
            .ToResult($"There is no project named '{named}'. `project list` lists them.")
            .Bind(project => act(project.Id).Map(() => describe(project.Name)))
            .Match(Success, ControlReply.Fail);

    // The record a caller in the manager folder reads: its project's assistant's, or the single manager's in the root.
    ManagerRecord? ManagerRecordOf(Maybe<Guid> assistant) =>
        assistant.HasValue ? manager.State.Assistants?.GetValueOrDefault(assistant.Value) : manager.State.Manager;

    // ...and where it is written back.
    void StoreManagerRecord(Maybe<Guid> assistant, ManagerRecord record)
    {
        if (assistant.HasValue) manager.SetAssistant(assistant.Value, record);
        else manager.SetManagerSession(record);
    }

    // `task overview`: the machine's load and the kept worktrees, then the board's lines, over one project's tasks when a
    // project is given (TaskProjects.Scope), headed by the project's name so the reader knows the list is not everything.
    ControlReply Overview(TaskService service, Maybe<TaskProject> project)
    {
        var board = project.Map(p => TaskProjects.Scope(service.Board, p)).GetValueOrDefault(service.Board);
        var heading = project.Map(p => $"Project {p.Name}: only its tasks are listed.\n").GetValueOrDefault("");
        return Said(MachineLoadLines(service) + "\n" + WorktreeKeptLines() + heading
            + TaskOverview.Text(board, service.Now, id => WorkspaceNameOf(id) ?? "", Busy, t => service.DeliveryOf(t).Shipping, service.StateOf));
    }

    // `task project-next - [--project <name>]` (AppState.ProjectNext): the assistant's own project, where naming another
    // is refused; anyone else must name one. The text is shortened for one block on the project's line
    // (TaskProjects.ProjectNextText); an empty one clears the list, so the line falls back to the one Deskbar computes.
    ControlReply ProjectNextCommand(TaskService service, Maybe<Guid> assistant, string text, Maybe<string> named)
    {
        var project = assistant.HasValue
            ? named.HasValue && TaskProjects.Named(manager.State.Projects, named.Value).Map(p => p.Id != assistant.Value).GetValueOrDefault(true)
                ? Result.Failure<TaskProject>("An assistant writes its own project's do-next list; leave out --project.")
                : ProjectById(assistant.Value).ToResult("Your project no longer exists.")
            : named.ToResult("task project-next needs --project <name>: whose do-next list is it?")
                .Bind(name => TaskProjects.Named(manager.State.Projects, name).ToResult($"There is no project named '{name}'. `project list` lists them."));
        return project
            .Bind(p => manager.SetProjectNext(p.Id, TaskProjects.ProjectNextText(text), service.Now).Map(() => p))
            .Match(p => Success(new { project = p.Name, next = manager.State.ProjectNext?.GetValueOrDefault(p.Id)?.Text }), ControlReply.Fail);
    }
}
