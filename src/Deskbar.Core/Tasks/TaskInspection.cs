using CSharpFunctionalExtensions;
using System.Text;
using System.Text.RegularExpressions;

namespace Deskbar.Core.Tasks;

// THE TASK INSPECTOR: WHAT IS WRONG ACROSS THE BOARD, FOUND WITHOUT A MODEL (Deskbar task 9a61011a). Asked for on the
// "every slot is free" task (d9e8af73), where six release-run nudges sat under "Waiting for a slot" for an hour after a
// Deskbar restart until the user started them by hand. The user: a periodic inspector that "goes through every open task,
// finds what is wrong (a wake held while slots are free, a stuck session, a merged PR nobody finishes, a red main nobody
// takes), files a task or an issue for each problem, starts it, and nudges the affected tasks or the user. It does what
// the user does by hand today. Also a button or menu item in Deskbar to run it on demand".
//
// NOT A SECOND MECHANISM. The task asked to build on the timed sweep (task 636e2394, ManagerSweep), not beside it. So the
// split is the one the sweep already has for shared pull requests: Deskbar finds the problems here, deterministically,
// from what it already knows (the board, the repo watch, the held messages, the sessions list); the manager, which can
// read a transcript, judge, comment, file and start, acts on them. The findings ride two roads:
//   * the timed sweep's message (ManagerSweep.Message), every three hours when the manager is idle;
//   * on demand, `deskbar task manager inspect` or the manager page's Inspect button (ManagerActions.Inspect), which wakes
//     the manager with Wake(findings) by the usage alert's road, so the manager's conversation is kept.
//
// THE FOUR CHECKS (Find). Each has a grace period, so a problem a running rule is about to settle is not reported:
//   * HeldWake: a message to a session held for HeldAfter. Deskbar only holds a message for a slot, so one held that
//     long means either the slots are full of sessions that only wait (the d9e8af73 case: idle sessions counted as
//     running after a restart) or a slot is free and the release did not fire (a Deskbar bug). Both are shown with the
//     slot count, so the manager can tell them apart.
//   * Stuck: a task's live session listed busy in one turn for StuckAfter with nothing said on the task in that time.
//     The stall rule (StalledTasks) already handles a session whose turn ENDED quietly; a turn that never ends is what
//     it cannot see.
//   * MergedUnfinished: an open, not Done task of a session whose every pull request GitHub says merged, quiet for
//     MergedAfter. The release, deploy and done steps are the session's; nobody else notices they never came.
//   * RedMainUntaken: a repository's main red for RedAfter with no task owning the fix (RedMain.Owner and Awaits empty,
//     or the owner no longer in flight). The repo watch hands the fix to the task whose merge broke it; a red main from
//     elsewhere (a push, a scheduled run) has nobody.
//
// GITHUB ISSUES AND THEIR TASKS (the user, on this task: "let that task inspector also look at github issues and their
// linking with the deskbar tasks, identify if anything needs to be assigned to the current user or a task be created";
// "Issues in this PR too"). These need GitHub, which the board does not hold, so ManagerActions keeps a snapshot
// (IssueSnapshot) it refreshes in the background every ScanEvery, and before an Inspect, with two of the Claude inbox's
// own questions: every open issue and pull request assigned to the user (any label), and the open issues labelled claude
// that nobody is assigned to in the repositories the board works in but Team intake does not cover (ScanRepos). The
// inbox already takes what is labelled claude and assigned, and Team intake's repositories; these checks find what falls
// between them. A snapshot that failed or never ran gives no issue findings, never a guess.
//   * AssignedUnlinked: assigned to the user, open, IssueAfter quiet, and no task on the board holds it (its issues, its
//     pull requests, or its link in a task's own words). Work nobody tracks: a task should be made.
//   * AssignedClosedTask: the same, but the only tasks holding it are closed. The work was given up or finished
//     elsewhere, and the issue still says it is the user's.
//   * UnassignedClaude: labelled claude, nobody assigned, IssueAfter quiet, in a repository the board works in outside
//     Team intake: no Deskbar will ever take it. It needs assigning to the user (or the repository added to the intake).
//   * IssueClosedTaskOpen: an open task picked up from an issue (side Picked) whose every such issue has closed, not Done,
//     no question, quiet for MergedAfter. The issue watch told its session of the close; nothing came of it.
//
// GITHUB ACTIONS RUNS (Deskbar tasks a4dc53da and 08f94ea2): RunnerWait, SlowStep and RunPileUp, one finding per kind and
// repository, from a snapshot of the recent runs of the project's repositories (RunHealth has the rules, the thresholds and
// why they are here). They wake the project's assistant by themselves (AssistantWakes), since no task owns them.
//
// A PURE CLASS: the facts come in (InspectionFacts), the findings go out. ManagerActions gathers the facts.

