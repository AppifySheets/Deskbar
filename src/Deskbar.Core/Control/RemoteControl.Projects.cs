using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// `deskbar.cmd project ...`: the remote twin of the project line in the Inbox (step 1 of the project assistant design,
// 2026-12-16; Tasks/TaskProjects.cs has the model, Tasks/InboxProjects.cs the Inbox side). A project is one of the bar's
// groups (Deskbar task 715d31b6), named by its group's name, so there is nothing here to make, rename or remove one:
// `set`, `remove`, `rename` and `suggest` went with Settings' Projects page. Group the workspaces on the bar instead.
//   list                          every project as JSON: name, workspaces, open, snoozedUntil, weekends
//   open|fold <name>              the click on a project's line in the Inbox: show or hide its tasks
//   merge-commands <name>         the project's pull requests waiting on his merge, and the gh commands that merge
//                                 them. Prints them; never merges anything. Once the twin of a button on the project's
//                                 line; the button became the user's merge-commands skill on 2026-12-16 (which reads
//                                 `task merge-commands --repo`, per repo), and this stays for the manager's merge-loop
//                                 task (ManagerSession.Briefing), which starts from a project's list
//   merge-loop <name>             the twin of the Merge loop button on the project's line (Deskbar task e9aff00f,
//                                 Tasks/MergeLoop.cs): prints the card the button posts on the assistant's page, the
//                                 loop over every open pull request that is not a draft. Prints it; merges nothing
//   snooze <name> <when>          the Snooze menu on a project's line (Deskbar task c6dc34b6, Tasks/ProjectSnoozes.cs):
//   snooze <name> --weekends on|off   the project and every open task under it sleep until <when> (1h, 3h, tomorrow,
//   snooze <name> --wake              monday, or a time), or every weekend from Saturday 00:00 to Monday 09:00; --wake
//                                     wakes it now (for the rest of this weekend, when the switch put it to sleep)
public sealed partial class RemoteControl
{
    ControlReply Project(string[] rest) => rest switch
    {
        ["list"] => Success(ProjectsAsJson()),
        // The verbs that edited Settings' list, answered with where projects come from now rather than "wrong arguments".
        ["set" or "remove" or "rename" or "suggest", ..] => ControlReply.Fail(
            "Projects are the bar's groups now: group the workspaces on the bar to make one, and rename or ungroup the group to change it."),
        ["open", var name] => ProjectOpen(name, true),
        ["fold", var name] => ProjectOpen(name, false),
        ["merge-commands", var name] => ProjectMergeCommands(name),
        ["merge-loop", var name] => ProjectMergeLoop(name),
        ["snooze", var name, "--wake"] => ProjectSnooze(name, (s, now) => ProjectSnoozes.Woken(s, now, TimeZoneInfo.Local.GetUtcOffset)),
        ["snooze", var name, "--weekends", "on"] => ProjectSnooze(name, (s, _) => s with { Weekends = true }),
        ["snooze", var name, "--weekends", "off"] => ProjectSnooze(name, (s, _) => s with { Weekends = false }),
        ["snooze", var name, var when] when !when.StartsWith("--", StringComparison.Ordinal) =>
            ProjectSnoozes.Parse(when, DateTimeOffset.Now, TimeZoneInfo.Local.GetUtcOffset)
                .Ensure(until => until > DateTimeOffset.Now, "A snooze has to end later than now")
                .Match(until => ProjectSnooze(name, (s, _) => ProjectSnoozes.Snoozed(s, until)), ControlReply.Fail),
        _ => ControlReply.Fail($"Wrong arguments for project.\n{ProjectUsage()}"),
    };

    // The merge loop's card for a project (MergeLoop.Message), over the repositories the project owns: those its tasks have
    // pull requests in that no other project's tasks have more in (Deskbar task 20813a7f).
    ControlReply ProjectMergeLoop(string name) =>
        tasks is not { } service ? ControlReply.Fail("Tasks are not available")
        : TaskProjects.Named(manager.State.Projects, name).ToResult($"There is no project named '{name}'. `project list` lists them.")
            .Bind(project => MergeLoop.Repositories(service.Board, manager.State.Projects, project) is { Count: > 0 } repositories
                ? Result.Success(MergeLoop.Message(project.Name, repositories))
                : Result.Failure<string>(MergeLoop.NoRepositories(project.Name)))
            .Match(text => new ControlReply(ControlReply.Ok, text), ControlReply.Fail);

    ControlReply ProjectOpen(string name, bool open) =>
        TaskProjects.Named(manager.State.Projects, name).ToResult($"There is no project named '{name}'. `project list` lists them.")
            .Bind(project => manager.SaveInboxOpenProjects(open
                ? [.. manager.State.InboxOpenProjects, project.Id]
                : manager.State.InboxOpenProjects.Where(id => id != project.Id).ToArray()))
            .Match(() => Success(ProjectsAsJson()), ControlReply.Fail);

    // A change to a project's snooze, applied to its tasks at once (ProjectSnoozing.Change), answered with the list.
    ControlReply ProjectSnooze(string name, Func<ProjectSnooze, DateTimeOffset, ProjectSnooze> change)
    {
        if (tasks is not { } service) return ControlReply.Fail("Tasks are not available");
        var now = DateTimeOffset.Now;
        return ProjectSnoozing.Change(manager, service, name, s => change(s, now), now, TimeZoneInfo.Local.GetUtcOffset)
            .Match(_ => Success(ProjectsAsJson()), ControlReply.Fail);
    }

    // The project's pull requests that a task asks him to merge, read off the board. The whole board goes in, not only the
    // project's tasks: whose pull request it is decides, not whose question names it (MergeCommands.Ready).
    ControlReply ProjectMergeCommands(string name)
    {
        if (tasks is not { } service) return ControlReply.Fail("Tasks are not available");
        return TaskProjects.Named(manager.State.Projects, name).ToResult($"There is no project named '{name}'. `project list` lists them.")
            .Map(project => MergeCommands.Text(project.Name, MergeCommands.Ready(service.Board, manager.State.Projects, project),
                link => RepoWatch.Held(link, service.Watch, service.Board, service.Now),
                link => RepoWatch.GreenHead(link, service.Watch)))
            .Match(text => new ControlReply(ControlReply.Ok, text), ControlReply.Fail);
    }

    // One project per entry, its workspaces by name (an id the bar no longer has is left out), and whether it is open in
    // the Inbox.
    object ProjectsAsJson() => manager.State.Projects.Select(p => new
    {
        name = p.Name,
        workspaces = p.Workspaces.Select(id => manager.State.Workspaces.TryFirst(w => w.Id == id).Map(w => w.Name))
            .Where(n => n.HasValue).Select(n => n.Value).ToArray(),
        open = manager.State.InboxOpenProjects.Contains(p.Id),
        // Deskbar task c6dc34b6: until when it sleeps (null while awake) and whether it sleeps every weekend.
        snoozedUntil = ProjectSnoozing.SleepsUntil(manager, p.Id, DateTimeOffset.Now, TimeZoneInfo.Local.GetUtcOffset)
            .Map(u => (DateTimeOffset?)u).GetValueOrDefault(),
        weekends = manager.State.ProjectSnoozes?.GetValueOrDefault(p.Id)?.Weekends ?? false,
    }).ToArray();

    static string ProjectUsage() => string.Join("\n", ControlUsage.Sections.SelectMany(s => s.Commands)
        .Where(c => c.Verb == "project").Select(c => $"usage: deskbar.cmd project {c.Arguments}"));
}
