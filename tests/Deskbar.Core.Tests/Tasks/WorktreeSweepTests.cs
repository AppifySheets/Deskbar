using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The rules for removing a closed task's worktree (Deskbar task f3a15645), judged on facts with no git or processes.
// Design: docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md.
public class WorktreeSweepTests
{
    static readonly DateTimeOffset now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    static WorktreeOwner Owner(TaskStatus status = TaskStatus.Closed) =>
        new(Guid.NewGuid(), "A task", status, Maybe<DateTimeOffset>.From(now.AddDays(-1)), ["s1"]);

    // Defaults describe a plainly removable worktree: one Closed owner, nobody there, clean, merged, nothing running.
    static WorktreeFacts Facts(
        IReadOnlyList<WorktreeOwner>? owners = null,
        bool locked = false,
        bool deskbarRunsHere = false,
        bool liveSession = false,
        Maybe<DateTimeOffset> otherActivity = default,
        Maybe<DateTimeOffset> reflog = default,
        IReadOnlyList<string>? changes = null,
        bool onDefault = true,
        IReadOnlyList<WorktreeProcess>? processes = null,
        DateTimeOffset? created = null) =>
        new(@"E:\repos\R\.claude\worktrees\x", @"E:\repos\R", Maybe<string>.From("x"), locked, deskbarRunsHere,
            owners ?? [Owner()], liveSession, otherActivity, reflog, changes ?? [], onDefault,
            processes ?? [], created ?? now.AddDays(-1));

    static void AssertKept(WorktreeVerdict verdict, string words) =>
        Assert.Contains(words, Assert.IsType<WorktreeVerdict.Keep>(verdict).Reason);

    [Fact]
    public void Removable_worktree_is_removed() =>
        Assert.Empty(Assert.IsType<WorktreeVerdict.Remove>(WorktreeSweep.Judge(Facts(), now)).EndFirst);

    [Fact]
    public void Done_owner_keeps_it() =>
        AssertKept(WorktreeSweep.Judge(Facts(owners: [Owner(TaskStatus.Done)]), now), "not closed");

    [Fact]
    public void Locked_worktree_is_kept() =>
        AssertKept(WorktreeSweep.Judge(Facts(locked: true), now), "locked");

    [Fact]
    public void Deskbar_running_from_it_keeps_it() =>
        AssertKept(WorktreeSweep.Judge(Facts(deskbarRunsHere: true), now), "Deskbar runs from it");

    [Fact]
    public void Live_session_keeps_it() =>
        AssertKept(WorktreeSweep.Judge(Facts(liveSession: true), now), "a session is at it");

    [Fact]
    public void Other_activity_within_12_hours_keeps_it()
    {
        AssertKept(WorktreeSweep.Judge(Facts(otherActivity: now.AddHours(-11)), now), "12 hours");
        Assert.IsType<WorktreeVerdict.Remove>(WorktreeSweep.Judge(Facts(otherActivity: now.AddHours(-13)), now));
    }

    [Fact]
    public void Reflog_only_counts_without_owner()
    {
        Assert.IsType<WorktreeVerdict.Remove>(WorktreeSweep.Judge(Facts(reflog: now.AddHours(-1)), now));
        AssertKept(WorktreeSweep.Judge(Facts(owners: [], reflog: now.AddHours(-1)), now), "moved");
    }

    [Fact]
    public void Real_changes_keep_it() =>
        AssertKept(WorktreeSweep.Judge(Facts(changes: ["src/New.cs", "b.txt"]), now), "src/New.cs");

    [Fact]
    public void Work_not_on_default_branch_keeps_it() =>
        AssertKept(WorktreeSweep.Judge(Facts(onDefault: false), now), "not on main");

    [Fact]
    public void Helper_process_is_ended_first()
    {
        var helper = new WorktreeProcess(10, "testhost.exe", "testhost.exe --port 1");
        var verdict = Assert.IsType<WorktreeVerdict.Remove>(WorktreeSweep.Judge(Facts(processes: [helper]), now));

        Assert.Equal(helper, Assert.Single(verdict.EndFirst));
    }

