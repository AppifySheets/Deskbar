using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE INBOX FOLDED BY PROJECT, pure (step 1 of the project assistant design, approved on 2026-12-16; TaskProjects has the
// model). Petre: "i want to manage my attention better". The Inbox had dozens of lines and too many pins; with projects it
// opens with one line per project at the top, that project's tasks folded under it.
//
// HOW IT RIDES ON THE WORKSPACE GROUPING (InboxWorkspaceGroups): the Inbox already draws each workspace's lines as one
// block, and the bar's groups as a caption over their members' blocks, foldable. A project is drawn as that same upper
// level: the app's `groupOf` answers a workspace's PROJECT first and its bar group only for a workspace in no project, so
// InboxWorkspaceGroups.GroupCaptionAt, Folded and FoldsHiding work for projects unchanged, and a bar group's caption is
// never drawn inside a project (the project's caption already frames those workspaces). What differs is here:
//   * Arrange: the projects' blocks come first, right under the pinned lines, in the projects' order, the workspaces
//     inside each in the bar's order (the order InboxWorkspaceGroups.Arrange left them). Every other block follows, as
//     before. So a project's line is at the top whatever its workspaces' rows on the bar;
//   * FOLDED BY DEFAULT: a project's tasks are behind its line until he opens it ("the inbox is about six lines instead
//     of sixty"). The set kept is the OPEN projects (AppState.InboxOpenProjects), and Folded adds every other project's id
//     to the folded set the drawing reads, so a new project starts folded with nothing to migrate;
//   * Summaries: the line's own words, computed over EVERY tab's lines, so a project line says the same in each tab: how
//     many of its tasks wait on him (questions, merges, deploys), the top of them in the Inbox's own section order (the
//     do-next list step 2's assistant will write; until then the order the sections already give), and its actions.
//
// WHEN: only where the workspace grouping applies (every workspace on show, the tabs apply, "By workspace" ticked), since
// a project is a level above the workspace blocks. Pinned lines (Stuck, With others, Pinned) stay above every project:
// "existing per-task pins still work". The Recent tab keeps its own flat list (InboxRecent).
//
// THE ACTIONS ROW ("it should also have frequently used actions accessible all the time - generate merge commands"): a
// list of ProjectAction, drawn as buttons on the project's line: the assistant's two (step 2), and Close finished (Deskbar
// task d1e06aa0), which closes the project's finished tasks that are not pinned and wait on nothing. Each action is always on
// the row, so the row does not jump around. Step 1's Merge commands button left the row on 2026-12-16 (Petre: "make this
// a skill, userlevel, for each repo, instead of this button"): Deskbar writes it as the user's merge-commands skill
// (ClaudeSkill.MergeCommandsText), which prints the same list for the repo a session works in (`task merge-commands`).
public static class InboxProjects
{
    /// <summary>How many waiting tasks a project's line names as its do-next list.</summary>
    public const int DoNextCount = 3;

    /// <summary>
    /// The lines with every project's blocks first, right under the pinned lines, in the projects' order, each block keeping
    /// the place InboxWorkspaceGroups.Arrange gave it inside its project; the blocks in no project after them, as they were.
    /// Lines with no Group (pinned lines, or lines not grouped at all) keep their place on top. The lines must be as
    /// InboxWorkspaceGroups.Arrange left them. A project in <paramref name="asleep"/> goes to the bottom instead, after the
    /// blocks in no project (Deskbar task 7ed2b114).
    /// </summary>
    /// <param name="projectOf">A workspace's project (TaskProjects.ProjectOf).</param>
    /// <param name="projects">The projects, in the order their lines are drawn.</param>
    /// <param name="asleep">
    /// The projects asleep now (ProjectSnoozes.SleepsUntil). None given, none sleeps.
    /// </param>
    // SNOOZED AT THE BOTTOM (Deskbar task 7ed2b114, Petre: "move snoozed at the bottom of the list", with a screenshot of
    // Gepha's and EuroCredit's lines, both asleep for the weekend, at the top of the Inbox). A sleeping project's tasks are
    // asleep with it, but not all of them: one he woke by hand, a recurring one, or one that slept on its own to a later
    // time keeps its line, so the project still has a block and its line (its Snooze button reading "Snoozed") would stand
    // first. He put the org away, so it goes last, below every awake project and below the blocks in no project, right
    // above the sleeping projects' quiet lines (TasksWindow.DrawSleepingProjects draws one for every sleeping project,
    // this one included). Among the sleeping ones the projects' own order stands.
    public static IReadOnlyList<InboxLine> Arrange(IReadOnlyList<InboxLine> lines, Func<Guid, Maybe<Guid>> projectOf, IReadOnlyList<TaskProject> projects,
        IReadOnlySet<Guid>? asleep = null)
    {
        var rank = projects.Select((p, i) => (p.Id, i)).ToDictionary(x => x.Id, x => x.i);
        var awakeCount = projects.Count;
        // Ungrouped lines (pinned) -1, so they stay first; a block in an awake project by its project's place; any block in
        // no project after every awake project (awakeCount); a block in a sleeping project after those, by its project's
        // place. OrderBy is stable, so inside each rank the order Arrange gave stands.
        int ProjectRank(Guid project) =>
            !rank.TryGetValue(project, out var r) ? awakeCount
            : asleep is not null && asleep.Contains(project) ? awakeCount + 1 + r
            : r;
        int RankOf(InboxLine line) =>
            line.Group is not { } group ? -1
            : group.Bind(projectOf).Map(ProjectRank).GetValueOrDefault(awakeCount);
        return lines.OrderBy(RankOf).ToArray();
    }

    /// <summary>
    /// The keys folded for the drawing: the folded workspaces and groups as saved, plus every project not open (projects
    /// are folded by default, see the header). An OPEN project is never folded, even when its id is in the saved set: a
    /// project is a bar group (Deskbar task 715d31b6), so a group folded under its caption before groups became projects
    /// left its id in AppState.InboxFoldedWorkspaces, and the project's own open/fold (InboxOpenProjects) is what counts.
    /// </summary>
    public static IReadOnlySet<Guid> Folded(IReadOnlySet<Guid> folded, IReadOnlyList<TaskProject> projects, IReadOnlyCollection<Guid> open) =>
        folded.Where(id => !open.Contains(id)).Concat(projects.Select(p => p.Id).Where(id => !open.Contains(id))).ToHashSet();

    /// <summary>
    /// The part of the Inbox a line waits on him in, for a project's counts and do-next list: its own section while that
    /// is one of the waiting ones (permission questions, questions, quiet sessions, a red main's fix, merges, deploys); for
    /// a pinned line, whose section is Pinned, the one its mark would give it in Needs you. None for any other line.
    /// </summary>
    // A subtask drawn under its parent (Nested) sits in its parent's section (InboxTabs: a block moves whole), so it is
    // read by its own mark too (review finding: one that asks under a working parent was not counted).
    public static Maybe<InboxSection> WaitingSection(InboxLine line) =>
        InboxTabs.IsPinned(line.Section)
            ? line.Tab == InboxTab.NeedsYou ? FromMark(line.Mark) : Maybe<InboxSection>.None
            : line.Nested ? FromMark(line.Mark)
            : line.Section is InboxSection.Permissions or InboxSection.Questions or InboxSection.WentQuiet
                or InboxSection.FixesRedMain or InboxSection.Merges or InboxSection.Deploys
                ? line.Section : Maybe<InboxSection>.None;

    static Maybe<InboxSection> FromMark(InboxMark mark) => mark switch
    {
        InboxMark.AsksPermission => InboxSection.Permissions,
        InboxMark.Asks => InboxSection.Questions,
        InboxMark.WentQuiet => InboxSection.WentQuiet,
        InboxMark.ReadyToMerge => InboxSection.Merges,
        InboxMark.WaitsForDeploy => InboxSection.Deploys,
        _ => Maybe<InboxSection>.None,
    };

    /// <summary>
    /// Each project's line (see the header), in the projects' order: its waiting counts, its do-next list and its actions,
    /// from <paramref name="lines"/>, every tab's lines (InboxView.Lines). A task counts for the project of ITS OWN
    /// workspace, even when it is drawn under a parent in another project's block; a task is counted once.
    /// </summary>
    /// <param name="taskOf">The task a line is for; none drops the line.</param>
    /// <param name="nextOf">
    /// The do-next list a project's assistant wrote (step 2, `task project-next`, AppState.ProjectNext) and still current
    /// (<see cref="CurrentNext"/>); none leaves the line with the list computed here.
    /// </param>
    /// <param name="greenOf">
    /// A task's own pull requests that are open with their checks passed, by the GitHub watch's last look
    /// (<see cref="GreenPulls"/>); none counts only the merges a task asked for.
    /// </param>
    // THE MERGE CHIP COUNTS EVERY GREEN OPEN PULL REQUEST (Deskbar task 626a3527, Petre: "merge count is off", then, asked
    // what it should count, "Every green open PR, asked or not"). It counted the tasks whose question asked for a merge,
    // so it said 2 while four of the project's pull requests were open and he merged three of them two minutes later: one
    // was green, but its session had not got round to asking yet. Now a merge is a pull request, not a task: the ones a
    // merge question names (a question naming none counts as one) together with every green open one of the project's
    // tasks, each once. A task with a green pull request and nothing else waiting joins the waiting lines as a merge, so
    // the chip's list and the do-next list show it; one that also asks a question stays a question there and is listed
    // under the merge chip as well (WithGreenPull).
    public static IReadOnlyList<InboxProjectSummary> Summaries(IReadOnlyList<InboxLine> lines, Func<Guid, Maybe<TaskItem>> taskOf,
        IReadOnlyList<TaskProject> projects, int doNext = DoNextCount, Func<Guid, Maybe<ProjectNext>>? nextOf = null,
        Func<TaskItem, IReadOnlyList<PullRequestLink>>? greenOf = null)
    {
        var projectOf = TaskProjects.ProjectOf(projects);
        var green = greenOf ?? (_ => []);
        var waiting = lines.DistinctBy(l => l.Id)
            .Select(line => (Line: line, Task: taskOf(line.Id), Section: WaitingSection(line)))
            .Where(x => x.Task.HasValue)
            // A snoozed or asleep task's pull request does not count (review finding): he put it away, and its line never
            // waits on him while it sleeps, even when it asks for a merge, though the watch still follows it.
            .Select(x => (x.Line, Task: x.Task.Value, x.Section,
                Green: x.Line.Section == InboxSection.Snoozed || x.Line.Asleep ? [] : green(x.Task.Value)))
            .Where(x => x.Section.HasValue || x.Green.Count > 0)
            // A line waiting only because of a green pull request counts in Merges' place in the section order.
            .Select(x => (x.Line, x.Task, Section: x.Section.GetValueOrDefault(InboxSection.Merges), Asked: x.Section.HasValue, x.Green,
                Project: x.Task.WorkspaceId.Bind(projectOf)))
            .Where(x => x.Project.HasValue)
            .ToArray();
        // The finished tasks Close finished would close (see FinishedToClose): its own count on the row, by project.
        var finished = lines.DistinctBy(l => l.Id)
            .Select(line => (Line: line, Task: taskOf(line.Id)))
            .Where(x => x.Task.HasValue && ClosesWithFinished(x.Line, x.Task.Value))
            .Select(x => (x.Line.Id, Project: x.Task.Value.WorkspaceId.Bind(projectOf)))
            .Where(x => x.Project.HasValue)
            .ToArray();
        return projects.Select(project =>
        {
            // In the Inbox's section order; inside a section the lines' own order (OrderBy is stable).
            var mine = waiting.Where(x => x.Project.Value == project.Id).OrderBy(x => x.Section).ToArray();
            var toClose = finished.Where(x => x.Project.Value == project.Id).Select(x => x.Id).ToArray();
            // The pull requests waiting for his merge, each once by its key: those a merge question names (a question that
            // names none, by its task), and every green open one.
            var merges = mine
                .Where(x => x.Asked && KindOf(x.Section) == WaitKind.Merge)
                .SelectMany(x => AskedPullRequests.In(x.Task.Question.GetValueOrDefault("")) is { Count: > 0 } asked
                    ? asked.Select(link => link.Key)
                    : [$"task:{x.Task.Id}"])
                .Concat(mine.SelectMany(x => x.Green.Select(link => link.Key)))
                .Distinct()
                .Count();
            return new InboxProjectSummary(project.Id, project.Name,
                mine.Count(x => x.Section is InboxSection.Permissions or InboxSection.Questions or InboxSection.WentQuiet),
                merges,
                mine.Count(x => x.Section == InboxSection.Deploys),
                mine.Take(doNext).Select(x => x.Line).ToArray(),
                // Step 2's two: the project's assistant (its page) and "What else do I need to do here" (asks it, its
                // answer comes back on the line). Neither has a count; 0 draws no number (TasksWindow.ProjectActions).
                [
                    new ProjectAction(ProjectActionKind.Assistant, "Assistant", 0),
                    new ProjectAction(ProjectActionKind.WhatElse, "What else do I need to do here", 0),
                    // Deskbar task e9aff00f: the assistant's page with a merge loop over every open pull request (MergeLoop).
                    new ProjectAction(ProjectActionKind.MergeLoop, MergeLoop.Label, 0),
                    // Deskbar task d1e06aa0: closes the project's finished tasks in one press; its count is how many.
                    new ProjectAction(ProjectActionKind.CloseFinished, CloseFinishedLabel, toClose.Length),
                ],
                (nextOf ?? (_ => Maybe<ProjectNext>.None))(project.Id))
            {
                FinishedToClose = toClose,
                // Every waiting line, for a pressed kind chip (Shown); DoNext is the first few of these.
                WaitingLines = mine.Select(x => x.Line).ToArray(),
                WithGreenPull = mine.Where(x => x.Green.Count > 0).Select(x => x.Line.Id).ToHashSet(),
            };
        }).ToArray();
    }

    // THE KIND CHIPS AND THE AGES (Deskbar task e72c3610, Petre picked option A of the mockup
    // docs/superpowers/mockups/2026-12-16-project-lines.html on 2026-12-19). The head's run-on "8 questions · 1 to merge"
    // became one chip per kind that waits (WaitKind); a press on a chip lists only that kind of the project's tasks, every
    // one of them, and a second press, or a press on another chip, changes or clears that. With no chip pressed the list is
    // the do-next list, as before. Each item says how long it has waited (InboxLine.Since), brighter once that is over
    // OldAfter, so one old question in a quiet project still stands out.

    /// <summary>How long a task may wait on him before its project's line draws its age brighter.</summary>
    public static readonly TimeSpan OldAfter = TimeSpan.FromDays(1);

    /// <summary>Whether a line that has waited since <paramref name="since"/> is old by <paramref name="now"/>.</summary>
    public static bool IsOld(DateTimeOffset since, DateTimeOffset now) => now - since > OldAfter;

    /// <summary>
    /// The kind chip a waiting section counts under, the same split as the summary's counts: an answer (permission
    /// questions, questions, quiet sessions), a merge (a red main's fix too), or a deploy.
    /// </summary>
    public static WaitKind KindOf(InboxSection section) => section switch
    {
        InboxSection.Merges or InboxSection.FixesRedMain => WaitKind.Merge,
        InboxSection.Deploys => WaitKind.Deploy,
        _ => WaitKind.Answer,
    };

    /// <summary>
    /// The lines a project's line lists: with no chip pressed, its do-next list; with one pressed, every waiting line of
    /// that kind, in the Inbox's section order.
    /// </summary>
    // A line with a green open pull request is a merge whatever else it waits for (Summaries, Deskbar task 626a3527).
    public static IReadOnlyList<InboxLine> Shown(InboxProjectSummary project, Maybe<WaitKind> pressed) =>
        pressed.HasNoValue ? project.DoNext
        : project.WaitingLines.Where(l =>
            (WaitingSection(l).Map(KindOf) is { HasValue: true } kind && kind.Value == pressed.Value)
            || (pressed.Value == WaitKind.Merge && project.WithGreenPull.Contains(l.Id))).ToArray();

    /// <summary>
    /// A task's own pull requests that the GitHub watch last saw open with their head commit's checks passed (Deskbar task
    /// 626a3527): the ones the project's merge chip counts whether or not the task asked for the merge.
    /// </summary>
    // From the watch's memory, not a fresh GitHub call: Seen is the state its last look found and ChecksSeen the head's
    // check rollup, both kept for every pull request in flight (RepoWatch.InFlight). A pull request the watch has not seen
    // is left out, as RedMainNotices.OpenPulls does: it may long be merged.
    public static IReadOnlyList<PullRequestLink> GreenPulls(TaskItem task, RepoWatchState watch) =>
        task.PullRequests
            .Where(link => watch.Seen.TryGetValue(link.Key, out var state) && state == PullRequestState.Open
                && watch.ChecksSeen.TryGetValue(link.Key, out var seen) && seen.Checks == HeadChecks.Success)
            .DistinctBy(link => link.Key)
            .ToArray();

    /// <summary>
    /// Every green open pull request the watch knows, as one comparable string, so a change to the set can repaint the
    /// Inbox (TaskService.StoreWatch).
    /// </summary>
    public static string GreenKeys(RepoWatchState watch) =>
        string.Join("\n", watch.Seen
            .Where(kv => kv.Value == PullRequestState.Open
                && watch.ChecksSeen.TryGetValue(kv.Key, out var seen) && seen.Checks == HeadChecks.Success)
            .Select(kv => kv.Key)
            .Order(StringComparer.Ordinal));

    // THE RED MAINS ON A PROJECT'S LINE (Deskbar task f4561130, "show red main somewhere clear"). A red main used to show
    // only through the tasks it touches: the owner's merge under Fixes red main, a waiting task's RED WITH MAIN band. With
    // nothing of the project in those places, a glance at the project's line said nothing about main being red. Now the
    // head carries a red chip per red main of the project's repositories, ahead of the kind chips.
    //
    // WHOSE RED MAIN IT IS (Deskbar task 964abf45, Petre: "is main red?", with iam.ge's line saying "main red" while every
    // iam.ge repository was green). Any pull request of any task, closed ones too, used to make a repository the project's:
    // two iam.ge tasks closed weeks before had each fixed something in Deskbar, so Deskbar's red main showed on iam.ge's
    // line. Now a red main shows on a project's line when one of these holds:
    //   * the repository's HOME is the project: more tasks (open or closed) with a pull request there are its than any
    //     other project's (IsHome; a tie counts for each). Closed ones count, so a quiet project keeps its repositories;
    //   * one of its tasks has a pull request open there now (the watch's Seen): that merge waits on the red main;
    //   * the red main's owner, awaited owner or sharer is one of its tasks.
    // The last two may bring in a repository of another project, so ProjectRedMain.Home says which it is and the chip
    // names a repository that is not the project's own (TasksWindow.RedMainChip).
    // A red main is shown only while the watch has looked at that repository lately (RedMainFreshFor): the records outlive restarts (RedMainsFile) and a repository with
    // nothing in flight is not polled, so a saved red main can be days stale and long green. Red runs in a repository
    // nobody watches are Deskbar task 4511d667's (the CI webhook), not this.

    /// <summary>How long after the watch's last successful look at a repository its red main still shows on a project's line.</summary>
    public static readonly TimeSpan RedMainFreshFor = TimeSpan.FromHours(1);

    /// <summary>
    /// The red mains of <paramref name="project"/>'s repositories that the watch saw lately (see RedMainFreshFor), ordered by
    /// repository, each with the task in flight that owns its fix (or, while nobody owns it, the one it waits for) when there
    /// is one, and a task of the project to open the run's link from.
    /// </summary>
    /// <param name="projectOf">A workspace's project (TaskProjects.ProjectOf), to tell whose repository it mostly is.</param>
    public static IReadOnlyList<ProjectRedMain> RedMainsOf(TaskProject project, RepoWatchState watch, IReadOnlyCollection<TaskItem> tasks,
        DateTimeOffset now, Func<Guid, Maybe<Guid>> projectOf)
    {
        var workspaces = project.Workspaces.ToHashSet();
        var mine = tasks.Where(t => t.WorkspaceId.HasValue && workspaces.Contains(t.WorkspaceId.Value)).ToArray();
        var ids = mine.Select(t => t.Id).ToHashSet();
        // The repositories a task of the project has a pull request open in, by the watch's last look.
        var openIn = mine.SelectMany(t => t.PullRequests)
            .Where(link => watch.Seen.TryGetValue(link.Key, out var state) && state == PullRequestState.Open)
            .Select(RepositoryOf)
            .ToHashSet();
        return watch.RedMains
            .Where(kv => watch.LastSuccess.TryGetValue(kv.Key, out var at) && now - at <= RedMainFreshFor)
            .Select(kv => (kv.Key, kv.Value, Home: IsHome(kv.Key, workspaces, tasks, projectOf)))
            .Where(kv => kv.Home || openIn.Contains(kv.Key)
                || kv.Value.Owner.HasValue && ids.Contains(kv.Value.Owner.Value)
                || kv.Value.Awaits.HasValue && ids.Contains(kv.Value.Awaits.Value)
                || kv.Value.Sharers.Any(ids.Contains))
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv =>
            {
                var ownerId = kv.Value.Owner.HasValue ? kv.Value.Owner : kv.Value.Awaits;
                // Only an owner still at work is named (RepoWatch.Flying), as RedMainNotices does: a saved record can keep
                // a done or closed owner.
                var owner = ownerId.HasValue
                    ? tasks.TryFirst(t => t.Id == ownerId.Value && RepoWatch.Flying(t))
                    : Maybe<TaskItem>.None;
                // The task the run's link is opened for (TasksBoard.OpenLink goes to its workspace): the owner, else the
                // project's newest task with a pull request in that repository, else any of its tasks.
                // Only the project's own owner (review finding): an owner in another project names that task in the
                // tooltip, but the click stays in this project's workspace.
                var anchor = owner.HasValue && ids.Contains(owner.Value.Id)
                    ? owner.Value.Id
                    : mine.Where(t => t.PullRequests.Any(l => RepositoryOf(l) == kv.Key)).Select(t => t.Id).LastOrDefault(mine.FirstOrDefault()?.Id ?? Guid.Empty);
                return new ProjectRedMain(kv.Key, kv.Value, anchor, owner.Map(t => t.Title), kv.Home);
            })
            .ToArray();
    }

    // Whether the project holding these workspaces is the repository's home: at least one of its tasks has a pull request
    // there, and no other project has more such tasks. A workspace in no project is counted as a project of its own, so
    // its work can be a repository's home too; a task on no workspace belongs to nobody and is left out.
    static bool IsHome(string repository, IReadOnlySet<Guid> workspaces, IReadOnlyCollection<TaskItem> tasks, Func<Guid, Maybe<Guid>> projectOf)
    {
        var working = tasks
            .Where(t => t.WorkspaceId.HasValue && t.PullRequests.Any(link => RepositoryOf(link) == repository))
            .Select(t => t.WorkspaceId.Value)
            .ToArray();
        var own = working.Count(workspaces.Contains);
        return own > 0 && working.Where(w => !workspaces.Contains(w))
            .GroupBy(w => projectOf(w).GetValueOrDefault(w))
            .All(other => other.Count() <= own);
    }

    /// <summary>
    /// Everything the red main chips read from the watch, as one comparable string at <paramref name="now"/>: each red
    /// main's run, checks and owner, the pull requests open in its repository (one opened there by a project's task brings
    /// the chip to that project's line), and whether the watch saw its repository lately (RedMainFreshFor). TaskService.StoreWatch
    /// repaints the Inbox when it changes (review finding): a red main's new run changes no owner or waiting list, and the
    /// first poll after a restart or the last one before a repository goes quiet changes only its freshness.
    /// </summary>
    public static string RedMainKeys(RepoWatchState watch, DateTimeOffset now) =>
        string.Join(";", watch.RedMains.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv =>
            $"{kv.Key}:{kv.Value.Branch}:{kv.Value.Url}:{kv.Value.At:O}:{string.Join(',', kv.Value.Checks)}:{kv.Value.Owner}:{kv.Value.Awaits}:"
            + string.Join(',', watch.Seen.Where(s => s.Value == PullRequestState.Open && s.Key.StartsWith($"{kv.Key}#", StringComparison.Ordinal))
                .Select(s => s.Key).Order(StringComparer.Ordinal)) + ":"
            + (watch.LastSuccess.TryGetValue(kv.Key, out var at) && now - at <= RedMainFreshFor)));

    static string RepositoryOf(PullRequestLink link) => $"{link.Owner}/{link.Repo}".ToLowerInvariant();

    /// <summary>The label of the project line's Close finished action.</summary>
    public const string CloseFinishedLabel = "Close finished";

    /// <summary>
    /// Whether the project line's Close finished closes this line's task (Deskbar task d1e06aa0, Petre: "add a button to
    /// close all done, finished, not pinned, not waiting tasks"): its mark is the plain Finished one, and it is not pinned.
    /// </summary>
    // WHY THE MARK DECIDES. The Finished mark (InboxTabs.MarkOf) is given only to a Done task that is not closed, not
    // snoozed, asks no permission, has no turn under way (DoneAtWork, and the turn override in InboxTabs) and whose change
    // is running already. The other Done marks are left out on purpose, as "not waiting":
    //   * FinishedNotRunning: merged, but its release or deploy is still to come, so it still waits on that;
    //   * DeployUnchecked: its session said it cannot tell whether it was deployed, so it waits on him to look;
    //   * Working: Claude is at it right now.
    // A pinned task (TaskItem.PinnedOnTop) stays even when finished: a pin is his own "keep this in view", and a task with
    // others is pinned by its first thread (TaskBoard.AddIssue), so neither is swept away by a bulk press. The mark is the
    // task's own wherever the line is drawn, so a finished subtask under its parent counts too (TasksBoard.CloseFinished
    // still skips any task the board would refuse or ask about, such as a parent with an open subtask).
    public static bool ClosesWithFinished(InboxLine line, TaskItem task) =>
        line.Mark == InboxMark.Finished && task.Status == TaskStatus.Done && !task.PinnedOnTop;

    /// <summary>
    /// The assistant's do-next list while it is current: written on <paramref name="today"/>, the local day. A list from an
    /// earlier day is yesterday's assistant's, and the tasks have moved on since (a fresh conversation each day, so today's
    /// assistant writes its own at its first wake); the project's line then shows the list Deskbar computes.
    /// </summary>
    public static Maybe<ProjectNext> CurrentNext(ProjectNext? next, DateOnly today) =>
        next is { } written && DateOnly.FromDateTime(written.At.LocalDateTime) == today ? written : Maybe<ProjectNext>.None;
}

