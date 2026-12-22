using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;

namespace Deskbar.Core.Tasks;

// THE RULES OF A DEPLOY RECIPE (Deskbar task 30a1e404, spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md;
// the data is in DeployRecipe.cs, the timer and the reads in DeployRecipeWatch). Pure functions only, so every rule is a
// test with values in and values out, with no timer, no HTTP and no gh.
//
// WHAT A RECIPE MAY BE (Make). One or more absolute http(s) URLs, and the repository whose merged pull requests the pages
// must hold: `--repo` when given, otherwise the one repository among the task's PullRequests (not its DeployPullRequests:
// a stacks pull request pins a version, it is not what the page reports). Refused when the task has pull requests in
// several repositories and no `--repo`, when it has none in the named repository, and when the repository is the running
// build's own, which RunningChangeWatch and RunningQuestions already settle against the running exe.
//
// WHEN A RECIPE MATCHES (Judge). A page matches when its commit holds every MERGED pull request of the task in the
// recipe's repository, by GitHub's compare (GitHubCli.Arrival: ahead or identical). One still open means not yet; one
// closed without a merge is left out; no merged one at all is not yet. The recipe matches when every page does.
//
// ONLY WHAT IS NOT LIVE YET IS EVIDENCE (Deskbar-reports #144, 2026-12-18). An iam.ge task that had reported its three
// code pull requests deployed days before handed over the check of a REDEPLOY: stacks #438, pinning build 2026.12.18.9
// (commit 98dcc4d). The page still showed 2026.12.17.98, which held those three old pull requests, so the first look
// matched and settled the redeploy hand-over on a version that had not changed. So a pull request whose deploy was
// reported before the recipe was handed over is not asked about (LinksOf): it was live already and says nothing about
// this deploy. What such a hand-over waits for is the build its deploy pull request pins, which the session names with
// `--commit <sha>` (DeployRecipe.Commits); every page must hold each named commit too, by the same compare. A recipe with
// nothing left to wait for (every pull request reported deployed, no commit named) is refused when handed over (Make),
// since it could only match on what is already live or never match at all. A match on a named commit reports the
// task's deploy pull requests deployed too (Confirmed), since that is what the hand-over was for.
//
// WHEN A RECIPE IS DROPPED (After). A look that fails (a page with no answer or no commit, a compare GitHub cannot do)
// starts a run of failures, kept in memory; once failures have run for an hour with no success between, the recipe is
// dropped with the last reason. An automatic deploy (no deploy hand-over open, TaskItem.QuestionIsDeploy) that has not
// matched 24 hours after the hand-over is dropped too. While the user still owes the deploy there is no such limit: no
// match only means they have not deployed yet.
//
// WHAT IS NOT ASKED AGAIN (Reused). A page whose commit has not changed since the last look is not asked of GitHub again
// about a pull request whose answer cannot have changed: a merged or closed one (the compare of two fixed commits is
// fixed), or an open one that Deskbar's GitHub watch still knows as open. Only a pull request whose state may have moved
// (open in the cache and merged, or unknown, by the watch's word) is asked again.
public static class DeployRecipes
{
    /// <summary>How often the watch ticks.</summary>
    public static readonly TimeSpan Poll = TimeSpan.FromMinutes(1);

    /// <summary>How long after its last look a live recipe is looked at again.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(5);

    /// <summary>How long failures may run, with no success between, before the recipe is dropped.</summary>
    public static readonly TimeSpan FailureLimit = TimeSpan.FromHours(1);

    /// <summary>How long an automatic deploy (nobody owes it) may go unmatched before the recipe is dropped.</summary>
    public static readonly TimeSpan NoMatchLimit = TimeSpan.FromHours(24);

    /// <summary>Why a look of a recipe with nothing left to wait for fails (Judge, NOTHING LEFT TO WAIT FOR).</summary>
    public const string NothingLeftReason =
        "nothing left to wait for: no pull request of the task in the repository is open or merged without a deploy report, and no commit is named";

    /// <summary>The reason of a drop for <see cref="NoMatchLimit"/>.</summary>
    public const string NoMatchReason = "no match after 24 hours";

    /// <summary>Why a recipe is refused for the repository Deskbar itself is built from.</summary>
    public const string OwnRepositoryRefusal =
        "Deskbar's own repository needs no recipe: Deskbar checks its own deploys against the build it runs";