/// <summary>What the inspector found wrong, one problem each.</summary>
public enum FindingKind { HeldWake, Stuck, MergedUnfinished, RedMainUntaken, AssignedUnlinked, AssignedClosedTask, UnassignedClaude, IssueClosedTaskOpen, RunnerWait, SlowStep, RunPileUp }

/// <summary>
/// One problem: its kind, the task it is about (none for a red main nobody owns), and the line the manager reads, which
/// already names the task by its short id and title.
/// </summary>
public sealed record Finding(FindingKind Kind, Maybe<Guid> TaskId, string Line)
{
    /// <summary>
    /// What makes two findings the same problem, for the memory of what was already handed to the manager
    /// (TaskInspection.Unreported): the kind and the task, or for a finding with no task (a red main, an issue) the first
    /// word of its line, which is the repository or the issue's link.
    /// </summary>
    public string Key => $"{Kind}:{TaskId.Map(id => id.ToString()).GetValueOrDefault(Line.Split(' ')[0])}";

    /// <summary>When the newest evidence of a run finding is from (RunHealth); none for the other kinds, which stand for as long as they are found.</summary>
    public Maybe<DateTimeOffset> Since { get; init; }
}

/// <summary>A message to a session Deskbar holds for a slot (CommentWaker's held list): its task, what it is and how long it waited.</summary>
public sealed record HeldWake(Guid TaskId, string What, TimeSpan Waited);

/// <summary>
/// What GitHub said at <paramref name="At"/>: the open issues and pull requests assigned to the user, and the open issues
/// labelled claude that nobody is assigned to in the repositories ScanRepos named (the Claude inbox's thread shape).
/// </summary>
/// <paramref name="InboxOwns"/> are the assigned threads labelled claude, the Claude inbox's own: it takes them, or leaves
/// them alone on purpose (a claim another PC of the login won, a bot's assignment), so the inspector never reports them.
public sealed record IssueSnapshot(DateTimeOffset At, IReadOnlyList<InboxThread> Assigned, IReadOnlyList<InboxThread> Unassigned)
{
    public IReadOnlyList<InboxThread> InboxOwns { get; init; } = [];
}

/// <summary>
/// Everything the inspector reads, gathered by the app at one moment.
/// <paramref name="Held"/> leaves out messages the user held and ones waiting for the usage limit (CommentWaker.HeldCount's
/// own filter): those wait on purpose. <paramref name="Running"/> and <paramref name="Cap"/> are the sessions counted as
/// running and the most that may run (ClaudeSessions). <paramref name="TurnsStarted"/> is when each session's current
/// turn began, by session id (TaskService.TurnsStarted).
/// </summary>
public sealed record InspectionFacts(
    TaskBoard Board,
    RepoWatchState Watch,
    IReadOnlyCollection<ClaudeAgent> Listed,
    IReadOnlyList<HeldWake> Held,
    int Running,
    int Cap,
    IReadOnlyDictionary<string, DateTimeOffset> TurnsStarted,
    Func<PullRequestLink, Maybe<PullRequestState>> StateOf,
    DateTimeOffset Now)
{
    /// <summary>The last GitHub issue snapshot (ManagerActions), or none when it never succeeded: then no issue findings.</summary>
    public Maybe<IssueSnapshot> Issues { get; init; }

    /// <summary>The last look at the repositories' workflow runs (ManagerActions), or none when it never succeeded: then no run findings.</summary>
    public Maybe<RunSnapshot> Runs { get; init; }
}

