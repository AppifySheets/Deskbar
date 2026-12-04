namespace Deskbar.Core.Tasks;

/// <summary>
/// One task told about a deploy another task reported (DeployNotices.For): the repositories of that report it waits on,
/// the task that reported it and the report's evidence.
/// </summary>
public sealed record DeployNotice(Guid TaskId, IReadOnlyList<string> Repositories, Guid ReporterId, string ReporterTitle, string Evidence);

/// <summary>
/// A deploy report that made <see cref="Repositories"/> deployed (DeployNotices.Deployed), by the task
/// <see cref="ReporterId"/>: what TaskService.DeployReported hands the deploy recipe watch (Deskbar task 30a1e404).
/// </summary>
public sealed record DeployReport(Guid ReporterId, IReadOnlyList<string> Repositories);

// A DEPLOY REPORTED REACHES THE SESSIONS WAITING ON IT (task 43765c61; the user: "when a session learns that its PR has
// been deployed, it should notify the manager and the manager should notify all sessions waiting for the deployment").
//
// The first build (PR 654, v2.6.62) went through the manager: the report woke it, and it commented each waiting task.
// That cost a Fable turn per wake, waited up to the manager's 30 minute gap, and did nothing on a day the user had not
// opened the manager, while Deskbar had already worked out the list itself. So Deskbar now tells the waiting sessions
// directly, at the moment the report lands (TaskService.MarkDeployed), and the manager is not involved (the user: "okay,
// go for it").
//
// The report itself is the notice: a session's `task deployed` (or the user's "Mark deployed") lands in TaskItem.Deployed
// with its time and evidence, so the reporting session runs nothing new.
//
// WHO WAITS. A deploy ships everything merged before it, so another task whose pull request in the SAME repository is
// merged (GitHub's word, from the running-change watch: TaskService's arrivals) but not reported deployed may be in it
// too. Only a task with a Claude session is told (the message is what wakes the session), and not one that is Done (its
// session settled its deploy already: merged, released, deployed, done; an older Done task without a report would
// otherwise be resumed on every deploy of its repository, for good), Closed, snoozed (put aside on purpose), or a
// recurring task between runs (a message there starts a whole new run). The session then checks its own app's evidence
// and reports `task deployed` itself: a deploy of one service does not prove another service of the same repository
// was redeployed.
//
// WHAT IS NOT A DEPLOY. A "nothing to deploy" report (the session briefing tells a session whose change nothing runs,
// docs or a library, to report exactly that) sends nobody looking. One report stamps every unreported pull request of
// the task at once (TaskBoard.MarkDeployed), so a task with pull requests in two repositories reports both, though its
// evidence may speak for one; the message names the repositories and the waiting session checks either way. Of those
// stamps only the MERGED pull requests make their repository deployed (an open one cannot have shipped), and never one
// of Deskbar's own repository, which the running build decides (selfChecked). One deploy confirmed by several tasks in
// turn tells each waiting task once an hour per repository (Quiet, NotToldRecently), not once per confirmation.
//
// A TASK WITH A LIVE DEPLOY RECIPE IS NOT TOLD (Deskbar task 30a1e404, DeployRecipe.cs): Deskbar checks its deploy itself,
// and the whole point of a recipe is that its session is not woken for a check. Waits leaves it out, so no notice is
// made for it and StillWaitsOnDeploy drops one that waited in the queue; instead TaskService.DeployReported tells
// DeployRecipeWatch, which looks at the recipe on its next tick, for nothing (DeployRecipes.Hinted).
//
// Accepted gaps: GitHub's answers arrive in the minute or two after a Deskbar start, and a report made before a waiting
// task's pull request is known merged tells nobody. A pull request merged after the deploy is still told, and its
// session's check settles it.
//
// A PURE FUNCTION: the boards before and after the report, the reporting task and GitHub's answers come in.
public static class DeployNotices
{
    /// <summary>How a session reports a change nothing runs (the session briefing's words); such a report is no deploy.</summary>
    public const string NothingToDeploy = "nothing to deploy";