    // --- making one ------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The recipe the task gets from these pages and the optional repository, set at <paramref name="now"/>, or why it is
    /// refused (see WHAT A RECIPE MAY BE). <paramref name="build"/> is the running build, none while it is not known yet;
    /// Deskbar's own repository is refused by name either way.
    /// </summary>
    public static Result<DeployRecipe> Make(TaskItem task, IReadOnlyList<string> urls, Maybe<string> repository,
        Maybe<RunningBuild> build, DateTimeOffset now) =>
        Make(task, urls, repository, [], build, now);

    /// <summary>
    /// As above, with <paramref name="commits"/> the pages must hold too (`--commit`, see ONLY WHAT IS NOT LIVE YET IS
    /// EVIDENCE): refused when there is none and every pull request of the task in the repository is reported deployed.
    /// </summary>
    public static Result<DeployRecipe> Make(TaskItem task, IReadOnlyList<string> urls, Maybe<string> repository,
        IReadOnlyList<string> commits, Maybe<RunningBuild> build, DateTimeOffset now) =>
        Urls(urls)
            .Bind(pages => RepositoryFor(task, repository).Map(repo => (Pages: pages, Repository: repo)))
            // Deskbar's own repository by name too (review finding): the running build is not known in the first moments
            // after a start, nor ever in a build whose version names no commit, and the rule must hold there as well.
            .Ensure(r => !r.Repository.Equals($"{RunningBuild.DeskbarOwner}/{RunningBuild.DeskbarRepo}", StringComparison.OrdinalIgnoreCase)
                && (!build.HasValue || !r.Repository.Equals($"{build.Value.Owner}/{build.Value.Repo}", StringComparison.OrdinalIgnoreCase)),
                OwnRepositoryRefusal)
            // Something must be left to wait for (see ONLY WHAT IS NOT LIVE YET IS EVIDENCE): a named commit, or a pull
            // request of the repository whose deploy nobody has reported yet.
            .Ensure(r => commits.Count > 0 || Fresh(task, r.Repository, now).Count > 0, r => AllLiveRefusal(r.Repository))
            .Map(r => new DeployRecipe(r.Pages, r.Repository, now, new DeployRecipeState.Live())
            {
                Commits = commits.Select(c => c.ToLowerInvariant()).Distinct(StringComparer.Ordinal).ToArray(),
            });

    /// <summary>
    /// Why a recipe with nothing left to wait for is refused (see ONLY WHAT IS NOT LIVE YET IS EVIDENCE): every pull
    /// request of the task in <paramref name="repository"/> is reported deployed and no commit is named.
    /// </summary>
    public static string AllLiveRefusal(string repository) =>
        $"Every pull request of this task in {repository} is reported deployed already, so the page holds them whether or not "
        + "this deploy happened. Name the commit the deploy brings with --commit <sha> (the build a deploy pull request pins)";

    // The task's pull requests in the repository with no deploy reported before `before` (see ONLY WHAT IS NOT LIVE YET IS
    // EVIDENCE): the only ones a page can show this deploy by.
    static IReadOnlyList<PullRequestLink> Fresh(TaskItem task, string repository, DateTimeOffset before) =>
        task.PullRequests
            .Where(p => DeployNotices.RepositoryOf(p.Key) == repository)
            .Where(p => !task.Deployed.Any(d => d.Key == p.Key && d.At < before))
            .ToArray();

    /// <summary>Whether the word can be a commit `--commit` names: 7 to 40 hex digits.</summary>
    public static bool IsCommit(string word) => word.Length is >= 7 and <= 40 && word.All(Uri.IsHexDigit);

    // The pages, each an absolute http(s) URL, each once; refused when there is none or one is not such a URL.
    static Result<IReadOnlyList<string>> Urls(IReadOnlyList<string> urls) =>
        urls.Count == 0 ? Result.Failure<IReadOnlyList<string>>($"Name at least one page.\n{Usage}")
        : urls.FirstOrDefault(u => !ControlArguments.IsWebAddress(u)) is { } bad
            ? Result.Failure<IReadOnlyList<string>>($"'{bad}' is not an absolute http(s) URL.\n{Usage}")
            : Result.Success<IReadOnlyList<string>>(urls.Distinct(StringComparer.Ordinal).ToArray());

    // The recipe's repository, lower case like a PullRequestLink.Key (see WHAT A RECIPE MAY BE).
    static Result<string> RepositoryFor(TaskItem task, Maybe<string> named)
    {
        var mine = task.PullRequests.Select(p => DeployNotices.RepositoryOf(p.Key)).Distinct().Order(StringComparer.Ordinal).ToArray();
        return named.HasValue
            ? named.Value.Trim().ToLowerInvariant() is var repo && repo.Split('/') is [{ Length: > 0 }, { Length: > 0 }]
                ? mine.Contains(repo)
                    ? Result.Success(repo)
                    : Result.Failure<string>($"The task has no pull request in {repo}; add one with task pr")
                : Result.Failure<string>($"--repo takes owner/name, not '{named.Value}'")
            : mine switch
            {
                [] => Result.Failure<string>(TaskBoard.NoPullRequestToDeploy),
                [var only] => Result.Success(only),
                _ => Result.Failure<string>($"The task has pull requests in {string.Join(", ", mine)}; name the one the pages report with --repo owner/name"),
            };
    }

