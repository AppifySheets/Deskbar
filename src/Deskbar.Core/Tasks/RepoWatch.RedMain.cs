using System.Collections.Immutable;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tasks;

// ONE TASK FIXES A RED MAIN, THE OTHERS WAIT FOR IT (Deskbar task fdf06e82, 2026-12-12). Petre: "red mains tracked by
// deskbar so that not all tasks have to fix them, or tell me what to do".
//
// What happened before this: a test broke on main (seven times between 2026-12-01 and 12-11, measured from main's check
// history). The task whose merge broke it was told by the merge follow ("Look at it"), the manager was told, and then
// every other task with an open pull request rebased onto main, saw its own checks fail on the same test, and was told
// "A check failed ... fix it and push". So each session fixed main's test inside its own pull request: Deskbar #969
// carried a fix for a test it had not touched, the manager opened two tasks for one red main (7607dc6b and its duplicate
// ddb3964d), and the fixes conflicted with each other once the first merged.
//
// Now the watch keeps one RED MAIN per repository (RepoWatchState.RedMains) and gives it ONE OWNER:
//   * THE SIGNAL is the default branch's head commit, read in the query the watch already makes each minute (no extra
//     call): main is red when one of its check runs FAILED. A cancelled run is not red (release.yml cancels an older
//     build when a newer merge lands, and GitHub's rollup then says FAILURE for a commit nothing is wrong with, measured
//     on 2a15de1c and 36656eb8 on 2026-12-12), nor is a skipped one. So the rollup state is not used, only the runs.
//   * THE OWNER is the task whose merge's runs went red (the merge follow sees it, RepoWatch.Follow), since it has the
//     context; when main went red without a followed merge (a person merged, or the follow had ended), the first task
//     whose own pull request then fails takes it. An owner that leaves flight (closed, Done) gives it up, and the next
//     failing task takes it. The owner is told to fix main in a pull request of its own off main, so the fix can merge
//     before everybody else's work.
//   * EVERY OTHER TASK whose pull request on main fails while main is red is told that main is red, which task owns the
//     fix, and to leave main's failure alone if its failure is the same one (only its session can compare the two; a
//     different failure it still fixes). Those whose checks had already failed before the watch saw main red are told
//     the same at once, so a session already busy on main's test stops.
//   * MAIN GOES GREEN when a check that failed passes on a later head and nothing fails there (a docs-only merge that
//     skips the build does not count: the test has not run). Then everyone who was told to wait, and the owner, hears
//     it once, and the waiting ones are told how to rerun their checks on the fixed main (gh pr update-branch --rebase,
//     which GitHub does on its side, so the session needs no local rebase).
//
// In memory only, like the rest of the watch: after a restart a main still red is seen afresh, the tasks failing at that
// moment are told again, and the owner is found again by the first failure. While main is red, no release ships, so the
// auto-update does not restart Deskbar in the middle of one.
public static partial class RepoWatch
{
    // How long a breaker (a followed merge whose run failed before the poll saw main red, RepoWatchState.Breakers) waits
    // for the poll to see main red and make it the owner. A failed run on main is on main's head within a minute or two;
    // an hour covers a burst of merges whose newer head is still building.
    static readonly TimeSpan BreakerFor = TimeSpan.FromHours(1);

    // The check runs of main's head that failed.
    static IReadOnlyList<MainCheck> FailedOn(MainFacts main) => main.Checks.Where(c => c.State == CheckState.Failed).ToArray();

    // Main is green again for this red main: nothing failed on the head, and one of the checks that went red passed there.
    // Requiring the same check is what keeps a docs-only merge (build skipped) from calling main green.
    static bool GreenFor(RedMain red, MainFacts main) =>
        FailedOn(main).Count == 0 && main.Checks.Any(c => c.State == CheckState.Passed && red.Checks.Contains(c.Name));

    // A task can own main's fix: open, a Claude task, not Done, not between runs (Flying), and not snoozed (nobody would
    // work on it until the snooze ends).
    static bool CanOwn(TaskBoard board, Guid id) =>
        board.Tasks.FirstOrDefault(t => t.Id == id) is { } task && Flying(task) && !task.IsSnoozed;

    static bool IsFlying(TaskBoard board, Guid id) => board.Tasks.FirstOrDefault(t => t.Id == id) is { } task && Flying(task);