/// <summary>
/// A project's line in the Inbox (InboxProjects.Summaries): the project, its name, how many of its tasks wait on him for an
/// answer (permission questions, questions, quiet sessions), for a merge, and for a deploy; the first of those as its
/// do-next list, in the Inbox's section order; and the actions on its row.
/// </summary>
/// <para>Step 2: <paramref name="Next"/>, the do-next list the project's assistant wrote today, drawn in place of DoNext.</para>
public sealed record InboxProjectSummary(Guid Project, string Name, int Questions, int Merges, int Deploys,
    IReadOnlyList<InboxLine> DoNext, IReadOnlyList<ProjectAction> Actions,
    Maybe<ProjectNext> Next = default)
{
    /// <summary>
    /// Step 2: what the project's assistant says to the user, its open question or its unread answer's first line, drawn on
    /// the line; none when it has nothing open. The app fills it from the assistant's record (TasksBoard.Inbox).
    /// </summary>
    public Maybe<string> AssistantSays { get; init; }

    /// <summary>Step 2: whether that is a question (it waits on him) rather than an answer to read.</summary>
    public bool AssistantAsks { get; init; }

    /// <summary>Step 2: the assistant was woken and he has not opened it since (ManagerRecord.Unread).</summary>
    public bool AssistantUnread { get; init; }

    /// <summary>
    /// Deskbar task f4561130: the red mains of the project's repositories, each a red chip on the line's head. The app fills
    /// it (TasksBoard.Inbox, InboxProjects.RedMainsOf); none by default.
    /// </summary>
    public IReadOnlyList<ProjectRedMain> RedMains { get; init; } = [];

    /// <summary>Everything that waits on him in the project.</summary>
    public int Waiting => Questions + Merges + Deploys;

    /// <summary>
    /// Deskbar task d1e06aa0: the project's tasks its Close finished action closes (InboxProjects.ClosesWithFinished), in
    /// the lines' order. The app takes out any its press would skip (TasksBoard.WithClosing).
    /// </summary>
    public IReadOnlyList<Guid> FinishedToClose { get; init; } = [];

    /// <summary>
    /// Every line of the project that waits on him, in the Inbox's section order (DoNext is the first of these). Deskbar
    /// task e72c3610: a pressed kind chip lists all of one kind (InboxProjects.Shown).
    /// </summary>
    public IReadOnlyList<InboxLine> WaitingLines { get; init; } = [];

    /// <summary>
    /// Deskbar task 626a3527: the waiting lines whose task has a green open pull request, which a pressed merge chip lists
    /// even when the line waits for an answer.
    /// </summary>
    public IReadOnlySet<Guid> WithGreenPull { get; init; } = new HashSet<Guid>();

    /// <summary>
    /// How many of the project's tasks wait on him for an answer or a deploy; for a merge, how many pull requests (every
    /// green open one and every one a task asked him to merge, InboxProjects.Summaries).
    /// </summary>
    public int CountOf(WaitKind kind) => kind switch
    {
        WaitKind.Merge => Merges,
        WaitKind.Deploy => Deploys,
        _ => Questions,
    };

    /// <summary>
    /// Deskbar task d1e06aa0: the tasks the project's last Close finished closed that are still in their undo window,
    /// filled by the app (TasksBoard.WithClosing); the row offers Undo for them while there are any.
    /// </summary>
    public IReadOnlyList<Guid> Closing { get; init; } = [];
}

