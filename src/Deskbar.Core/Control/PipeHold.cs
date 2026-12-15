namespace Deskbar.Core.Control;

// HOW LONG ONE COMMAND MAY HOLD THE CONTROL PIPE (Deskbar-reports #110, #111).
//
// The pipe has one instance and serves one client at a time (ControlPipeServer), and a command runs on the app's UI thread
// behind a gate (App.RunControl). On a paired server that UI thread stalled for minutes right after a hosted start, and the
// command at the front waited all that time with the pipe's only instance in its hand: every later `deskbar.cmd` call,
// hooks included, met a busy pipe for 5 to 10 minutes and gave up after its 10 s connect wait ("control pipe stayed busy"),
// with 18 clients queued behind it. The server waited for the handler however long it took (Deskbar-reports #68 made it
// so, rightly, for the reply's sake), so nothing bounded the hold.
//
// So a command gets the pipe for a short while only. Answered within `hold`, its reply goes back as before. Past that the
// pipe answers Pending with a ticket (LaterReplies, the contract ControlClient already follows for a hosted session's calls
// and for `task restart`'s late answer): the caller's own process polls `proxy-wait`, which the app answers without the
// gate or the UI thread, and the pipe is free for the next client at once. The command still runs when the UI thread comes
// back, as it did before; only the waiting moves out of the pipe.
//
// The budgets keep each caller's total wait where it was. A hook sits in front of a prompt and used to give up after 5 s
// (ControlClient.HookReplyTimeout), so it is held 1 s and then given 2 s, which with the client's 2 s grace (ProxyGrace)
// is still 5 s. Every other command, the comment waiter's claude-wait included (nobody waits on it, and CommentInbox
// refuses an ask older than 20 s anyway), is held 2 s and then given 28 s: the 30 s ReplyTimeout it had.
public static class PipeHold
{
    public static readonly TimeSpan CommandHold = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan CommandBudget = TimeSpan.FromSeconds(28);
    public static readonly TimeSpan HookHold = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan HookBudget = TimeSpan.FromSeconds(2);

    /// <summary>The hold and the Pending budget for one command line, by the rules in the header.</summary>
    public static (TimeSpan Hold, TimeSpan Budget) For(IReadOnlyList<string> args) =>
        ControlArguments.IsClaudeHook(args) && !ControlArguments.IsClaudeWait(args)
            ? (HookHold, HookBudget)
            : (CommandHold, CommandBudget);

    /// <summary>
    /// <paramref name="running"/>'s reply when it comes within <paramref name="hold"/>; otherwise what
    /// <paramref name="defer"/> makes of the rest of it (the Pending answer from LaterReplies.Open). A reply that is itself
    /// late (ControlReply.Later) is followed to its final answer, so the deferred task never resolves to a half answer.
    /// <paramref name="delay"/> is a seam for the tests.
    /// </summary>
    public static async Task<ControlReply> Within(Task<ControlReply> running, TimeSpan hold, Func<Task<ControlReply>, ControlReply> defer,
        Func<TimeSpan, Task>? delay = null)
    {
        var first = await Task.WhenAny(running, (delay ?? (t => Task.Delay(t)))(hold)).ConfigureAwait(false);
        if (first == running) return await running.ConfigureAwait(false);
        return defer(Final(running));
    }

    // The command's final answer: its reply, or the late answer that reply promises.
    static async Task<ControlReply> Final(Task<ControlReply> running)
    {
        var reply = await running.ConfigureAwait(false);
        return reply.Later is { } later ? await later.ConfigureAwait(false) : reply;
    }
}