    static string Short(string sha) => sha[..Math.Min(7, sha.Length)];

    // "build failed on main at 1234567 (https://...)": what main's red looks like, for every text below.
    static string RedWords(RedMain red) =>
        $"{Joined(red.Checks)} failed on {red.Branch} at {Short(red.Head)} ({red.Url})";

    // The owner by name for the other tasks, "one task" while nobody owns it yet.
    static string OwnerWords(TaskBoard board, RedMain red) =>
        red.Owner.HasValue && board.Tasks.FirstOrDefault(t => t.Id == red.Owner.Value) is { } owner
            ? $"task {owner.Id.ToString()[..8]} \"{owner.Title}\""
            : "one task";

    // What the owner is asked to do. The fix goes in a pull request of its own so it can merge first: a fix carried inside
    // a feature pull request waits on that feature's review, and the other tasks wait with it.
    static string OwnerDuty(string branch) =>
        $"Fix main's failure in a pull request of its own off {branch} (gh pr create puts it on your task), so it can merge before "
        + "anything else. Deskbar tells the other tasks' sessions to leave it to you, and tells you when main is green again.";

    /// <summary>
    /// What one poll does to the repository's red main (Deskbar task fdf06e82): starts one when main's head has a failed
    /// check (the owner a breaker from the merge follow, if one is waiting), carries it to a newer red head, ends it when
    /// main is green again, and drops an owner that left flight. The nudges are for the owner a breaker gave, the tasks
    /// whose checks had already failed when main went red, and (at green) everyone who was told to wait.
    /// </summary>
    static RedMainStep MainStep(RepoWatchState state, TaskBoard board, string repository, Maybe<MainFacts> main,
        IReadOnlyList<(TaskItem Task, PullRequestLink Link)> flying, IReadOnlyList<PullFacts> facts, Func<PullFacts, bool> toldNow, DateTimeOffset now)
    {
        var was = state.RedMains.TryGetValue(repository, out var known) ? Maybe.From(known) : Maybe<RedMain>.None;
        if (main.HasNoValue) return new(was, [], state.Breakers);
        var head = main.Value;
        var failed = FailedOn(head);

        if (was.HasValue)
        {
            var red = was.Value;
            if (red.Branch != head.Branch) return new(was, [], state.Breakers);
            if (GreenFor(red, head)) return new(Maybe<RedMain>.None, GreenNudges(board, red, head), state.Breakers);
            var carried = red with
            {
                // A newer red head: the latest failure is the one to look at. The checks add up, so main is green only once
                // one of them passes with nothing failing.
                Head = failed.Count > 0 ? head.Head : red.Head,
                Url = failed.Count > 0 ? failed[0].Url : red.Url,
                Checks = red.Checks.Concat(failed.Select(c => c.Name)).Distinct().ToValueList(),
                // An owner that left flight (closed, Done, between runs) can no longer fix anything: the next failing task takes it.
                Owner = red.Owner.HasValue && IsFlying(board, red.Owner.Value) ? red.Owner : Maybe<Guid>.None,
            };
            return new(carried, [], state.Breakers);
        }

        if (failed.Count == 0) return new(was, [], state.Breakers);

        // Main just went red. A merge whose run failed a little earlier (the follow saw it before this poll saw main) owns it.
        var breaker = state.Breakers.TryGetValue(repository, out var b) && b.Base == head.Branch && now - b.At <= BreakerFor && CanOwn(board, b.TaskId)
            ? Maybe.From(b)
            : Maybe<Breaker>.None;
        var started = new RedMain(head.Branch, head.Head, failed.Select(c => c.Name).Distinct().ToValueList(), failed[0].Url, now)
        {
            Head = head.Head,
            Owner = breaker.Map(x => x.TaskId),
        };
        // The tasks whose own pull request on this branch had already failed, and is not being told of a failure in this
        // same poll (Poll's failure text covers those): told to leave main's failure alone, and remembered for green.
        var alreadyFailing = facts
            .Where(f => f.State == PullRequestState.Open && f.BaseRef == head.Branch && f.Checks == HeadChecks.Failure && !toldNow(f))
            .SelectMany(f => flying.Where(x => x.Link.Key == f.Link.Key && !IsDeployOf(x.Task, f.Link) && !x.Task.IsSnoozed
                && x.Task.Id != started.Owner.GetValueOrDefault()))
            .DistinctBy(x => (x.Task.Id, x.Link.Key))
            .ToArray();
        var told = started with { Told = alreadyFailing.Select(x => new StoodDown(x.Task.Id, x.Link)).ToValueList() };
        var ownerNudge = breaker
            .Map(x => new WatchNudge(x.TaskId, $"Main is red: {RedWords(told)}, the failure your merge's run found. You own its fix. {OwnerDuty(head.Branch)}"))
            .ToList();
        var waitNudges = alreadyFailing
            .GroupBy(x => x.Task.Id)
            .Select(g => new WatchNudge(g.Key,
                $"Main is red: {RedWords(told)}, and {OwnerWords(board, told)} owns its fix. The checks on {Joined(g.Select(x => x.Link.Label).Distinct().ToArray())} "
                + "failed earlier: if that failure is main's, leave it alone and start no watch; Deskbar tells you when main is green again. "
                + "A failure of your own you still fix as usual.")
            {
                PullRequests = g.Select(x => x.Link.Key).Distinct().Order(StringComparer.Ordinal).ToValueList(),
            });
        return new(told, [.. ownerNudge, .. waitNudges], state.Breakers.Where(kv => kv.Key != repository).ToDictionary());
    }