/// <summary>
/// What an action on a project's line does. The app maps each kind to its handler; step 2 of the design adds the assistant's
/// actions here.
/// </summary>
public enum ProjectActionKind
{
    /// <summary>Step 2: opens the project's assistant on the manager page.</summary>
    Assistant,

    /// <summary>Step 2: asks the project's assistant what else the user needs to do; its answer shows on the line.</summary>
    WhatElse,

    /// <summary>
    /// Deskbar task d1e06aa0: closes every finished task of the project that is not pinned and waits on nothing
    /// (InboxProjects.ClosesWithFinished), each with the usual undo window. Its count is how many it would close.
    /// </summary>
    CloseFinished,

    /// <summary>
    /// Deskbar task e9aff00f: opens the project's assistant with Deskbar's merge loop card on its page (MergeLoop), a script
    /// over every open pull request that is not a draft, with a Run here button; no model turn writes it.
    /// </summary>
    MergeLoop,
}

/// <summary>An action on a project's line: what it does, its label, and the count shown beside it (0 draws it quiet).</summary>
public sealed record ProjectAction(ProjectActionKind Kind, string Label, int Count);

/// <summary>A pull request ready to merge, and the task it belongs to (MergeCommands.OwnerOf): not always the one that asked.</summary>
public sealed record ReadyPullRequest(PullRequestLink Link, Guid Task, string TaskTitle);