public static class TaskInspection
{
    /// <summary>A held message is a problem once it waited this long: a slot turns over in minutes on a normal day.</summary>
    public static readonly TimeSpan HeldAfter = TimeSpan.FromMinutes(30);

    /// <summary>A session busy in one turn this long with nothing said on its task is a problem.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromHours(3);

    /// <summary>A task whose work merged and that has been quiet this long is a problem: release, deploy and done take less.</summary>
    public static readonly TimeSpan MergedAfter = TimeSpan.FromHours(2);

    /// <summary>A red main nobody owns this long is a problem; the repo watch hands a fix out at its next poll when it can.</summary>
    public static readonly TimeSpan RedAfter = TimeSpan.FromMinutes(30);

    /// <summary>
    /// An issue is a problem once it has been quiet this long (GitHub's updated_at): the Claude inbox takes a labelled,
    /// assigned thread within minutes, and a fresh assignment deserves a moment for its person to act.
    /// </summary>
    public static readonly TimeSpan IssueAfter = TimeSpan.FromHours(1);

    /// <summary>How often ManagerActions asks GitHub for a fresh IssueSnapshot: each look is a few gh calls, mostly 304s.</summary>
    public static readonly TimeSpan ScanEvery = TimeSpan.FromMinutes(30);

    /// <summary>
    /// A snapshot older than this gives no issue findings: scans that keep failing (gh signed out, offline) must not
    /// report issues that may have closed hours ago.
    /// </summary>
    public static readonly TimeSpan SnapshotStale = TimeSpan.FromHours(1);

    /// <summary>
    /// A finding already handed to the manager by a sweep is not handed again for this long (Unreported), so a problem
    /// the manager or the user chose to leave does not come back every three hours. An Inspect hands everything.
    /// </summary>
    public static readonly TimeSpan RepeatAfter = TimeSpan.FromHours(24);

    /// <summary>At most this many repositories are asked for unassigned claude issues in one scan, so a big board stays cheap.</summary>
    public const int ReposScanned = 15;

    /// <summary>At most this many findings of one kind go into a message, so a bad hour stays readable.</summary>
    public const int PerKind = 10;

    /// <summary>Every problem found, in the order of FindingKind, oldest first within a kind.</summary>
    public static IReadOnlyList<Finding> Find(InspectionFacts facts)
    {
        var open = facts.Board.Tasks.Where(t => t.IsOpen).ToDictionary(t => t.Id);
        // A snapshot from a scan too long ago is no evidence of anything now.
        var issues = facts.Issues.Where(snapshot => facts.Now - snapshot.At <= SnapshotStale);
        return HeldWakes(facts, open)
            .Concat(Stuck(facts, open))
            .Concat(MergedUnfinished(facts, open))
            .Concat(RedMainsUntaken(facts, open))
            .Concat(issues.Map(snapshot => AssignedThreads(facts, snapshot)).GetValueOrDefault([]))
            .Concat(issues.Map(snapshot => UnassignedClaude(facts, snapshot)).GetValueOrDefault([]))
            .Concat(IssueClosedTaskOpen(facts, open))
            .Concat(facts.Runs.Where(runs => facts.Now - runs.At <= SnapshotStale).Map(RunHealth.Find).GetValueOrDefault([]))
            .ToList();
    }

