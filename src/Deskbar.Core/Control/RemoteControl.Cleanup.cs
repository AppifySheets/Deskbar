using CSharpFunctionalExtensions;

namespace Deskbar.Core.Control;

// CLOSED TASKS' WORKTREES (Deskbar task f3a15645; the rules are WorktreeSweep in Core, the sweep is WorktreeCleanup in the
// app, the design docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md). The remote twins:
//   * `cleanup` and `cleanup --dry-run`: START a sweep in the background and answer at once. `cleanup report` says the
//     last finished sweep's result. `cleanup` runs with the setting off too: a typed command is a deliberate request.
//   * `worktree-cleanup on|off|status`: AppState.NoWorktreeCleanup, whether Deskbar sweeps by itself (no Manage box).
// Neither is a `task` verb, and the manager may run only `task` verbs, so it cannot run them.
//
// WHY `cleanup` DOES NOT WAIT FOR THE SWEEP (review finding 1). ControlPipeServer answers one client at a time with a 10
// second request timeout, and every hook and verb of every session goes through it. A sweep runs git and gh for minutes
// on a big repo, so a `cleanup` that held the pipe for the sweep would block them all, and time out itself. The verb
// therefore only starts the sweep and replies; `cleanup report` is the short second call that reads what it found. Both
// are plain synchronous verbs on the dispatcher path like every other: the sweep itself runs on the pool inside
// WorktreeCleanup, which marshals the board work to the UI thread by itself.
public sealed partial class RemoteControl
{
    ControlReply Cleanup(string[] rest) =>
        (taskSessions?.WorktreeCleanupStart, taskSessions?.WorktreeCleanupReport, rest) switch
        {
            (null, _, _) or (_, null, _) => ControlReply.Fail("no worktree cleanup in this copy of Deskbar"),
            (_, var report, ["report"]) => Said(report!()),
            (var start, _, [] or ["--dry-run"]) => start!(rest is ["--dry-run"]).Match(Said, ControlReply.Fail),
            _ => ControlReply.Fail($"Wrong arguments for cleanup.\n{ControlUsage.LineFor("cleanup")}"),
        };

    ControlReply WorktreeCleanupSetting(string word) =>
        word.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(Result.Success().Tap(() => manager.SetWorktreeCleanup(true)), DescribeWorktreeCleanup),
            "off" or "false" or "no" => Reply(Result.Success().Tap(() => manager.SetWorktreeCleanup(false)), DescribeWorktreeCleanup),
            _ => ControlReply.Fail(ControlUsage.LineFor("worktree-cleanup")),
        };

    object DescribeWorktreeCleanup() => new { worktreeCleanup = manager.State.WorktreeCleanup ? "on" : "off" };

    // `task overview`'s line about worktrees kept for Petre to judge, with its newline, or nothing when there are none.
    string WorktreeKeptLines() =>
        taskSessions?.WorktreeKeptLine().Map(line => line + "\n").GetValueOrDefault("") ?? "";
}