    /// <summary>The form's usage, for a refusal of its words.</summary>
    public const string Usage = "task deploy-check -|<url>... [--repo owner/name] [--commit <sha>] --session <session>, the pages on stdin for -";

    /// <summary>
    /// The words of `task deploy-check` after the verb (and after the task id in the by-id form; --session is already off):
    /// the pages and, anywhere among them, `--repo owner/name` and any number of `--commit <sha>` (see ONLY WHAT IS NOT
    /// LIVE YET IS EVIDENCE). Any other option is refused with the usage line.
    /// </summary>
    public static Result<DeployCheckWords> Words(string[] words) =>
        Words(words, new DeployCheckWords([], Maybe<string>.None, []));

    static Result<DeployCheckWords> Words(string[] words, DeployCheckWords so) => words switch
    {
        [] => so,
        ["--repo"] => Result.Failure<DeployCheckWords>($"--repo needs owner/name.\n{Usage}"),
        ["--repo", var repo, .. var rest] => Words(rest, so with { Repository = repo }),
        ["--commit"] => Result.Failure<DeployCheckWords>($"--commit needs a commit sha.\n{Usage}"),
        ["--commit", var commit, .. var rest] => IsCommit(commit.Trim())
            ? Words(rest, so with { Commits = [.. so.Commits, commit.Trim().ToLowerInvariant()] })
            : Result.Failure<DeployCheckWords>($"--commit takes a commit sha of 7 to 40 hex digits, not '{commit}'.\n{Usage}"),
        [var option, ..] when option.StartsWith("--", StringComparison.Ordinal) =>
            Result.Failure<DeployCheckWords>($"task deploy-check does not take '{option}'.\n{Usage}"),
        // A word may hold several pages, whitespace or line separated: the `-` form's stdin arrives as one word.
        [var pages, .. var rest] => Words(rest, so with { Urls = [.. so.Urls, .. ControlArguments.Pages(pages)] }),
    };

    // --- the thread's lines ----------------------------------------------------------------------------------------------

    /// <summary>Deskbar's line when a recipe is handed over (spec, "Handing it over").</summary>
    public static string SetLine(DeployRecipe recipe) =>
        $"Deskbar checks {Joined(recipe.Urls)} for this change"
        + (recipe.Commits.Count > 0 ? $" (commit {Joined(recipe.Commits.Select(Short).ToArray())})" : "")
        + $" every {Every.TotalMinutes:0} minutes.";

    // A commit as people quote it: its first 7 digits.
    static string Short(string commit) => commit.Length > 7 ? commit[..7] : commit;

    /// <summary>
    /// Deskbar's line when every page held the merge: the evidence, and what Deskbar did with it. <paramref name="waiting"/>
    /// are the task's merged pull requests in other repositories still not reported deployed, which keep it from done.
    /// <paramref name="wakes"/>: the task is finished but its session, not Deskbar, marks it done (Deskbar-reports #131).
    /// </summary>
    public static string MatchedLine(string evidence, bool done, IReadOnlyList<PullRequestLink> waiting, bool wakes = false) =>
        $"{evidence}. Marked deployed{(done && !wakes ? " and done" : "")}."
        + (wakes ? " Its session is woken to finish the task." : "")
        + (waiting.Count > 0 ? $" Not done yet: no deploy is reported for {Joined(waiting.Select(l => l.Label).ToArray())}." : "");

    // THE WAKE A MATCH SENDS (Deskbar-reports #131). Deskbar has already reported the deploy and settled a deploy hand-over,
    // so the session must not report it again; what is left is whatever its task asks after the deploy (answer a reporter,
    // close their thread, a release note), then done. Worded so a session with nothing left just marks done and stops.
    /// <summary>The watch nudge a finished match wakes the task's session with (TaskService.RecipeMatched).</summary>
    public static string FinishNudge(string evidence) =>
        $"your deploy check matched: {evidence}. Deskbar has reported it deployed (do not report it again) and settled any deploy hand-over. "
        + $"Do what your task still asks after the deploy (its description may name a step, such as answering the reporter or closing their thread), "
        + $"then {SessionBriefing.Shim} task done --session <your session id>, with what to try in the status line. If nothing is left, mark it done now.";

