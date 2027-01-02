using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Claude;

// ASKS GITHUB WHERE A PULL REQUEST STANDS, through the `gh` program (task b7f987b4: a merged pull request settles the
// question that asked for the merge; PullRequestWatch and AskedPullRequests in Core hold the rules).
//
// Why gh and not GitHub's REST API over HTTP: gh is signed in as Petre, so it sees his private repositories too, and its
// rate limit is the signed-in 5000 an hour rather than the anonymous 60. The sessions that ask "merge this" already use
// gh for every pull request, so it is on any machine where such questions are asked. Where it is not, every look fails,
// nothing is settled, and the questions wait for `task answered` as before.
//
// gh is run through ClaudeCli with gh.exe as the program: that class is a general "run a program, read stdout, bound
// the time" runner whose only Claude-specific parts are the default program and the variables it strips, and those
// variables (CLAUDECODE and friends) mean nothing to gh. Found fresh on every look, for the reason ClaudeLocator gives:
// a gh installed while Deskbar runs should be used from the next look on, so a miss is never cached.
public static partial class GitHubCli
{
    // `gh pr view` answers in about a second (measured 2026-11-25); twenty covers a slow network without holding the
    // next look back for long (a look still out makes the next tick skip).
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// What GitHub says about one pull request: its state and when it closed, from <see cref="Pull"/>. A failure when gh
    /// cannot be found or run, or prints anything but the expected JSON.
    /// </summary>
    public static Task<Result<PullRequestFacts>> PullRequest(PullRequestLink link) =>
        Find() is { HasValue: true } gh
            ? Pull(gh.Value, link).Bind(AskedPullRequests.Parse)
            : Task.FromResult(Result.Failure<PullRequestFacts>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    // One pull request over GitHub's REST API, printed as `gh pr view --json state,closedAt,mergeCommit` prints it:
    // `gh api repos/o/r/pulls/n --jq <AskedPullRequests.RestJq>`. Not `gh pr view` itself, which asks GraphQL, and GraphQL
    // was refused for minutes on end while REST answered (task 5edf0e00; the reasons are at RestJq). The jq is one
    // argument of the argument list, so it needs no shell quoting.
    //
    // CONDITIONAL (Deskbar task 80ee03b4; ConditionalRest holds the reasons and the measurements). The look sends the last
    // answer's ETag, and GitHub answers 304 for a pull request that did not change, which costs none of the hourly REST
    // budget Petre's sessions and his nightly deploy share; the remembered output then stands. Both watches that call
    // this (PullRequestWatch every half minute, RunningChangeWatch every minute) share the one memory, keyed by the path.
    // It lives as long as the process and holds one short JSON per pull request ever looked at, a few dozen a day.
    static Task<Result<string>> Pull(string gh, PullRequestLink link) =>
        Conditional(gh, $"pull:{link.Key}", AskedPullRequests.RestPath(link), AskedPullRequests.RestJq);

    // One REST path through `jq`, asked with the last answer's ETag remembered under `key` (ConditionalRest). One page
    // only: gh's --paginate with --include prints every page's headers between the bodies, so a paginated question cannot
    // be asked this way, and its callers ask in full when a page comes back full.
    //
    // The key need not name the path exactly. An ETag is GitHub's digest of the answer, so an ETag remembered for another
    // path (Changed's question moves to the next hour) answers 304 only when the new answer is the same, and the
    // remembered output is then the right one anyway (Deskbar task 6ac96ad2). One entry per key keeps the memory to one
    // short answer per pull request and per repository asked about, for the life of the process.
    static async Task<Result<string>> Conditional(string gh, string key, string path, string jq)
    {
        var last = Answers.TryGetValue(key, out var known) ? Maybe.From(known) : Maybe<RestAnswer>.None;
        var answer = ConditionalRest.Read(await new ClaudeCli(gh).Run(ConditionalRest.Arguments(path, jq, last), null, Timeout), last);
        // Only a new answer is written: a 304 hands back `last`, and writing it could put an older ETag over the newer
        // answer another watch stored meanwhile (it would heal at the cost of one paid look, but need not happen).
        answer.Tap(a => a.Remember.Match(
            remember => { if (last.HasNoValue || last.Value.ETag != remember.ETag) Answers[key] = remember; },
            () => Answers.TryRemove(key, out _)));
        return answer.Map(a => a.Output);
    }

    // The last answer per key, for Conditional's If-None-Match: a pull request by PullRequestLink.Key (lower-cased, so two
    // spellings of a repository share one entry), a repository's "what changed" and the inbox's questions by name.
    // Concurrent: the watches look from the thread pool and can ask the same thing at once.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, RestAnswer> Answers = new();

    // Whether a one-page answer filled its page, so more pages may follow and the question must be asked in full.
    static bool FullPage(string output, int pageSize) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= pageSize;

    /// <summary>
    /// What GitHub says about one pull request (task 8470d176; RunningChanges holds the rules): its state and merge commit
    /// from <see cref="Pull"/>, and, given <paramref name="runningCommit"/> (a pull request of the running
    /// build's own repository), for a merged one GitHub's compare of its merge commit with it (<c>gh api
    /// repos/o/r/compare/&lt;merge&gt;...&lt;running&gt; --jq .status</c>). `per_page=1` keeps the compare's list of commits
    /// to one; only its status is read. Without a running commit (a pull request of another repository, whose deploy a
    /// session reports) only the state is asked, and Running is false. A failure when gh cannot be run, either answer is
    /// not what was expected, or GitHub does not know the running commit (a local build answers 404).
    /// </summary>
    public static Task<Result<PullRequestArrival>> Arrival(PullRequestLink link, Maybe<string> runningCommit) =>
        Find() is { HasValue: true } gh
            ? Pull(gh.Value, link)
                // The tasks a merged pull request's body says it fixes ride along (FixLinks, Deskbar task 29187cc1), read
                // from the same answer: an open one's body can still change, so only a merge's is read.
                .Bind(json => RunningChanges.ParseMerge(json)
                    .Map(pr => (pr.State, pr.MergeCommit, pr.MergedAt, Fixes: pr.State == PullRequestState.Merged ? FixLinks.InPullJson(json) : [],
                        StackedOn: StackedMerges.StackedOn(json))))
                .Bind(pr => pr.State == PullRequestState.Merged && runningCommit.HasValue
                    ? (pr.StackedOn.HasNoValue
                        ? Holds(gh.Value, link, pr.MergeCommit.Value, runningCommit.Value)
                        // Merged into a feature branch: when its own merge commit is not in the running commit (or that
                        // compare fails: the commit may live only on a deleted branch), the pull requests that carried
                        // that branch decide (StackedMerges, Deskbar task c8383208). Asked only in this case, so a pull
                        // request merged into the default branch costs nothing more.
                        : StackedHolds(gh.Value, link, pr.MergeCommit.Value, pr.StackedOn.Value, pr.MergedAt, runningCommit.Value))
                        .Map(running => new PullRequestArrival(pr.State, running) { Fixes = pr.Fixes, MergedAt = pr.MergedAt })
                    // The merge time rides along for the deploy notices (DeployNotices.Margin, Deskbar task c5629563).
                    : Task.FromResult(Result.Success(new PullRequestArrival(pr.State, false) { Fixes = pr.Fixes, MergedAt = pr.MergedAt })))
            : Task.FromResult(Result.Failure<PullRequestArrival>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    /// <summary>
    /// Whether, in <paramref name="repository"/> ("owner/name"), <paramref name="runningCommit"/> holds
    /// <paramref name="commit"/>, by GitHub's compare (RunningChanges.Contains): a deploy recipe's named commit against
    /// the commit its page shows (DeployRecipe.Commits, Deskbar-reports #144). A failure as for <see cref="Arrival"/>.
    /// </summary>
    public static Task<Result<bool>> Holds(string repository, string commit, string runningCommit) =>
        Find() is { HasValue: true } gh && repository.Split('/') is [var owner, var repo]
            ? Holds(gh.Value, new PullRequestLink(owner, repo, 0), commit, runningCommit)
            : Task.FromResult(Result.Failure<bool>($"gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI, or '{repository}' is not owner/name"));

    // Whether the running commit holds `commit`, by GitHub's compare (RunningChanges.Contains). `per_page=1` keeps the
    // compare's list of commits to one; only its status is read.
    static Task<Result<bool>> Holds(string gh, PullRequestLink link, string commit, string runningCommit) =>
        new ClaudeCli(gh)
            .Run(["api", $"repos/{link.Owner}/{link.Repo}/compare/{commit}...{runningCommit}?per_page=1", "--jq", ".status"], null, Timeout)
            .Bind(RunningChanges.Contains);

    // Whether a stacked pull request runs: its own merge commit in the running commit, or else a carrier's (CarriedIn).
    static async Task<Result<bool>> StackedHolds(string gh, PullRequestLink link, string mergeCommit, string branch,
        Maybe<DateTimeOffset> mergedAt, string runningCommit) =>
        await Holds(gh, link, mergeCommit, runningCommit) is { IsSuccess: true, Value: true }
        || (await CarriedIn(gh, link, branch, mergedAt, runningCommit, StackedMerges.Depth)).GetValueOrDefault(false);

    // Whether a pull request merged into `branch` at `mergedAt` runs, by the pull requests that carried that branch on
    // (StackedMerges' THE RULE): each one whose head is the branch, merged at or after it, earliest first, until one's
    // merge commit is in the running commit; one that is itself stacked is followed, `depth` links at most. No carrier,
    // the depth spent, or a lookup that fails is "not running" (a success), as Deskbar said before it followed carriers.
    static async Task<Result<bool>> CarriedIn(string gh, PullRequestLink link, string branch, Maybe<DateTimeOffset> mergedAt,
        string runningCommit, int depth)
    {
        if (depth <= 0) return false;
        var candidates = await new ClaudeCli(gh)
            .Run(["api", StackedMerges.CarriersPath(link, branch), "--jq", StackedMerges.CarriersJq], null, Timeout)
            .Bind(StackedMerges.ParseCarriers);
        if (candidates.IsFailure) return false;
        // One after another, stopping at the first that holds: most branches have exactly one carrier, so one compare.
        return await StackedMerges.CarriersOf(candidates.Value, mergedAt).Aggregate(Task.FromResult(false),
            async (sofar, carrier) => await sofar
                || await Holds(gh, link, carrier.MergeCommit, runningCommit) is { IsSuccess: true, Value: true }
                || (carrier.Stacked && await CarriedIn(gh, link, carrier.Base, carrier.MergedAt, runningCommit, depth - 1) is { IsSuccess: true, Value: true }));
    }

    /// <summary>
    /// The pull requests whose head is <paramref name="branch"/>, open or merged (Deskbar-reports #179; the rules are in
    /// RepoWatch.Stacked.cs): <c>gh api</c> of StackedMerges.TakersPath. A failure when gh cannot be run or its answer read.
    /// </summary>
    public static Task<Result<IReadOnlyList<Taker>>> Takers(PullRequestLink link, string branch) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", StackedMerges.TakersPath(link, branch), "--jq", StackedMerges.TakersJq], null, Timeout)
                .Bind(StackedMerges.ParseTakers)
            : Task.FromResult(Result.Failure<IReadOnlyList<Taker>>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    /// <summary>
    /// Main's last hundred commits with their checks, in a pull request's repository (Deskbar-reports #222,
    /// RepoWatch.RedMainHistory.cs): <c>gh api graphql</c> of RepoWatch.HistoryQuery. A failure as for <see cref="Repository"/>.
    /// </summary>
    public static Task<Result<IReadOnlyList<RecentCommit>>> MainHistory(PullRequestLink link) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", "graphql", "-f", $"query={RepoWatch.HistoryQuery(link)}"], null, Timeout)
                .Bind(RepoWatch.ParseHistory)
            : Task.FromResult(Result.Failure<IReadOnlyList<RecentCommit>>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    /// <summary>
    /// Whether the signed-in user may push to (and so merge in) a pull request's repository (task 4d890f8c; MergePermissions
    /// holds the rules): <c>gh api repos/o/r --jq .permissions</c>, read by MergePermissions.ParsePush. REST, as Pull is
    /// (task 5edf0e00). A failure when gh cannot be found or run, or prints anything but the expected JSON.
    /// </summary>
    public static Task<Result<bool>> CanPush(PullRequestLink link) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", MergePermissions.RestPath(link), "--jq", MergePermissions.RestJq], null, Timeout)
                .Bind(MergePermissions.ParsePush)
            : Task.FromResult(Result.Failure<bool>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    /// <summary>
    /// What GitHub says about the given pull requests of one repository, in ONE request (Deskbar task c8e6967d, RepoWatch
    /// holds the rules): <c>gh api graphql -f query=&lt;RepoWatch.Query&gt;</c>, read by RepoWatch.ParseRepository. The query
    /// is a single argument of the argument list, so it needs no shell quoting. A failure when gh cannot be found or
    /// run, or answers with anything but the expected JSON.
    /// </summary>
    // In batches of RepoWatch.BatchSize (Deskbar task ec45a034, RepoWatch.Batches has the why): one request per batch, one
    // after another, stopping at the first that fails, which fails the whole look as a single request's failure did.
    public static Task<Result<IReadOnlyList<PullFacts>>> Repository(string repository, IReadOnlyList<PullRequestLink> links) =>
        Find() is { HasValue: true } gh
            ? RepoWatch.Batches(links).Aggregate(
                Task.FromResult(Result.Success<IReadOnlyList<PullFacts>>([])),
                async (soFar, batch) => await soFar is { IsSuccess: true } found
                    ? (await new ClaudeCli(gh.Value).Run(["api", "graphql", "-f", $"query={RepoWatch.Query(batch)}"], null, Timeout)
                        .Bind(json => RepoWatch.ParseRepository(batch, json)))
                        .Map(more => (IReadOnlyList<PullFacts>)[.. found.Value, .. more])
                    : await soFar)
            : Task.FromResult(Result.Failure<IReadOnlyList<PullFacts>>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    /// <summary>
    /// The workflow runs on a merge commit (Deskbar task c8e6967d): <c>gh run list --repo o/r --commit &lt;sha&gt; --json
    /// name,status,conclusion,url,createdAt,event</c>, read by RepoWatch.ParseRuns. The start time and event are what a run
    /// a newer merge cancelled finds its successor by (task 08bafb3c). A failure as for <see cref="Repository"/>.
    /// </summary>
    public static Task<Result<IReadOnlyList<RunFacts>>> Runs(PullRequestLink link, string sha) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["run", "list", "--repo", $"{link.Owner}/{link.Repo}", "--commit", sha, "--json", RunFields], null, Timeout)
                .Bind(RepoWatch.ParseRuns)
            : Task.FromResult(Result.Failure<IReadOnlyList<RunFacts>>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    /// <summary>
    /// The newest runs of a cancelled run's workflow on a base branch, started by the same event (Deskbar task 08bafb3c):
    /// <c>gh run list --repo o/r --workflow &lt;name&gt; --branch &lt;base&gt; --event &lt;event&gt; --limit 20 --json ...</c>, read by
    /// RepoWatch.ParseRuns. RepoWatch.Follow picks from them the run that took over from the cancelled one. An empty base
    /// or event leaves that filter out. Twenty runs reach well past one burst of merges inside a follow's three hours.
    /// A failure as for <see cref="Repository"/>.
    /// </summary>
    public static Task<Result<IReadOnlyList<RunFacts>>> LaterRuns(PullRequestLink link, string baseBranch, RunFacts cancelled) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(
                    [
                        "run", "list", "--repo", $"{link.Owner}/{link.Repo}", "--workflow", cancelled.Name,
                        .. baseBranch.Length > 0 ? new[] { "--branch", baseBranch } : [],
                        .. cancelled.Event.Length > 0 ? new[] { "--event", cancelled.Event } : [],
                        "--limit", "20", "--json", RunFields,
                    ], null, Timeout)
                .Bind(RepoWatch.ParseRuns)
            : Task.FromResult(Result.Failure<IReadOnlyList<RunFacts>>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    // The run fields RepoWatch.ParseRuns reads.
    const string RunFields = "name,status,conclusion,url,createdAt,event";

    /// <summary>
    /// One watched issue (Deskbar task 4c1efc97, IssueWatchPoll): its state from <c>gh api repos/o/r/issues/N</c>, then
    /// every comment, as one JSON object per line (<see cref="TaskIssues.CommentsJq"/>), from the comments endpoint,
    /// paginated so a long thread is read to its end. Read together by TaskIssues.Parse. A failure as for
    /// <see cref="Repository"/>; the issue's memory then stays as it was.
    /// </summary>
    ///
    /// A pull request's REVIEWS are read too (Deskbar-reports #109), from <c>pulls/N/reviews</c> through
    /// <see cref="TaskIssues.ReviewsJq"/>: a review's own text is no comment, and a colleague's "changes requested" on stock
    /// #749 never reached the session that owned the pull request. Whether to ask comes from the issue's answer
    /// (TaskIssues.IsPullRequest), not the stored link. When the reviews cannot be read (a token that may read issues but
    /// not pull requests), the look goes on with the comments alone: Reviews stays null, so the reviews' mark does not
    /// move past a review that was not read, and the comments are watched as they were before reviews were.
    ///
    /// Its comments on LINES OF THE CODE are read the same way (Deskbar task 384cf3ad), from <c>pulls/N/comments</c> through
    /// <see cref="TaskIssues.LineCommentsJq"/>: a remark left on a line of the diff is a comment on the pull request as much
    /// as one in its conversation, and it woke nobody. Each of the two optional reads fails on its own: what could not be
    /// read stays null, so its mark does not move, and the rest is watched as before.
    ///
    /// The pull request ITSELF is read too (Deskbar-reports #143), from <c>pulls/N</c> through <see cref="TaskIssues.PullJq"/>:
    /// its head commit and requested reviewers, which the issues API does not carry, so a push or a review request ends a
    /// wait on others. Optional like the other two: unread, IssueFacts.PullRead stays false and nothing reads as a change.
    /// A push moves the thread's updated_at (one field for issue and pull request, measured 2026-12-19 on cli/cli), so the
    /// poll's Changed list brings it to a look.
    public static Task<Result<IssueFacts>> Issue(IssueLink link) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}"], null, Timeout)
                .Bind(issue => new ClaudeCli(gh.Value)
                    .Run(["api", "--paginate", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}/comments?per_page=100", "--jq", TaskIssues.CommentsJq], null, Timeout)
                    .Bind(async comments => TaskIssues.IsPullRequest(issue)
                        ? await TaskIssues.Parse(issue, comments,
                                await Optional(gh.Value, $"repos/{link.Owner}/{link.Repo}/pulls/{link.Number}/reviews?per_page=100", TaskIssues.ReviewsJq),
                                await Optional(gh.Value, $"repos/{link.Owner}/{link.Repo}/pulls/{link.Number}/comments?per_page=100", TaskIssues.LineCommentsJq))
                            .Map(async facts => TaskIssues.WithPull(facts,
                                (await new ClaudeCli(gh.Value).Run(["api", $"repos/{link.Owner}/{link.Repo}/pulls/{link.Number}", "--jq", TaskIssues.PullJq], null, Timeout))
                                    .Match(json => (string?)json, _ => null)))
                            // Who made the head commit, so a push by this login or a bot ends no wait (TaskIssues.Step).
                            .Map(async facts => facts.Head.Length == 0 ? facts : TaskIssues.WithHeadAuthor(facts,
                                (await new ClaudeCli(gh.Value).Run(["api", $"repos/{link.Owner}/{link.Repo}/commits/{facts.Head}", "--jq", TaskIssues.CommitJq], null, Timeout))
                                    .Match(json => (string?)json, _ => null)))
                        : TaskIssues.Parse(issue, comments)))
            : Task.FromResult(Result.Failure<IssueFacts>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    // One of a pull request's optional reads for Issue (its reviews, its comments on lines of the code): every page through
    // the given --jq, or null when gh could not answer, so the look goes on without it.
    static async Task<string?> Optional(string gh, string path, string jq) =>
        (await new ClaudeCli(gh).Run(["api", "--paginate", path, "--jq", jq], null, Timeout))
            .Match(lines => (string?)lines, _ => null);

    /// <summary>
    /// The numbers of a repository's issues and pull requests updated since <paramref name="since"/> (PR comment watch,
    /// IssueWatchPoll: one question per repository a minute, then a look only at the threads that moved). GitHub's issues
    /// list covers pull requests too, and a comment, a close, a reopen and a merge all move updated_at. Paginated, one
    /// number per line (`--jq ".[].number"`), read by TaskIssues.ParseChanged. A failure as for <see cref="Repository"/>;
    /// the poll then looks at nothing in that repository and asks from the same time next minute.
    /// </summary>
    ///
    /// Asked from the start of the since's hour with the last answer's ETag (TaskIssues.ChangedHourPath, Deskbar task
    /// 6ac96ad2), so a repository where nothing moved answers 304 and costs nothing; only a full page (more than a page of
    /// threads moved within the hour) is asked again in full, paginated, from the exact since.
    public static async Task<Result<IReadOnlyList<int>>> Changed(string owner, string repo, DateTimeOffset since)
    {
        if (Find() is not { HasValue: true } gh) return Result.Failure<IReadOnlyList<int>>(NoGh);
        var page = await Conditional(gh.Value, $"changed:{owner}/{repo}".ToLowerInvariant(), TaskIssues.ChangedHourPath(owner, repo, since), TaskIssues.ChangedJq);
        if (page.IsFailure) return Result.Failure<IReadOnlyList<int>>(page.Error);
        return FullPage(page.Value, TaskIssues.ChangedPage)
            ? await new ClaudeCli(gh.Value).Run(["api", "--paginate", TaskIssues.ChangedPath(owner, repo, since), "--jq", ".[].number"], null, Timeout)
                .Bind(TaskIssues.ParseChanged)
            : TaskIssues.ParseChangedSince(page.Value, since);
    }

    // ---- The Claude inbox (part 2 of the PR comment watch; InboxRules in Core holds the rules and the parsing). ----
    // Every list call is paginated: an inbox of more than one page must not lose threads, and an events list must be read
    // to its end so the NEWEST assignment is seen on a long thread.

    const string NoGh = "gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI";

    /// <summary>
    /// The open issues and pull requests assigned to the signed-in user that carry the label `claude`
    /// (<c>gh api --paginate "issues?filter=assigned&amp;state=open&amp;labels=claude&amp;per_page=100"</c>), one JSON object
    /// per line through <see cref="InboxRules.ThreadsJq"/>, read by InboxRules.ParseThreads. Across every repository the
    /// user can see, which is why it needs no repository. A failure when gh cannot be found or run.
    /// </summary>
    public static Task<Result<IReadOnlyList<InboxThread>>> Assigned() =>
        Threads("assigned", "issues?filter=assigned&state=open&labels=claude&per_page=100")
            .Map(lines => InboxRules.ParseThreads(lines, false));

    /// <summary>
    /// A repository's team intake: open threads with the label `claude` that nobody is assigned to
    /// (<c>assignee=none</c>), read like <see cref="Assigned"/> but flagged as intake. A failure as for <see cref="Assigned"/>.
    /// </summary>
    public static Task<Result<IReadOnlyList<InboxThread>>> Intake(string owner, string repo) =>
        Threads($"intake:{owner}/{repo}".ToLowerInvariant(), $"repos/{owner}/{repo}/issues?state=open&labels=claude&assignee=none&per_page=100")
            .Map(lines => InboxRules.ParseThreads(lines, true));

    /// <summary>
    /// The task inspector's look at workflow runs (Deskbar task a4dc53da; RunHealth holds the rules): the latest hundred
    /// runs of each repository, and the jobs of those worth asking about. The repositories go one after another, so a slow
    /// gh never piles calls up. One that fails (Actions off, no access) is left out; when every one does, the look fails.
    /// </summary>
    public static async Task<Result<RunSnapshot>> InspectionRuns(IReadOnlyList<string> repos)
    {
        if (Find() is not { HasValue: true } gh) return Result.Failure<RunSnapshot>(NoGh);
        var now = DateTimeOffset.Now;
        var each = Math.Max(1, RunHealth.JobsPerLook / Math.Max(1, repos.Count));
        var looks = await repos.Aggregate(Task.FromResult<IReadOnlyList<Result<RepositoryRuns>>>([]),
            async (sofar, repo) => [.. await sofar, await RecentRuns(gh.Value, repo, now, each)]);
        var read = looks.Where(look => look.IsSuccess).Select(look => look.Value).ToList();
        return read.Count == 0 && looks.Count > 0 ? Result.Failure<RunSnapshot>(looks[0].Error) : new RunSnapshot(now, read);
    }

    // One repository's runs with their jobs. The list is asked with its ETag, so a quiet repository costs nothing. A finished
    // run's jobs never change, so they are remembered (FinishedJobs) until the run leaves the list; those of a run under way
    // are asked again each time. At most `jobRequests` requests, one after another; a run past that, or one whose
    // jobs could not be read, has none this time and is asked about again in the next look.
    static async Task<Result<RepositoryRuns>> RecentRuns(string gh, string repo, DateTimeOffset now, int jobRequests)
    {
        var list = await Conditional(gh, $"runs:{repo}", RunHealth.RunsPath(repo), RunHealth.RunsJq);
        if (list.IsFailure) return Result.Failure<RepositoryRuns>(list.Error);
        var runs = RunHealth.ParseRuns(list.Value);
        var known = FinishedJobs.GetValueOrDefault(repo) ?? new Dictionary<(long, int), IReadOnlyList<RunJob>>();
        var asked = await RunHealth.WorthAsking(runs, now)
            .Where(run => !known.ContainsKey((run.Id, run.Attempt)))
            .Take(jobRequests)
            .Aggregate(Task.FromResult<IReadOnlyList<(WorkflowRun Run, IReadOnlyList<RunJob> Jobs)>>([]), async (sofar, run) =>
            {
                var before = await sofar;
                var jobs = await new ClaudeCli(gh).Run(["api", RunHealth.JobsPath(repo, run.Id), "--jq", RunHealth.JobsJq], null, Timeout);
                return jobs.IsSuccess ? [.. before, (run, RunHealth.ParseJobs(jobs.Value))] : before;
            });
        var jobsOf = known.Concat(asked.Select(a => KeyValuePair.Create((a.Run.Id, a.Run.Attempt), a.Jobs))).ToDictionary();
        FinishedJobs[repo] = runs.Where(run => run.Completed && jobsOf.ContainsKey((run.Id, run.Attempt)))
            .DistinctBy(run => (run.Id, run.Attempt))
            .ToDictionary(run => (run.Id, run.Attempt), run => jobsOf[(run.Id, run.Attempt)]);
        return new RepositoryRuns(repo, runs.Select(run => new RunWithJobs(run, jobsOf.GetValueOrDefault((run.Id, run.Attempt)) ?? [])).ToList());
    }

    // The jobs of finished runs by repository, then by run and attempt (RecentRuns). At most a page of runs each.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyDictionary<(long Run, int Attempt), IReadOnlyList<RunJob>>> FinishedJobs = new();

    /// <summary>
    /// The task inspector's GitHub snapshot (Deskbar task 9a61011a, TaskInspection's issue checks): every open issue and
    /// pull request assigned to the signed-in user, ANY label (the inbox's <see cref="Assigned"/> asks only for `claude`),
    /// and the open, unassigned `claude` issues of each repository named (TaskInspection.ScanRepos, which leaves Team
    /// intake's out, so these never share a conditional cache key with the inbox's). The repositories are asked one after
    /// another, so a slow gh never piles calls up; one that fails is left out of the snapshot, a failed assigned list fails
    /// it all. With the ETags most answers are 304s and cost nothing of the hourly budget.
    /// </summary>
    public static async Task<Result<IssueSnapshot>> InspectionIssues(IReadOnlyList<string> repos)
    {
        var assigned = await Threads("inspect:assigned", "issues?filter=assigned&state=open&per_page=100")
            .Map(lines => InboxRules.ParseThreads(lines, false));
        if (assigned.IsFailure) return Result.Failure<IssueSnapshot>(assigned.Error);
        // The assigned threads labelled claude are the Claude inbox's (IssueSnapshot.InboxOwns). Asked under a key of
        // the inspector's own: the inbox's "assigned" ETag cache is never touched.
        var inboxOwns = await Threads("inspect:assigned-claude", "issues?filter=assigned&state=open&labels=claude&per_page=100")
            .Map(lines => InboxRules.ParseThreads(lines, false));
        if (inboxOwns.IsFailure) return Result.Failure<IssueSnapshot>(inboxOwns.Error);
        var unassigned = new List<InboxThread>();
        foreach (var repo in repos.Select(r => r.Split('/')).Where(parts => parts.Length == 2))
            (await Intake(repo[0], repo[1])).Tap(unassigned.AddRange);
        return new IssueSnapshot(DateTimeOffset.Now, assigned.Value, unassigned) { InboxOwns = inboxOwns.Value };
    }

    // One inbox question (a list of up to 100 threads per page): asked with the last answer's ETag (Conditional, Deskbar
    // task 6ac96ad2), so an inbox that did not change answers 304 and costs nothing of the hourly REST budget, where it
    // used to cost a call a minute. Only a full page is asked again in full, paginated, so no thread is lost.
    static async Task<Result<string>> Threads(string key, string path)
    {
        if (Find() is not { HasValue: true } gh) return Result.Failure<string>(NoGh);
        var page = await Conditional(gh.Value, key, path, InboxRules.ThreadsJq);
        return page.IsSuccess && FullPage(page.Value, 100)
            ? await new ClaudeCli(gh.Value).Run(["api", "--paginate", path, "--jq", InboxRules.ThreadsJq], null, Timeout)
            : page;
    }

    /// <summary>
    /// The person (not a bot) who assigned <paramref name="login"/> to the thread, from its paginated events
    /// (<see cref="InboxRules.AssignJq"/>), read by InboxRules.AssignerOf; None when no person did. A failure as for
    /// <see cref="Assigned"/>.
    /// </summary>
    public static Task<Result<Maybe<string>>> AssignedBy(IssueLink link, string login) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", "--paginate", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}/events?per_page=100", "--jq", InboxRules.AssignJq], null, Timeout)
                .Map(lines => InboxRules.AssignerOf(lines, login))
            : Task.FromResult(Result.Failure<Maybe<string>>(NoGh));

    /// <summary>
    /// A person's GitHub profile name (<c>gh api users/&lt;login&gt; --jq .name</c>), for the tasks made from threads
    /// (Deskbar task a9ade916, PersonNames): None when the profile has no name (jq prints an empty line for null), a
    /// failure when gh cannot be found or the call fails, which PersonNames does not keep.
    /// </summary>
    public static Task<Result<Maybe<string>>> NameOf(string login) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", $"users/{Uri.EscapeDataString(login)}", "--jq", ".name // \"\""], null, Timeout)
                .Map(name => name.Trim() is { Length: > 0 } named ? Maybe.From(named) : Maybe<string>.None)
            : Task.FromResult(Result.Failure<Maybe<string>>(NoGh));

    /// <summary>
    /// Posts a comment and returns its id (<c>--jq .id</c>), which a claim is ranked and deleted by. ClaudeCli.Run closes
    /// stdin at once and cannot feed it, so the body goes through a temp file read with `-F body=@file` (`-F`, not `-f`:
    /// only `-F` reads a file), deleted afterwards. That also keeps a multi-line body out of the argument list.
    /// </summary>
    public static async Task<Result<long>> PostComment(IssueLink link, string body)
    {
        if (Find() is not { HasValue: true } gh) return Result.Failure<long>(NoGh);
        var file = Path.Combine(Path.GetTempPath(), $"deskbar-comment-{Guid.NewGuid():N}.md");
        try
        {
            await File.WriteAllTextAsync(file, body);
            return (await new ClaudeCli(gh.Value).Run(["api", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}/comments", "-F", $"body=@{file}", "--jq", ".id"], null, Timeout))
                .Bind(id => long.TryParse(id.Trim(), out var parsed) ? Result.Success(parsed) : Result.Failure<long>($"gh answered no comment id: {id.Trim()}"));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result.Failure<long>($"the comment could not be written for gh: {e.Message}");
        }
        finally
        {
            // A leftover temp file is harmless, and the result computed above must win over a failed delete.
            try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Deletes a comment (a lost claim's): <c>gh api -X DELETE repos/o/r/issues/comments/id</c>.</summary>
    public static Task<Result> DeleteComment(string owner, string repo, long id) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", "-X", "DELETE", $"repos/{owner}/{repo}/issues/comments/{id}"], null, Timeout).Bind(_ => Result.Success())
            : Task.FromResult(Result.Failure(NoGh));

    /// <summary>Assigns <paramref name="login"/> to the thread (the intake claim): POST .../assignees.</summary>
    public static Task<Result> AssignSelf(IssueLink link, string login) => Assignees("POST", link, login);

    /// <summary>Takes <paramref name="login"/> off the thread again (a lost intake claim): DELETE .../assignees.</summary>
    public static Task<Result> UnassignSelf(IssueLink link, string login) => Assignees("DELETE", link, login);

    static Task<Result> Assignees(string method, IssueLink link, string login) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", "-X", method, $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}/assignees", "-f", $"assignees[]={login}"], null, Timeout).Bind(_ => Result.Success())
            : Task.FromResult(Result.Failure(NoGh));

    // ---- A task's own GitHub issue (docs/superpowers/specs/2026-12-10-task-issue-design.md). ----
    // The calls that WRITE. A later task wires them into the writer through delegates, so Core never sees gh.

    static string FirstLine(string text) => text.Split('\n', 2)[0].Trim();

    // gh prints "HTTP 404" for a missing resource; the failure text carries that output. Only the status counts (final
    // review, minors): "Not Found" alone could be any text in an error, a repository or a team named so, and reading it
    // as Missing would switch a repository off for the run.
    static bool IsNotFound(string error) => error.Contains("HTTP 404", StringComparison.Ordinal);

    // Runs gh with a body written to a temp file (ClaudeCli.Run closes stdin, so `-F body=@file` is the way, as in
    // PostComment) and deletes the file afterwards. `args` receives the file's path to put it into the arguments.
    static async Task<Result<string>> RunWithBody(string body, Func<string, string[]> args)
    {
        if (Find() is not { HasValue: true } gh) return Result.Failure<string>(NoGh);
        var file = Path.Combine(Path.GetTempPath(), $"deskbar-issue-{Guid.NewGuid():N}.md");
        try
        {
            await File.WriteAllTextAsync(file, body);
            return await new ClaudeCli(gh.Value).Run(args(file), null, Timeout);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Result.Failure<string>($"the issue text could not be written for gh: {e.Message}");
        }
        finally
        {
            // A leftover temp file is harmless, and the result computed above must win over a failed delete.
            try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Whether <paramref name="repo"/> (<c>owner/repo</c>) exists and is private (<c>gh api repos/o/r --jq .private</c>):
    /// the task issue's repository choice must know before it files a briefing there (spec 2026-12-10-task-issue-design.md).
    /// A 404 is a success, <see cref="RepoKind.Missing"/>; any other failure is a failure.
    /// </summary>
    public static async Task<Result<RepoKind>> Visibility(string repo)
    {
        if (Find() is not { HasValue: true } gh) return Result.Failure<RepoKind>(NoGh);
        var answer = await new ClaudeCli(gh.Value).Run(["api", $"repos/{repo}", "--jq", ".private"], null, Timeout);
        return answer.IsSuccess
            ? answer.Value.Trim() switch
            {
                "true" => RepoKind.Private,
                "false" => RepoKind.Public,
                var other => Result.Failure<RepoKind>($"gh answered no visibility for {repo}: {other}")
            }
            : IsNotFound(answer.Error) ? RepoKind.Missing : Result.Failure<RepoKind>(answer.Error);
    }

    /// <summary>
    /// Creates the private companion repository that holds task briefings for <paramref name="from"/> when that repository
    /// is public or not ours to write to (spec 2026-12-10-task-issue-design.md), then gives every team and direct
    /// collaborator of <paramref name="from"/> pull access so the same people can read the briefings. Only a failed
    /// <c>gh repo create</c> fails the call; the answer counts the grants tried (each a write, which the writer charges to
    /// its hourly budget, final review minors) and lists those that failed, each as <c>team or login: first line of the
    /// error</c>. A user-owned repository has no teams (the endpoint answers 404), which is no teams, not a failure.
    /// </summary>
    public static async Task<Result<CompanionGrants>> CreateCompanion(string companion, string from)
    {
        if (Find() is not { HasValue: true } gh) return Result.Failure<CompanionGrants>(NoGh);
        var cli = new ClaudeCli(gh.Value);
        var created = await cli.Run(["repo", "create", companion, "--private", "--description", $"Task briefings for {from}, kept by Deskbar"], null, Timeout);
        if (created.IsFailure) return Result.Failure<CompanionGrants>(created.Error);

        var org = from.Split('/')[0];
        var failed = new List<string>();
        var tried = 0;
        var lines = (string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Teams: pull on the companion, one PUT each.
        var teams = await cli.Run(["api", "--paginate", $"repos/{from}/teams?per_page=100", "--jq", ".[].slug"], null, Timeout);
        if (teams.IsFailure && !IsNotFound(teams.Error)) failed.Add($"teams: {FirstLine(teams.Error)}");
        foreach (var slug in teams.IsSuccess ? lines(teams.Value) : [])
        {
            tried++;
            var grant = await cli.Run(["api", "-X", "PUT", $"orgs/{org}/teams/{slug}/repos/{companion}", "-f", "permission=pull"], null, Timeout);
            if (grant.IsFailure) failed.Add($"{slug}: {FirstLine(grant.Error)}");
        }

        // Direct collaborators (not those who reach it through a team or the organisation): pull on the companion.
        var people = await cli.Run(["api", "--paginate", $"repos/{from}/collaborators?affiliation=direct&per_page=100", "--jq", ".[].login"], null, Timeout);
        if (people.IsFailure) failed.Add($"collaborators: {FirstLine(people.Error)}");
        // The companion's own owner is already admin there; granting them pull is refused, so skip them.
        var owner = companion.Split('/')[0];
        foreach (var login in people.IsSuccess ? lines(people.Value).Where(l => !l.Equals(owner, StringComparison.OrdinalIgnoreCase)) : [])
        {
            tried++;
            var grant = await cli.Run(["api", "-X", "PUT", $"repos/{companion}/collaborators/{login}", "-f", "permission=pull"], null, Timeout);
            if (grant.IsFailure) failed.Add($"{login}: {FirstLine(grant.Error)}");
        }
        return Result.Success(new CompanionGrants(tried, failed));
    }

    /// <summary>
    /// The issues <paramref name="login"/> opened in <paramref name="repo"/> (<c>owner/repo</c>), open and closed, newest
    /// first, with their bodies (final review F4: before it opens a task's issue again, the writer looks for the one an
    /// earlier create may have made): <c>gh api TaskIssueBody.CreatedByPath --jq ".[] | FoundJq"</c>, read by
    /// TaskIssueBody.ParseFound. Read-only. A failure when gh cannot be run or answers something unexpected.
    /// </summary>
    public static Task<Result<IReadOnlyList<FoundIssue>>> IssuesCreatedBy(string repo, string login) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", TaskIssueBody.CreatedByPath(repo, login), "--jq", ".[] | " + TaskIssueBody.FoundJq], null, Timeout)
                .Bind(lines => TaskIssueBody.ParseFound(repo, lines))
            : Task.FromResult(Result.Failure<IReadOnlyList<FoundIssue>>(NoGh));

    /// <summary>
    /// One issue with its body (<c>gh api repos/o/r/issues/n --jq FoundJq</c>), read by TaskIssueBody.ParseFound: the
    /// writer reads a thread an older build recorded as Filed to see whether its marker names the task (final review F4).
    /// Read-only. A failure as for <see cref="IssuesCreatedBy"/>, and when the number is a pull request.
    /// </summary>
    public static Task<Result<FoundIssue>> ReadIssue(IssueLink link) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}", "--jq", TaskIssueBody.FoundJq], null, Timeout)
                .Bind(lines => TaskIssueBody.ParseFound($"{link.Owner}/{link.Repo}", lines))
                .Bind(found => found.Count == 1 ? Result.Success(found[0]) : Result.Failure<FoundIssue>($"{link.Key} is not an issue"))
            : Task.FromResult(Result.Failure<FoundIssue>(NoGh));

    /// <summary>
    /// A thread's facts for the Start a Deskbar task button (<c>gh api repos/o/r/issues/n --jq ThreadFacts.Jq</c>, which
    /// answers pull requests too), parsed by ThreadFacts.Parse. Read-only.
    /// </summary>
    public static Task<Result<ThreadFacts>> Thread(IssueLink link) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}", "--jq", ThreadFacts.Jq], null, Timeout)
                .Bind(ThreadFacts.Parse)
            : Task.FromResult(Result.Failure<ThreadFacts>(NoGh));

    /// <summary>
    /// Files a task's issue (<c>POST repos/o/r/issues</c>, spec 2026-12-10-task-issue-design.md) and returns its link from
    /// <c>--jq .number</c>. The title is `-f`, the body goes through a temp file as in <see cref="PostComment"/>.
    /// </summary>
    public static async Task<Result<IssueLink>> CreateIssue(string repo, string title, string body)
    {
        var answer = await RunWithBody(body, file => ["api", "-X", "POST", $"repos/{repo}/issues", "-f", $"title={title}", "-F", $"body=@{file}", "--jq", ".number"]);
        var parts = repo.Split('/');
        return answer.Bind(n => int.TryParse(n.Trim(), out var number) && parts.Length == 2
            ? Result.Success(new IssueLink(parts[0], parts[1], number))
            : Result.Failure<IssueLink>($"gh answered no issue number: {n.Trim()}"));
    }

    /// <summary>
    /// Rewrites a task's issue title and body when the task changed (<c>PATCH repos/o/r/issues/n</c>, spec
    /// 2026-12-10-task-issue-design.md), the body through a temp file as in <see cref="PostComment"/>.
    /// </summary>
    public static async Task<Result> EditIssue(IssueLink link, string title, string body) =>
        (await RunWithBody(body, file => ["api", "-X", "PATCH", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}", "-f", $"title={title}", "-F", $"body=@{file}"]))
        .Bind(_ => Result.Success());

    /// <summary>
    /// A pull request's description and the login that opened it (<c>gh api repos/o/r/issues/n</c>, which answers pull
    /// requests too), for the button atop a recorded pull request (PullRequestButtons, spec 2026-12-10-task-issue-design.md,
    /// "The button"). The answer is a JSON object so the body arrives exactly as GitHub holds it, trailing whitespace and
    /// line endings included. Read-only.
    /// </summary>
    public static Task<Result<PullRequestBody>> ReadBody(IssueLink link) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}", "--jq", "{body: (.body // \"\"), author: .user.login}"], null, Timeout)
                .Bind(ParseBody)
            : Task.FromResult(Result.Failure<PullRequestBody>(NoGh));

    static Result<PullRequestBody> ParseBody(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            var root = document.RootElement;
            return Result.Success(new PullRequestBody(root.GetProperty("body").GetString() ?? "", root.GetProperty("author").GetString() ?? ""));
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return Result.Failure<PullRequestBody>($"gh answered something unexpected for a pull request body: {e.Message}");
        }
    }

    /// <summary>
    /// Replaces an issue's or pull request's description and nothing else (<c>PATCH repos/o/r/issues/n</c>), the body
    /// through a temp file as in <see cref="PostComment"/>: the button atop a recorded pull request.
    /// </summary>
    public static async Task<Result> EditBody(IssueLink link, string body) =>
        (await RunWithBody(body, file => ["api", "-X", "PATCH", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}", "-F", $"body=@{file}"]))
        .Bind(_ => Result.Success());

    /// <summary>
    /// Closes or reopens a task's issue when the task is done or comes back (<c>PATCH repos/o/r/issues/n</c>, spec
    /// 2026-12-10-task-issue-design.md). Closing carries <c>state_reason</c>: completed for a finished task,
    /// not_planned for one dropped.
    /// </summary>
    public static Task<Result> SetIssueState(IssueLink link, bool closed, bool completed) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value)
                .Run(["api", "-X", "PATCH", $"repos/{link.Owner}/{link.Repo}/issues/{link.Number}", "-f", $"state={(closed ? "closed" : "open")}",
                    .. closed ? new[] { "-f", $"state_reason={(completed ? "completed" : "not_planned")}" } : []], null, Timeout)
                .Bind(_ => Result.Success())
            : Task.FromResult(Result.Failure(NoGh));

    /// <summary>
    /// The organisations (lower case logins) where the signed-in user is an active admin
    /// (<c>gh api --paginate user/memberships/orgs</c>), which is where a companion repository may be created for them
    /// (spec 2026-12-10-task-issue-design.md). Kept, but no longer asked by TaskIssueWriter: since the final review (F1)
    /// an organisation is never "mine" for the default, whatever the login's role in it, so the writer has no use for it.
    /// </summary>
    public static Task<Result<IReadOnlySet<string>>> AdminOrgs() =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value)
                .Run(["api", "--paginate", "user/memberships/orgs?per_page=100", "--jq", ".[] | select(.role == \"admin\" and .state == \"active\") | .organization.login"], null, Timeout)
                .Map(text => (IReadOnlySet<string>)text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(l => l.ToLowerInvariant()).ToHashSet())
            : Task.FromResult(Result.Failure<IReadOnlySet<string>>(NoGh));

    /// <summary>
    /// The merged pull requests whose head branch is <paramref name="branch"/> (Deskbar task f3a15645, the worktree sweep):
    /// <c>gh pr list --head &lt;branch&gt; --state merged --json number,headRefOid</c>, run in <paramref name="repoDir"/> so
    /// gh finds the repository from its remote. A squash-merged branch is not an ancestor of main, so the sweep asks whether
    /// the merged head contains the worktree's HEAD instead (WorktreeFacts.OnDefaultBranch). A failure when gh cannot be
    /// found or run, or prints anything but the expected JSON.
    /// </summary>
    public static Task<Result<IReadOnlyList<(int Number, string HeadSha)>>> MergedHeads(string repoDir, string branch) =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["pr", "list", "--head", branch, "--state", "merged", "--json", "number,headRefOid"], repoDir, Timeout)
                .Bind(ParseMergedHeads)
            : Task.FromResult(Result.Failure<IReadOnlyList<(int Number, string HeadSha)>>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    // `[{"number":12,"headRefOid":"abc..."}]` -> (12, "abc..."). Anything else is a failure, not an empty list: an empty list
    // would read as "no merged pull request", and the worktree would be kept for the wrong reason.
    static Result<IReadOnlyList<(int Number, string HeadSha)>> ParseMergedHeads(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            return Result.Success<IReadOnlyList<(int Number, string HeadSha)>>(document.RootElement.EnumerateArray()
                .Select(pr => (pr.GetProperty("number").GetInt32(), pr.GetProperty("headRefOid").GetString() ?? ""))
                .Where(pr => pr.Item2.Length > 0)
                .ToList());
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return Result.Failure<IReadOnlyList<(int Number, string HeadSha)>>($"gh pr list answered something unexpected: {e.Message}");
        }
    }

    /// <summary>
    /// The GitHub login gh is signed in as (<c>gh api user --jq .login</c>): the issue watch counts an unmarked comment as
    /// the other side's only when another login wrote it. A failure when gh is missing, signed out or offline.
    /// </summary>
    public static Task<Result<string>> Login() =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["api", "user", "--jq", ".login"], null, Timeout)
                .Map(output => output.Trim())
                .Ensure(login => login.Length > 0, "gh answered no login")
            : Task.FromResult(Result.Failure<string>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    /// <summary>
    /// The token gh is signed in with (<c>gh auth token</c>), for the relay's CI news (CiNewsClient, task 4c8b43d7): the
    /// relay checks it with GitHub to learn the login and its organisations, and keeps neither the token nor anything
    /// else of it. A failure when gh is missing or signed out.
    /// </summary>
    public static Task<Result<string>> Token() =>
        Find() is { HasValue: true } gh
            ? new ClaudeCli(gh.Value).Run(["auth", "token"], null, Timeout)
                .Map(output => output.Trim())
                .Ensure(token => token.Length > 0, "gh is not signed in")
            : Task.FromResult(Result.Failure<string>("gh.exe is not on the PATH or in %ProgramFiles%\\GitHub CLI"));

    /// <summary>
    /// The full path of gh.exe: on Deskbar's own PATH, then the user's and the machine's as the registry holds them now,
    /// then the folder GitHub's installer (and winget) puts it in, then the per-user folder Deskbar's own setup unpacks it
    /// into (ToolSetup, task eb28fb28), which a Deskbar started before that setup may not see on its PATH yet. None when
    /// it is in none of them.
    /// </summary>
    public static Maybe<string> Find() =>
        ToolLocator.SearchFolders()
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "GitHub CLI"))
            .Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), ToolSetup.GitHubCliFolder, "bin"))
            .Select(folder => Path.Combine(folder, "gh.exe"))
            .TryFirst(File.Exists);
}