// MERGE COMMANDS (Petre on the design: "it should also have frequently used actions accessible all the time - generate
// merge commands"). A button on a project's line at first; since 2026-12-16 the user's merge-commands skill, which Deskbar
// writes into ~/.claude/skills (ClaudeSkill.MergeCommandsText) so a session in any repo can print the list for that repo,
// read through `task merge-commands [--repo owner/name]` (RemoteControl.Tasks). WHICH PULL REQUESTS: those a task asks
// him to merge, and only those (AskedPullRequests
// .AsksMerge: a question that only asks for a merge, with the pull request's link). A session asks that once its pull
// request is open and its checks are green (the task prompt's rule: "Merge [PR 512](...): CI is green"), and the ask is
// taken back once the pull request is merged or closed (AskedPullRequests.Settlements), so "asked to merge" is the green,
// open, waiting-on-him list without asking GitHub again. A merge another person must make never gets that ask
// (AskedPullRequests.WaitsOnOthersMerge).
// THE COMMAND is gh's, with "Rebase and merge" (the repositories' rule: PRs merge with Rebase and merge, never squash).
// Deskbar only writes the text: Claude never merges, and neither does this.
// WHILE MAIN IS RED (Deskbar-reports #172) a pull request that does not fix it gets no command: it is listed apart, with
// why it waits (RepoWatch.HeldByRedMain), so neither a pasted block nor a merge loop a session writes from this text merges
// onto the red main. The same goes for one whose own required check is not green, in the repositories that require one
// (Deskbar-reports #194, RepoWatch.HeldByTests); a command given there names the commit whose check was green.
// WHOSE A PULL REQUEST IS (Deskbar-reports #196): a task can ask for the merge of pull requests it only names, as a reminder
// listing every new one does, and those stood in the reminder's project under the reminder's title. The task that RECORDS
// a pull request (TaskItem.PullRequests or DeployPullRequests) is the one it belongs to, for its title and for its
// project (OwnerOf, HomesOf). This is per pull request, unlike the merge loop, which merges whole repositories and so goes
// by who owns the repository (MergeLoop.Repositories): a task's own pull request in another project's repository stays
// in the task's project here.
public static class MergeCommands
{
    /// <summary>
    /// The pull requests the tasks ask him to merge, each once, in the tasks' order, each with the task it belongs to.
    /// <paramref name="tasks"/> is the whole board: the owner need not be a task that asks.
    /// </summary>
    public static IReadOnlyList<ReadyPullRequest> Ready(IReadOnlyList<TaskItem> tasks) =>
        Listing(Asked(tasks), tasks);

