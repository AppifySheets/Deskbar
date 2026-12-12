using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// What a worktree sweep says (Deskbar task f3a15645): chat lines, trace summary, CLI report and the overview line, made
// from outcomes with no git or UI. Design: docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md.
[Trait("Category", "WindowsOnly")]
public class WorktreeReportTests
{
    static readonly DateTimeOffset now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    static WorktreeFacts Facts(string name, int closedDaysAgo = 1, int createdDaysAgo = 1, Guid? task = null) =>
        new($@"E:\repos\R\.claude\worktrees\{name}", @"E:\repos\R", Maybe<string>.From(name), false, false,
            [new WorktreeOwner(task ?? Guid.NewGuid(), "A task", TaskStatus.Closed, Maybe<DateTimeOffset>.From(now.AddDays(-closedDaysAgo)), ["s1"])],
            false, Maybe<DateTimeOffset>.None, Maybe<DateTimeOffset>.None, [], true, [], now.AddDays(-createdDaysAgo));

    static WorktreeOutcome Removed(WorktreeFacts f, long bytes) =>
        new(f, new WorktreeVerdict.Remove([]), Maybe<string>.None, bytes);

    static WorktreeOutcome Kept(WorktreeFacts f, string reason) =>
        new(f, new WorktreeVerdict.Keep(reason), Maybe<string>.None, 0);

    [Fact]
    public void Removed_line_names_worktree_branch_and_size()
    {
        var task = Guid.NewGuid();
        var lines = WorktreeReport.ChatLines([Removed(Facts("x", task: task), 3_328_599_654)], now);
        var (id, text) = Assert.Single(lines);
        Assert.Equal(task, id);
        Assert.Equal("Removed its worktree `x` and branch `x` (3.1 GB).", text);
    }

    [Fact]
    public void Size_reads_as_gb_mb_or_kb() =>
        Assert.Equal(["640 MB", "12 KB", "1.0 GB"], new[] { 640L << 20, 12L << 10, 1L << 30 }.Select(WorktreeReport.Size));

    [Fact]
    public void Old_closed_task_gets_no_line() =>
        Assert.Empty(WorktreeReport.ChatLines([Removed(Facts("x", closedDaysAgo: 8), 100)], now));

    [Fact]
    public void Failed_removal_is_reported_kept_with_gits_message()
    {
        var failed = new WorktreeOutcome(Facts("x"), new WorktreeVerdict.Remove([]), "Permission denied", 100);
        Assert.Empty(WorktreeReport.ChatLines([failed], now));
        Assert.Contains("could not remove it: Permission denied", WorktreeReport.Cli([failed], now, dryRun: false));
        Assert.Contains("kept 1", WorktreeReport.Summary([failed], TimeSpan.FromSeconds(2), dryRun: false));
    }

    [Fact]
    public void Kept_line_counts_kept_for_you()
    {
        // Two old kept ones count; a young one is plainly in use, and a removed one is gone.
        var outcomes = new[]
        {
            Kept(Facts("a", createdDaysAgo: 10), "work not on main yet"),
            Kept(Facts("b", createdDaysAgo: 20), "uncommitted changes, such as src/New.cs"),
            Kept(Facts("c", createdDaysAgo: 1), "work not on main yet"),
            Removed(Facts("d", createdDaysAgo: 10), 5),
        };
        Assert.Equal("2 worktrees kept for you to judge (deskbar.cmd cleanup --dry-run, then cleanup report, lists them)", WorktreeReport.KeptLine(outcomes, now).Value);
        Assert.True(WorktreeReport.KeptLine([Removed(Facts("d"), 5)], now).HasNoValue);
    }

    [Fact]
    public void Dry_run_report_says_would_remove_and_lists_kept_with_reasons()
    {
        var text = WorktreeReport.Cli([Removed(Facts("a"), 1L << 20), Kept(Facts("b", createdDaysAgo: 3), "a session is at it")], now, dryRun: true);
        Assert.Contains("Would remove 1 worktree(s), kept 1.", text);
        Assert.Contains("would remove E:\\repos\\R\\.claude\\worktrees\\a", text);
        Assert.Contains("kept E:\\repos\\R\\.claude\\worktrees\\b (repo E:\\repos\\R, branch b, 3 days old): a session is at it", text);
    }
}