    // Main is green again: everyone told to wait, and the owner, hears it once. Only tasks still in flight.
    static IReadOnlyList<WatchNudge> GreenNudges(TaskBoard board, RedMain red, MainFacts head)
    {
        var passed = Joined(red.Checks.Where(n => head.Checks.Any(c => c.Name == n && c.State == CheckState.Passed)).ToArray());
        var green = $"Main is green again: {passed} passed on {red.Branch} at {Short(head.Head)}.";
        var waiting = red.Told
            .Where(s => IsFlying(board, s.TaskId))
            .GroupBy(s => s.TaskId)
            .Select(g => new WatchNudge(g.Key, green + " " + string.Join(" ", g.Select(s => s.Link).DistinctBy(l => l.Key).Select(l =>
                    $"If {l.Label} is still open and failed only on main's failure, rerun its checks on the fixed {red.Branch}: "
                    + $"gh pr update-branch {l.Number} --repo {l.Owner}/{l.Repo} --rebase (GitHub rebases it on its side; pull before you work on the branch again)."))
                + " Deskbar tells you when its checks finish.")
            {
                PullRequests = g.Select(s => s.Link.Key).Distinct().Order(StringComparer.Ordinal).ToValueList(),
            });
        var owner = red.Owner.HasValue && IsFlying(board, red.Owner.Value) && red.Told.All(s => s.TaskId != red.Owner.Value)
            ? [new WatchNudge(red.Owner.Value, green + " You owned its fix: if your fix is not what turned it green (a flaky test, another merge), "
                + "say so on your task, and carry on as the briefing says.")]
            : Array.Empty<WatchNudge>();
        return [.. waiting, .. owner];
    }

    // What a task whose pull request just failed is to the red main: it took the fix in this poll, it already owned it,
    // or it waits for the owner.
    enum RedRole { Took, Owns, Waits }

    /// <summary>
    /// The red main's say on the failures Poll tells in this poll (Deskbar task fdf06e82): for each task and pull request
    /// whose checks just failed on the red branch, whether it owns main's fix (it already did, or nobody did and it can)
    /// or should leave main's failure to the owner, and the red main with its owner and waiting list updated. Taken in
    /// the order given, so the first failing task becomes the owner and the rest wait.
    /// </summary>
    static (Maybe<RedMain> Red, IReadOnlyDictionary<(Guid, string), RedRole> Roles) FailureRoles(Maybe<RedMain> red, TaskBoard board,
        IEnumerable<(TaskItem Task, PullFacts Facts)> failing)
    {
        if (red.HasNoValue) return (red, new Dictionary<(Guid, string), RedRole>());
        var (next, roles) = failing
            .Where(x => x.Facts.BaseRef == red.Value.Branch && !IsDeployOf(x.Task, x.Facts.Link))
            .Aggregate((Red: red.Value, Roles: ImmutableDictionary<(Guid, string), RedRole>.Empty), (acc, x) =>
            {
                var key = (x.Task.Id, x.Facts.Link.Key);
                if (acc.Red.Owner.HasNoValue && CanOwn(board, x.Task.Id))
                    return (acc.Red with { Owner = x.Task.Id }, acc.Roles.SetItem(key, RedRole.Took));
                if (acc.Red.Owner.HasValue && acc.Red.Owner.Value == x.Task.Id)
                    return (acc.Red, acc.Roles.SetItem(key, RedRole.Owns));
                var stood = new StoodDown(x.Task.Id, x.Facts.Link);
                return (acc.Red with { Told = acc.Red.Told.Contains(stood) ? acc.Red.Told : acc.Red.Told.Append(stood).ToValueList() },
                    acc.Roles.SetItem(key, RedRole.Waits));
            });
        return (Maybe.From(next), roles);
    }