    /// <summary>
    /// One project's part of <see cref="Ready(IReadOnlyList{TaskItem})"/>: the pull requests that belong to it, whichever
    /// project's task asks for the merge (Deskbar-reports #196).
    /// </summary>
    public static IReadOnlyList<ReadyPullRequest> Ready(TaskBoard board, IReadOnlyList<TaskProject> projects, TaskProject project)
    {
        // Which projects own each repository, for the pull requests no task records.
        var owned = projects.Select(p => (p.Id, Repositories: MergeLoop.Repositories(board, projects, p))).ToArray();
        return Listing(Asked(board.Tasks).Where(a => HomesOf(a.Link, a.Asker, board.Tasks, projects, owned).Contains(project.Id)), board.Tasks);
    }

    // Every pull request the merge asks name, each once, with the task that asks: one that records it before one that only
    // names it, so a reminder earlier on the board cannot decide whose it is. One asker each means one owner each.
    static IEnumerable<(PullRequestLink Link, TaskItem Asker)> Asked(IReadOnlyList<TaskItem> tasks) =>
        tasks.Where(AskedPullRequests.AsksMerge)
            .SelectMany(task => AskedPullRequests.In(task.Question.GetValueOrDefault("")).Select(link => (Link: link, Asker: task)))
            .GroupBy(a => a.Link.Key)
            .Select(asks => asks.TryFirst(a => AskedPullRequests.Records(a.Asker, a.Link)).GetValueOrDefault(asks.First()));

