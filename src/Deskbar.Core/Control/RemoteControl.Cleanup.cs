using CSharpFunctionalExtensions;

namespace Deskbar.Core.Control;

// CLOSED TASKS' WORKTREES (Deskbar task f3a15645; the rules are WorktreeSweep in Core, the sweep is WorktreeCleanup in the
// app, the design docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md). The remote twins:
//   * `cleanup`: runs a sweep now and says what it removed and what it kept and why. It runs with the setting off too: a
//     typed command is a deliberate request. `cleanup --dry-run` only says.
//   * `worktree-cleanup on|off|status`: AppState.NoWorktreeCleanup, whether Deskbar sweeps by itself (no Manage box).
// Neither is a `task` verb, and the manager may run only `task` verbs, so it cannot run them.
//
// WHY `cleanup` HAS ITS OWN ASYNC PATH. Every other verb is synchronous: ControlPipeServer hands the request to the app,
// which runs `Execute` ON THE UI THREAD through the dispatcher (App.xaml.cs, "controlServer"). A sweep runs git and gh,
// which take seconds to minutes on a big repo (GitCli's timeout alone is 60 s), so waiting for it there, with
// `.GetAwaiter().GetResult()` or by awaiting inside the dispatcher call, would freeze the bar and every window of the
// app for that long. The pipe server itself is off the UI thread (its handler returns a Task and is awaited on a pool
// thread), so the app asks `IsAsync` first and, for `cleanup`, calls `ExecuteAsync` straight from the pipe thread without
// the dispatcher. WorktreeCleanup does its own marshalling: git runs on the pool, and the parts that touch the board
// (Refolder, the chat lines) go to the UI thread inside it. Any other verb falls through to `Execute` unchanged.
public sealed partial class RemoteControl
{
    /// <summary>Whether the request must run through <see cref="ExecuteAsync"/>, off the UI thread (only `cleanup`).</summary>
    public static bool IsAsync(IReadOnlyList<string> args) =>
        args is [var verb, ..] && verb.Equals("cleanup", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <see cref="Execute"/> for every verb, and the sweep's report for `cleanup`, awaited without blocking the caller's
    /// thread. The caller must NOT be the UI thread for `cleanup` (see the header).
    /// </summary>
    public System.Threading.Tasks.Task<ControlReply> ExecuteAsync(IReadOnlyList<string> args) =>
        IsAsync(args) ? Cleanup(args.Skip(1).ToArray()) : System.Threading.Tasks.Task.FromResult(Execute(args));

    async System.Threading.Tasks.Task<ControlReply> Cleanup(string[] rest)
    {
        // Only the literal --dry-run flag or nothing; anything else gets the usage line, as the other verbs do.
        if (rest is not ([] or ["--dry-run"]))
            return ControlReply.Fail($"Wrong arguments for cleanup.\n{ControlUsage.LineFor("cleanup")}");
        var run = taskSessions?.WorktreeCleanupRun;
        if (run is null)
            return ControlReply.Fail("no worktree cleanup in this copy of Deskbar");
        var result = await run(rest.Length == 1).ConfigureAwait(false);
        return result.Match(Said, ControlReply.Fail);
    }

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