    /// <summary>
    /// The thread line when no session could be resumed for <see cref="FinishNudge"/> and a new one starts: the new session
    /// reads only the thread, so the line says what the nudge would have.
    /// </summary>
    public static string StartedNewLine(string evidence) =>
        "No session of this task could be resumed, so a new one is starting to finish it. To that session: " + FinishNudge(evidence);

    // THE STATUS LINE A MATCH LEAVES (Deskbar task c8383208, 2026-12-16). A session that hands its deploy over writes a
    // status line such as "Released; waits for the portal redeploy" and stops. When the recipe matched, Deskbar marked the
    // task deployed and done but left that line, so six done iam.ge tasks still said they waited on a redeploy that had
    // happened. A match now replaces the line with what Deskbar read, the version the page showed.
    /// <summary>
    /// The status line a match leaves on the task: "Live in" and what the pages showed, and, while
    /// <paramref name="waiting"/> holds merged pull requests of other repositories with no deploy reported, how many.
    /// </summary>
    public static string LiveLine(IReadOnlyList<string> shown, IReadOnlyList<PullRequestLink> waiting) =>
        $"Live in {(shown.Count == 0 ? "the checked page" : string.Join(", ", shown))}"
        + (waiting.Count == 0 ? "" : $"; {waiting.Count} more to deploy");

    /// <summary>Deskbar's line when it stops checking: which pages, and why.</summary>
    public static string DroppedLine(DeployRecipe recipe, string reason) =>
        $"Deskbar stopped checking {Joined(recipe.Urls)}: {reason.TrimEnd('.')}.";

    static string Joined(IReadOnlyList<string> items) =>
        items.Count <= 1 ? string.Join("", items) : $"{string.Join(", ", items.Take(items.Count - 1))} and {items[^1]}";

    // --- "used before in this repository" --------------------------------------------------------------------------------

    /// <summary>
    /// The pages recipes on any task, open or closed, have named for <paramref name="repository"/> ("owner/name", any
    /// case), the latest handed over first, each once, five at most: what RepoWatch's nudge offers a session once a merge
    /// commit's runs finish, so it can hand the check over without hunting for the page.
    /// </summary>
    public static IReadOnlyList<string> UsedBefore(TaskBoard board, string repository) =>
        board.Tasks
            .Where(t => t.DeployRecipe.HasValue && t.DeployRecipe.Value.Repository.Equals(repository, StringComparison.OrdinalIgnoreCase))
            .Select(t => t.DeployRecipe.Value)
            .OrderByDescending(r => r.SetAt)
            .SelectMany(r => r.Urls)
            .Distinct(StringComparer.Ordinal)
            .Take(5)
            .ToArray();

    // --- which recipes to look at ----------------------------------------------------------------------------------------

    /// <summary>
    /// The task's pull requests in the recipe's repository whose deploy was not reported before the recipe was handed over:
    /// the ones the pages must hold once merged (see ONLY WHAT IS NOT LIVE YET IS EVIDENCE).
    /// </summary>
    public static IReadOnlyList<PullRequestLink> LinksOf(TaskItem task, DeployRecipe recipe) => Fresh(task, recipe.Repository, recipe.SetAt);

    /// <summary>
    /// The deploy pull request a match on a named commit reports deployed (see ONLY WHAT IS NOT LIVE YET IS EVIDENCE):
    /// the task's ONE deploy pull request that has ended (merged, or closed) with no deploy reported, or none. Two such
    /// (a portal pin and an api pin) leave it to the session (review finding): the commit stands for one build, and
    /// stamping both would report a pin deployed that no page was ever checked for. An open one cannot run yet.
    /// None for a recipe that names no commit.
    /// </summary>
    public static IReadOnlyList<string> DeployKeysOf(TaskItem task, DeployRecipe recipe) =>
        recipe.Commits.Count == 0
            ? []
            : task.DeployPullRequests.Select(p => p.Key).Distinct()
                .Where(k => task.DeployPullRequestsEnded.Contains(k) && task.Deployed.All(d => d.Key != k))
                .ToArray() is [var only] ? [only] : [];

    /// <summary>The memory's key for a task's recipe: a recipe set again is a new one, with no memory.</summary>
    public static RecipeKey KeyOf(TaskItem task, DeployRecipe recipe) => new(task.Id, recipe.SetAt);