    // Each pull request under its owner's title; under the asker's when no task records it.
    static IReadOnlyList<ReadyPullRequest> Listing(IEnumerable<(PullRequestLink Link, TaskItem Asker)> asked, IReadOnlyList<TaskItem> tasks) =>
        asked.Select(a => (a.Link, Task: OwnerOf(a.Link, a.Asker, tasks).GetValueOrDefault(a.Asker)))
            .Select(x => new ReadyPullRequest(x.Link, x.Task.Id, x.Task.Title))
            .ToArray();

    // The task a pull request belongs to: the asking one when it records it, else an open task that does, else the newest
    // closed one (MergeLoop.Owner's order); none when no task records it.
    static Maybe<TaskItem> OwnerOf(PullRequestLink link, TaskItem asker, IReadOnlyList<TaskItem> tasks)
    {
        var owners = tasks.Where(t => AskedPullRequests.Records(t, link)).ToArray();
        return owners.TryFirst(t => t.Id == asker.Id)
            .Or(() => owners.TryFirst(t => t.IsOpen))
            .Or(() => owners.TryLast());
    }

    // The projects a pull request is listed in: its owner's, and so none when the owner is filed in no project (`task
    // merge-commands` still lists it). With no owner, those that own its repository (several on a tie); when none does,
    // the asker's, so an ask made in a project is not lost from every list.
    static IReadOnlyList<Guid> HomesOf(PullRequestLink link, TaskItem asker, IReadOnlyList<TaskItem> tasks,
        IReadOnlyList<TaskProject> projects, IReadOnlyList<(Guid Id, IReadOnlyList<string> Repositories)> owned)
    {
        Maybe<Guid> ProjectOf(TaskItem task) => task.WorkspaceId.Bind(TaskProjects.ProjectOf(projects));
        var owner = OwnerOf(link, asker, tasks);
        if (owner.HasValue) return ProjectOf(owner.Value).Map(id => new[] { id }).GetValueOrDefault([]);
        var repository = owned.Where(o => o.Repositories.Contains(link.Repository)).Select(o => o.Id).ToArray();
        return repository.Length > 0 ? repository : ProjectOf(asker).Map(id => new[] { id }).GetValueOrDefault([]);
    }