    /// <summary>
    /// The repositories a scan asks for unassigned claude issues: the lower-case "owner/repo" of every open task's pull
    /// requests and issues (not the briefing issues, which live in the task-issues repository), less Team intake's, which
    /// the inbox already takes. Most used first, at most ReposScanned.
    /// </summary>
    public static IReadOnlyList<string> ScanRepos(TaskBoard board, IReadOnlyCollection<string> intake)
    {
        var skip = intake.Select(r => r.ToLowerInvariant()).ToHashSet();
        return board.Tasks.Where(t => t.IsOpen)
            .SelectMany(t => t.PullRequests.Select(p => p.Repository)
                .Concat(t.Issues.Where(i => i.Side != IssueSide.Briefing).Select(i => $"{i.Link.Owner}/{i.Link.Repo}".ToLowerInvariant())))
            .Where(repo => !skip.Contains(repo))
            .GroupBy(repo => repo)
            .OrderByDescending(g => g.Count())
            .Take(ReposScanned)
            .Select(g => g.Key)
            .ToList();
    }

    // AssignedUnlinked and AssignedClosedTask: each thread assigned to the user, quiet for IssueAfter, by the tasks that
    // hold it. Any open holder: tracked, fine. Only closed holders: AssignedClosedTask. None: AssignedUnlinked.
    // The inbox's own threads (InboxOwns) are left out. A closed task holds a thread only by its links, not its words:
    // the words of every closed task on a long board would cost the UI thread a regex each, for a hint at best.
    static IEnumerable<Finding> AssignedThreads(InspectionFacts facts, IssueSnapshot issues)
    {
        var inboxOwns = issues.InboxOwns.Select(t => t.Link.Key).ToHashSet();
        return issues.Assigned
            .Where(thread => facts.Now - thread.UpdatedAt >= IssueAfter && !inboxOwns.Contains(thread.Link.Key))
            .Select(thread => (Thread: thread, Holders: facts.Board.Tasks
                .Where(t => t.IsOpen ? Holds(t, thread.Link) : HoldsByLink(t, thread.Link)).ToList()))
            .Where(x => !x.Holders.Any(t => t.IsOpen))
            .OrderBy(x => x.Thread.UpdatedAt)
            .Select(x => x.Holders.Count == 0
                ? new Finding(FindingKind.AssignedUnlinked, Maybe<Guid>.None,
                    $"{x.Thread.Link.Url} \"{x.Thread.Title}\", quiet for {Took(facts.Now - x.Thread.UpdatedAt)}")
                : new Finding(FindingKind.AssignedClosedTask, x.Holders[0].Id,
                    $"{x.Thread.Link.Url} \"{x.Thread.Title}\" is still open and assigned to the user; its task {Name(x.Holders[0])} is closed"));
    }

    // UnassignedClaude: labelled claude, nobody assigned, quiet for IssueAfter, and no task holds it yet (one that does
    // is being worked on; its assignment is a nicety, not a gap).
    static IEnumerable<Finding> UnassignedClaude(InspectionFacts facts, IssueSnapshot issues) =>
        issues.Unassigned
            .Where(thread => facts.Now - thread.UpdatedAt >= IssueAfter && !facts.Board.Tasks.Any(t => t.IsOpen && Holds(t, thread.Link)))
            .OrderBy(thread => thread.UpdatedAt)
            .Select(thread => new Finding(FindingKind.UnassignedClaude, Maybe<Guid>.None,
                $"{thread.Link.Url} \"{thread.Title}\" by {thread.Author}, unassigned for {Took(facts.Now - thread.UpdatedAt)}"));

    // IssueClosedTaskOpen: from the board alone, so it needs no snapshot.
    static IEnumerable<Finding> IssueClosedTaskOpen(InspectionFacts facts, IReadOnlyDictionary<Guid, TaskItem> open) =>
        open.Values
            .Where(t => t.Status != TaskStatus.Done && !t.IsBetweenRuns && t.Question.HasNoValue && facts.Now - t.UpdatedAt >= MergedAfter)
            .Select(t => (Task: t, Picked: t.Issues.Where(i => i.Side == IssueSide.Picked).ToList()))
            .Where(x => x.Picked.Count > 0 && x.Picked.All(i => i.Closed))
            .OrderBy(x => x.Task.UpdatedAt)
            .Select(x => new Finding(FindingKind.IssueClosedTaskOpen, x.Task.Id,
                $"{Name(x.Task)}: {string.Join(", ", x.Picked.Select(i => i.Link.Label))} closed, and the task has been quiet for {Took(facts.Now - x.Task.UpdatedAt)}"));

