using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHICH REPOSITORY A TASK'S OWN ISSUE GOES TO, AND WHETHER THAT REPOSITORY IS SWITCHED ON (spec
// docs/superpowers/specs/2026-12-10-task-issue-design.md, "Which repository, and when the issue is opened"). Pure rules:
// nothing here calls GitHub or reads a disk. The folder's origin comes in as a delegate (GitOrigin.OfFolder in the app) and
// whether an owner is the user's own comes in as another: the gh login itself, nothing else (final review F1: an
// organisation the login administers is not "mine" for the default; it is on only by a switch).

/// <summary>What GitHub says about a repository, as far as these rules care: it is not there, it is private, or it is public.</summary>
public enum RepoKind { Missing, Private, Public }

/// <summary>
/// The user's switches for the task-issue feature, per owner and per repository, both keyed by lower-case name ("owner" and
/// "owner/repo"). A repository switch beats its owner's; no switch at all falls back to the default in
/// <see cref="TaskIssueRepos.IsOn"/>. Persisted in AppState.TaskIssueSwitches; every state.json that predates it reads None.
/// </summary>
public sealed record IssueRepoSwitches(IReadOnlyDictionary<string, bool> Owners, IReadOnlyDictionary<string, bool> Repos)
{
    public static readonly IssueRepoSwitches None = new(new Dictionary<string, bool>(), new Dictionary<string, bool>());
}

public static class TaskIssueRepos
{
    // GitHub name characters only: letters, digits, '-', '_' and '.'. One part is an owner, two parts joined by '/' a repository.
    static readonly Regex KeyShape = new(@"^[a-z0-9._-]+(/[a-z0-9._-]+)?$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// The repository the task's issue belongs to: the first folder with a GitHub origin among its sessions, newest Joined
    /// first, as lower-case "owner/repo". None when no session's folder is a GitHub checkout.
    /// </summary>
    public static Maybe<string> RepoOf(TaskItem task, Func<string, Maybe<string>> originOf) =>
        task.Sessions
            .OrderByDescending(s => s.Joined)
            .Select(s => originOf(s.Folder))
            .FirstOrDefault(origin => origin.HasValue)
            .Map(origin => origin.ToLowerInvariant());

    /// <summary>
    /// Whether the feature is on for <paramref name="repo"/> ("owner/repo", any case): its own switch first; then, for a
    /// repository that is not public, its owner's switch, then the default. The default is on for a private repository
    /// whose owner is the user's own (the gh login itself, nothing else) and off for everything else. A public repository
    /// is on ONLY by its own repository switch: an owner's switch sets the default for that owner's private repositories,
    /// so ticking an owner never starts writing about public code (final review F2). An explicit repository switch, even
    /// on a Missing repository, is the user's word and is returned as given.
    /// </summary>
    // Spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "Which repository, and when the issue is opened". The
    // owner switch is read for Missing too (the caller treats Missing as off anyway), and for the Private stand-in the
    // writer passes when it asks "could this be on whatever GitHub says?", which must stay true under an owner switch.
    public static bool IsOn(string repo, RepoKind kind, IssueRepoSwitches switches, Func<string, bool> ownerIsMine)
    {
        var key = repo.ToLowerInvariant();
        var owner = key.Split('/')[0];
        return switches.Repos.TryGetValue(key, out var own) ? own
            : kind == RepoKind.Public ? false
            : switches.Owners.TryGetValue(owner, out var theirs) ? theirs
            : kind == RepoKind.Private && ownerIsMine(owner);
    }

    /// <summary>The repository the issue is written to: the repository itself when private, its "-tasks" companion when public.</summary>
    public static string Target(string repo, RepoKind kind) => kind == RepoKind.Public ? repo + "-tasks" : repo;

    /// <summary>
    /// Whether the task should get an issue of its own: not when it already has one (a Briefing thread), not when it was
    /// picked up from an issue someone else wrote (a Picked thread, which is its briefing already), and not once it is over.
    /// </summary>
    public static bool Wants(TaskItem task) =>
        task.Status is not (TaskStatus.Done or TaskStatus.Closed)
        && !task.Issues.Any(i => i.Side is IssueSide.Briefing or IssueSide.Picked);

    /// <summary>What a click on a switch's three-state box does to the stored switch: none -> on -> off -> none.</summary>
    public static Maybe<bool> NextSwitch(Maybe<bool> stored) =>
        stored.HasValue ? stored.Value ? false : Maybe<bool>.None : true;

    /// <summary>A switch key, trimmed and lower case, or a failure naming the two accepted forms.</summary>
    public static Result<string> SwitchKey(string? word) =>
        (word ?? "").Trim().ToLowerInvariant() is var key && KeyShape.IsMatch(key)
            ? key
            : Result.Failure<string>($"'{word}' is not an owner or an owner/repo: use <owner> or <owner/repo>, letters, digits, - _ and . only.");

    /// <summary>
    /// The switches with <paramref name="key"/> ("owner" or "owner/repo") set to <paramref name="on"/>, or removed when none.
    /// The same switches, reference-equal, when nothing changes, so the caller can skip the write.
    /// </summary>
    public static IssueRepoSwitches With(IssueRepoSwitches switches, string key, Maybe<bool> on)
    {
        var isRepo = key.Contains('/');
        var map = isRepo ? switches.Repos : switches.Owners;
        var unchanged = on.HasValue ? map.TryGetValue(key, out var now) && now == on.Value : !map.ContainsKey(key);
        if (unchanged) return switches;
        var next = map.Where(p => p.Key != key).Concat(on.HasValue ? [new KeyValuePair<string, bool>(key, on.Value)] : []).ToDictionary(p => p.Key, p => p.Value);
        return isRepo ? switches with { Repos = next } : switches with { Owners = next };
    }
}