    /// <summary>
    /// The live recipes of open tasks to look at now: never looked at, last looked at <see cref="Every"/> or more ago, or
    /// hinted (<paramref name="hints"/>: another task reported a deploy of the recipe's repository, see Hinted).
    /// </summary>
    public static IReadOnlyList<(TaskItem Task, DeployRecipe Recipe)> Due(TaskBoard board,
        IReadOnlyDictionary<RecipeKey, RecipeMemory> memory, IReadOnlyDictionary<RecipeKey, long> hints, DateTimeOffset now) =>
        board.Tasks
            .Where(t => t.IsOpen && t.HasLiveRecipe)
            .Select(t => (Task: t, Recipe: t.DeployRecipe.Value))
            // Half a tick of slack: the ticks of a timer wander by milliseconds, and a look stamped a hair late would
            // otherwise miss its fifth tick by that hair and wait for the sixth.
            .Where(x => !memory.TryGetValue(KeyOf(x.Task, x.Recipe), out var m) || now - m.LastLook >= Every - Poll / 2
                || hints.ContainsKey(KeyOf(x.Task, x.Recipe)))
            .ToArray();

    /// <summary>The memory (or the hints) with only the recipes still live on open tasks: the rest would only grow it.</summary>
    public static ImmutableDictionary<RecipeKey, T> Kept<T>(ImmutableDictionary<RecipeKey, T> memory, TaskBoard board) =>
        memory.RemoveRange(memory.Keys.Where(key => !board.Tasks.Any(t =>
            t.Id == key.TaskId && t.IsOpen && t.HasLiveRecipe && t.DeployRecipe.Value.SetAt == key.SetAt)).ToArray());

    // HINTS (review finding on the first build). A deploy another task reports of a recipe's repository makes that recipe
    // due on the next tick: free, where the DeployNotice it replaces would have woken the task's session. The hint used to
    // be its last look forgotten, and a look already out when the hint came then wrote its own start time back over it, so
    // the hint was lost. So hints are kept apart, each with the watch's GENERATION when it came (a counter the watch moves
    // on every hint and every look's start), and a hint is cleared only by a look that started after it (Cleared).

    /// <summary>
    /// The hints after another task reported a deploy of <paramref name="repositories"/>: every live recipe of those
    /// repositories on another open task is hinted at <paramref name="generation"/> (see HINTS).
    /// </summary>
    public static ImmutableDictionary<RecipeKey, long> Hinted(ImmutableDictionary<RecipeKey, long> hints,
        TaskBoard board, Guid reporterId, IReadOnlyList<string> repositories, long generation) =>
        hints.SetItems(board.Tasks
            .Where(t => t.Id != reporterId && t.IsOpen && t.HasLiveRecipe && repositories.Contains(t.DeployRecipe.Value.Repository))
            .Select(t => KeyValuePair.Create(KeyOf(t, t.DeployRecipe.Value), generation)));

    /// <summary>
    /// The hints once a look of <paramref name="key"/> that started at generation <paramref name="lookedAt"/> finished: its
    /// hint goes only when the hint came before that look started (see HINTS).
    /// </summary>
    public static ImmutableDictionary<RecipeKey, long> Cleared(ImmutableDictionary<RecipeKey, long> hints, RecipeKey key, long lookedAt) =>
        hints.TryGetValue(key, out var hinted) && hinted < lookedAt ? hints.Remove(key) : hints;

    /// <summary>
    /// The answer for <paramref name="link"/> that need not be asked of GitHub again (see WHAT IS NOT ASKED AGAIN): the
    /// last look's, when the page still reports <paramref name="commit"/> and that answer cannot have changed.
    /// <paramref name="known"/> is what Deskbar's GitHub watch knows of the pull request's state now (TaskService.StateOf).
    /// </summary>
    public static Maybe<PullRequestArrival> Reused(Maybe<RecipeMemory> memory, string url, string commit, PullRequestLink link,
        Maybe<PullRequestState> known) =>
        memory.Bind(m => m.Pages.TryGetValue(url, out var page) && page.Page.Commit == commit
                && page.Answers.TryGetValue(link.Key, out var answer) && answer.IsSuccess
                && (answer.Value.Settled || known == answer.Value.State)
            ? Maybe.From(answer.Value)
            : Maybe<PullRequestArrival>.None);

    /// <summary>
    /// The answer for the named <paramref name="pinned"/> commit that need not be asked of GitHub again: the last look's,
    /// when the page still reports <paramref name="commit"/> (a compare of two fixed commits is fixed) and it was answered.
    /// </summary>
    public static Maybe<bool> ReusedPin(Maybe<RecipeMemory> memory, string url, string commit, string pinned) =>
        memory.Bind(m => m.Pages.TryGetValue(url, out var page) && page.Page.Commit == commit
                && page.Pinned.TryGetValue(pinned, out var answer) && answer.IsSuccess
            ? Maybe.From(answer.Value)
            : Maybe<bool>.None);

