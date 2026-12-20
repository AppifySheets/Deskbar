using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Projects (TaskProjects) and the Inbox folded by project (InboxProjects): step 1 of the project assistant design,
// 2026-12-16. A project is a named set of the bar's workspaces; its tasks' lines come first in the Inbox, folded under one
// line that counts what waits on him and names the first of it, with a Merge commands action.
public class InboxProjectsTests
{
    static readonly DateTimeOffset At = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid Gph = Guid.NewGuid(), Ecom = Guid.NewGuid(), Services = Guid.NewGuid(), Loose = Guid.NewGuid();

    static readonly TaskProject Gepha = new(Guid.NewGuid(), "Gepha", [Gph, Ecom]);
    static readonly TaskProject EuroCredit = new(Guid.NewGuid(), "EuroCredit", [Services]);
    static readonly IReadOnlyList<TaskProject> Projects = [Gepha, EuroCredit];

    readonly Dictionary<Guid, TaskItem> tasks = [];

    static TaskItem Task(Maybe<Guid> workspace, string title = "a task") =>
        new(Guid.NewGuid(), title, workspace, TaskStatus.InProgress, "", Maybe<string>.None, At, At, At, [], []);

    InboxLine Line(InboxSection section, Guid workspace, InboxMark mark = InboxMark.Idle, TaskItem? task = null, bool grouped = true)
    {
        var item = task ?? Task(workspace);
        tasks[item.Id] = item;
        return new InboxLine(item.Id, InboxTabs.TabOf(section), section, mark, At, false, false)
        {
            Group = InboxTabs.IsPinned(section) || !grouped ? null : (Maybe<Guid>)workspace,
        };
    }

    Maybe<TaskItem> TaskOf(Guid id) => tasks.TryGetValue(id, out var task) ? task : Maybe<TaskItem>.None;

    // --- TaskProjects -----------------------------------------------------------------------------------------------

    [Fact]
    public void Set_makes_a_new_project_last_and_takes_its_workspaces_out_of_every_other()
    {
        var made = TaskProjects.Set(Projects, "Shop", [Ecom], Guid.NewGuid).Value;

        Assert.Equal(["Gepha", "EuroCredit", "Shop"], made.Select(p => p.Name));
        Assert.Equal([Gph], made[0].Workspaces);
        Assert.Equal([Ecom], made[2].Workspaces);
    }

    [Fact]
    public void Set_on_an_existing_name_keeps_its_id_and_place_and_replaces_its_workspaces()
    {
        var made = TaskProjects.Set(Projects, "gepha", [Gph, Loose], Guid.NewGuid).Value;

        Assert.Equal(Gepha.Id, made[0].Id);
        Assert.Equal("gepha", made[0].Name);
        Assert.Equal([Gph, Loose], made[0].Workspaces);
    }

    [Fact]
    public void A_project_left_with_no_workspace_goes_and_one_with_none_is_refused()
    {
        var made = TaskProjects.Set(Projects, "Everything", [Services], Guid.NewGuid).Value;

        Assert.Equal(["Gepha", "Everything"], made.Select(p => p.Name));
        Assert.True(TaskProjects.Set(Projects, "Empty", [], Guid.NewGuid).IsFailure);
        Assert.True(TaskProjects.Set(Projects, "  ", [Loose], Guid.NewGuid).IsFailure);
    }

    [Fact]
    public void Remove_and_rename_find_the_project_by_name_and_refuse_what_is_not_there()
    {
        Assert.Equal(["EuroCredit"], TaskProjects.Remove(Projects, "GEPHA").Value.Select(p => p.Name));
        Assert.True(TaskProjects.Remove(Projects, "Nope").IsFailure);
        Assert.Equal(["Gepha", "EC"], TaskProjects.Rename(Projects, "EuroCredit", "EC").Value.Select(p => p.Name));
        Assert.True(TaskProjects.Rename(Projects, "EuroCredit", "gepha").IsFailure);
    }