    // The failure text while main is red (Deskbar task fdf06e82), in place of ChecksText's "fix it and push".
    static string RedFailureText(PullFacts f, TaskBoard board, RedMain red, RedRole role)
    {
        var failedOn = $"A check failed on {f.Link.Label} (head {Short(f.HeadCommit)}): {f.Link.Url}/checks.";
        return role != RedRole.Waits
            ? $"{failedOn} Main is red too: {RedWords(red)}, and {(role == RedRole.Took ? "no task owned its fix yet, so you do" : "you own its fix")}. "
              + OwnerDuty(red.Branch) + $" A failure of {f.Link.Label}'s own you fix here as usual."
            : $"{failedOn} Main is red as well: {RedWords(red)}, and {OwnerWords(board, red)} owns that fix. "
              + $"Compare your failure with main's once (gh pr checks {f.Link.Number} --repo {f.Link.Owner}/{f.Link.Repo}, then gh run view <run id> --log-failed): "
              + "if it is the same failure, leave it alone and start no watch; Deskbar tells you when main is green again. "
              + "If it is a different failure, fix it and push as usual.";
    }

    /// <summary>
    /// What a failed run on a followed merge means for the repository's red main (Deskbar task fdf06e82), and the words it
    /// adds to the follow's red text. Main already red on that branch: with no owner, or this task as owner, the task owns
    /// the fix; with another owner it is told to leave it and is remembered for green. Main not seen red yet (the poll
    /// reads main's head, which in a burst of merges may still be building): the task is kept as a breaker, which the poll
    /// makes the owner once it sees main red.
    /// </summary>
    static (RepoWatchState State, string Words) RedRunOnMain(RepoWatchState state, TaskBoard? board, FollowedMerge merge, DateTimeOffset now)
    {
        var repository = RepositoryOf(merge.Link);
        if (state.RedMains.TryGetValue(repository, out var red) && red.Branch == merge.Base)
        {
            if (red.Owner.HasNoValue || red.Owner.Value == merge.TaskId)
                return (state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(repository, red with { Owner = merge.TaskId })]) },
                    $" Main is red with it ({RedWords(red)}) and you own its fix. {OwnerDuty(red.Branch)}");
            var stood = new StoodDown(merge.TaskId, merge.Link);
            var told = red with { Told = red.Told.Contains(stood) ? red.Told : red.Told.Append(stood).ToValueList() };
            return (state with { RedMains = Updated(state.RedMains, [KeyValuePair.Create(repository, told)]) },
                $" Main was red already ({RedWords(red)}) and {(board is null ? "another task" : OwnerWords(board, red))} owns its fix: "
                + "if this is the same failure, leave it to that task; Deskbar tells you when main is green again.");
        }
        return merge.Base.Length == 0
            ? (state, "")
            : (state with { Breakers = Updated(state.Breakers, [KeyValuePair.Create(repository, new Breaker(merge.TaskId, merge.Base, now))]) }, "");
    }

    // ------------------------------------------------------------------------------------------------------------------
    // THE GH ANSWER FOR MAIN (MainQuery, ParseMain)
    // ------------------------------------------------------------------------------------------------------------------

    // The default branch's head commit and its check runs and statuses, asked once per repository in the same request as
    // the pull requests. detailsUrl / targetUrl is the page of the failed job, which the texts link.
    const string MainQuery =
        "defaultBranchRef { name target { oid ... on Commit { statusCheckRollup { contexts(first: 50) { nodes { __typename "
        + "... on CheckRun { name status conclusion detailsUrl } ... on StatusContext { context state targetUrl } } } } } } }";

    /// <summary>
    /// The default branch from the repository object of the GraphQL answer (Deskbar task fdf06e82); None when the answer
    /// has no defaultBranchRef (an older answer shape, an empty repository). A commit with no checks gives no checks,
    /// which is never red.
    /// </summary>
    static Maybe<MainFacts> ParseMain(JsonElement repository) =>
        repository.TryGetProperty("defaultBranchRef", out var branch) && branch.ValueKind == JsonValueKind.Object
        && branch.TryGetProperty("target", out var target) && target.ValueKind == JsonValueKind.Object
        && Text(branch, "name") is { Length: > 0 } name
            ? Maybe.From(new MainFacts(name, Text(target, "oid"), ChecksOn(target)))
            : Maybe<MainFacts>.None;

    static ValueList<MainCheck> ChecksOn(JsonElement commit) =>
        commit.TryGetProperty("statusCheckRollup", out var rollup) && rollup.ValueKind == JsonValueKind.Object
        && rollup.TryGetProperty("contexts", out var contexts) && contexts.ValueKind == JsonValueKind.Object
        && contexts.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array
            ? nodes.EnumerateArray().Where(n => n.ValueKind == JsonValueKind.Object).Select(CheckOf).ToValueList()
            : [];

    // One check run or commit status, folded. Failed is exactly the follow's red conclusions (RedConclusions); cancelled,
    // skipped, neutral and stale are Other, never red. An unknown word is Other too, so a state GitHub adds later can
    // neither fake a red main nor a green one.
    static MainCheck CheckOf(JsonElement node) =>
        Text(node, "__typename") == "StatusContext"
            ? new MainCheck(Text(node, "context"), Text(node, "targetUrl"), Text(node, "state").ToUpperInvariant() switch
            {
                "SUCCESS" => CheckState.Passed,
                "FAILURE" or "ERROR" => CheckState.Failed,
                "PENDING" or "EXPECTED" => CheckState.Running,
                _ => CheckState.Other,
            })
            : new MainCheck(Text(node, "name"), Text(node, "detailsUrl"),
                !Text(node, "status").Equals("COMPLETED", StringComparison.OrdinalIgnoreCase) ? CheckState.Running
                : Text(node, "conclusion").ToLowerInvariant() is var conclusion && conclusion == "success" ? CheckState.Passed
                : RedConclusions.Contains(conclusion) ? CheckState.Failed
                : CheckState.Other);
}

