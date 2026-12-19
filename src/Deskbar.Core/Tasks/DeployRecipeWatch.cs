using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// DESKBAR CHECKS A DEPLOY ITSELF, WITH NO SESSION (Deskbar task 30a1e404, spec
// docs/superpowers/specs/2026-11-29-deploy-recipes-design.md, "The watch"; the rules are in DeployRecipes, the data in
// DeployRecipe.cs). Built like RunningChangeWatch beside it: an Rx interval on `scheduler` (the UI thread in the app, a
// TestScheduler in the tests), the looks started on `background` (the thread pool unless a test says otherwise), the
// recipes of one tick looked at ONE AFTER ANOTHER, a tick skipped while a look is still out, and a look that throws never
// leaves the watch stuck (its OnError clears `looking`).
//
// THE PACE. It ticks every minute and looks at each live recipe of an open task whose last look started 5 minutes ago or
// more (DeployRecipes.Due), so a recipe handed over is looked at on the next tick. The last look is stamped when the look
// STARTS, so a look of a few seconds does not push the next one to the tick after. A deploy another task reports for a
// recipe's repository (TaskService.DeployReported) makes the next tick look at it at once (DeployRecipes.Hinted): free,
// where the DeployNotice it replaces would have woken the task's session. Hints are kept apart from the last looks and
// cleared only by a look that started after them, so one that comes while its recipe is being looked at is not lost.
//
// A LOOK THAT THROWS stays that recipe's failure (review finding on the first build): each recipe's look carries its own
// Catch, which turns the exception into a failed page, so the recipes after it in the same tick are still looked at and
// the failure still counts toward the hour that drops the recipe. The pages' reads cannot throw (DeployPages.ReadAsync
// turns everything into a Result); `compare`, or anything unforeseen, can.
//
// ONE LOOK. For each page in turn: read it (`read`, DeployPages.ReadAsync in the app) and find its commit
// (DeployPages.CommitIn), then ask GitHub whether that commit holds each of the task's pull requests in the recipe's
// repository (`compare`, GitHubCli.Arrival in the app), unless the last look's answer for the same commit cannot have
// changed (DeployRecipes.Reused, with what Deskbar's GitHub watch knows of the pull request's state). Back on
// `scheduler`, DeployRecipes.Judge and After turn the answers into a verdict, and TaskService applies it: RecipeMatched
// (the deploy reported, the task done when nothing else is asked) or RecipeDropped.
//
// IN MEMORY ONLY. The last look, the run of failures and the page cache live here, so a restart looks at every live recipe
// at once and starts any run of failures afresh. The recipe itself, and how it ended, are on the task in tasks.json.
public sealed class DeployRecipeWatch : IDisposable
{
    readonly TaskService tasks;
    readonly Func<string, Task<Result<string>>> read;
    readonly Func<PullRequestLink, Maybe<string>, Task<Result<PullRequestArrival>>> compare;
    readonly Func<string, string, string, Task<Result<bool>>> holds;
    readonly IScheduler scheduler;
    readonly IScheduler background;
    readonly Action<string>? trace;
    readonly SerialDisposable lookCall = new();
    readonly CompositeDisposable subscriptions = new();

    // What each live recipe's looks left behind (RecipeMemory), keyed by task and hand-over time.
    ImmutableDictionary<RecipeKey, RecipeMemory> memory = ImmutableDictionary<RecipeKey, RecipeMemory>.Empty;

    // The hints of deploys other tasks reported, each with the generation it came at (DeployRecipes' HINTS).
    ImmutableDictionary<RecipeKey, long> hints = ImmutableDictionary<RecipeKey, long>.Empty;

    // Moved on every hint and every look's start, so a hint can tell whether a look started after it.
    long generation;

    // Whether a look is out: a tick that comes meanwhile skips.
    bool looking;

