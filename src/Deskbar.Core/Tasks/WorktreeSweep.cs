using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE RULES FOR REMOVING A WORKTREE A CLOSED TASK LEFT BEHIND (Deskbar task f3a15645, 2026-12-05). Design:
// docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md, "When a candidate is removed".
//
// WHY. Every task's session makes a git worktree under <repo>\.claude\worktrees\<topic> with its own bin, obj and
// node_modules, and nothing removed them, so C: filled every few days. Deskbar now removes them by fixed rules, with no
// Claude session and no tokens.
//
// THIS IS A PURE FUNCTION. It judges FACTS somebody else gathered (git, gh, the process list, transcripts), so it is
// unit tested without git or processes, and "now" comes in. The App's WorktreeCleanup gathers the facts and acts on
// the verdict.
//
// WHEN IN DOUBT, KEEP. Each check that fails becomes the reason the worktree is kept, checked in the spec's order:
// owners, shared or in use by an open task (Deskbar-reports#52), locked or Deskbar's own folder, a live session, recent activity, real changes, work not on the default
// branch, then processes. The first failing check is the reason; the list of reasons is what "kept for you to judge"
// shows Petre.

/// <summary>A task that owns a worktree (WorktreeOwnership): its status, when it was last closed and its sessions.</summary>
public sealed record WorktreeOwner(
    Guid TaskId,
    string Title,
    TaskStatus Status,
    Maybe<DateTimeOffset> ClosedAt,
    IReadOnlyList<string> SessionIds);

/// <summary>The latest use of a worktree by a session of a task that is not Closed (WorktreeOwnership.OpenUse): whose, and when.</summary>
public sealed record WorktreeUse(string Title, DateTimeOffset At);

/// <summary>A process found running from a worktree's folder (image path under it, or command line naming it).</summary>
public sealed record WorktreeProcess(int Pid, string Name, string CommandLine);

/// <summary>
/// Everything the rules need to know about one worktree. OtherActivity is the newest transcript write in its project
/// folder by a session that is NOT an owner's (an owner's own writes are left out on purpose: SessionKeeper stops a
/// Done task's session about a minute after its last write, so counting them would keep everything). OnDefaultBranch is
/// true when `git cherry` shows no `+`, or when a merged pull request's head contains HEAD.
/// </summary>
public sealed record WorktreeFacts(
    string Path,
    string Repo,
    Maybe<string> Branch,
    bool Locked,
    bool DeskbarRunsHere,
    IReadOnlyList<WorktreeOwner> Owners,
    bool LiveSessionThere,
    Maybe<DateTimeOffset> OtherActivity,
    Maybe<DateTimeOffset> ReflogMoved,
    IReadOnlyList<string> RealChanges,
    bool OnDefaultBranch,
    IReadOnlyList<WorktreeProcess> Processes,
    DateTimeOffset Created)
{
    /// <summary>
    /// Ignored files that may matter (GitOutput.IgnoredThatMatter): a `.env`, a local database. Init, not positional, so
    /// a fact set that does not know them reads "none". Judged right after RealChanges, before the default branch.
    /// </summary>
    public IReadOnlyList<string> IgnoredFiles { get; init; } = [];

    /// <summary>
    /// A reason the facts above cannot be trusted, so the worktree is kept whatever else they say (fail closed): a
    /// transcript that could not be read (an owner may be missing), or a git folder that could not be found for a
    /// worktree with no owner. None when everything was read. Judged first.
    /// </summary>
    public Maybe<string> Doubt { get; init; }

    /// <summary>
    /// The latest use by a session of a task that is not Closed, owner or not (report Deskbar-reports#52): a peek counts
    /// here, though it never makes an owner. Init, not positional, so a fact set that does not know it reads "none".
    /// </summary>
    public Maybe<WorktreeUse> OpenUse { get; init; }
}

/// <summary>What the rules say: remove it (ending these helper processes first) or keep it, with the reason.</summary>
public abstract record WorktreeVerdict
{
    /// <summary>Remove the worktree after ending <see cref="EndFirst"/>.</summary>
    public sealed record Remove(IReadOnlyList<WorktreeProcess> EndFirst) : WorktreeVerdict;

    /// <summary>Keep the worktree; <see cref="Reason"/> says why, in words fit for the dry-run report.</summary>
    public sealed record Keep(string Reason) : WorktreeVerdict;
}

public static class WorktreeSweep
{
    /// <summary>How long nobody else may have touched a worktree before it can go (the spec's 12 hours).</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromHours(12);

    /// <summary>A task closed longer ago than this gets no chat line (so old threads are not woken), and a kept worktree older than this with no open owner is "kept for you".</summary>
    public static readonly TimeSpan Speaks = TimeSpan.FromDays(7);