/// <summary>The repository's default branch as one poll saw it: its name, head commit and that commit's checks (task fdf06e82).</summary>
public sealed record MainFacts(string Branch, string Head, ValueList<MainCheck> Checks);

/// <summary>One check run or commit status on main's head; <see cref="Url"/> is the failed job's page.</summary>
public sealed record MainCheck(string Name, string Url, CheckState State);

/// <summary>A check on main's head, folded: still running, passed, failed (a red conclusion), or anything else (cancelled, skipped).</summary>
public enum CheckState { Running, Passed, Failed, Other }

/// <summary>
/// A repository's main while it is red (Deskbar task fdf06e82, RepoWatchState.RedMains): the branch, the head it was first
/// seen red at, the checks that failed, the latest failed job's page and when it went red. <see cref="Owner"/> is the one
/// task that fixes it; <see cref="Told"/> the tasks (and their pull requests) told to leave it, which hear when it is green.
/// </summary>
public sealed record RedMain(string Branch, string Since, ValueList<string> Checks, string Url, DateTimeOffset At)
{
    /// <summary>The latest head seen red, the one the texts name.</summary>
    public string Head { get; init; } = "";

    public Maybe<Guid> Owner { get; init; }

    public ValueList<StoodDown> Told { get; init; } = [];
}

/// <summary>A task told to leave main's failure to the owner, with the pull request it was told about.</summary>
public sealed record StoodDown(Guid TaskId, PullRequestLink Link);

/// <summary>A followed merge whose run failed before the poll saw main red: it becomes the owner when the poll does (task fdf06e82).</summary>
public sealed record Breaker(Guid TaskId, string Base, DateTimeOffset At);

/// <summary>What one poll did to a repository's red main: the red main after it, the nudges, and the breakers left.</summary>
sealed record RedMainStep(Maybe<RedMain> Red, IReadOnlyList<WatchNudge> Nudges, IReadOnlyDictionary<string, Breaker> Breakers);