    // --- judging a look --------------------------------------------------------------------------------------------------

    /// <summary>
    /// What one look says (see WHEN A RECIPE MATCHES): a failure (the first page or compare that failed, with why), not
    /// yet, or a match with the evidence ("Deskbar read 2026.11.29.14-f1dab20 at https://app.iam.ge/version, which holds
    /// iam.ge #618"). <paramref name="links"/> are the task's pull requests in the recipe's repository, the ones each
    /// page's answers were asked about.
    /// </summary>
    public static RecipeOutcome Judge(IReadOnlyList<PullRequestLink> links, IReadOnlyList<Result<PageLook>> pages) =>
        Judge(links, pages, [], []);

    /// <summary>
    /// As above, with the recipe's named <paramref name="commits"/> each page must hold too (PageLook.Pinned), and
    /// <paramref name="deployKeys"/>, the task's deploy pull requests a match on a named commit reports deployed (see ONLY
    /// WHAT IS NOT LIVE YET IS EVIDENCE).
    /// </summary>
    public static RecipeOutcome Judge(IReadOnlyList<PullRequestLink> links, IReadOnlyList<Result<PageLook>> pages,
        IReadOnlyList<string> commits, IReadOnlyList<string> deployKeys)
    {
        var failure = pages.Where(p => p.IsFailure).Select(p => p.Error)
            .Concat(pages.Where(p => p.IsSuccess).SelectMany(p => links
                .Where(l => !p.Value.Answers.TryGetValue(l.Key, out var a) || a.IsFailure)
                .Select(l => $"GitHub could not compare {l.Label} with {p.Value.Page.Commit} from {p.Value.Page.Url}: "
                    + (p.Value.Answers.TryGetValue(l.Key, out var a) ? a.Error : "not asked"))))
            .Concat(pages.Where(p => p.IsSuccess).SelectMany(p => commits
                .Where(c => !p.Value.Pinned.TryGetValue(c, out var a) || a.IsFailure)
                .Select(c => $"GitHub could not compare commit {Short(c)} with {p.Value.Page.Commit} from {p.Value.Page.Url}: "
                    + (p.Value.Pinned.TryGetValue(c, out var a) ? a.Error : "not asked"))))
            .TryFirst();
        if (failure.HasValue) return new RecipeOutcome.Failure(failure.Value);
        var looked = pages.Select(p => p.Value).ToArray();
        // One answer per link, the same state on every page (a page's commit changes only whether it holds the merge).
        var states = links.Select(l => (Link: l, State: looked.Select(p => p.Answers[l.Key].Value.State).DefaultIfEmpty(PullRequestState.Open).First())).ToArray();
        var merged = states.Where(s => s.State == PullRequestState.Merged).Select(s => s.Link).ToArray();
        // NOTHING LEFT TO WAIT FOR (review finding): no pull request open or merged and no named commit (every one closed
        // unmerged, or removed after the hand-over) can never match, and a deploy owed has no 24-hour limit, so the recipe
        // would sit live for ever with no session woken. A failure instead: after an hour of them it is dropped and the
        // task waits on its session's check again (DeployWaits).
        if (looked.Length > 0 && commits.Count == 0 && states.All(s => s.State == PullRequestState.Closed))
            return new RecipeOutcome.Failure(NothingLeftReason);
        // Something must show this deploy: a merged pull request not live before, or a named commit (see ONLY WHAT IS NOT
        // LIVE YET IS EVIDENCE). Every page must hold all of it.
        var matches = looked.Length > 0
            && states.All(s => s.State != PullRequestState.Open)
            && (merged.Length > 0 || commits.Count > 0)
            && looked.All(p => merged.All(l => p.Answers[l.Key].Value.Running))
            && looked.All(p => commits.All(c => p.Pinned[c].Value));
        var held = merged.Select(l => l.Label).Concat(commits.Select(c => $"commit {Short(c)}")).ToArray();
        return matches
            ? new RecipeOutcome.Match(string.Join("; ", looked.Select(p =>
                $"Deskbar read {p.Page.Shown} at {p.Page.Url}, which holds {Joined(held)}")),
                merged.Select(l => l.Key).Concat(commits.Count > 0 ? deployKeys : []).Distinct().ToArray())
            {
                // What each page showed, once each: the status line a match leaves on the task (LiveLine).
                Shown = looked.Select(p => p.Page.Shown).Distinct(StringComparer.Ordinal).ToArray(),
            }
            : new RecipeOutcome.NotYet();
    }

