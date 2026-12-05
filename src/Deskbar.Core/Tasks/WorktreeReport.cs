using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT A WORKTREE SWEEP SAYS (Deskbar task f3a15645, 2026-12-05). Design:
// docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md, "What Petre sees".
//
// WHY A SEPARATE PURE CLASS. WorktreeCleanup (App) gathers facts, acts on WorktreeSweep's verdicts and then has to say
// what happened in four places: a chat line in each owning task's thread, one trace summary, the report `deskbar.cmd
// cleanup` prints, and the line `task overview` shows for worktrees kept for Petre to judge. All four are text made
// from the same list of outcomes, so they are made here, with no git, clock or UI, and tested with literal strings.
//
// AN OUTCOME is a worktree's facts, the rules' verdict, what removal said when it was tried (None: it worked, or it was a
// dry run, or the verdict was Keep) and the size measured just before removal (0 when not measured).

/// <summary>One worktree's way through a sweep.</summary>
public sealed record WorktreeOutcome(WorktreeFacts Facts, WorktreeVerdict Verdict, Maybe<string> RemoveError, long Bytes)
{
    /// <summary>The rules said remove it (a dry run stops here, so this is "would be removed" there).</summary>
    public bool Judged => Verdict is WorktreeVerdict.Remove;

    /// <summary>Removed for real: the rules said so and nothing failed.</summary>
    public bool Removed => Judged && RemoveError.HasNoValue;

    /// <summary>The words for why it stays, None for a removed one. A failed removal is kept with git's own message.</summary>
    public Maybe<string> KeptBecause =>
        Verdict is WorktreeVerdict.Keep keep ? keep.Reason
        : RemoveError.HasValue ? $"could not remove it: {RemoveError.Value}"
        : Maybe<string>.None;

    /// <summary>The verdict as the rest of the code sees it: a failed removal makes it a Keep with the reason above.</summary>
    public WorktreeVerdict Effective =>
        KeptBecause.HasValue ? new WorktreeVerdict.Keep(KeptBecause.Value) : Verdict;
}

public static class WorktreeReport
{
    /// <summary>A byte count as the chat line shows it: "3.1 GB" (one decimal), "640 MB", "12 KB", "7 B".</summary>
    public static string Size(long bytes) =>
        bytes >= 1L << 30 ? $"{(bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture)} GB"
        : bytes >= 1L << 20 ? $"{bytes >> 20} MB"
        : bytes >= 1L << 10 ? $"{bytes >> 10} KB"
        : $"{bytes} B";

    // The folder's own name, which is the topic: E:\repos\R\.claude\worktrees\topic -> topic.
    static string NameOf(string path) => Path.GetFileName(path.TrimEnd('\\', '/'));

    /// <summary>
    /// The chat line a removed worktree puts in an owning task's thread: Removed its worktree `x` and branch `x` (3.1 GB).
    /// Without a branch (a detached worktree) it names only the worktree.
    /// </summary>
    public static string ChatLine(WorktreeOutcome outcome) =>
        outcome.Facts.Branch.Match(
            branch => $"Removed its worktree `{NameOf(outcome.Facts.Path)}` and branch `{branch}` ({Size(outcome.Bytes)}).",
            () => $"Removed its worktree `{NameOf(outcome.Facts.Path)}` ({Size(outcome.Bytes)}).");

    /// <summary>
    /// The chat lines of a sweep: one per removed worktree per owning task that was closed within
    /// <see cref="WorktreeSweep.Speaks"/>. An older task gets none, so the first sweeps after this ships do not wake dozens
    /// of old threads, and a worktree with no owner gets none either (it is traced only).
    /// </summary>
    public static IReadOnlyList<(Guid TaskId, string Text)> ChatLines(IEnumerable<WorktreeOutcome> outcomes, DateTimeOffset now) =>
        outcomes
            .Where(o => o.Removed)
            .SelectMany(o => o.Facts.Owners
                .Where(owner => owner.ClosedAt.Where(at => now - at <= WorktreeSweep.Speaks).HasValue)
                .Select(owner => (owner.TaskId, ChatLine(o))))
            .ToArray();

    /// <summary>The trace line for a sweep: removed (with the space freed), kept by reason, and how long it took.</summary>
    public static string Summary(IReadOnlyList<WorktreeOutcome> outcomes, TimeSpan took, bool dryRun)
    {
        var removed = outcomes.Where(o => dryRun ? o.Judged : o.Removed).ToArray();
        var kept = outcomes.Where(o => o.KeptBecause.HasValue && (dryRun || o.Effective is WorktreeVerdict.Keep)).ToArray();
        var reasons = kept
            .GroupBy(o => o.KeptBecause.Value)
            .Select(g => $"{g.Count()} {g.Key}")
            .ToArray();
        return $"worktree sweep{(dryRun ? " (dry run)" : "")}: {(dryRun ? "would remove" : "removed")} {removed.Length} "
               + $"({Size(removed.Sum(o => o.Bytes))}), kept {kept.Length}"
               + (reasons.Length > 0 ? $" [{string.Join("; ", reasons)}]" : "")
               + $", took {took.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)} s";
    }

    // "3 days", "5 hours", "12 minutes": the age a report line shows.
    static string Age(TimeSpan age) =>
        age.TotalDays >= 1 ? $"{(int)age.TotalDays} days"
        : age.TotalHours >= 1 ? $"{(int)age.TotalHours} hours"
        : $"{Math.Max(0, (int)age.TotalMinutes)} minutes";

    // One line of the CLI report: where, which branch, how old, how big when known, and (for a kept one) why.
    static string Line(WorktreeOutcome o, DateTimeOffset now, string verb) =>
        $"  {verb} {o.Facts.Path} (repo {o.Facts.Repo}, branch {o.Facts.Branch.GetValueOrDefault("none")}, "
        + $"{Age(now - o.Facts.Created)} old{(o.Bytes > 0 ? $", {Size(o.Bytes)}" : "")})"
        + (o.KeptBecause.HasValue ? $": {o.KeptBecause.Value}" : "");

    /// <summary>
    /// The report `deskbar.cmd cleanup` prints: the worktrees removed (or, on a dry run, that would be) and the ones kept,
    /// each with repo, branch, age, size if measured and, for a kept one, the reason.
    /// </summary>
    public static string Cli(IReadOnlyList<WorktreeOutcome> outcomes, DateTimeOffset now, bool dryRun)
    {
        var removed = outcomes.Where(o => dryRun ? o.Judged : o.Removed).ToArray();
        var kept = outcomes.Where(o => o.KeptBecause.HasValue && !(dryRun && o.Judged)).ToArray();
        return string.Join("\n",
            new[] { $"{(dryRun ? "Would remove" : "Removed")} {removed.Length} worktree(s), kept {kept.Length}." }
                .Concat(removed.Select(o => Line(o, now, dryRun ? "would remove" : "removed")))
                .Concat(kept.Select(o => Line(o, now, "kept"))));
    }

    /// <summary>
    /// The line `task overview` shows when worktrees are kept for Petre to judge (WorktreeSweep.KeptForYou), None when
    /// there are none. Counted on the verdicts after removal, so a removal that failed counts like any other keep.
    /// </summary>
    public static Maybe<string> KeptLine(IEnumerable<WorktreeOutcome> outcomes, DateTimeOffset now) =>
        outcomes.Count(o => WorktreeSweep.KeptForYou(o.Facts, o.Effective, now)) is var n and > 0
            ? $"{n} worktree{(n == 1 ? "" : "s")} kept for you to judge (deskbar.cmd cleanup --dry-run, then cleanup report, lists them)"
            : Maybe<string>.None;
}
