using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Projects (TaskProjects) and the Inbox folded by project (InboxProjects): step 1 of the project assistant design,
// 2026-12-16. A project is one of the bar's groups (since Deskbar task 715d31b6); its tasks' lines come first in the Inbox, folded under one
// line that counts what waits on him and names the first of it, with a Merge commands action.
public class InboxProjectsTests
{
    static readonly DateTimeOffset At = new(2026, 12, 16, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid Gph = Guid.NewGuid(), Ecom = Guid.NewGuid(), Services = Guid.NewGuid(), Loose = Guid.NewGuid();

    static readonly TaskProject Gepha = new(Guid.NewGuid(), "Gepha", [Gph, Ecom]);
    static readonly TaskProject EuroCredit = new(Guid.NewGuid(), "EuroCredit", [Services]);
    static readonly IReadOnlyList<TaskProject> Projects = [Gepha, EuroCredit];
    static Maybe<Guid> ProjectOf(Guid workspace) => TaskProjects.ProjectOf(Projects)(workspace);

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

    // Deskbar task 715d31b6: the projects are the bar's groups, in the bar's order, each with its members in that order.
    [Fact]
    public void The_projects_are_the_bars_groups_in_the_bars_order()
    {
        var gepha = new Group(Guid.NewGuid(), "GPH");
        var euro = new Group(Guid.NewGuid(), "EuroCredit");
        var empty = new Group(Guid.NewGuid(), "Empty");
        IReadOnlyList<Workspace> bar =
        [
            new(Services, "Services", null) { GroupId = euro.Id },
            new(Loose, "loose", null),
            new(Gph, "GPH", null) { GroupId = gepha.Id },
            new(Ecom, "ecom", null) { GroupId = gepha.Id },
        ];

        var projects = TaskProjects.FromGroups(bar, [gepha, empty, euro]);

        Assert.Equal(["EuroCredit", "GPH"], projects.Select(p => p.Name));
        Assert.Equal([euro.Id, gepha.Id], projects.Select(p => p.Id));
        Assert.Equal([Gph, Ecom], projects[1].Workspaces);
    }

    // An old project from Settings becomes the group of its name, else the group holding most of its workspaces.
    [Fact]
    public void An_old_project_matches_its_group_by_name_then_by_shared_workspaces()
    {
        var gph = new TaskProject(Guid.NewGuid(), "GPH", [Gph]);
        var shop = new TaskProject(Guid.NewGuid(), "Shop", [Ecom]);
        IReadOnlyList<TaskProject> groups = [shop, gph];

        Assert.Equal(gph.Id, TaskProjects.MatchGroup(Gepha with { Name = "gph" }, groups).Value);
        Assert.Equal(gph.Id, TaskProjects.MatchGroup(new TaskProject(Guid.NewGuid(), "Gepha", [Gph, Loose]), groups).Value);
        Assert.False(TaskProjects.MatchGroup(EuroCredit, groups).HasValue);
    }

    // A group folded under its caption before groups became projects left its id in the saved folded set: once its
    // project is opened, the project's open state wins.
    [Fact]
    public void An_open_project_is_never_folded_by_an_old_group_fold()
    {
        var folded = InboxProjects.Folded(new HashSet<Guid> { Gepha.Id, Loose }, Projects, [Gepha.Id]);

        Assert.DoesNotContain(Gepha.Id, folded);
        Assert.Contains(Loose, folded);
        Assert.Contains(EuroCredit.Id, folded);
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
        var text = MergeCommands.Text("AppifySheets/stock", ready, _ => Maybe<string>.None);
        Assert.StartsWith("AppifySheets/stock: 1 pull request ready to merge", text);
        Assert.Contains("stock PR #792: Stock fix", text);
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

    // Deskbar-reports #196: a reminder task in one project asked for the merge of another project's pull requests, and they
    // were listed as the reminder's project's, all under the reminder's title. The task that records a pull request says
    // whose it is and what it is called, wherever it was asked for.
    [Fact]
    public void Merge_commands_give_a_pull_request_to_the_project_of_the_task_that_records_it()
    {
        var reminder = AsksToMerge(Gph, "Merge these: https://github.com/AppifySheets/stock/pull/1 https://github.com/AppifySheets/alta/pull/2", "Remind me");
        var stock = Task(Ecom, "Stock fix") with { PullRequests = [new PullRequestLink("AppifySheets", "stock", 1)] };
        var alta = Task(Services, "Alta fix") with { PullRequests = [new PullRequestLink("AppifySheets", "alta", 2)] };
        var board = new TaskBoard([reminder, stock, alta]);

        Assert.Equal([("appifysheets/stock#1", "Stock fix")], Listed(board, Gepha));
        Assert.Equal([("appifysheets/alta#2", "Alta fix")], Listed(board, EuroCredit));
        // The merge-commands skill's list, over every project, names them the same way.
        Assert.Equal(["Stock fix", "Alta fix"], MergeCommands.Ready(board.Tasks).Select(p => p.TaskTitle));
    }

    // A pull request a task asks for and records is its own, even in a repository another project mostly works in.
    [Fact]
    public void Merge_commands_keep_a_tasks_own_pull_request_in_another_projects_repository()
    {
        var link = new PullRequestLink("AppifySheets", "alta", 3);
        var visitor = AsksToMerge(Gph, $"Merge {link.Url}", "Visitor") with { PullRequests = [link] };
        var home = Task(Services, "Home") with { PullRequests = [new PullRequestLink("AppifySheets", "alta", 2)] };
        var second = Task(Services, "Home too") with { PullRequests = [new PullRequestLink("AppifySheets", "alta", 4)] };
        // It records the same pull request, but the task that asks for its own comes first.
        var other = Task(Services, "Also has it") with { PullRequests = [link] };
        var board = new TaskBoard([home, second, other, visitor]);

        Assert.Equal([("appifysheets/alta#3", "Visitor")], Listed(board, Gepha));
        Assert.Empty(Listed(board, EuroCredit));
    }

    // No task records it: the project that owns the repository has it, and when none does, the project that asks.
    [Fact]
    public void Merge_commands_place_a_pull_request_no_task_records_by_its_repository_then_by_who_asks()
    {
        var asks = AsksToMerge(Gph, "Merge https://github.com/AppifySheets/alta/pull/9 https://github.com/AppifySheets/new/pull/1", "Asks");
        var alta = Task(Services, "Alta fix") with { PullRequests = [new PullRequestLink("AppifySheets", "alta", 2)] };
        var board = new TaskBoard([asks, alta]);

        Assert.Equal([("appifysheets/new#1", "Asks")], Listed(board, Gepha));
        Assert.Equal([("appifysheets/alta#9", "Asks")], Listed(board, EuroCredit));
    }

    // Of several tasks that record it, an open one names it before a closed one.
    [Fact]
    public void Merge_commands_prefer_the_open_task_that_records_a_pull_request()
    {
        var link = new PullRequestLink("AppifySheets", "alta", 2);
        var asks = AsksToMerge(Gph, $"Merge {link.Url}", "Asks");
        var open = Task(Services, "Open") with { PullRequests = [link] };
        var closed = Task(Ecom, "Closed") with { PullRequests = [link], Status = TaskStatus.Closed };
        var board = new TaskBoard([asks, open, closed]);

        Assert.Equal([("appifysheets/alta#2", "Open")], Listed(board, EuroCredit));
        Assert.Empty(Listed(board, Gepha));
    }

    // Its task is in no project: the project that has most work in the repository does not get it for that.
    [Fact]
    public void Merge_commands_leave_a_pull_request_of_a_task_in_no_project_out_of_every_project()
    {
        var link = new PullRequestLink("AppifySheets", "alta", 5);
        var loose = AsksToMerge(Loose, $"Merge {link.Url}", "Loose") with { PullRequests = [link] };
        var alta = Task(Services, "Alta fix") with { PullRequests = [new PullRequestLink("AppifySheets", "alta", 2)] };
        var board = new TaskBoard([loose, alta]);

        Assert.Empty(Listed(board, EuroCredit));
        Assert.Empty(Listed(board, Gepha));
        Assert.Equal(["Loose"], MergeCommands.Ready(board.Tasks).Select(p => p.TaskTitle));
    }

    // Two tasks record it and one of them asks: that one has it, though a reminder and the other record come first.
    [Fact]
    public void Merge_commands_prefer_the_asking_task_that_records_a_pull_request()
    {
        var link = new PullRequestLink("AppifySheets", "alta", 6);
        var reminder = AsksToMerge(Gph, $"Merge {link.Url}", "Remind me");
        var also = Task(Ecom, "Also has it") with { PullRequests = [link] };
        var asks = AsksToMerge(Services, $"Merge {link.Url}", "Asks") with { PullRequests = [link] };
        var board = new TaskBoard([reminder, also, asks]);

        Assert.Equal([("appifysheets/alta#6", "Asks")], Listed(board, EuroCredit));
        Assert.Empty(Listed(board, Gepha));
        Assert.Equal(["Asks"], MergeCommands.Ready(board.Tasks).Select(p => p.TaskTitle));
    }

    static (string, string)[] Listed(TaskBoard board, TaskProject project) =>
        MergeCommands.Ready(board, Projects, project).Select(p => (p.Link.Key, p.TaskTitle)).ToArray();

    [Fact]
    public void Merge_commands_say_so_when_nothing_is_ready() =>
        Assert.Equal("Gepha: nothing is ready to merge.", MergeCommands.Text("Gepha", [], _ => Maybe<string>.None));

    // Deskbar-reports #172: a pull request a red main holds is listed with the reason, once per main, and gets no command.
    [Fact]
    public void Merge_commands_give_no_command_for_a_pull_request_a_red_main_holds()
    {
        var ready = MergeCommands.Ready([
            AsksToMerge(Gph, "Merge [PR 792](https://github.com/AppifySheets/stock/pull/792): CI is green", "Stock fix"),
            AsksToMerge(Gph, "Merge [PR 793](https://github.com/AppifySheets/stock/pull/793): CI is green", "Second"),
            AsksToMerge(Gph, "Merge [PR 800](https://github.com/AppifySheets/stock/pull/800): CI is green", "Fix main"),
        ]);

        var text = MergeCommands.Text("Gepha", ready, link => link.Number == 800 ? Maybe<string>.None : "main is red: Build failed");

        Assert.StartsWith("Gepha: 1 pull request ready to merge", text);
        Assert.Single(text.Split("HELD, 2 pull requests: main is red: Build failed.").Skip(1));
        Assert.Contains("https://github.com/AppifySheets/stock/pull/792", text);
        Assert.Single(text.Split("gh pr merge").Skip(1));
        Assert.EndsWith("gh pr merge 800 --repo AppifySheets/stock --rebase", text);

        var none = MergeCommands.Text("Gepha", ready, _ => "main is red");
        Assert.StartsWith("Gepha: nothing can merge now", none);
        Assert.DoesNotContain("gh pr merge", none);
    }

    // Deskbar-reports #194: a command names the commit whose check was green, where the repository requires one.
    [Fact]
    public void A_merge_command_names_the_commit_it_is_given()
    {
        var ready = MergeCommands.Ready([AsksToMerge(Gph, "Merge [PR 792](https://github.com/AppifySheets/stock/pull/792): CI is green")]);

        Assert.EndsWith("gh pr merge 792 --repo AppifySheets/stock --rebase --match-head-commit abc",
            MergeCommands.Text("Gepha", ready, _ => Maybe<string>.None, _ => "abc"));
    }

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

    // --- The merge chip counts every green open pull request (Deskbar task 626a3527) -----------------------------------

    static PullRequestLink Pull(int number) => new("AppifySheets", "Deskbar", number);

    static TaskItem WithPulls(TaskItem task, params int[] numbers) => task with { PullRequests = numbers.Select(Pull).ToArray() };

    // The screenshot's moment: two tasks asked for their merge, a third's pull request was green before its session asked,
    // a fourth's was still on CI. He merged three, so the chip says 3, and pressed it lists the green one too.
    [Fact]
    public void The_merge_chip_counts_every_green_open_pull_request_asked_or_not()
    {
        var asked = Line(InboxSection.Merges, Gph, InboxMark.ReadyToMerge,
            WithPulls(AsksToMerge(Gph, "Merge [Deskbar #1507](https://github.com/AppifySheets/Deskbar/pull/1507) once CI is green."), 1507));
        var redMain = Line(InboxSection.FixesRedMain, Gph, InboxMark.ReadyToMerge,
            WithPulls(AsksToMerge(Gph, "Merge [Deskbar #1503](https://github.com/AppifySheets/Deskbar/pull/1503): main is red."), 1503));
        var greenNotAsked = Line(InboxSection.WorkingNow, Gph, InboxMark.Working, WithPulls(Task(Gph), 1505));
        var onCi = Line(InboxSection.WorkingNow, Gph, InboxMark.Working, WithPulls(Task(Gph), 1506));
        // Put away: neither a snoozed task's nor an asleep project's green pull request counts.
        var snoozed = Line(InboxSection.Snoozed, Gph, InboxMark.Snoozed, WithPulls(Task(Gph), 1508));
        var asleep = Line(InboxSection.WorkingNow, Gph, InboxMark.Working, WithPulls(Task(Gph), 1509)) with { Asleep = true };
        IReadOnlySet<int> green = new HashSet<int> { 1503, 1505, 1507, 1508, 1509 };

        var summary = InboxProjects.Summaries([asked, redMain, greenNotAsked, onCi, snoozed, asleep], TaskOf, Projects,
            greenOf: task => task.PullRequests.Where(l => green.Contains(l.Number)).ToArray())[0];

        Assert.Equal(3, summary.CountOf(WaitKind.Merge));
        Assert.Equal([redMain, asked, greenNotAsked], InboxProjects.Shown(summary, WaitKind.Merge));
    }

    // A green pull request of a task that asks a question counts as a merge too, and the task stays a question.
    [Fact]
    public void A_green_pull_request_of_a_task_that_asks_counts_as_a_merge_and_it_stays_a_question()
    {
        var question = Line(InboxSection.Questions, Gph, InboxMark.Asks, WithPulls(Task(Gph), 12));
        var merge = Line(InboxSection.Merges, Gph, InboxMark.ReadyToMerge,
            WithPulls(AsksToMerge(Gph, "Merge [Deskbar #12](https://github.com/AppifySheets/Deskbar/pull/12) and [Deskbar #13](https://github.com/AppifySheets/Deskbar/pull/13)."), 13));
        var noLink = Line(InboxSection.Merges, Gph, InboxMark.ReadyToMerge, AsksToMerge(Gph, "Merge the release pull request."));

        var summary = InboxProjects.Summaries([question, merge, noLink], TaskOf, Projects,
            greenOf: task => task.PullRequests.Where(l => l.Number == 12).ToArray())[0];

        // #12 (asked and green, once), #13 (asked), the question naming none (one).
        Assert.Equal(3, summary.Merges);
        Assert.Equal(1, summary.Questions);
        Assert.Equal([question], InboxProjects.Shown(summary, WaitKind.Answer));
        Assert.Equal([question, merge, noLink], InboxProjects.Shown(summary, WaitKind.Merge));
    }

    [Fact]
    public void Green_pulls_are_the_tasks_own_open_ones_whose_checks_passed()
    {
        var watch = RepoWatchState.Empty with
        {
            Seen = new Dictionary<string, PullRequestState>
            {
                [Pull(1).Key] = PullRequestState.Open, [Pull(2).Key] = PullRequestState.Open,
                [Pull(3).Key] = PullRequestState.Merged, [Pull(4).Key] = PullRequestState.Open,
            },
            ChecksSeen = new Dictionary<string, SeenChecks>
            {
                [Pull(1).Key] = new("a", HeadChecks.Success, At), [Pull(2).Key] = new("b", HeadChecks.Pending, At),
                [Pull(3).Key] = new("c", HeadChecks.Success, At), [Pull(5).Key] = new("e", HeadChecks.Success, At),
            },
        };

        Assert.Equal([1], InboxProjects.GreenPulls(WithPulls(Task(Gph), 1, 2, 3, 4, 5), watch).Select(l => l.Number));
        Assert.Equal(Pull(1).Key, InboxProjects.GreenKeys(watch));
    }

    // --- The red mains on a project's line (Deskbar task f4561130, "show red main somewhere clear") ------------------------

    static RedMain Red(string url = "https://github.com/AppifySheets/Deskbar/actions/runs/1") =>
        new("main", "abc", ["Build"], url, At);

    // A red main of a repository the project has a pull request in shows, with its owner in flight named; one in a
    // repository only another project works in does not; one the watch has not looked at for over an hour does not, as
    // its record may be days stale (RedMainsFile keeps it across restarts and nothing polls a repository with no flight).
    [Fact]
    public void A_project_line_shows_the_red_mains_of_its_repositories_the_watch_saw_lately()
    {
        var owner = WithPulls(Task(Gph, "Fix main"), 7) with { Sessions = [new TaskSession("s", @"C:\repos\Deskbar", At, Maybe<DateTimeOffset>.None)] };
        var closedInShop = Task(Ecom, "old shop work") with
        {
            Status = TaskStatus.Closed, PullRequests = [new PullRequestLink("AppifySheets", "shop", 3)],
        };
        var otherProject = Task(Services, "credit work") with { PullRequests = [new PullRequestLink("AppifySheets", "credit", 9)] };
        var watch = RepoWatchState.Empty with
        {
            RedMains = new Dictionary<string, RedMain>
            {
                ["appifysheets/deskbar"] = Red() with { Owner = owner.Id },
                ["appifysheets/shop"] = Red("https://github.com/AppifySheets/shop/actions/runs/2"),
                ["appifysheets/credit"] = Red(),
                ["appifysheets/stale"] = Red(),
            },
            LastSuccess = new Dictionary<string, DateTimeOffset>
            {
                ["appifysheets/deskbar"] = At, ["appifysheets/shop"] = At.AddMinutes(-50),
                ["appifysheets/credit"] = At, ["appifysheets/stale"] = At.AddHours(-2),
            },
        };
        var stale = Task(Gph, "stale repo work") with { PullRequests = [new PullRequestLink("AppifySheets", "stale", 1)] };

        var reds = InboxProjects.RedMainsOf(Gepha, watch, [owner, closedInShop, otherProject, stale], At, ProjectOf);

        Assert.Equal(["appifysheets/deskbar", "appifysheets/shop"], reds.Select(r => r.Repository));
        Assert.Equal("Fix main", reds[0].OwnerTitle.Value);
        Assert.Equal(owner.Id, reds[0].Anchor);
        // Nobody owns the shop's fix: no owner named, and the run opens from the project's own task in that repository.
        Assert.True(reds[1].OwnerTitle.HasNoValue);
        Assert.Equal(closedInShop.Id, reds[1].Anchor);
    }

    // A red main whose owner is one of the project's tasks shows even when no task of the project has a pull request there
    // yet (the owner has just taken the fix up), and an owner that is done is not named.
    [Fact]
    public void A_red_main_owned_by_a_project_task_shows_and_a_done_owner_is_not_named()
    {
        var owner = Task(Gph, "Fix main");
        var done = Task(Services, "Fixed credit") with { Status = TaskStatus.Done };
        var watch = RepoWatchState.Empty with
        {
            RedMains = new Dictionary<string, RedMain>
            {
                ["appifysheets/deskbar"] = Red() with { Owner = owner.Id },
                ["appifysheets/credit"] = Red() with { Owner = done.Id },
            },
            LastSuccess = new Dictionary<string, DateTimeOffset> { ["appifysheets/deskbar"] = At, ["appifysheets/credit"] = At },
        };

        var gepha = InboxProjects.RedMainsOf(Gepha, watch, [owner, done], At, ProjectOf);
        var credit = InboxProjects.RedMainsOf(EuroCredit, watch, [owner, done], At, ProjectOf);

        Assert.Equal(["appifysheets/deskbar"], gepha.Select(r => r.Repository));
        // The owner has no session, so it is not in flight and not named.
        Assert.True(gepha[0].OwnerTitle.HasNoValue);
        Assert.Equal(["appifysheets/credit"], credit.Select(r => r.Repository));
        Assert.True(credit[0].OwnerTitle.HasNoValue);
    }

    // Deskbar task 964abf45: iam.ge's line said "main red" for Deskbar's red main, because two of its closed tasks had once
    // had a pull request in Deskbar. A repository is the project's own only when no other project works in it more.
    [Fact]
    public void A_red_main_does_not_show_on_a_project_that_only_once_had_a_pull_request_there()
    {
        TaskItem Worked(Guid workspace, int pull, TaskStatus status = TaskStatus.Closed) =>
            Task(workspace, $"work {pull}") with { Status = status, PullRequests = [new PullRequestLink("AppifySheets", "Deskbar", pull)] };
        TaskItem[] tasks = [Worked(Gph, 1), Worked(Services, 2), Worked(Services, 3)];
        var watch = RepoWatchState.Empty with
        {
            RedMains = new Dictionary<string, RedMain> { ["appifysheets/deskbar"] = Red() },
            LastSuccess = new Dictionary<string, DateTimeOffset> { ["appifysheets/deskbar"] = At },
        };

        Assert.Empty(InboxProjects.RedMainsOf(Gepha, watch, tasks, At, ProjectOf));
        var home = Assert.Single(InboxProjects.RedMainsOf(EuroCredit, watch, tasks, At, ProjectOf));
        Assert.Equal("main red", home.Words(alone: true));
        Assert.Equal("deskbar main red", home.Words(alone: false));

        // A pull request of the project open there now waits on that main: the chip shows, naming the repository.
        var open = Worked(Gph, 4, TaskStatus.InProgress);
        var seen = watch with { Seen = new Dictionary<string, PullRequestState> { [open.PullRequests[0].Key] = PullRequestState.Open } };
        var visiting = Assert.Single(InboxProjects.RedMainsOf(Gepha, seen, [.. tasks, open, Worked(Services, 5)], At, ProjectOf));
        Assert.False(visiting.Home);
        Assert.Equal("deskbar main red", visiting.Words(alone: true));
        Assert.NotEqual(InboxProjects.RedMainKeys(watch, At), InboxProjects.RedMainKeys(seen, At));
    }

    // The Inbox repaints for a red main's new run and for its repository's watch turning fresh or stale (review finding).
    [Fact]
    public void Red_main_keys_change_with_a_new_run_and_with_freshness()
    {
        var watch = RepoWatchState.Empty with
        {
            RedMains = new Dictionary<string, RedMain> { ["appifysheets/deskbar"] = Red() },
            LastSuccess = new Dictionary<string, DateTimeOffset> { ["appifysheets/deskbar"] = At },
        };
        var newRun = watch with { RedMains = new Dictionary<string, RedMain> { ["appifysheets/deskbar"] = Red("https://github.com/AppifySheets/Deskbar/actions/runs/2") } };

        Assert.Equal(InboxProjects.RedMainKeys(watch, At), InboxProjects.RedMainKeys(watch with { }, At));
        Assert.NotEqual(InboxProjects.RedMainKeys(watch, At), InboxProjects.RedMainKeys(newRun, At));
        Assert.NotEqual(InboxProjects.RedMainKeys(watch, At), InboxProjects.RedMainKeys(watch, At.AddHours(2)));
    }

    [Fact]
    public void A_line_is_old_once_it_has_waited_more_than_a_day()
    {
        Assert.False(InboxProjects.IsOld(At, At.AddHours(23)));
        Assert.False(InboxProjects.IsOld(At, At.AddDays(1)));
        Assert.True(InboxProjects.IsOld(At, At.AddDays(1).AddMinutes(1)));
    }
}
