namespace Deskbar.Core.Tasks;

/// <summary>
/// One task told about a deploy another task reported (DeployNotices.For): the repositories of that report it waits on,
/// the task that reported it and the report's evidence.
/// </summary>
public sealed record DeployNotice(Guid TaskId, IReadOnlyList<string> Repositories, Guid ReporterId, string ReporterTitle, string Evidence)
{
    /// <summary>
    /// The keys (PullRequestLink.Key) of the task's merged pull requests this notice is about: those in
    /// <see cref="Repositories"/> it has not been told about before (see TOLD ONCE PER PULL REQUEST in DeployNotices).
    /// </summary>
    public IReadOnlyList<string> PullRequests { get; init; } = [];

    /// <summary>
    /// Of <see cref="PullRequests"/>, the ones this deploy is taken to hold: merged at least DeployNotices.Margin before
    /// the report, or at an unknown time. TaskService keeps them on the task (TaskBoard.DeployNoticed) once the notice
    /// goes out, and no later report tells the task about them again.
    /// </summary>
    public IReadOnlyList<string> Covered { get; init; } = [];
}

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
// TOLD ONCE PER PULL REQUEST (Deskbar task c5629563, from the usage alarm of 2026-12-08 17:52, task 04876931). The hour
// window alone let one merged pull request wake its task for every deploy of its repository until the task reported it.
// "Advice requests round" (70bbb7c1) merged personalized-health #759 and #762 on 12-07 as steps of a feature it went on
// building on a new branch, so it reported neither until the feature shipped on 12-09: in between, eleven deploys other
// tasks reported each woke it, each a cold reload of about 68K tokens for a notice that had nothing new for it. The
// pull requests WERE in those deploys; what made every notice after the first a waste is that the first deploy holding
// them already did. So a task is told about each merged pull request once: at the first report that comes at least
// Margin after its merge (DeployNotice.Covered, kept on the task as TaskItem.DeployNoticed, so it holds across restarts).
// A report sooner after the merge may come from a build cut before it, so it tells the task but does not use up the
// pull request: the next deploy past the margin tells it again. A merge time GitHub did not give (a deploy pull request
// has no answer of its own as a rule, see SHIPPED) counts the first notice as the one. A pull request merged later is
// news again and is told at the next deploy. WaitingOn, which DeployWaits and the delivery check read, is unchanged: a
// deploy hand-over still gets its scheduled checks, and a notice already queued is not dropped for being recorded.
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
        // The report's own time (TaskBoard.MarkDeployed stamps it), against which each merge is measured (Holds).
        var reportedAt = fresh[0].At;
        return after.Tasks
            .Where(t => t.Id != reporterId)
            // The pull requests the task waits on in those repositories, less the ones an earlier deploy already held
            // (see TOLD ONCE PER PULL REQUEST above).
            .Select(t => (Task: t, Links: Waiting(t, repositories, pullRequests, selfChecked).Where(p => !t.DeployNoticed.Contains(p.Key)).ToArray()))
            .Where(w => w.Links.Length > 0)
            .Select(w => new DeployNotice(w.Task.Id, RepositoriesOf(repositories, w.Links), reporter.Id, reporter.Title, fresh[0].Note)
            {
                PullRequests = w.Links.Select(p => p.Key).ToArray(),
                Covered = w.Links.Where(p => Holds(reportedAt, p, pullRequests)).Select(p => p.Key).ToArray(),
            })
            .ToList();
    }

    /// <summary>
    /// How long after a merge a deploy report must come to be taken as holding the merged pull request (see TOLD ONCE PER
    /// PULL REQUEST above). Half an hour covers a release build and its image push (personalized-health's runs take 10 to
    /// 20 minutes from the merge); a report sooner than that may speak of a build cut before the merge.
    /// </summary>
    public static readonly TimeSpan Margin = TimeSpan.FromMinutes(30);

    // Whether a deploy reported at reportedAt is taken to hold the pull request: merged at least Margin before, or at a
    // time GitHub did not give.
    static bool Holds(DateTimeOffset reportedAt, PullRequestLink link, IReadOnlyDictionary<string, PullRequestArrival> pullRequests) =>
        !(pullRequests.TryGetValue(link.Key, out var arrival) && arrival.MergedAt.HasValue && reportedAt - arrival.MergedAt.Value < Margin);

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
        RepositoriesOf(repositories, Waiting(task, repositories, pullRequests, selfChecked));

    // Which of the repositories, in their order, the pull requests belong to.
    static IReadOnlyList<string> RepositoriesOf(IReadOnlyList<string> repositories, IEnumerable<PullRequestLink> links) =>
        repositories.Where(r => links.Any(p => RepositoryOf(p.Key) == r)).ToList();

    // The task's pull requests in those repositories that wait on a deploy: recorded, not Deskbar's own, not reported
    // deployed, and shipped (merged). None for a task that cannot be waiting at all (Waits).
    static IReadOnlyList<PullRequestLink> Waiting(TaskItem task, IReadOnlyList<string> repositories,
        IReadOnlyDictionary<string, PullRequestArrival> pullRequests, Func<PullRequestLink, bool> selfChecked) =>
        Waits(task)
            ? Recorded(task).Where(p => repositories.Contains(RepositoryOf(p.Key)) && !selfChecked(p)
                && task.Deployed.All(d => d.Key != p.Key) && Shipped(task, p, pullRequests)).ToArray()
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

    /// <summary>
    /// Whether the pull request has gone out as far as Deskbar knows (see SHIPPED above): a deploy pull request the
    /// repository watch saw end, unless GitHub says it closed without a merge; any other one merged by GitHub's answer.
    /// DeployRecipes.Unreported reads it too, so a recipe's match and the waits agree on a deploy pull request.
    /// </summary>
    public static bool Shipped(TaskItem task, PullRequestLink link, IReadOnlyDictionary<string, PullRequestArrival> pullRequests) =>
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
            .Select(n => Within(n, n.Repositories.Where(r => !told.TryGetValue((n.TaskId, r), out var at) || now - at >= Quiet).ToList()))
            .Where(n => n.Repositories.Count > 0)
            .ToList();

    // The notice cut down to the repositories left: a pull request of a repository taken out is neither told nor used up
    // (TOLD ONCE PER PULL REQUEST above).
    static DeployNotice Within(DeployNotice notice, IReadOnlyList<string> left) =>
        notice with
        {
            Repositories = left,
            PullRequests = notice.PullRequests.Where(k => left.Contains(RepositoryOf(k))).ToArray(),
            Covered = notice.Covered.Where(k => left.Contains(RepositoryOf(k))).ToArray(),
        };

    // Who can be waiting on a deploy at all (see WHO WAITS above).
    // A task with a live deploy recipe is Deskbar's to check, never its session's (see the header).
    // Nor a task waiting on others (Deskbar-reports #137): put aside until a colleague answers, as a snoozed one is, so
    // another task's deploy never resumes its session (and its join would end the wait).
    static bool Waits(TaskItem task) =>
        task.Sessions.Count > 0 && task.Status is not (TaskStatus.Done or TaskStatus.Closed or TaskStatus.WaitingOnOthers) && !task.IsSnoozed && !task.IsBetweenRuns
        && !task.HasLiveRecipe
        // Reopened by his message and not picked up yet (TaskItem.ReopenedByReply, Deskbar task f1168835): the work was
        // done, and the comment, not a deploy, is what wakes it.
        && !task.AwaitsPickUp;

    /// <summary>"owner/repo" from a PullRequestLink.Key ("owner/repo#12"), lower case like the key.</summary>
    public static string RepositoryOf(string key) => key.LastIndexOf('#') is var hash and > 0 ? key[..hash] : key;

    /// <summary>The Deskbar line in the waiting task's thread, so the user sees why its session woke.</summary>
    public static string ThreadLine(DeployNotice notice) =>
        $"{string.Join(", ", notice.Repositories)} was reported deployed by \"{notice.ReporterTitle}\"; asked Claude to check whether this task's change is in it.";
}