    /// <summary>
    /// The tasks to tell about the deploy <paramref name="reporterId"/> just reported: the pull requests stamped in
    /// <paramref name="after"/> and not in <paramref name="before"/>. None when nothing new was stamped, when the report
    /// says nothing was deployed, or when no other task waits on those repositories.
    /// </summary>
    /// <param name="pullRequests">What GitHub said about the recorded pull requests, keyed by PullRequestLink.Key.</param>
    /// <param name="selfChecked">
    /// Whether a pull request belongs to the repository of the build Deskbar runs (RunningBuild.Builds): Deskbar decides
    /// those from the running build and never from a report (RunningChanges' header), so they neither make a deploy nor
    /// wait on one. Without this, a report on a task holding a Deskbar pull request would wake every open Deskbar task with
    /// a merged one, each of whose reports would wake the rest again.
    /// </param>
    public static IReadOnlyList<DeployNotice> For(TaskBoard before, TaskBoard after, Guid reporterId,
        IReadOnlyDictionary<string, PullRequestArrival> pullRequests, Func<PullRequestLink, bool> selfChecked)
    {
        if (after.Tasks.FirstOrDefault(t => t.Id == reporterId) is not { } reporter) return [];
        var repositories = Deployed(before, after, reporterId, pullRequests, selfChecked);
        if (repositories.Count == 0) return [];
        var fresh = Fresh(before, reporter);
        return after.Tasks
            .Where(t => t.Id != reporterId)
            .Select(t => new DeployNotice(t.Id, WaitingOn(t, repositories, pullRequests, selfChecked), reporter.Id, reporter.Title, fresh[0].Note))
            .Where(notice => notice.Repositories.Count > 0)
            .ToList();
    }

    /// <summary>
    /// The repositories the report of <paramref name="reporterId"/> just made deployed: the repositories of the pull
    /// requests stamped in <paramref name="after"/> and not in <paramref name="before"/> that are merged and not Deskbar's
    /// own. None when nothing new was stamped or the report says nothing was deployed. TaskService.DeployReported hands
    /// them to the recipe watch (see the header), DeployNotices.For to the waiting sessions.
    /// </summary>
    public static IReadOnlyList<string> Deployed(TaskBoard before, TaskBoard after, Guid reporterId,
        IReadOnlyDictionary<string, PullRequestArrival> pullRequests, Func<PullRequestLink, bool> selfChecked)
    {
        if (after.Tasks.FirstOrDefault(t => t.Id == reporterId) is not { } reporter) return [];
        var fresh = Fresh(before, reporter);
        if (fresh.Count == 0 || fresh[0].Note.TrimStart().StartsWith(NothingToDeploy, StringComparison.OrdinalIgnoreCase)) return [];

        // A report stamps every unreported pull request of the task, open ones too (TaskBoard.MarkDeployed). Only a MERGED
        // one can have gone out, so only its repository counts as deployed: an open infra pull request beside the app's
        // must not tell the infra repository's tasks that anything shipped there.
        // Its deploy pull requests count as its own here (see A DEPLOY PULL REQUEST IS THE TASK'S TOO below).
        return fresh
            .Select(d => Recorded(reporter).FirstOrDefault(p => p.Key == d.Key))
            .Where(link => link is not null && !selfChecked(link) && Shipped(reporter, link, pullRequests))
            .Select(link => RepositoryOf(link!.Key))
            .Distinct().Order(StringComparer.Ordinal).ToList();
    }

    // The reports the reporter has in its new state and did not have before.
    static IReadOnlyList<DeployedPullRequest> Fresh(TaskBoard before, TaskItem reporter)
    {
        var earlier = before.Tasks.FirstOrDefault(t => t.Id == reporter.Id)?.Deployed ?? [];
        return reporter.Deployed.Where(d => !earlier.Contains(d)).ToList();
    }

    /// <summary>
    /// Which of <paramref name="repositories"/> the task still waits on a deploy of (see WHO WAITS above): none for a task
    /// that cannot be waiting at all. Asked again at delivery, so a notice that waited in the queue is dropped once the
    /// task reported the deploy, finished, or was put aside meanwhile.
    /// </summary>
    public static IReadOnlyList<string> WaitingOn(TaskItem task, IReadOnlyList<string> repositories,
        IReadOnlyDictionary<string, PullRequestArrival> pullRequests, Func<PullRequestLink, bool> selfChecked) =>
        Waits(task)
            ? repositories.Where(r => Recorded(task).Any(p => RepositoryOf(p.Key) == r && !selfChecked(p)
                && task.Deployed.All(d => d.Key != p.Key) && Shipped(task, p, pullRequests))).ToList()
            : [];