    [Fact]
    public void Suggest_takes_only_workspaces_the_bar_has_and_no_project_holds_and_never_a_name_that_exists()
    {
        var bar = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase) { ["GPH"] = Gph, ["ecom"] = Ecom, ["Deskbar"] = Loose };
        Maybe<Guid> Named(string name) => bar.TryGetValue(name, out var id) ? id : Maybe<Guid>.None;

        var suggested = TaskProjects.Suggest([EuroCredit with { Workspaces = [Ecom] }], Named);

        var gepha = suggested.Single(s => s.Name == "Gepha");
        Assert.True(gepha.Adds);
        Assert.Equal([Gph], gepha.Workspaces);
        Assert.Contains("ecom (already in a project)", gepha.Skipped);
        Assert.Contains("ecom-briefs (no such workspace)", gepha.Skipped);
        Assert.False(suggested.Single(s => s.Name == "EuroCredit").Adds);
        Assert.False(suggested.Single(s => s.Name == "Infra").Adds);
        Assert.True(suggested.Single(s => s.Name == "Deskbar").Adds);
    }

    // --- InboxProjects.Arrange --------------------------------------------------------------------------------------

    // The lines as InboxWorkspaceGroups.Arrange leaves them (pinned first, then workspace blocks in the bar's order):
    // projects' blocks move up under the pinned lines, in the projects' order, the rest keep their order after them.
    [Fact]
    public void Projects_blocks_come_right_under_the_pinned_lines_in_the_projects_order()
    {
        var pinned = Line(InboxSection.Pinned, Loose);
        var loose = Line(InboxSection.Questions, Loose);
        var services = Line(InboxSection.Questions, Services);
        var gph = Line(InboxSection.Idle, Gph);
        var ecom = Line(InboxSection.Questions, Ecom);

        var arranged = InboxProjects.Arrange([pinned, loose, services, gph, ecom], TaskProjects.ProjectOf(Projects), Projects);

        Assert.Equal([pinned.Id, gph.Id, ecom.Id, services.Id, loose.Id], arranged.Select(l => l.Id));
    }

    // Deskbar task 7ed2b114: a sleeping project's block (tasks it did not put to sleep) goes to the bottom, after the
    // blocks in no project; the pinned lines and the awake projects keep their places.
    [Fact]
    public void A_sleeping_projects_block_goes_to_the_bottom()
    {
        var pinned = Line(InboxSection.Pinned, Loose);
        var loose = Line(InboxSection.Questions, Loose);
        var services = Line(InboxSection.Questions, Services);
        var gph = Line(InboxSection.Idle, Gph);
        var ecom = Line(InboxSection.Questions, Ecom);

        var arranged = InboxProjects.Arrange([pinned, loose, services, gph, ecom], TaskProjects.ProjectOf(Projects), Projects,
            new HashSet<Guid> { Gepha.Id });

        Assert.Equal([pinned.Id, services.Id, loose.Id, gph.Id, ecom.Id], arranged.Select(l => l.Id));
    }

    // Two asleep: both at the bottom, in the projects' order.
    [Fact]
    public void Sleeping_projects_keep_the_projects_order_at_the_bottom()
    {
        var loose = Line(InboxSection.Questions, Loose);
        var services = Line(InboxSection.Questions, Services);
        var gph = Line(InboxSection.Idle, Gph);

        var arranged = InboxProjects.Arrange([services, loose, gph], TaskProjects.ProjectOf(Projects), Projects,
            new HashSet<Guid> { Gepha.Id, EuroCredit.Id });

        Assert.Equal([loose.Id, gph.Id, services.Id], arranged.Select(l => l.Id));
    }

    [Fact]
    public void Ungrouped_lines_are_left_as_they_were()
    {
        var a = Line(InboxSection.Questions, Loose, grouped: false);
        var b = Line(InboxSection.Questions, Gph, grouped: false);

        Assert.Equal([a.Id, b.Id], InboxProjects.Arrange([a, b], TaskProjects.ProjectOf(Projects), Projects).Select(l => l.Id));
    }

    [Fact]
    public void Projects_are_folded_unless_open()
    {
        var saved = new HashSet<Guid> { Loose };

        var folded = InboxProjects.Folded(saved, Projects, [EuroCredit.Id]);

        Assert.True(folded.SetEquals([Loose, Gepha.Id]));
    }

    // Folded by project through the workspace grouping's own rules: a project stands in for a bar group.
    [Fact]
    public void A_folded_project_hides_its_lines_and_keeps_its_caption()
    {
        var gph = Line(InboxSection.Questions, Gph);
        var ecom = Line(InboxSection.Idle, Ecom);
        var loose = Line(InboxSection.Idle, Loose);
        var lines = InboxProjects.Arrange([gph, ecom, loose], TaskProjects.ProjectOf(Projects), Projects);
        var groupOf = TaskProjects.ProjectOf(Projects);
        var folded = InboxProjects.Folded(new HashSet<Guid>(), Projects, []);

        var caption = InboxWorkspaceGroups.GroupCaptionAt(lines, 0, groupOf, folded);

        Assert.Equal(Gepha.Id, caption.Value.Group);
        Assert.Equal(2, caption.Value.Count);
        Assert.True(InboxWorkspaceGroups.Folded(lines[0], folded, groupOf));
        Assert.True(InboxWorkspaceGroups.Folded(lines[1], folded, groupOf));
        Assert.False(InboxWorkspaceGroups.Folded(lines[2], folded, groupOf));
    }

    // An open project that is the only one in the tab keeps its line: it is the only way to fold it again (review finding).
    [Fact]
    public void An_open_project_alone_in_the_tab_keeps_its_caption()
    {
        var lines = new[] { Line(InboxSection.Questions, Gph), Line(InboxSection.Idle, Ecom) };
        var groupOf = TaskProjects.ProjectOf(Projects);

        Assert.False(InboxWorkspaceGroups.GroupCaptionAt(lines, 0, groupOf, new HashSet<Guid>()).HasValue);
        Assert.Equal(Gepha.Id, InboxWorkspaceGroups.GroupCaptionAt(lines, 0, groupOf, new HashSet<Guid>(), id => id == Gepha.Id).Value.Group);
    }

    // A subtask drawn under its parent sits in the parent's section; it still waits on him by its own mark.
    [Fact]
    public void A_subtask_under_a_working_parent_counts_by_its_mark()
    {
        var parent = Line(InboxSection.WorkingNow, Gph, InboxMark.Working);
        var child = Line(InboxSection.WorkingNow, Gph, InboxMark.Asks) with { Nested = true };

        var summary = InboxProjects.Summaries([parent, child], TaskOf, Projects)[0];

        Assert.Equal(1, summary.Questions);
        Assert.Equal([child.Id], summary.DoNext.Select(l => l.Id));
    }

    // --- InboxProjects.Summaries ------------------------------------------------------------------------------------

    [Fact]
    public void A_project_counts_what_waits_on_him_and_lists_the_first_in_section_order()
    {
        var deploy = Line(InboxSection.Deploys, Gph, InboxMark.WaitsForDeploy);
        var merge = Line(InboxSection.Merges, Ecom, InboxMark.ReadyToMerge);
        var question = Line(InboxSection.Questions, Gph, InboxMark.Asks);
        var permission = Line(InboxSection.Permissions, Ecom, InboxMark.AsksPermission);
        var working = Line(InboxSection.WorkingNow, Gph, InboxMark.Working);
        var elsewhere = Line(InboxSection.Questions, Services, InboxMark.Asks);

        var summary = InboxProjects.Summaries([deploy, merge, question, permission, working, elsewhere], TaskOf, Projects)[0];

        Assert.Equal((2, 1, 1), (summary.Questions, summary.Merges, summary.Deploys));
        Assert.Equal(4, summary.Waiting);
        Assert.Equal([permission.Id, question.Id, merge.Id], summary.DoNext.Select(l => l.Id));
    }

    // A pinned line's section is Pinned; it still waits on him by its mark, and it counts once.
    [Fact]
    public void A_pinned_task_counts_by_its_mark()
    {
        // A pinned line keeps the tab its own state gives it (InboxTabs' PINNED): a question's is Needs you.
        var pinned = Line(InboxSection.Pinned, Services, InboxMark.Asks) with { Tab = InboxTab.NeedsYou };
        var pinnedNote = Line(InboxSection.Pinned, Services, InboxMark.Note);

        var summary = InboxProjects.Summaries([pinned, pinned, pinnedNote with { Tab = InboxTab.Notes }], TaskOf, Projects)[1];

        Assert.Equal(1, summary.Questions);
        Assert.Equal([pinned.Id], summary.DoNext.Select(l => l.Id));
    }

    [Fact]
    public void A_project_with_nothing_waiting_still_has_its_line_and_its_actions()
    {
        var summary = InboxProjects.Summaries([Line(InboxSection.Idle, Gph)], TaskOf, Projects)[0];

        Assert.Equal(0, summary.Waiting);
        Assert.Empty(summary.DoNext);
        // The assistant's two actions; Merge commands left the row for the user's merge-commands skill.
        Assert.Equal([
            new ProjectAction(ProjectActionKind.Assistant, "Assistant", 0),
            new ProjectAction(ProjectActionKind.WhatElse, "What else do I need to do here", 0),
            new ProjectAction(ProjectActionKind.MergeLoop, "Merge loop", 0),
            new ProjectAction(ProjectActionKind.CloseFinished, "Close finished", 0),
        ], summary.Actions);
    }

    // --- Close finished (Deskbar task d1e06aa0) ------------------------------------------------------------------------

    TaskItem Done(Guid workspace, bool pinned = false) => Task(workspace) with { Status = TaskStatus.Done, PinnedOnTop = pinned };

    // Done, not pinned, plain Finished mark: closed. Merged but not running yet, deploy unchecked, at work, or pinned: kept.
    [Fact]
    public void Close_finished_takes_only_the_plain_finished_tasks_that_are_not_pinned()
    {
        var finished = Line(InboxSection.Finished, Services, InboxMark.Finished, Done(Services));
        var nested = Line(InboxSection.Idle, Services, InboxMark.Finished, Done(Services)) with { Nested = true };
        var notRunning = Line(InboxSection.Finished, Services, InboxMark.FinishedNotRunning, Done(Services));
        var deployUnchecked = Line(InboxSection.Finished, Services, InboxMark.DeployUnchecked, Done(Services));
        var working = Line(InboxSection.Finished, Services, InboxMark.Working, Done(Services));
        var pinned = Line(InboxSection.Finished, Services, InboxMark.Finished, Done(Services, pinned: true));
        var asks = Line(InboxSection.Questions, Services, InboxMark.Asks);

        var summary = InboxProjects.Summaries([finished, nested, notRunning, deployUnchecked, working, pinned, asks, finished], TaskOf, Projects)[1];

        Assert.Equal([finished.Id, nested.Id], summary.FinishedToClose);
        Assert.Equal(2, summary.Actions.Single(a => a.Kind == ProjectActionKind.CloseFinished).Count);
    }

    // A task counts for its own workspace's project only; another project's finished task is not swept with it.
    [Fact]
    public void Close_finished_stays_inside_its_own_project()
    {
        var gepha = Line(InboxSection.Finished, Gph, InboxMark.Finished, Done(Gph));
        var euro = Line(InboxSection.Finished, Services, InboxMark.Finished, Done(Services));
        var loose = Line(InboxSection.Finished, Loose, InboxMark.Finished, Done(Loose));

        var summaries = InboxProjects.Summaries([gepha, euro, loose], TaskOf, Projects);

        Assert.Equal([gepha.Id], summaries[0].FinishedToClose);
        Assert.Equal([euro.Id], summaries[1].FinishedToClose);
    }

    // --- Merge commands (the merge-commands skill reads them through `task merge-commands`) ---------------------------

    static TaskItem AsksToMerge(Guid workspace, string question, string title = "Ship it") =>
        Task(workspace, title) with { Status = TaskStatus.WaitingOnYou, Question = question };

    [Fact]
    public void Merge_commands_list_the_pull_requests_his_tasks_ask_him_to_merge_each_once()
    {
        var one = AsksToMerge(Gph, "Merge [PR 792](https://github.com/AppifySheets/stock/pull/792): CI is green", "Stock fix");
        var again = AsksToMerge(Ecom, "Merge https://github.com/AppifySheets/stock/pull/792 please");
        var decision = AsksToMerge(Gph, "Merge [PR 5](https://github.com/AppifySheets/stock/pull/5) or wait for the fix?");

        var ready = MergeCommands.Ready([one, again, decision]);

        Assert.Equal(["appifysheets/stock#792"], ready.Select(p => p.Link.Key));
        Assert.Equal("gh pr merge 792 --repo AppifySheets/stock --rebase", MergeCommands.Command(ready[0].Link));
        var text = MergeCommands.Text("AppifySheets/stock", ready);
        Assert.StartsWith("AppifySheets/stock: 1 pull request ready to merge", text);
        Assert.Contains("stock #792: Stock fix", text);
        Assert.Contains("https://github.com/AppifySheets/stock/pull/792", text);
        Assert.EndsWith("gh pr merge 792 --repo AppifySheets/stock --rebase", text);
    }

    // The skill passes the repo its session is in, as gh prints it; GitHub's names ignore case. No repo keeps them all.
    [Fact]
    public void Merge_commands_keep_one_repositorys_pull_requests()
    {
        var ready = MergeCommands.Ready([
            AsksToMerge(Gph, "Merge [PR 792](https://github.com/AppifySheets/stock/pull/792): CI is green"),
            AsksToMerge(Gph, "Merge [Deskbar #10](https://github.com/AppifySheets/Deskbar/pull/10): CI is green"),
        ]);

        Assert.Equal(["appifysheets/stock#792"], MergeCommands.In(ready, " appifysheets/Stock ").Select(p => p.Link.Key));
        Assert.Equal(2, MergeCommands.In(ready, "").Count);
        Assert.Empty(MergeCommands.In(ready, "AppifySheets/other"));
    }

    [Fact]
    public void Merge_commands_say_so_when_nothing_is_ready() =>
        Assert.Equal("Gepha: nothing is ready to merge.", MergeCommands.Text("Gepha", []));

    // --- The kind chips and the ages (Deskbar task e72c3610) ----------------------------------------------------------

    [Fact]
    public void A_pressed_chip_lists_every_waiting_line_of_its_kind_and_none_pressed_lists_the_do_next()
    {
        var questions = Enumerable.Range(0, 4).Select(_ => Line(InboxSection.Questions, Gph, InboxMark.Asks)).ToArray();
        var permission = Line(InboxSection.Permissions, Gph, InboxMark.AsksPermission);
        var merge = Line(InboxSection.Merges, Gph, InboxMark.ReadyToMerge);
        var redMain = Line(InboxSection.FixesRedMain, Ecom, InboxMark.ReadyToMerge);
        var deploy = Line(InboxSection.Deploys, Gph, InboxMark.WaitsForDeploy);
        var working = Line(InboxSection.WorkingNow, Gph, InboxMark.Working);
        var summary = InboxProjects.Summaries([.. questions, permission, merge, redMain, deploy, working], TaskOf, Projects)[0];

        Assert.Equal(summary.DoNext, InboxProjects.Shown(summary, Maybe<WaitKind>.None));
        Assert.Equal([permission, .. questions], InboxProjects.Shown(summary, WaitKind.Answer));
        Assert.Equal([redMain, merge], InboxProjects.Shown(summary, WaitKind.Merge));
        Assert.Equal([deploy], InboxProjects.Shown(summary, WaitKind.Deploy));
        Assert.Equal(5, summary.CountOf(WaitKind.Answer));
        Assert.Equal(2, summary.CountOf(WaitKind.Merge));
        Assert.Equal(1, summary.CountOf(WaitKind.Deploy));
    }

    [Fact]
    public void A_line_is_old_once_it_has_waited_more_than_a_day()
    {
        Assert.False(InboxProjects.IsOld(At, At.AddHours(23)));
        Assert.False(InboxProjects.IsOld(At, At.AddDays(1)));
        Assert.True(InboxProjects.IsOld(At, At.AddDays(1).AddMinutes(1)));
    }
}
