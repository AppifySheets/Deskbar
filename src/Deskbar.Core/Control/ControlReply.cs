namespace Deskbar.Core.Control;

// What one remote-control command answers: an exit code the calling process hands back to its shell,
// and the text it prints (JSON on success, a sentence on failure).
//
// The exit codes are part of the contract with whoever scripts this, an agent most of all, so they are
// named here once and never renumbered:
//   0  done
//   1  refused: a bad command line, a missing workspace, a move Windows would not make
//   2  no running Deskbar answered (decided by the client, which is the only side that can know)
//   3  a selector matched no window. Nothing was changed. The client's --wait retries on exactly this,
//      because the usual cause is a window that has been asked for and has not opened yet.
//   4  pending (remote sessions step 4): the call is a hosted session's and went to the PC that owns its task.
//      Output is "<ticket> <budget ms>". Only ControlClient ever sees it: it asks `proxy-wait <ticket>` until a
//      final answer comes and never hands 4 to a shell (plan: docs/superpowers/plans/2026-12-10-remote-sessions-step4.md,
//      "The central choice").
public sealed record ControlReply(int ExitCode, string Output)
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int NotRunning = 2;
    public const int NothingMatched = 3;
    public const int Pending = 4;

    public static ControlReply Fail(string message) => new(Failed, message);

    /// <summary>
    /// A reply that is not ready when the command returns (Deskbar-reports #88: `task restart --on` waits for its move's
    /// checks). The pipe never waits for it (one instance: every other client would be shut out meanwhile): it answers
    /// Pending with a ticket the caller polls (LaterReplies). This reply's own code and text are the immediate answer, for
    /// a caller that cannot poll (a hosted session's call, HostedCallRunner). The task is started on the UI thread, so its
    /// continuations run there and may read the board.
    /// </summary>
    public Task<ControlReply>? Later { get; init; }

    /// <summary>
    /// The wake this reply starts, when it is a Stop hook's nudge (RemoteControl.Nudge: set-aside, closing question or
    /// parked); null for every other reply. Report Deskbar-reports #166: a hosted session's Stop hook runs on the PC that
    /// owns its task, which records the wake in ITS ledger, while the session's transcript is written on the server. The
    /// server's usage digest, audit and alarm read the server's transcripts against the server's ledger, so they took the
    /// nudged turns for the user's typing. HostedCallRunner carries this on the ProxyReply (ProxyReply.Wake), and the
    /// server records the same wake in its own ledger (RemoteHosting). The pipe ignores it.
    /// </summary>
    public Tasks.WakeReason? Wake { get; init; }
}
