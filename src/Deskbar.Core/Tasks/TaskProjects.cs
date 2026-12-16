using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// PROJECTS, pure (step 1 of the project assistant design, approved on 2026-12-16 on the "per-repo tasks" parent task).
// Petre: "i want an assistant per project, not repo. so gepha would get one and it would include all repos under gepha",
// "eurocredit would be another", "instead of having to have the tasks randomly scattered in the inbox, those manager
// sessions would tell me what i need to do", "i want to manage my attention better".
//
// WHAT A PROJECT IS: a name and a set of the bar's workspaces, the ones tasks are filed under (TaskItem.WorkspaceId). A task
// belongs to the project that holds its workspace; a workspace is in one project at most, so a task is never counted twice.
// A workspace in no project stays as it is today: its block keeps its place in the Inbox, under its bar group if any.
// The order of the list is the order of the projects' lines at the top of the Inbox.
//
// WHY NOT THE BAR'S GROUPS: a group is the bar's layout (one colour, one bracket, its members next to each other on the
// bar); a project is about attention, and the first guess (Infra: contabo, freight, Rustdesk; Personal: Personal, LLC,
// Meta, Corne, dating) does not follow the bar's rows. Tying one to the other would make a change to either move the other.
//
// KEPT BY WORKSPACE ID, NOT NAME, so renaming a workspace keeps it in its project. The pipe and Settings take names and
// resolve them (RemoteControl.Projects.cs). NOTHING IS SEEDED: the user's first guess (Suggested) is only ever applied when
// he asks for it (Settings' "Add the suggested projects", `deskbar.cmd project suggest --apply`).
public static class TaskProjects
{
    /// <summary>
    /// The projects offered on first use, as the user named them on the design (2026-12-16): each project's name and the
    /// names of its workspaces. Only applied when asked (see the header); a workspace the bar does not have is skipped.
    /// </summary>
    public static readonly IReadOnlyList<(string Name, IReadOnlyList<string> Workspaces)> Suggested =
    [
        ("Gepha", ["GPH", "ecom", "ecom-briefs"]),
        ("EuroCredit", ["Services"]),
        ("iam.ge", ["iam.ge"]),
        ("Deskbar", ["Deskbar"]),
        ("Infra", ["contabo", "freight", "Rustdesk"]),
        ("Personal", ["Personal", "LLC", "Meta", "Corne", "dating"]),
    ];

    /// <summary>The project with this name (case ignored, trimmed) or this id, none when there is no such project.</summary>
    public static Maybe<TaskProject> Named(IReadOnlyList<TaskProject> projects, string nameOrId) =>
        projects.TryFirst(p => string.Equals(p.Name, nameOrId.Trim(), StringComparison.OrdinalIgnoreCase)
            || (Guid.TryParse(nameOrId, out var id) && p.Id == id));

    /// <summary>
    /// The projects with <paramref name="name"/> holding exactly <paramref name="workspaces"/>: an existing project of that
    /// name keeps its id and place and has its workspaces replaced; a new one goes last. A workspace can be in one project
    /// only, so each of them leaves any other project it was in, and a project that this leaves with no workspace is
    /// removed. Fails on an empty name or no workspace (`project remove` removes one).
    /// </summary>
    public static Result<IReadOnlyList<TaskProject>> Set(IReadOnlyList<TaskProject> projects, string name, IReadOnlyList<Guid> workspaces, Func<Guid> newId)
    {
        var trimmed = name.Trim();
        if (trimmed.Length == 0) return Result.Failure<IReadOnlyList<TaskProject>>("A project needs a name.");
        var members = workspaces.Distinct().ToArray();
        if (members.Length == 0) return Result.Failure<IReadOnlyList<TaskProject>>($"Project '{trimmed}' needs at least one workspace; `project remove` removes a project.");
        var existing = Named(projects, trimmed);
        // The project itself: its old id and place when it exists (its name as now typed), a new one last otherwise.
        var updated = existing.Map(p => p with { Name = trimmed, Workspaces = members }).GetValueOrDefault(new TaskProject(newId(), trimmed, members));
        var others = projects
            .Select(p => existing.HasValue && p.Id == existing.Value.Id ? updated : p with { Workspaces = p.Workspaces.Except(members).ToArray() })
            .Where(p => p.Workspaces.Count > 0)
            .ToList();
        IReadOnlyList<TaskProject> result = existing.HasValue ? others : [.. others, updated];
        return Result.Success(result);
    }

    /// <summary>The projects without the one named; fails when there is none of that name.</summary>
    public static Result<IReadOnlyList<TaskProject>> Remove(IReadOnlyList<TaskProject> projects, string name) =>
        Named(projects, name).ToResult(NoSuch(projects, name))
            .Map(found => (IReadOnlyList<TaskProject>)projects.Where(p => p.Id != found.Id).ToArray());