    /// <param name="read">A page's body, at most 4 KB of it, or why it could not be read (DeployPages.ReadAsync in the app).</param>
    /// <param name="compare">
    /// What GitHub says about one pull request against the page's commit (GitHubCli.Arrival in the app): its state, and
    /// for a merged one whether the commit holds the merge.
    /// </param>
    /// <param name="holds">
    /// Whether, in a repository ("owner/name"), the page's commit (the third argument) holds a commit a recipe names
    /// (the second; DeployRecipe.Commits, Deskbar-reports #144): GitHubCli.Holds in the app. Left out, every such compare
    /// fails, which only a recipe naming a commit ever asks.
    /// </param>
    public DeployRecipeWatch(TaskService tasks, Func<string, Task<Result<string>>> read,
        Func<PullRequestLink, Maybe<string>, Task<Result<PullRequestArrival>>> compare,
        IScheduler scheduler, IScheduler? background = null, Action<string>? trace = null,
        Func<string, string, string, Task<Result<bool>>>? holds = null)
    {
        this.tasks = tasks;
        this.read = read;
        this.compare = compare;
        this.holds = holds ?? ((_, _, _) => Task.FromResult(Result.Failure<bool>("this Deskbar cannot compare commits")));
        this.scheduler = scheduler;
        this.background = background ?? TaskPoolScheduler.Default;
        this.trace = trace;
        subscriptions.Add(Observable.Interval(DeployRecipes.Poll, scheduler).StartWith(scheduler, 0L).Subscribe(_ => Look()));
        subscriptions.Add(tasks.DeployReported.Subscribe(report =>
            hints = DeployRecipes.Hinted(hints, tasks.Board, report.ReporterId, report.Repositories, ++generation)));
        subscriptions.Add(lookCall);
    }

    void Look()
    {
        if (looking) return;
        var now = scheduler.Now;
        memory = DeployRecipes.Kept(memory, tasks.Board);
        hints = DeployRecipes.Kept(hints, tasks.Board);
        // Everything a look needs is read here, on `scheduler`: the board is the UI thread's, and so is what the GitHub
        // watch knows of each pull request's state.
        var due = DeployRecipes.Due(tasks.Board, memory, hints, now)
            .Select(d => new Due(d.Task, d.Recipe, DeployRecipes.LinksOf(d.Task, d.Recipe),
                memory.TryGetValue(DeployRecipes.KeyOf(d.Task, d.Recipe), out var m) ? m : Maybe<RecipeMemory>.None)
            {
                // The deploy pull requests a match on a named commit reports deployed, read here on `scheduler` too.
                DeployKeys = DeployRecipes.DeployKeysOf(d.Task, d.Recipe),
            })
            .Select(d => d with { Known = d.Links.ToImmutableDictionary(l => l.Key, tasks.StateOf) })
            .ToArray();
        if (due.Length == 0) return;
        looking = true;
        var started = ++generation;
        lookCall.Disposable = due.ToObservable()
            .Select(d => Observable.FromAsync(() => Pages(d))
                // Each recipe's own Catch (see A LOOK THAT THROWS): one throwing look is that recipe's failed page.
                .Catch((Exception e) => Observable.Return(Thrown(e)))
                .Select(pages => (Due: d, Pages: pages)))
            .Concat()
            .SubscribeOn(background)
            .ObserveOn(scheduler)
            .Subscribe(
                answer => Heard(answer.Due, answer.Pages, now, started),
                error =>
                {
                    looking = false;
                    trace?.Invoke($"deploy recipes: look threw: {error.Message}");
                },
                () => looking = false);
    }

    // A look that threw, as the one failed page it stands for.
    static IReadOnlyList<Result<PageLook>> Thrown(Exception e) => [Result.Failure<PageLook>($"the look threw: {e.Message}")];

    // One recipe's pages, each read and compared in turn (see ONE LOOK above).
    async Task<IReadOnlyList<Result<PageLook>>> Pages(Due due) =>
        await due.Recipe.Urls.Aggregate(Task.FromResult(ImmutableList<Result<PageLook>>.Empty),
            async (sofar, url) => (await sofar).Add(await Page(due, url)));