    /// <summary>
    /// The pull requests in one repository, "owner/name" as gh names it, any case (GitHub's own names ignore case); an
    /// empty name keeps them all.
    /// </summary>
    public static IReadOnlyList<ReadyPullRequest> In(IReadOnlyList<ReadyPullRequest> ready, string repository) =>
        string.IsNullOrWhiteSpace(repository)
            ? ready
            : ready.Where(p => p.Link.Repository == repository.Trim().ToLowerInvariant()).ToArray();

    /// <summary>
    /// The gh command that merges one pull request, with Rebase and merge; with a <paramref name="head"/>, only while that is
    /// still the branch's last commit.
    /// </summary>
    public static string Command(PullRequestLink link, Maybe<string> head = default) =>
        $"gh pr merge {link.Number} --repo {link.Owner}/{link.Repo} --rebase{head.Map(h => $" --match-head-commit {h}").GetValueOrDefault("")}";

    /// <summary>
    /// The text the skill prints: a heading naming the scope (a repository, or "Every repository"), each pull request with
    /// its task and link, then the held ones with the reason and no command (<paramref name="heldBy"/>, RepoWatch.Held), then
    /// every command, one per line, so the block can be pasted into a shell as it is. <paramref name="headOf"/> gives the
    /// commit a command names, where there is one (RepoWatch.GreenHead).
    /// </summary>
    public static string Text(string scope, IReadOnlyList<ReadyPullRequest> asked, Func<PullRequestLink, Maybe<string>> heldBy,
        Func<PullRequestLink, Maybe<string>>? headOf = null)
    {
        var judged = asked.Select(p => (Pull: p, Why: heldBy(p.Link))).ToArray();
        var ready = judged.Where(x => x.Why.HasNoValue).Select(x => x.Pull).ToArray();
        var held = judged.Where(x => x.Why.HasValue).ToArray();
        if (judged.Length == 0) return $"{scope}: nothing is ready to merge.";
        return string.Join("\n", new[]
            {
                ready.Length == 0 ? $"{scope}: nothing can merge now" : $"{scope}: {Counted(ready.Length)} ready to merge",
                "",
            }
            .Concat(ready.SelectMany(Listed))
            // One paragraph per reason: the reason once, then the pull requests it holds.
            .Concat(held.GroupBy(x => x.Why.Value).SelectMany(g => new[]
                {
                    $"HELD, {Counted(g.Count())}: {g.Key}.",
                    "Leave these out of any merge command or loop while that is so:",
                    "",
                }.Concat(g.SelectMany(x => Listed(x.Pull)))))
            .Concat(ready.Select(p => Command(p.Link, headOf?.Invoke(p.Link) ?? Maybe<string>.None))))
            .TrimEnd('\n');
    }