    /// <summary>The projects with the one named renamed; fails on an empty name or a name another project has.</summary>
    public static Result<IReadOnlyList<TaskProject>> Rename(IReadOnlyList<TaskProject> projects, string name, string newName) =>
        Named(projects, name).ToResult(NoSuch(projects, name))
            .Ensure(_ => newName.Trim().Length > 0, "A project needs a name.")
            .Ensure(found => Named(projects, newName).Map(other => other.Id == found.Id).GetValueOrDefault(true),
                $"There is already a project named '{newName.Trim()}'.")
            .Map(found => (IReadOnlyList<TaskProject>)projects.Select(p => p.Id == found.Id ? p with { Name = newName.Trim() } : p).ToArray());

    /// <summary>The project a workspace is in, by id; none for a workspace in no project.</summary>
    public static Func<Guid, Maybe<Guid>> ProjectOf(IReadOnlyList<TaskProject> projects)
    {
        // First project wins, though Set never lets a workspace be in two; a hand-edited state.json could.
        var map = projects.SelectMany(p => p.Workspaces.Select(w => (w, p.Id))).DistinctBy(x => x.w).ToDictionary(x => x.w, x => x.Id);
        return workspace => map.TryGetValue(workspace, out var project) ? project : Maybe<Guid>.None;
    }

    /// <summary>
    /// The suggested projects (<see cref="Suggested"/>) as they would be added to <paramref name="projects"/>: each with the
    /// workspaces the bar has (resolved by <paramref name="workspaceNamed"/>) and is not already in a project, and the names
    /// it could not take, with why. A project whose name exists already, or that would get no workspace, is left out of
    /// <see cref="ProjectSuggestion.Adds"/>.
    /// </summary>
    public static IReadOnlyList<ProjectSuggestion> Suggest(IReadOnlyList<TaskProject> projects, Func<string, Maybe<Guid>> workspaceNamed)
    {
        var taken = projects.SelectMany(p => p.Workspaces).ToHashSet();
        return Suggested.Select(s =>
        {
            var resolved = s.Workspaces.Select(name => (name, id: workspaceNamed(name))).ToArray();
            var found = resolved.Where(r => r.id.HasValue && !taken.Contains(r.id.Value)).Select(r => r.id.Value).Distinct().ToArray();
            var skipped = resolved.Where(r => r.id.HasValue == false).Select(r => $"{r.name} (no such workspace)")
                .Concat(resolved.Where(r => r.id.HasValue && taken.Contains(r.id.Value)).Select(r => $"{r.name} (already in a project)"))
                .ToArray();
            var exists = Named(projects, s.Name).HasValue;
            return new ProjectSuggestion(s.Name, found, skipped, !exists && found.Length > 0);
        }).ToArray();
    }

    /// <summary><paramref name="projects"/> with every suggestion that <see cref="ProjectSuggestion.Adds"/> added, last, in order.</summary>
    public static IReadOnlyList<TaskProject> WithSuggested(IReadOnlyList<TaskProject> projects, IReadOnlyList<ProjectSuggestion> suggestions, Func<Guid> newId) =>
        [.. projects, .. suggestions.Where(s => s.Adds).Select(s => new TaskProject(newId(), s.Name, s.Workspaces))];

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

    static string NoSuch(IReadOnlyList<TaskProject> projects, string name) =>
        projects.Count == 0
            ? $"There is no project named '{name}'; there are no projects yet. `project set <name> <workspace>...` makes one."
            : $"There is no project named '{name}'. The projects are: {string.Join(", ", projects.Select(p => p.Name))}.";
}

/// <summary>
/// A project (TaskProjects): its id, its name and the bar's workspaces it holds, by id. Kept in AppState.Projects, in the
/// order its line is drawn at the top of the Inbox.
/// </summary>
public sealed record TaskProject(Guid Id, string Name, IReadOnlyList<Guid> Workspaces);

/// <summary>
/// One suggested project as it would be added: its name, the workspaces it would get, the workspace names it could not take
/// and why, and whether it is added at all (not when the name exists already or no workspace was found).
/// </summary>
public sealed record ProjectSuggestion(string Name, IReadOnlyList<Guid> Workspaces, IReadOnlyList<string> Skipped, bool Adds);

/// <summary>
/// A project's do-next list as its assistant last wrote it with `task project-next -` (AppState.ProjectNext): the text,
/// already shortened (TaskProjects.ProjectNextText), and when it was written, for its age on the project's line.
/// </summary>
public sealed record ProjectNext(string Text, DateTimeOffset At);
