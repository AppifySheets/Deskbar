using System.Globalization;
using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A PULL REQUEST WHOSE OWN TESTS ARE NOT GREEN IS NOT OFFERED FOR A MERGE (Deskbar-reports #194, 2026-12-22), in the
// repositories listed in RequiredChecks and nowhere else. On 2026-12-20 personalized-health's main went red twice in an
// hour because three pull requests were merged with their "Tests passed" check red or still running. GitHub cannot
// require the check there: the repository is private and its organization is on the free plan. Asked how to hold red
// merges back, the user picked "Soft guard, no upgrade: the merge-commands skill and Deskbar's merge asks hold back any
// pull request whose Tests passed is not green".
//
// That narrows an earlier decision, for this repository only: "the loop should merge all the open PRs that aren't
// drafts, not only the ones with passing checks" (MergeLoop's header). Everywhere else the earlier one stands, so a
// repository is added here only when the user asks for it.
//
// Where it holds:
//   * the Merge loop's script reads the check from GitHub itself right before each merge (MergeLoop.Script), since a
//     check can turn red, or start over after a push, while the loop runs;
//   * `task merge-commands` and `project merge-commands` list it as held, with no command (HeldByTests below). They
//     answer at once from the watch's memory, which is at most a minute old, so each command they do give names the
//     commit whose check was green (GreenHead): GitHub refuses the merge if the branch has moved on since;
//   * `task ask` refuses a question that only asks for such a merge (AskHeldByTests).
//
// NO ANSWER HOLDS IT TOO, unlike a red main: right after a restart, or when GitHub cannot be read, the listing says the
// check has not been read. The ask is the exception. It is refused only on a check the watch did read, so a watch that
// is behind never keeps a session from reaching the user; the listing and the loop still hold that pull request.
//
// A fix for a red main gets no exemption: it merges once its own check is green. The user can still merge a held one by
// hand on GitHub.
public static partial class RepoWatch
{
    // "owner/repo" lower case (PullRequestLink.Repository), and the check that must be green on the head commit.
    static readonly IReadOnlyDictionary<string, string> RequiredChecks = new Dictionary<string, string>
    {
        ["appifysheets/personalized-health"] = "Tests passed",
    };

    /// <summary>The check a pull request of <paramref name="repository"/> needs green before it is offered for a merge; none for most.</summary>
    public static Maybe<string> RequiredCheck(string repository) =>
        RequiredChecks.TryGetValue(repository.ToLowerInvariant(), out var check) ? check : Maybe<string>.None;

    // How old the watch's sighting may be before it counts as not read: the age Covers trusts a look for.
    static readonly TimeSpan TestsFreshFor = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Why <paramref name="pull"/> should not merge now by its own checks: a draft, or its required check is red, running,
    /// absent or not read lately. None when the check is green, and always in a repository that requires none.
    /// </summary>
    public static Maybe<string> HeldByTests(PullRequestLink pull, RepoWatchState watch, DateTimeOffset now) =>
        RequiredCheck(pull.Repository).Bind(check => Sighted(pull, watch, now) is { HasValue: true } seen
            ? NotGreen(check, seen.Value)
            : Maybe.From($"Deskbar has not read its \"{check}\" check in the last few minutes (it reads those recorded on open tasks, `task pr <url>`, and not one that was closed and reopened; the project's Merge loop reads GitHub itself)"));

    /// <summary>Everything that holds a merge back: its repository's red main first, then its own checks.</summary>
    public static Maybe<string> Held(PullRequestLink pull, RepoWatchState watch, TaskBoard board, DateTimeOffset now) =>
        HeldByRedMain(pull, watch, board, now) is { HasValue: true } red ? red : HeldByTests(pull, watch, now);

    /// <summary>The head commit whose required check the watch saw green, for a merge command to name; none where no check is required.</summary>
    public static Maybe<string> GreenHead(PullRequestLink pull, RepoWatchState watch) =>
        RequiredCheck(pull.Repository).HasValue && watch.ChecksSeen.TryGetValue(pull.Key, out var seen) && seen.Tests == OwnTests.Passed && seen.Head.Length > 0
            ? seen.Head
            : Maybe<string>.None;

    /// <summary>
    /// What a session hears when <paramref name="question"/> only asks the user for a merge and one of its pull requests is
    /// known not to be green; none when the question may be asked. A check nobody read lately refuses nothing.
    /// <paramref name="own"/> are the asking task's pull requests, the only ones whose finished checks wake its session.
    /// </summary>
    public static Maybe<string> AskHeldByTests(string question, RepoWatchState watch, DateTimeOffset now, IReadOnlyList<PullRequestLink> own)
    {
        if (!AskedPullRequests.AsksMerge(question)) return Maybe<string>.None;
        var held = AskedPullRequests.In(question)
            .Select(link => (Link: link, Why: RequiredCheck(link.Repository)
                .Bind(check => Sighted(link, watch, now).Bind(seen => NotGreen(check, seen)))))
            .Where(x => x.Why.HasValue)
            .ToArray();
        var wakes = held.All(x => own.Any(l => l.Key == x.Link.Key));
        return held.Length == 0
            ? Maybe<string>.None
            : $"Not asked: the user wants no merge asks in this repository before the check is green. {string.Join(" ", held.Select(x => $"{x.Link.Label} ({x.Link.Url}): {x.Why.Value}."))} "
              + "Get it green first (a draft is marked ready; a check that never ran, and does not start within minutes of a push, needs a push or a rebase), then ask again. "
              + "Deskbar reads GitHub once a minute, so if it just turned green, ask again in a minute. "
              + (wakes
                  ? "While it runs, end your turn: Deskbar tells you when the checks finish. "
                  : "Deskbar tells you when the checks finish only for pull requests your task records (task pr <url>, for this task's own work only). Leave another session's pull request out of the question until it is green. ")
              + "If the user has to decide about it before that, ask a question, not for the merge.";
    }

    // The watch's sighting of the pull request, when it is recent and did read the required check.
    static Maybe<SeenChecks> Sighted(PullRequestLink pull, RepoWatchState watch, DateTimeOffset now) =>
        watch.ChecksSeen.TryGetValue(pull.Key, out var seen) && seen.Tests != OwnTests.NotRead && now - seen.At <= TestsFreshFor
            ? seen
            : Maybe<SeenChecks>.None;

    static Maybe<string> NotGreen(string check, SeenChecks seen) =>
        seen.Draft ? "it is a draft"
        : seen.Tests switch
        {
            OwnTests.Passed => Maybe<string>.None,
            OwnTests.Failed => $"its \"{check}\" check is red",
            OwnTests.Running => $"its \"{check}\" check is still running",
            _ => $"its \"{check}\" check never ran, or was cancelled or skipped",
        };

    // ------------------------------------------------------------------------------------------------------------------
    // READING IT (Query, ParsePull)
    // ------------------------------------------------------------------------------------------------------------------

    // The head commit's checks by name, added to the rollup's state only where a check is required, so other repositories'
    // queries stay as they were. Measured 2026-12-23 on personalized-health: two pull requests with it cost 1 point.
    static string RequiredCheckFragment(PullRequestLink link) =>
        RequiredCheck(link.Repository).HasValue
            ? " contexts(first: 100) { nodes { __typename ... on CheckRun { name status conclusion startedAt } ... on StatusContext { context state } } }"
            : "";

    // The required check on the pull request's head commit. A commit without a rollup has no checks, so it never ran. The
    // same name can be there more than once (the pull request was closed and reopened on one head): the latest start
    // decides, and one that has not started yet is the latest of all.
    static OwnTests OwnTestsOf(PullRequestLink link, JsonElement pull)
    {
        if (RequiredCheck(link.Repository) is not { HasValue: true } check || HeadCommitOf(pull) is not { HasValue: true } commit)
            return OwnTests.NotRead;
        return CheckNodes(commit.Value)
            .Select(node => (Check: CheckOf(node), Started: DateTimeOffset.TryParse(Text(node, "startedAt"), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MaxValue))
            .Where(x => x.Check.Name == check.Value)
            .OrderByDescending(x => x.Started)
            .Select(x => x.Check.State switch
            {
                CheckState.Passed => OwnTests.Passed,
                CheckState.Failed => OwnTests.Failed,
                CheckState.Running => OwnTests.Running,
                _ => OwnTests.NeverRan,
            })
            .FirstOrDefault(OwnTests.NeverRan);
    }
}

/// <summary>
/// A pull request's required check (RepoWatch.RequiredCheck) on its head commit: NotRead where the repository requires
/// none or no poll has read it yet; NeverRan also when it was cancelled or skipped.
/// </summary>
public enum OwnTests { NotRead, Passed, Failed, Running, NeverRan }