    static string Counted(int count) => $"{count} pull request{(count == 1 ? "" : "s")}";

    // A pull request as the text lists it: its label with its task's title, its link, and a blank line.
    static IEnumerable<string> Listed(ReadyPullRequest p) => [$"{p.Link.Label}: {p.TaskTitle}", p.Link.Url, ""];
}

/// <summary>
/// What a project's waiting task waits on him for, one kind chip each on the project's line (Deskbar task e72c3610): an
/// answer, a merge or a deploy.
/// </summary>
public enum WaitKind { Answer, Merge, Deploy }

/// <summary>
/// A red main on a project's line (Deskbar task f4561130, InboxProjects.RedMainsOf): the repository ("owner/repo" lower
/// case), the watch's record, the task the run's link is opened for, and the title of the task in flight that owns the fix,
/// none while nobody does. <paramref name="Home"/> is whether the repository is the project's own (InboxProjects.IsHome).
/// </summary>
public sealed record ProjectRedMain(string Repository, RedMain Red, Guid Anchor, Maybe<string> OwnerTitle, bool Home)
{
    /// <summary>
    /// The chip's words: "main red" for the project's one red main in its own repository, else with the repository's name
    /// in front, "deskbar main red", so a red main elsewhere is never read as the project's (Deskbar task 964abf45).
    /// </summary>
    public string Words(bool alone) =>
        alone && Home ? $"{Red.Branch} red" : $"{Repository.Split('/').Last()} {Red.Branch} red";
}
