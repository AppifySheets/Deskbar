using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A MERGE INTO ANOTHER FEATURE BRANCH SHIPS NOTHING BY ITSELF (Deskbar-reports #179, Deskbar task 744bd54e, 2026-12-22).
//
// WHAT WENT WRONG. A stacked pull request (stock #826, base dev-web-625) was folded into its base branch, which GitHub
// reports as merged. The poll took that for a merge like any other: it told the session "Deskbar follows the runs on its
// merge commit", followed them, and then sent it on to "released, deployed, done". Nothing had shipped: the change
// reaches main only with the base branch's own pull request, stock #819. StackedMerges already knew this for the question
// "does the running commit hold the change"; the watch never compared the base with the default branch at all.
//
// THE RULE. When a pull request merges into a branch that is not the repository's default one (MainFacts.Branch, which
// every poll reads anyway), the poll asks GitHub once which pull requests have that branch as their head (its TAKERS,
// StackedMerges.TakersPath; RepoWatchPoll does the asking and puts the answer on PullFacts.Takers):
// - one takes it on (StackedMerges.TakerOf): the task WAITS on it (FollowedMerge.Waiting). The taker is asked about in the
//   repository's one query a minute, no run is looked at and no three-hour limit counts, since a base pull request may
//   stay open for days. When it merges into the default branch, the runs on ITS merge commit are followed; when it
//   merges into yet another feature branch, the wait moves on to that branch's taker; when it is closed, the session is told.
// - none does: a repository that releases from another branch on purpose (a "release" or "develop" branch) looks just like
//   this, so its runs are followed as they always were, and the text says what was assumed.
//
// The wait is a FollowedMerge, not a list of its own, because everything that asks "is Deskbar still on this merge" must
// say yes: the prompt line's "Deskbar watches" (Covers), the stalled check, the page's header (RunWaitOf), and the file
// that brings the follows back after a restart (FollowsFile).
public static partial class RepoWatch
{
    // The default branch, when this pull request's base is another one; None when it is the default branch, or when the
    // answer did not say (then the merge counts as one into the default branch, as before).
    static Maybe<string> DefaultBeside(PullFacts f) =>
        f.BaseRef.Length > 0 && f.Main.HasValue && f.Main.Value.Branch != f.BaseRef ? f.Main.Value.Branch : Maybe<string>.None;

    // The pull request that takes a merged one's base branch on, when there is one.
    static Maybe<Taker> TakerOf(PullFacts f) =>
        DefaultBeside(f).HasValue ? StackedMerges.TakerOf(f.Takers, f.MergedAt, DefaultBeside(f).Value) : Maybe<Taker>.None;

    static PullRequestLink LinkOf(PullFacts f, Taker taker) => f.Link with { Number = taker.Number };

    // Merged now, and seen Open before (Poll's MERGED).
    static bool IsNewMerge(RepoWatchState state, PullFacts f) =>
        f.State == PullRequestState.Merged && f.MergeCommit.HasValue
        && state.Seen.TryGetValue(f.Link.Key, out var seen) && seen == PullRequestState.Open;

    static IEnumerable<FollowedMerge> WaitingIn(RepoWatchState state, string repository) =>
        state.Following.Where(m => m.Waiting && m.Carrier is not null && RepositoryOf(m.Link) == repository.ToLowerInvariant());

    /// <summary>The pull requests the waiting merges of a repository wait on: the poll asks about them in the same query as the tasks' own.</summary>
    public static IReadOnlyList<PullRequestLink> CarriersIn(RepoWatchState state, string repository) =>
        WaitingIn(state, repository).Select(m => m.Carrier!).DistinctBy(l => l.Key).ToArray();

    /// <summary>
    /// The pull requests of a poll's answer whose base branch's takers must be asked for before <see cref="Poll"/> reads it:
    /// those that just merged into a branch other than the default one, a task's own work or the one a merge waits on.
    /// Once per merge, so an ordinary poll asks nothing more.
    /// </summary>
    public static IReadOnlyList<PullFacts> NeedTakers(RepoWatchState state, TaskBoard board, string repository, IReadOnlyList<PullFacts> facts)
    {
        var own = InFlight(board, state).GetValueOrDefault(repository.ToLowerInvariant(), [])
            .Where(x => !IsDeployOf(x.Task, x.Link)).Select(x => x.Link.Key).ToHashSet();
        var carriers = CarriersIn(state, repository).Select(l => l.Key).ToHashSet();
        return facts
            .Where(f => f.State == PullRequestState.Merged && DefaultBeside(f).HasValue
                && (carriers.Contains(f.Link.Key) || own.Contains(f.Link.Key) && IsNewMerge(state, f)))
            .ToArray();
    }

    // What a task's own new merge starts: a follow of its merge commit's runs, a wait on the pull request that takes its
    // base branch on, or nothing when that one is the task's own and merged too (its follow is enough). Text is what the
    // session is told, None while a taker already merged: the next poll reads that one and tells both merges at once.
    static (Maybe<FollowedMerge> Follow, Maybe<string> Text) NewMerge(RepoWatchState state, TaskItem task, PullFacts f,
        IReadOnlyList<PullFacts> facts, DateTimeOffset now)
    {
        var follow = new FollowedMerge(task.Id, f.Link, f.MergeCommit.Value, now) { Base = f.BaseRef, Default = DefaultBeside(f).GetValueOrDefault("") };
        if (TakerOf(f) is not { HasValue: true } found)
            return (follow, $"{f.Link.Label} merged{Onto(f)}. Deskbar follows the runs on its merge commit and nudges you with the result; you need not wait on them in a loop.{ReleaseBranch(f)}");
        var (taker, link) = (found.Value, LinkOf(f, found.Value));
        if (taker.MergedAt.HasValue && FollowsOwn(state, task, link, facts))
            return (Maybe<FollowedMerge>.None, $"{f.Link.Label} merged into {f.BaseRef}, and {link.Label}, which takes that branch to {taker.Base}, merged too: the change ships with that one.");
        // The task's own, still open: finishing it is this session's work, so it is not told to stop and wait, and no wait
        // keeps the stalled check quiet (review finding). Its merge is told and followed as the task's own.
        if (taker.MergedAt.HasNoValue && IsOwn(task, link))
            return (Maybe<FollowedMerge>.None, $"{f.Link.Label} merged into {f.BaseRef}, not into {DefaultBeside(f).Value}: it ships with {link.Label}, your task's own pull request that takes {f.BaseRef} to {taker.Base}. Carry on with that one.");
        return (follow with { Carrier = link, Waiting = true }, taker.MergedAt.HasValue
            ? Maybe<string>.None
            : $"{f.Link.Label} merged into {f.BaseRef}, not into {DefaultBeside(f).Value}, so it has not shipped. {WaitsOn(f, taker, link)}");
    }

    static bool IsOwn(TaskItem task, PullRequestLink link) =>
        !IsDeployOf(task, link) && task.PullRequests.Any(p => p.Key == link.Key);

    // What a poll makes of one task's merges that wait on the same pull request. They ship together, so they are told in one
    // text and go on as one follow (review finding: two follows of one merge commit reported its runs, and a failure, twice).
    static IEnumerable<(FollowedMerge Was, Maybe<FollowedMerge> Next, Maybe<string> Text)> Landings(RepoWatchState state, TaskItem task,
        IReadOnlyList<FollowedMerge> waiting, IReadOnlyList<PullFacts> facts, DateTimeOffset now)
    {
        var labels = Joined(waiting.Select(m => m.Link.Label).ToArray());
        return waiting.Select((m, i) => Landing(state, task, m, labels, facts, now) is var landing && i == 0
            ? landing
            : (landing.Was, landing.Next.Where(next => next.Waiting), Maybe<string>.None));
    }

    // The task's own merge of `link` is followed already, or this very poll starts it: nothing to add for a merge it carried.
    static bool FollowsOwn(RepoWatchState state, TaskItem task, PullRequestLink link, IReadOnlyList<PullFacts> facts) =>
        IsOwn(task, link)
        && (state.Following.Any(m => m.TaskId == task.Id && m.Link.Key == link.Key)
            || facts.Any(f => f.Link.Key == link.Key && IsNewMerge(state, f)));

    // One waiting merge against what the poll says of the pull request it waits on: what becomes of it (None: it ends) and
    // what its session is told.
    static (FollowedMerge Was, Maybe<FollowedMerge> Next, Maybe<string> Text) Landing(RepoWatchState state, TaskItem task,
        FollowedMerge waiting, string labels, IReadOnlyList<PullFacts> facts, DateTimeOffset now)
    {
        var carrier = waiting.Carrier!;
        if (facts.FirstOrDefault(f => f.Link.Key == carrier.Key) is not { } f
            || f.State == PullRequestState.Open || f.State == PullRequestState.Merged && f.MergeCommit.HasNoValue)
            return (waiting, waiting, Maybe<string>.None);
        if (f.State == PullRequestState.Closed)
            return (waiting, Maybe<FollowedMerge>.None,
                $"{carrier.Label} ({carrier.Url}) was closed without merging. It was to take {waiting.Base}, and your merged {labels} with it, to {f.BaseRef}, so your change has not shipped: find out what takes it there now, or ask the user.");
        // The task's own pull request: its merge is told and followed as such.
        if (FollowsOwn(state, task, carrier, facts)) return (waiting, Maybe<FollowedMerge>.None, Maybe<string>.None);
        var carried = $"{carrier.Label} ({carrier.Url}) merged into {f.BaseRef} and took your {labels} with it.";
        if (TakerOf(f) is { HasValue: true } next)
            return (waiting, waiting with { Carrier = LinkOf(f, next.Value), Base = f.BaseRef },
                next.Value.MergedAt.HasValue ? Maybe<string>.None : $"{carried} That is not {DefaultBeside(f).Value} yet. {WaitsOn(f, next.Value, LinkOf(f, next.Value))}");
        return (waiting, waiting with { MergeCommit = f.MergeCommit.Value, Base = f.BaseRef, Since = now, Waiting = false, Default = DefaultBeside(f).GetValueOrDefault("") },
            $"{carried} Deskbar follows the runs on that merge commit and nudges you with the result; you need not wait on them in a loop.{ReleaseBranch(f)}");
    }

    static string WaitsOn(PullFacts f, Taker taker, PullRequestLink link) =>
        $"{link.Label} ({link.Url}) takes {f.BaseRef} to {taker.Base}: Deskbar watches it and nudges you when it merges. Until then report no release or deploy and do not mark the task done; end your turn. "
        + $"Only if {RepositoryOf(f.Link)} releases from {f.BaseRef} itself, carry on as the briefing says.";

    // " into release" for a merge into another branch than the default one, nothing otherwise.
    static string Onto(PullFacts f) => DefaultBeside(f).HasValue ? $" into {f.BaseRef}" : "";

    // The same at the end of the follow, whose text is the one the session acts on (review finding).
    static string NotDefault(FollowedMerge merge) =>
        merge.Default.Length > 0
            ? $" But it merged into {merge.Base}, not {merge.Default}: unless the repository releases from {merge.Base}, it has not shipped yet."
            : "";

    // What following a merge into another branch assumes, said so the session can tell a mistake.
    static string ReleaseBranch(PullFacts f) =>
        DefaultBeside(f) is { HasValue: true } main
            ? $" {f.BaseRef} is not the default branch ({main.Value}); Deskbar takes it for one the repository releases from. If it does not, the change has not shipped: find what takes it to {main.Value} before you report a release or a deploy."
            : "";
}