    // Whether a task holds a thread: one of its issues, its own or deploy pull requests, or the thread's link or label
    // ("repo#12", "repo #12", "repo PR #12", "repo issue #12") in its own words. Words are a hint the manager checks; the links are certain.
    static bool Holds(TaskItem task, IssueLink link) =>
        HoldsByLink(task, link)
        || Regex.IsMatch(string.Join("\n", new[] { task.Title, task.StatusLine, task.Description }),
            $@"github\.com/{Regex.Escape(link.Owner)}/{Regex.Escape(link.Repo)}/(issues|pull)/{link.Number}(?!\d)|(?<![\w./-]){Regex.Escape(link.Repo)}\s?(?:(?:PR|issue) )?#{link.Number}(?!\d)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // HeldWake: one line per task (a task can have several messages held), its longest wait, a closed task's left out
    // (the waker drops those on its next pass).
    static IEnumerable<Finding> HeldWakes(InspectionFacts facts, IReadOnlyDictionary<Guid, TaskItem> open) =>
        facts.Held
            .Where(h => h.Waited >= HeldAfter && open.ContainsKey(h.TaskId))
            .GroupBy(h => h.TaskId)
            .Select(g => g.MaxBy(h => h.Waited)!)
            .OrderByDescending(h => h.Waited)
            .Select(h => new Finding(FindingKind.HeldWake, h.TaskId,
                $"{Name(open[h.TaskId])}: its {h.What} has waited {Took(h.Waited)} for a slot"));

    // Stuck: the task's live session, found in the list by its id, busy with a process, its turn older than StuckAfter
    // and the task unchanged for as long. A turn with no start mark (a restart lost it) counts from the task's own last
    // change only. A task waiting on the user is the user's, not stuck.
    static IEnumerable<Finding> Stuck(InspectionFacts facts, IReadOnlyDictionary<Guid, TaskItem> open) =>
        open.Values
            .Where(t => t.Status == TaskStatus.InProgress && t.Question.HasNoValue && facts.Now - t.UpdatedAt >= StuckAfter)
            .SelectMany(t => t.Sessions.Where(s => s.IsLive)
                .Where(s => facts.Listed.Any(a => a.SessionId == s.Id && a.HasProcess && a.Busy && !a.WaitsOnPrompt))
                .Where(s => !facts.TurnsStarted.TryGetValue(s.Id, out var began) || facts.Now - began >= StuckAfter)
                .Take(1)
                .Select(s => (Task: t, Quiet: facts.Now - Later(t.UpdatedAt, facts.TurnsStarted.GetValueOrDefault(s.Id)), Session: s.Id)))
            .OrderByDescending(x => x.Quiet)
            .Select(x => new Finding(FindingKind.Stuck, x.Task.Id,
                $"{Name(x.Task)}: its session {x.Session[..8]} has been busy in one turn with nothing said on the task for {Took(x.Quiet)}"));

    // MergedUnfinished: a Claude task in flight (RepoWatch.Flying: open, not Done, not between runs) with at least one
    // pull request, each either merged or closed unmerged, at least one merged, by the repo watch's word (Seen) or the
    // running-change watch's (StateOf), and the task quiet for MergedAfter. One still open, or unknown, is not finished
    // work. A question to the user puts the next move with the user.
    static IEnumerable<Finding> MergedUnfinished(InspectionFacts facts, IReadOnlyDictionary<Guid, TaskItem> open) =>
        open.Values
            .Where(t => RepoWatch.Flying(t) && t.Question.HasNoValue && t.PullRequests.Count > 0 && facts.Now - t.UpdatedAt >= MergedAfter)
            .Select(t => (Task: t, States: t.PullRequests.Select(l => StateOf(facts, l)).ToList()))
            .Where(x => x.States.All(s => s is { HasValue: true, Value: PullRequestState.Merged or PullRequestState.Closed })
                && x.States.Any(s => s is { HasValue: true, Value: PullRequestState.Merged }))
            .OrderBy(x => x.Task.UpdatedAt)
            .Select(x => new Finding(FindingKind.MergedUnfinished, x.Task.Id,
                $"{Name(x.Task)}: {string.Join(", ", x.Task.PullRequests.Select(l => l.Label))} merged, and the task has been quiet for {Took(facts.Now - x.Task.UpdatedAt)} without being marked done"));

    // RedMainUntaken: a red main with no owner and nobody awaiting it, or one whose owner is no longer in flight (Done,
    // closed or gone: a record can outlive its owner, RedMainNotices reads it the same way).
    static IEnumerable<Finding> RedMainsUntaken(InspectionFacts facts, IReadOnlyDictionary<Guid, TaskItem> open) =>
        facts.Watch.RedMains
            .Where(pair => facts.Now - pair.Value.At >= RedAfter)
            .Where(pair => !Taken(pair.Value.Owner, open) && !Taken(pair.Value.Awaits, open))
            .OrderBy(pair => pair.Value.At)
            .Select(pair => new Finding(FindingKind.RedMainUntaken, Maybe<Guid>.None,
                $"{pair.Key} {pair.Value.Branch} has been red for {Took(facts.Now - pair.Value.At)} with no task fixing it"
                + (pair.Value.Checks.Count > 0 ? $" (failed: {string.Join(", ", pair.Value.Checks)})" : "")
                + (pair.Value.Url.Length > 0 ? $": {pair.Value.Url}" : "")));

    static bool Taken(Maybe<Guid> id, IReadOnlyDictionary<Guid, TaskItem> open) =>
        id.HasValue && open.GetValueOrDefault(id.Value) is { } task && RepoWatch.Flying(task);

    // What GitHub last said about a pull request: the repo watch's Seen first (it follows tasks in flight), else the
    // running-change watch's answer.
    static Maybe<PullRequestState> StateOf(InspectionFacts facts, PullRequestLink link) =>
        facts.Watch.Seen.TryGetValue(link.Key, out var seen) ? Maybe.From(seen) : facts.StateOf(link);

    // Whether one of the task's recorded issues or pull requests is the thread.
    static bool HoldsByLink(TaskItem task, IssueLink link) =>
        task.Issues.Any(i => i.Link.Key == link.Key)
        || task.PullRequests.Concat(task.DeployPullRequests).Any(p => p.Key == link.Key);

    /// <summary>
    /// The findings a sweep hands the manager: those not handed within RepeatAfter (by Key), and the memory with these
    /// added and entries past RepeatAfter dropped. Pure, so the rule is tested; ManagerActions keeps the memory.
    /// </summary>
    public static (IReadOnlyList<Finding> Fresh, IReadOnlyDictionary<string, DateTimeOffset> Reported) Unreported(
        IReadOnlyList<Finding> findings, IReadOnlyDictionary<string, DateTimeOffset> reported, DateTimeOffset now)
    {
        var kept = reported.Where(pair => now - pair.Value < RepeatAfter).ToDictionary(pair => pair.Key, pair => pair.Value);
        var fresh = findings.Where(f => !kept.ContainsKey(f.Key)).ToList();
        return (fresh, kept.Concat(fresh.DistinctBy(f => f.Key).Select(f => KeyValuePair.Create(f.Key, now))).ToDictionary());
    }

    /// <summary>
    /// The repositories whose workflow runs a project's assistant looks at: those its open tasks work in, less any that
    /// another project has more open tasks in (a tie goes to the project listed first), so one slow run is reported by one
    /// assistant. Most used first, at most ReposScanned.
    /// </summary>
    public static IReadOnlyList<string> RunRepos(TaskBoard board, IReadOnlyList<TaskProject> projects, TaskProject mine) =>
        projects
            .SelectMany((project, order) => WorkedIn(TaskProjects.Scope(board, project).Tasks)
                .GroupBy(repo => repo)
                .Select(g => (Repo: g.Key, project.Id, order, Uses: g.Count())))
            .GroupBy(x => x.Repo)
            .Select(g => g.OrderByDescending(x => x.Uses).ThenBy(x => x.order).First())
            .Where(x => x.Id == mine.Id)
            .OrderByDescending(x => x.Uses)
            .Take(ReposScanned)
            .Select(x => x.Repo)
            .ToList();

    // The repository of every pull request and issue (not the briefing issues) of the open tasks, in lower case, once per use.
    static IEnumerable<string> WorkedIn(IEnumerable<TaskItem> tasks) =>
        tasks.Where(t => t.IsOpen)
            .SelectMany(t => t.PullRequests.Select(p => p.Repository)
                .Concat(t.Issues.Where(i => i.Side != IssueSide.Briefing).Select(i => $"{i.Link.Owner}/{i.Link.Repo}")))
            .Select(r => r.ToLowerInvariant());

    static DateTimeOffset Later(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>
    /// THE FINDINGS OF ONE PROJECT (step 2 of the project assistant design: "Task inspector findings route to the owning
    /// project's assistant"). The inspector runs once over the whole board (one GitHub snapshot for every project), and
    /// each project's assistant gets its share: a finding about a task goes to that task's project; one about a repository
    /// (a red main, an issue nobody holds) to the project whose open tasks work in it (their pull requests and issues),
    /// read from the finding's first word, which is the repository or the issue's link (Finding.Key says the same). A
    /// finding no project owns goes to none.
    /// </summary>
    public static IReadOnlyList<Finding> Route(IReadOnlyList<Finding> findings, TaskBoard board, TaskProject project)
    {
        var mine = TaskProjects.Scope(board, project).Tasks;
        var ids = mine.Select(t => t.Id).ToHashSet();
        var repos = WorkedIn(mine).ToHashSet();
        return findings.Where(f => f.TaskId.HasValue ? ids.Contains(f.TaskId.Value) : RepoOf(f).Map(repos.Contains).GetValueOrDefault(false)).ToList();
    }

    /// <summary>The repository a finding with no task is about, owner/name in lower case, from its first word.</summary>
    public static Maybe<string> RepoOf(Finding finding)
    {
        var first = finding.Line.Split(' ', 2)[0];
        var path = first.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ? first["https://github.com/".Length..] : first;
        var parts = path.Split('/');
        return parts.Length >= 2 && parts[0].Length > 0 && parts[1].Length > 0 ? $"{parts[0]}/{parts[1]}".ToLowerInvariant() : Maybe<string>.None;
    }

    static string Name(TaskItem task) => $"{task.Id.ToString()[..8]} \"{task.Title}\"";

    /// <summary>A duration as the manager reads it: "45 minutes", "3 hours", "2 days".</summary>
    public static string Took(TimeSpan span) =>
        span.TotalHours >= 48 ? $"{(int)span.TotalDays} days"
        : span.TotalMinutes >= 120 ? $"{(int)span.TotalHours} hours"
        : $"{Math.Max(1, (int)span.TotalMinutes)} minutes";

    /// <summary>What to do about the run findings, in the Inspect message and in an assistant's wake alike.</summary>
    public const string RunAdvice =
        "Slow, waiting or piled-up GitHub Actions runs. All that name one repository are one problem: check task overview for a task that already covers it and comment there; otherwise file one task (task add - --workspace <the repository's workspace>) with these numbers and links, asking its session to find the cause (the runner provider's status page, what else was running, the step's log) and put any choice to the user, then start it with task start <id>. Cancel no runs.";

    /// <summary>The kinds RunHealth finds.</summary>
    public static readonly IReadOnlySet<FindingKind> RunKinds =
        new HashSet<FindingKind> { FindingKind.RunnerWait, FindingKind.SlowStep, FindingKind.RunPileUp };

    /// <summary>
    /// The findings as a section of a manager message: a heading line, each kind with what to do about it, and at most
    /// PerKind lines of a kind. Empty when nothing was found.
    /// </summary>
    public static string Section(IReadOnlyList<Finding> findings, int running, int cap)
    {
        if (findings.Count == 0) return "";
        var text = new StringBuilder().AppendLine("Deskbar's inspector found these problems. Look at each before you act; a finding can be stale by the time you read it.");
        var byKind = findings.GroupBy(f => f.Kind).ToDictionary(g => g.Key, g => g.ToList());
        Kind(FindingKind.HeldWake,
            $"Messages held for a slot for {Took(HeldAfter)} or more ({running} of {cap} sessions count as running). If a slot is free, Deskbar failed to release them: send each with task start <id> --anyway and report it with deskbar report -. If none is free, check whether the running sessions are really working; ones that only wait on a Monitor or CI hold slots for nothing, and then start the held tasks with task start <id> --anyway.");
        Kind(FindingKind.Stuck,
            "Sessions busy in one turn for hours with nothing said on their task. Read the end of each transcript. If it is working, leave it; if it is stuck, comment on its task (task comment <id> -) with what you saw; if it is hung, ask the user with task ask whether to restart it.");
        Kind(FindingKind.MergedUnfinished,
            "Tasks whose pull requests merged but that were never finished. Nudge each with one comment (task comment <id> -) to finish in order: the release run, task deployed, task done.");
        Kind(FindingKind.RedMainUntaken,
            "Red mains that no task is fixing. For each, file one task that fixes it (task add - --workspace <the repository's workspace>, naming the failed run), then start it with task start <id>. Check task overview first that no task already works on it.");
        Kind(FindingKind.AssignedUnlinked,
            "Open GitHub issues and pull requests assigned to the user that no task holds. For each that is real work, file a task with its link in the text (task add - --workspace <the repository's workspace>) and start it; put any you are unsure of to the user in one task ask.");
        Kind(FindingKind.AssignedClosedTask,
            "Open GitHub issues still assigned to the user whose task is closed. Ask the user in one task ask, naming each, whether to reopen the work or close the issue.");
        Kind(FindingKind.UnassignedClaude,
            "Issues labelled claude that nobody is assigned to, in repositories the board works in but Team intake does not cover, so no Deskbar will take them. Ask the user in one task ask, naming each, whether to assign them to themselves (the Claude inbox then takes them) or add the repository to Team intake (deskbar intake add <owner/repo>).");
        Kind(FindingKind.IssueClosedTaskOpen,
            "Tasks picked up from a GitHub issue that has since closed, quiet for hours. Comment on each (task comment <id> -) to finish it or say why it stays open.");
        var runs = findings.Where(f => RunKinds.Contains(f.Kind)).ToList();
        if (runs.Count > 0)
        {
            text.AppendLine(RunAdvice);
            runs.ForEach(f => text.AppendLine($"- {f.Line}"));
        }
        return text.ToString();

        void Kind(FindingKind kind, string what)
        {
            if (!byKind.TryGetValue(kind, out var lines)) return;
            text.AppendLine(what);
            lines.Take(PerKind).ToList().ForEach(f => text.AppendLine($"- {f.Line}"));
            if (lines.Count > PerKind) text.AppendLine($"- and {lines.Count - PerKind} more like these.");
        }
    }

    /// <summary>
    /// The on-demand inspection's whole message to the manager (ManagerActions.Inspect): a wake, so the turn counts as one,
    /// then the findings, or a line saying there were none (the user pressed the button: they hear that it ran).
    /// </summary>
    public static string Message(IReadOnlyList<Finding> findings, int running, int cap) =>
        findings.Count == 0
            ? $"{ManagerWakes.Prefix} Inspect. The user asked Deskbar's inspector to look over the board; it found nothing wrong (no message held for a slot, no session stuck in a turn, no merged work left unfinished, no red main without an owner, no GitHub issue of the user's without a task, no slow or stuck workflow run). Tell the user so in one line, and look over the board yourself only if they asked for more."
            : $"{ManagerWakes.Prefix} Inspect. The user asked Deskbar's inspector to look over the board now.\n{Section(findings, running, cap)}Never close a task or mark one a duplicate. End with one line: what you did about each.";
}