    async Task<Result<PageLook>> Page(Due due, string url)
    {
        var page = await DeployPages.CommitAt(url, read);
        if (page.IsFailure) return Result.Failure<PageLook>($"{url} {page.Error}");
        var answers = await due.Links.Aggregate(
            Task.FromResult(ImmutableDictionary<string, Result<PullRequestArrival>>.Empty),
            async (sofar, link) => (await sofar).SetItem(link.Key,
                DeployRecipes.Reused(due.Memory, url, page.Value.Commit, link, due.Known.GetValueOrDefault(link.Key)) is { HasValue: true } kept
                    ? Result.Success(kept.Value)
                    : await compare(link, page.Value.Commit)));
        // The recipe's named commits (Deskbar-reports #144), each compared with the page's commit unless the last look
        // answered it for the same page commit.
        var pinned = await due.Recipe.Commits.Aggregate(
            Task.FromResult(ImmutableDictionary<string, Result<bool>>.Empty),
            async (sofar, commit) => (await sofar).SetItem(commit,
                DeployRecipes.ReusedPin(due.Memory, url, page.Value.Commit, commit) is { HasValue: true } kept
                    ? Result.Success(kept.Value)
                    : await holds(due.Recipe.Repository, commit, page.Value.Commit)));
        return new PageLook(page.Value, answers) { Pinned = pinned };
    }

    // One recipe's answers, back on `scheduler`: judged, remembered, and the verdict handed to TaskService. A recipe that
    // was replaced, ended or closed while it was looked at is left alone (TaskService checks again too).
    void Heard(Due due, IReadOnlyList<Result<PageLook>> pages, DateTimeOffset lookedAt, long started)
    {
        // A hint that came before this look started is answered by it; one that came while it was out stays.
        hints = DeployRecipes.Cleared(hints, DeployRecipes.KeyOf(due.Task, due.Recipe), started);
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == due.Task.Id) is not { IsOpen: true, HasLiveRecipe: true } task
            || task.DeployRecipe.Value.SetAt != due.Recipe.SetAt) return;
        var key = DeployRecipes.KeyOf(task, due.Recipe);
        var before = memory.TryGetValue(key, out var m) ? m : Maybe<RecipeMemory>.None;
        var outcome = DeployRecipes.Judge(due.Links, pages, due.Recipe.Commits, due.DeployKeys);
        var (next, verdict) = DeployRecipes.After(before, due.Recipe, task.QuestionIsDeploy, outcome, pages, lookedAt, scheduler.Now);
        memory = memory.SetItem(key, next);
        // The trace says why a look failed on the first of a run only, as RunningChangeWatch does.
        if (outcome is RecipeOutcome.Failure failed && before.Map(b => b.FailingSince is null).GetValueOrDefault(true))
            trace?.Invoke($"deploy recipes: could not look at the recipe of task {task.Id.ToString()[..8]}: {failed.Reason}");
        switch (verdict)
        {
            case RecipeVerdict.Matched matched:
                tasks.RecipeMatched(task.Id, due.Recipe.SetAt, matched.Evidence, matched.Confirmed, matched.Shown);
                break;
            case RecipeVerdict.Dropped dropped:
                tasks.RecipeDropped(task.Id, due.Recipe.SetAt, dropped.Reason);
                break;
        }
    }

    // A recipe due for a look, with what the look needs read on `scheduler`: the task's pull requests in the recipe's
    // repository, the last look's memory, and the state Deskbar's GitHub watch knows for each pull request.
    sealed record Due(TaskItem Task, DeployRecipe Recipe, IReadOnlyList<PullRequestLink> Links, Maybe<RecipeMemory> Memory)
    {
        public ImmutableDictionary<string, Maybe<PullRequestState>> Known { get; init; } = ImmutableDictionary<string, Maybe<PullRequestState>>.Empty;

        /// <summary>The deploy pull requests a match on a named commit reports deployed (DeployRecipes.DeployKeysOf).</summary>
        public IReadOnlyList<string> DeployKeys { get; init; } = [];
    }

    public void Dispose() => subscriptions.Dispose();
}