    // A DEPLOY PULL REQUEST IS THE TASK'S TOO (Deskbar task a193f19f, 2026-12-04). The user, on an iam.ge task whose
    // deploy hand-over had stood since 11-29 while the portal ran the change from 12-03: "this was never rechecked for
    // doneness, should have been". Its session had recorded its own code pull request with `task pr <url> --deploy`
    // (personalized-health #649), so the pull request sat in TaskItem.DeployPullRequests and PullRequests stayed empty.
    // Everything here read PullRequests alone, so the task waited on no repository: DeployWaits never woke its session
    // on the 15 minute to 2 hour schedule, and none of the dozens of personalized-health deploys other tasks reported
    // from 11-29 on told it. A deploy pull request (a stacks pin, or a code one recorded the wrong way) is the task's
    // change as much as its own pull requests are, and a report stamps both (TaskBoard.MarkDeployed), so both count.
    //
    // SHIPPED. GitHub's answers (the running-change watch) cover the task's own pull requests only (RunningChanges.Watched),
    // so a deploy pull request has none as a rule. For one, the repository watch's record stands in: it is in
    // DeployPullRequestsEnded once the session was told it merged or closed. Closed without a merge counts too, since
    // the usual reason is a replacement (stacks #308 by #309, DeployWait's header) and the check that follows costs one
    // short turn. Only GitHub's CLOSED overrides that record (a closed one never shipped); its OPEN does not, because it
    // can be stale for the life of the process (review finding): `gh pr create` records the pull request as the task's
    // own, the running-change watch asks about it while open and keeps the answer, then `task pr --deploy` moves it to
    // the deploy list (TaskBoard.AddDeployPullRequest), where the watch never asks again. That is how #649 got there.

    /// <summary>
    /// The task's recorded pull requests, its own and its deploy ones (see A DEPLOY PULL REQUEST IS THE TASK'S TOO),
    /// each once: what DeployWaits and the deploy notices read as the task's change.
    /// </summary>
    public static IReadOnlyList<PullRequestLink> Recorded(TaskItem task) =>
        task.PullRequests.Concat(task.DeployPullRequests).DistinctBy(p => p.Key).ToArray();

    // Whether the pull request has gone out as far as Deskbar knows (see SHIPPED above): a deploy pull request the
    // repository watch saw end, unless GitHub says it closed without a merge; any other one merged by GitHub's answer.
    static bool Shipped(TaskItem task, PullRequestLink link, IReadOnlyDictionary<string, PullRequestArrival> pullRequests) =>
        task.DeployPullRequestsEnded.Contains(link.Key)
            ? !(pullRequests.TryGetValue(link.Key, out var told) && told.State == PullRequestState.Closed)
            : pullRequests.TryGetValue(link.Key, out var arrival) && arrival.State == PullRequestState.Merged;

    /// <summary>How long a task told about a repository's deploy is not told again about the same repository.</summary>
    // One deploy is often reported by several tasks in turn: each waiting session that finds its change running reports it
    // too. Without the window a task whose own change was not in it (another service, or a session that cannot be reached)
    // would be resumed once per confirming report. An hour covers the confirmations of one deploy; a deploy an hour later
    // is news again.
    public static readonly TimeSpan Quiet = TimeSpan.FromHours(1);

    /// <summary>
    /// The notices left once each task's repositories told within <see cref="Quiet"/> of <paramref name="now"/> are taken
    /// out (<paramref name="told"/>: when each task was last told about each repository).
    /// </summary>
    public static IReadOnlyList<DeployNotice> NotToldRecently(IReadOnlyList<DeployNotice> notices,
        IReadOnlyDictionary<(Guid Task, string Repository), DateTimeOffset> told, DateTimeOffset now) =>
        notices
            .Select(n => n with
            {
                Repositories = n.Repositories.Where(r => !told.TryGetValue((n.TaskId, r), out var at) || now - at >= Quiet).ToList(),
            })
            .Where(n => n.Repositories.Count > 0)
            .ToList();

    // Who can be waiting on a deploy at all (see WHO WAITS above).
    // A task with a live deploy recipe is Deskbar's to check, never its session's (see the header).
    static bool Waits(TaskItem task) =>
        task.Sessions.Count > 0 && task.Status is not (TaskStatus.Done or TaskStatus.Closed) && !task.IsSnoozed && !task.IsBetweenRuns
        && !task.HasLiveRecipe;

    /// <summary>"owner/repo" from a PullRequestLink.Key ("owner/repo#12"), lower case like the key.</summary>
    public static string RepositoryOf(string key) => key.LastIndexOf('#') is var hash and > 0 ? key[..hash] : key;

    /// <summary>The Deskbar line in the waiting task's thread, so the user sees why its session woke.</summary>
    public static string ThreadLine(DeployNotice notice) =>
        $"{string.Join(", ", notice.Repositories)} was reported deployed by \"{notice.ReporterTitle}\"; asked Claude to check whether this task's change is in it.";
}