    /// <summary>
    /// The memory and the verdict after a look that started at <paramref name="lookedAt"/> and was judged
    /// <paramref name="outcome"/> (see WHEN A RECIPE IS DROPPED). <paramref name="owed"/>: the user still owes the deploy
    /// (a deploy hand-over is open), so no 24-hour limit applies. Successful pages are kept for <see cref="Reused"/>.
    /// </summary>
    public static (RecipeMemory Memory, RecipeVerdict Verdict) After(Maybe<RecipeMemory> before, DeployRecipe recipe, bool owed,
        RecipeOutcome outcome, IReadOnlyList<Result<PageLook>> pages, DateTimeOffset lookedAt, DateTimeOffset now)
    {
        var cache = pages.Where(p => p.IsSuccess)
            .Aggregate(before.Map(m => m.Pages).GetValueOrDefault(ImmutableDictionary<string, PageLook>.Empty),
                (kept, p) => kept.SetItem(p.Value.Page.Url, p.Value));
        DateTimeOffset? failingSince = outcome is RecipeOutcome.Failure ? before.Map(m => m.FailingSince).GetValueOrDefault() ?? now : null;
        RecipeVerdict verdict = outcome switch
        {
            RecipeOutcome.Match match => new RecipeVerdict.Matched(match.Evidence, match.Confirmed) { Shown = match.Shown },
            RecipeOutcome.Failure failed when now - failingSince >= FailureLimit => new RecipeVerdict.Dropped(failed.Reason),
            _ when !owed && now - recipe.SetAt >= NoMatchLimit => new RecipeVerdict.Dropped(NoMatchReason),
            _ => new RecipeVerdict.Keep(),
        };
        return (new RecipeMemory(lookedAt, failingSince, cache), verdict);
    }

    // --- what a finished recipe asks of the task -------------------------------------------------------------------------

    /// <summary>
    /// Whether a match also settles the task's question and marks it done (spec, "The watch"): only when the open question
    /// (waiting or set aside) is a deploy hand-over, or there is none. A plain question that only mentions a deploy stays
    /// with the task's own session (agreed with task c423da8b).
    /// </summary>
    public static bool FinishesOnMatch(TaskItem task) =>
        task.QuestionIsDeploy || (task.Question.HasNoValue && task.QuestionSetAside.HasNoValue);

    /// <summary>
    /// The task's merged pull requests no deploy report covers yet, its deploy ones included, in any repository (review finding on the first build:
    /// a match must not finish a task whose change in another repository nobody has seen running). A pull request of
    /// Deskbar's own repository is covered by the running build (<paramref name="selfChecked"/>), as everywhere else, and so
    /// is one GitHub says is open or closed unmerged (nothing of it can run). One whose state Deskbar does not know yet
    /// counts as not covered: a task is not marked done on a guess. A deploy pull request counts as well once it has gone
    /// out (DeployNotices.Shipped), as it does for the waits (see A DEPLOY PULL REQUEST STILL WAITS below).
    /// </summary>
    public static IReadOnlyList<PullRequestLink> Unreported(TaskItem task, IReadOnlyDictionary<string, PullRequestArrival> pullRequests,
        Func<PullRequestLink, bool> selfChecked) =>
        DeployNotices.Recorded(task)
            .Where(p => !selfChecked(p) && task.Deployed.All(d => d.Key != p.Key))
            .Where(p => task.PullRequests.Any(own => own.Key == p.Key)
                // The task's own: merged, or a state Deskbar does not know yet.
                ? !(pullRequests.TryGetValue(p.Key, out var arrival) && arrival.State != PullRequestState.Merged)
                // A deploy pull request only: ended and not closed unmerged by GitHub's word. An open one cannot run yet.
                : DeployNotices.Shipped(task, p, pullRequests))
            .ToArray();

    // A DEPLOY PULL REQUEST STILL WAITS (Deskbar-reports #157, 2026-12-19). An iam.ge task handed over the redeploy of
    // stacks #445 with a recipe naming no commit. The page soon held the task's code pull request, so the match reported
    // that one deployed and, since Unreported read the task's own pull requests alone, called the task finished and woke
    // its session to close it. Stacks #445 got no report: a match reports a deploy pull request only on a named commit
    // (DeployKeysOf). But DeployWaits and the deploy notices read the deploy pull requests too (DeployNotices.Recorded), so
    // the merged stacks pull request kept the task waiting on a deploy. When the session asked its next question, which
    // only mentioned a redeploy, DeployWaits woke it four times to check a deploy it had been told was done, and another
    // task's stacks deploy woke it once more. Both sides now read the same pull requests: a match leaves such a task
    // unfinished, its line names the deploy pull request still unreported, and the hand-over stands until the session,
    // woken on DeployWaits' schedule, reports it. Claiming the stacks pull request on the code's match instead was
    // weighed and left: without a commit nothing says which build it pins (the review finding under DeployKeysOf).

