using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// PROJECTS, pure (step 1 of the project assistant design, approved on 2026-12-16 on the "per-repo tasks" parent task).
// Petre: "i want an assistant per project, not repo. so gepha would get one and it would include all repos under gepha",
// "eurocredit would be another", "instead of having to have the tasks randomly scattered in the inbox, those manager
// sessions would tell me what i need to do", "i want to manage my attention better".
//
// WHAT A PROJECT IS: one of the bar's GROUPS (Domain/Group.cs), seen from the Inbox. Its id is the group's id, its name the
// group's name, its workspaces the group's members in the bar's order, and the projects come in the order the groups sit
// on the bar (FromGroups). A task belongs to the project whose group holds its workspace (TaskItem.WorkspaceId); a
// workspace is in one group at most, so a task is never counted twice. A workspace in no group stays as it was before
// projects: its block keeps its place in the Inbox.
//
// WHY THE BAR'S GROUPS (Deskbar task 715d31b6, 2026-12-20, Petre: "GPH is the project that needs the snooze and other
// goodies; projects in the settings is not needed, just use the workspace groups"). Projects started as a list of their
// own in Settings (2026-12-16), on the argument that a project is about attention and a group about the bar's layout, so
// the two should not move each other. In practice the list was a second copy of the groups to keep in step: GPH, already
// a group on the bar, never got a line to snooze until it was also typed into Settings. So the groups ARE the projects
// now, and Settings' Projects block and the pipe's `project set/remove/rename/suggest` are gone: to make, rename or
// change a project, change the group on the bar.
//
// THE OLD LIST is still read once from an older state.json (AppState.LegacyProjects) so what hung off a project id moves
// to its group: open in the Inbox, its snooze, its assistant's record and do-next list (AppState.ProjectsOntoGroups,
// matched by MatchGroup). A project with no group to match is dropped with what hung off it.
public static class TaskProjects
{
    /// <summary>The project with this name (case ignored, trimmed) or this id, none when there is no such project.</summary>
    public static Maybe<TaskProject> Named(IReadOnlyList<TaskProject> projects, string nameOrId) =>
        projects.TryFirst(p => string.Equals(p.Name, nameOrId.Trim(), StringComparison.OrdinalIgnoreCase)
            || (Guid.TryParse(nameOrId, out var id) && p.Id == id));

    /// <summary>
    /// The projects: one per group on the bar that has at least one member, in the order the groups sit on the bar (the
    /// first member's place in <paramref name="workspaces"/>, which is the bar's order), each holding its members in that
    /// order. A group with no members is no project: it has no tasks to hold.
    /// </summary>
    public static IReadOnlyList<TaskProject> FromGroups(IReadOnlyList<Workspace> workspaces, IReadOnlyList<Group> groups) =>
        workspaces
            .Where(w => w.GroupId.HasValue)
            .GroupBy(w => w.GroupId!.Value)
            .Select(members => groups.TryFirst(g => g.Id == members.Key)
                .Map(g => new TaskProject(g.Id, g.Name, members.Select(w => w.Id).ToArray())))
            .Where(p => p.HasValue)
            .Select(p => p.Value)
            .ToArray();

    /// <summary>
    /// The group an old project (from the Settings list, AppState.LegacyProjects) becomes: the group of the same name (case
    /// ignored), else the group holding the most of its workspaces, the earlier on the bar on a tie; none when no group
    /// holds any of them. <paramref name="groups"/> is FromGroups' list.
    /// </summary>
    public static Maybe<Guid> MatchGroup(TaskProject legacy, IReadOnlyList<TaskProject> groups) =>
        Named(groups, legacy.Name)
            .Map(g => g.Id)
            .Or(() => groups
                .Select(g => (g.Id, Shared: g.Workspaces.Count(legacy.Workspaces.Contains)))
                .Where(x => x.Shared > 0)
                .OrderByDescending(x => x.Shared)
                .Select(x => x.Id)
                .TryFirst());

    /// <summary>The project a workspace is in, by id; none for a workspace in no project.</summary>
    public static Func<Guid, Maybe<Guid>> ProjectOf(IReadOnlyList<TaskProject> projects)
    {
        // A workspace is in one group at most, so in one project; DistinctBy only guards a hand-edited state.json.
        var map = projects.SelectMany(p => p.Workspaces.Select(w => (w, p.Id))).DistinctBy(x => x.w).ToDictionary(x => x.w, x => x.Id);
        return workspace => map.TryGetValue(workspace, out var project) ? project : Maybe<Guid>.None;
    }

    /// <summary>
    /// The board limited to one project (step 2, the project assistants): the tasks filed under one of the project's
    /// workspaces. What an assistant's `task overview`, its wakes and the inspector's share for it read. A subtask whose
    /// parent is in another project stays (TaskOverview then shows it at the top level, as it does for any lone subtask).
    /// </summary>
    public static TaskBoard Scope(TaskBoard board, TaskProject project) =>
        new(board.Tasks.Where(t => t.WorkspaceId.Map(project.Workspaces.Contains).GetValueOrDefault(false)).ToArray());

    /// <summary>The most characters `task project-next` keeps: a short list for one line of the Inbox, not a report.</summary>
    public const int ProjectNextLimit = 300;

    /// <summary>
    /// The do-next text as stored: trimmed, its lines joined with " / " (the project line draws one block of text) and cut
    /// at <see cref="ProjectNextLimit"/> with an ellipsis.
    /// </summary>
    public static string ProjectNextText(string text)
    {
        var joined = string.Join(" / ", text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0));
        return joined.Length <= ProjectNextLimit ? joined : joined[..(ProjectNextLimit - 1)].TrimEnd() + "\u2026";
    }
}

/// <summary>
/// A project (TaskProjects): one of the bar's groups, as the Inbox sees it: the group's id and name and its members, by
/// id. Worked out from the groups each time (AppState.Projects); the old list from Settings is only read to migrate it.
/// </summary>
public sealed record TaskProject(Guid Id, string Name, IReadOnlyList<Guid> Workspaces);

/// <summary>
/// A project's do-next list as its assistant last wrote it with `task project-next -` (AppState.ProjectNext): the text,
/// already shortened (TaskProjects.ProjectNextText), and when it was written, for its age on the project's line.
/// </summary>
public sealed record ProjectNext(string Text, DateTimeOffset At);