    /// <summary>
    /// How recent an open task's use must be to keep a worktree (report Deskbar-reports#52). A week, so a repeating task
    /// that runs once a day, or on weekdays, keeps the mirror it relies on through a weekend; a long-lived task that only
    /// peeked into a closed task's worktree holds it back a week at most, never for good.
    /// </summary>
    public static readonly TimeSpan InUse = TimeSpan.FromDays(7);

    // An open task used it within InUse: a worktree somebody is still relying on, owner or not.
    static bool UsedLately(WorktreeFacts f, DateTimeOffset now) => f.OpenUse.Where(u => now - u.At < InUse).HasValue;

    // Helpers that rules 1 and 2 already make leftovers: ended before removal. Anything else running from the folder
    // (a Deskbar.exe test build Petre runs) keeps the worktree.
    static readonly string[] HelperNames = ["testhost.exe", "VBCSCompiler.exe", "node.exe"];
    static readonly string[] DotnetHelperWords = ["msbuild", "vstest", "testhost"];

    static bool Is(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether Deskbar may end this process before removing the worktree.</summary>
    public static bool IsHelper(WorktreeProcess process) =>
        HelperNames.Any(n => Is(n, process.Name))
        || (Is("dotnet.exe", process.Name)
            && DotnetHelperWords.Any(w => process.CommandLine.Contains(w, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The first rule the worktree fails, as a Keep, or None when every rule holds (the processes are judged after).</summary>
    static Maybe<string> FirstFailure(WorktreeFacts f, DateTimeOffset now) =>
        f.Doubt.HasValue ? f.Doubt.Value
        : f.Owners.FirstOrDefault(o => o.Status != TaskStatus.Closed) is { } open
            ? $"not closed: task \"{open.Title}\" is {open.Status}"
        // Report Deskbar-reports#52. Several tasks owning one worktree is a shared one (a mirror that a repo's hook keeps
        // for every session), not one task's leftover: closing those tasks is not a reason to remove it, and removing it
        // would also say "Removed its worktree" on every one of them. Kept; past a week it shows as kept for Petre to judge.
        : f.Owners.Count > 1 ? $"shared: {f.Owners.Count} tasks worked in it"
        // A session of an open task used it lately, even if it only peeked in: someone still relies on it.
        : UsedLately(f, now) ? $"in use: task \"{f.OpenUse.Value.Title}\" used it {f.OpenUse.Value.At.ToLocalTime():yyyy-MM-dd HH:mm}"
        : f.Locked ? "locked by git"
        : f.DeskbarRunsHere ? "Deskbar runs from it"
        : f.LiveSessionThere ? "a session is at it"
        : f.OtherActivity.Where(t => now - t < Quiet).HasValue ? "another session wrote there in the last 12 hours"
        // The reflog only matters without an owner: an owner's own last commit is exactly what a finished task leaves.
        : f.Owners.Count == 0 && f.ReflogMoved.Where(t => now - t < Quiet).HasValue ? "its branch moved in the last 12 hours"
        : f.RealChanges.Count > 0 ? $"uncommitted changes, such as {f.RealChanges[0]}"
        : f.IgnoredFiles.Count > 0 ? $"ignored files that may matter, such as {f.IgnoredFiles[0]}"
        : !f.OnDefaultBranch ? "work not on main yet"
        : Maybe<string>.None;

    /// <summary>Judges one worktree. Remove carries the helper processes to end first.</summary>
    public static WorktreeVerdict Judge(WorktreeFacts facts, DateTimeOffset now) =>
        FirstFailure(facts, now).Match<WorktreeVerdict, string>(
            reason => new WorktreeVerdict.Keep(reason),
            () => facts.Processes.FirstOrDefault(p => !IsHelper(p)) is { } stranger
                ? new WorktreeVerdict.Keep($"{stranger.Name} (pid {stranger.Pid}) runs from it")
                : new WorktreeVerdict.Remove(facts.Processes.ToArray()));

    /// <summary>
    /// Kept, no owner that is not Closed, and older than <see cref="Speaks"/>: what is "kept for you to judge" in the
    /// overview. A young worktree or one an open task owns is plainly in use, not a leftover for Petre.
    /// </summary>
    public static bool KeptForYou(WorktreeFacts facts, WorktreeVerdict verdict, DateTimeOffset now) =>
        verdict is WorktreeVerdict.Keep
        && facts.Owners.All(o => o.Status == TaskStatus.Closed)
        // In use by an open task is as plainly in use as an open owner (report Deskbar-reports#52).
        && !UsedLately(facts, now)
        && now - facts.Created > Speaks;
}