    /// <summary>
    /// Whether the task's recipe was dropped and no deploy was reported since (no report stamped at or after the drop, and
    /// no "cannot tell" since the recipe was handed over: said while Deskbar still read the page, it holds after the drop
    /// too, Deskbar-reports #185): the task then waits on a deploy check again (DeployWaits), its slots counted from the drop.
    /// </summary>
    public static Maybe<DateTimeOffset> DroppedUnreported(TaskItem task) =>
        task.DeployRecipe.HasValue && task.DeployRecipe.Value.DroppedAt is { } at
        && task.Deployed.All(d => d.At < at)
        && (task.DeployUnknown.HasNoValue || task.DeployUnknown.Value.At < task.DeployRecipe.Value.SetAt)
            ? at
            : Maybe<DateTimeOffset>.None;
}

/// <summary>A recipe's place in the watch's memory: the task and when the recipe was handed over.</summary>
public sealed record RecipeKey(Guid TaskId, DateTimeOffset SetAt);

/// <summary>
/// What the watch remembers about one live recipe, in memory only: when its last look started, when its current run of
/// failures began (none while the last look worked), and each page's last successful look, for DeployRecipes.Reused.
/// </summary>
public sealed record RecipeMemory(DateTimeOffset LastLook, DateTimeOffset? FailingSince, ImmutableDictionary<string, PageLook> Pages);

/// <summary>One page's look: the commit it reported and GitHub's answer per pull request, keyed by PullRequestLink.Key.</summary>
public sealed record PageLook(PageCommit Page, IReadOnlyDictionary<string, Result<PullRequestArrival>> Answers)
{
    /// <summary>
    /// GitHub's answer per named commit of the recipe (DeployRecipe.Commits): whether the page's commit holds it. Empty for
    /// a recipe that names none.
    /// </summary>
    public IReadOnlyDictionary<string, Result<bool>> Pinned { get; init; } = ImmutableDictionary<string, Result<bool>>.Empty;
}

/// <summary>The words of `task deploy-check` (DeployRecipes.Words): the pages, `--repo` and the `--commit`s.</summary>
public sealed record DeployCheckWords(IReadOnlyList<string> Urls, Maybe<string> Repository, IReadOnlyList<string> Commits);

/// <summary>What one look says about a recipe (DeployRecipes.Judge).</summary>
public abstract record RecipeOutcome
{
    RecipeOutcome() { }

    /// <summary>
    /// Every page holds every merged pull request; <paramref name="Confirmed"/> are those pull requests' keys
    /// (PullRequestLink.Key), the only ones the match may report deployed.
    /// </summary>
    public sealed record Match(string Evidence, IReadOnlyList<string> Confirmed) : RecipeOutcome
    {
        /// <summary>What each page showed around its commit, once each (PageCommit.Shown), for DeployRecipes.LiveLine.</summary>
        public IReadOnlyList<string> Shown { get; init; } = [];
    }

    /// <summary>A pull request is still open, none is merged yet, or a page's commit does not hold a merge yet.</summary>
    public sealed record NotYet : RecipeOutcome;

    /// <summary>A page or a compare could not be read.</summary>
    public sealed record Failure(string Reason) : RecipeOutcome;
}

/// <summary>What the watch does with a recipe after a look (DeployRecipes.After).</summary>
public abstract record RecipeVerdict
{
    RecipeVerdict() { }

    /// <summary>Nothing changes; the recipe is looked at again in five minutes.</summary>
    public sealed record Keep : RecipeVerdict;

    /// <summary>The recipe matched: the <paramref name="Confirmed"/> pull requests are reported deployed with the evidence.</summary>
    public sealed record Matched(string Evidence, IReadOnlyList<string> Confirmed) : RecipeVerdict
    {
        /// <summary>What each page showed around its commit (RecipeOutcome.Match.Shown), for DeployRecipes.LiveLine.</summary>
        public IReadOnlyList<string> Shown { get; init; } = [];
    }

    /// <summary>Deskbar stops checking, for the reason.</summary>
    public sealed record Dropped(string Reason) : RecipeVerdict;
}