    [Fact]
    public void Other_process_keeps_it() =>
        AssertKept(WorktreeSweep.Judge(Facts(processes: [new(11, "Deskbar.exe", "Deskbar.exe")]), now), "Deskbar.exe");

    [Fact]
    public void Dotnet_is_a_helper_only_for_build_and_test()
    {
        Assert.True(WorktreeSweep.IsHelper(new(1, "dotnet.exe", @"dotnet.exe C:\sdk\MSBuild.dll /nodemode:1")));
        Assert.False(WorktreeSweep.IsHelper(new(2, "dotnet.exe", "dotnet.exe run")));
    }

    // Review finding 10: an ignored file that is not build output keeps it, after real changes and before the default branch.
    [Fact]
    public void Ignored_file_that_may_matter_keeps_it()
    {
        AssertKept(WorktreeSweep.Judge(Facts() with { IgnoredFiles = [".env"] }, now), "ignored files that may matter, such as .env");
        AssertKept(WorktreeSweep.Judge(Facts(changes: ["a.cs"]) with { IgnoredFiles = [".env"] }, now), "uncommitted");
        AssertKept(WorktreeSweep.Judge(Facts(onDefault: false) with { IgnoredFiles = [".env"] }, now), "ignored files");
    }

    // Findings 6 and 8: facts that could not be read keep it, whatever the other rules say.
    [Fact]
    public void Doubt_keeps_it_first() =>
        AssertKept(WorktreeSweep.Judge(Facts(owners: [Owner(TaskStatus.Done)]) with { Doubt = "could not read a session's transcript" }, now),
            "could not read a session's transcript");

    [Fact]
    public void Kept_for_you_needs_age_and_no_open_owner()
    {
        var keep = new WorktreeVerdict.Keep("whatever");
        var old = now.AddDays(-8);

        Assert.True(WorktreeSweep.KeptForYou(Facts(created: old), keep, now));
        Assert.True(WorktreeSweep.KeptForYou(Facts(owners: [], created: old), keep, now));
        Assert.False(WorktreeSweep.KeptForYou(Facts(created: now.AddDays(-6)), keep, now));
        Assert.False(WorktreeSweep.KeptForYou(Facts(owners: [Owner(TaskStatus.Done)], created: old), keep, now));
        Assert.False(WorktreeSweep.KeptForYou(Facts(created: old), new WorktreeVerdict.Remove([]), now));
    }

    // Report Deskbar-reports#52: a mirror that three closed tasks each "owned" was removed, and said so on all three.
    [Fact]
    public void Several_closed_owners_keep_it_as_shared() =>
        AssertKept(WorktreeSweep.Judge(Facts(owners: [Owner(), Owner(), Owner()]), now), "shared: 3 tasks");

    // Report Deskbar-reports#52: the open task that ran every morning only peeked in, which owns nothing, but it still
    // relies on the mirror. Its use keeps it for a week, owners or none.
    [Fact]
    public void Open_task_use_within_a_week_keeps_it()
    {
        var used = Maybe<WorktreeUse>.From(new WorktreeUse("Morning run", now.AddDays(-6)));
        AssertKept(WorktreeSweep.Judge(Facts() with { OpenUse = used }, now), "in use: task \"Morning run\"");
        AssertKept(WorktreeSweep.Judge(Facts(owners: []) with { OpenUse = used }, now), "in use");
        Assert.IsType<WorktreeVerdict.Remove>(WorktreeSweep.Judge(Facts() with { OpenUse = new WorktreeUse("Old", now.AddDays(-8)) }, now));
    }

    // In use is plainly in use, like an open owner: not a leftover for Petre to judge.
    [Fact]
    public void Open_task_use_is_not_kept_for_you()
    {
        var old = now.AddDays(-8);
        var keep = new WorktreeVerdict.Keep("in use");
        Assert.False(WorktreeSweep.KeptForYou(Facts(created: old) with { OpenUse = new WorktreeUse("T", now.AddDays(-1)) }, keep, now));
        Assert.True(WorktreeSweep.KeptForYou(Facts(owners: [Owner(), Owner()], created: old), keep, now));
    }
}
