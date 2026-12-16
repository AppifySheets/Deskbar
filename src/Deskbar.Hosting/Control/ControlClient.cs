using CSharpFunctionalExtensions;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Deskbar.Core.Control;
using Deskbar.Core.Abstractions;

namespace Deskbar.Hosting.Control;

// The asking end of the remote control: what `Deskbar.exe ctl ...` does instead of starting the app.
//
// It forwards the command line verbatim and prints what comes back (see ControlWire for why the client
// does not parse commands itself). The two things it does decide on its own are the two things only it
// can know: that nobody answered (exit 2), and how long to keep re-asking while the answer is "nothing
// matched yet" (--wait).
public static class ControlClient
{
    // How long to wait for the running app to accept the connection. Short, because the usual reason for
    // no answer is that Deskbar is not running, and an agent should hear that quickly.
    static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);

    // HOW LONG AN ORDINARY COMMAND WAITS FOR A BUSY PIPE (Deskbar-reports #43). ConnectTimeout's 2 s dates from before
    // PipeExistsAsync, when a connect that timed out was how a client learnt Deskbar was down. A missing pipe is now
    // answered in 100 ms before any connect, so a connect that times out means the pipe IS there and another caller's
    // command holds its one instance. Two seconds of that told a `start` twice that Deskbar was not running while
    // `workspaces` in between answered normally. A command typed by a person or a session can wait for its turn, so it
    // waits up to 10 s, then says the pipe was busy. The hooks keep their half second (HookConnectTimeout), and the comment
    // waiter keeps ConnectTimeout with its own retries.
    static readonly TimeSpan CommandConnectTimeout = TimeSpan.FromSeconds(10);

    // How long to wait for the reply once connected. Generous, because a move runs on the app's UI thread
    // and can sit behind a bar rebuild or a COM call to the shell.
    static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(30);

    // The same for `claude-hook`, and short: Claude Code waits for a hook before it goes on, so a UserPromptSubmit hook
    // that waited 30 s on a Deskbar whose UI thread is stuck would hold every prompt that long. Past this the hook gives
    // up, prints nothing and the session goes on without its context (plan Task 7, review focus 1: "Deskbar is not
    // running, or slow"). Five seconds is far more than an answer from memory needs.
    static readonly TimeSpan HookReplyTimeout = TimeSpan.FromSeconds(5);

    // And the connect wait for `claude-hook` (review of PR B, M-2). The server answers one request at a time on one pipe
    // instance, so while the app's UI thread is stuck on a request every later client finds the pipe busy and waits to
    // connect. For a hook that wait sits in front of the prompt, so it is half a second rather than 2 s: a stuck Deskbar
    // costs each later prompt that much at most, and a healthy one answers a busy pipe in milliseconds.
    static readonly TimeSpan HookConnectTimeout = TimeSpan.FromMilliseconds(500);

    // How long a missing pipe is given to appear before the client concludes nobody is there (PipeExistsAsync).
    // Measured against the running app with eight clients at once: between two replies the pipe was missing for up to
    // 16 ms. 100 ms leaves room for a busier app, and is what a down Deskbar costs instead of 2 s.
    static readonly TimeSpan PipeGap = TimeSpan.FromMilliseconds(100);

    // Between --wait attempts. A window that is opening takes about a second to appear; asking twice a
    // second costs the app nothing it would notice.
    static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(500);

    // THE COMMENT WAITER'S ONE CALL IS NOT IN FRONT OF ANYTHING, so it does not get the hooks' short waits (task 40820b17).
    //
    // `claude-wait` is what claude-wait-hook.cmd runs once after each turn to register the session's comment waiter. That
    // hook entry is Claude Code's `asyncRewake`: it runs in the background and nobody waits for it, so the half second
    // that protects a prompt from a busy Deskbar protects nothing here. What it cost instead, measured on 2026-11-29: a
    // session's turn ended at 12:06:11.212, its claude-hook Stop was answered, and the waiter's claude-wait never reached
    // Deskbar (no trace line, the gen file left at the previous waiter's 12:05:51.122). Another session's `task deployed`
    // held the one pipe instance while the UI thread stalled for about a second (the 12:06:11.8 stats tick ran at
    // 12:06:12.395, and that request was answered at 12:06:12.393), so the waiter gave up connecting after 500 ms, was told
    // "not running", printed nothing and exited 0. The previous waiter had already fired to start that very turn, so the
    // session was left with NO waiter, and two comments Petre posted three minutes later sat in its inbox unread while
    // the session idled.
    //
    // So claude-wait connects with the ordinary 2 s, waits for its answer as long as any command does, and while Deskbar
    // does not answer at all (the pipe busy past the connect wait, or missing while a new release restarts it) it asks
    // again every WaiterRetryInterval for up to WaiterPatience. Only "not running" is asked again: a refusal (an older
    // Deskbar that does not know the verb, a hook JSON that does not read) is an answer, and asking again cannot change it.
    // Asking again is safe: each answer registers a newer generation, and the script waits on whichever it read last.
    // A Deskbar that is really down costs each turn one background process trying for a minute, a 100 ms spin
    // (PipeExistsAsync) every 2 s, which nobody waits for.
    static readonly TimeSpan WaiterPatience = TimeSpan.FromSeconds(60);
    static readonly TimeSpan WaiterRetryInterval = TimeSpan.FromSeconds(2);

    // THE HOOK AFTER A TOOL CALL GETS MORE PATIENCE TOO (Deskbar-reports #117, ControlArguments.IsToolRanHook).
    //
    // A session ran `gh pr create`, gh printed the new pull request's link, and the task never got it. Measured on
    // 2026-12-16 from the session's transcript and this machine's trace: Claude Code's filter fires for that command (a
    // headless replay of the exact text on the same 2.1.347 reached a logging hook every time), Deskbar's parsing reads
    // it (the same JSON piped to `claude-hook` put the pull request on a task), and the session was on its task. But the
    // trace has no `claude-hook PostToolUse` line for that session within seconds of the call, while it has one for its
    // calls just before and after, and other sessions' hooks and a stalled UI thread kept the one pipe instance busy
    // in that second. Across this machine's transcripts from 2026-12-10 to 12-16, about ten of some five hundred pull
    // requests sessions created left no PostToolUse line within 5 seconds: the hook's half-second connect wait (HookConnectTimeout) ran
    // out, the client said "not running", the hook printed nothing, and nothing anywhere said the call was lost. The
    // same thing that once left a session with no comment waiter.
    //
    // So a PostToolUse `claude-hook` connects with the ordinary 2 s and, while the pipe stays BUSY, asks again every
    // ToolHookRetryInterval for up to ToolHookPatience. A Deskbar that is not running at all (no pipe on the FIRST try)
    // is answered at once, as before, so a session without Deskbar loses no time on its tool calls. Once a try has found
    // the pipe busy, Deskbar is known to be up, so a missing pipe after that (the server re-making its instance, or a
    // release restarting it) is asked again too (review of the branch). Asking again cannot double the call: a busy
    // connect or a missing pipe sent nothing. What it costs: while Deskbar is stuck, the tool call that matched a filter
    // waits longer before its result goes on, about 17 s at worst (the last try may start just before the 10 s run out,
    // then take its 2 s connect and 5 s reply wait), well inside Claude Code's 60 s hook timeout. That happens to a few
    // calls a day at most and is the price of the pull request reaching its task.
    static readonly TimeSpan ToolHookPatience = TimeSpan.FromSeconds(10);
    static readonly TimeSpan ToolHookRetryInterval = TimeSpan.FromMilliseconds(250);

    // The whole `ctl` command: strip --wait, then ask, re-asking on "nothing matched" until the wait runs
    // out. The last answer is the one returned, so a wait that expires reports what still did not match.
    // `tree` reads the machine's processes, for claude-wait's --claude (RegisterWaiterAsync): ProcessTree in Deskbar.Windows on
    // Windows, handed in since this client moved to Deskbar.Hosting, where nothing knows how to read processes on its own.
    public static Task<ControlReply> RunAsync(string pipeName, IReadOnlyList<string> args, IProcessTree tree) => RunAsync(pipeName, args, tree, WaiterPatience);

    // `waiterPatience` is a seam for the tests: how long claude-wait keeps asking a Deskbar that does not answer.
    // `toolHookPatience` the same for a PostToolUse hook and a busy pipe (ToolHookPatience when left out).
    public static async Task<ControlReply> RunAsync(string pipeName, IReadOnlyList<string> args, IProcessTree tree, TimeSpan waiterPatience,
        TimeSpan? toolHookPatience = null)
    {
        var split = ControlArguments.SplitWait(args);
        if (split.IsFailure) return ControlReply.Fail(split.Error);

        var (forwarded, wait) = split.Value;
        if (ControlArguments.IsClaudeWait(forwarded)) return await RegisterWaiterAsync(pipeName, forwarded, tree, waiterPatience).ConfigureAwait(false);
        if (ControlArguments.IsToolRanHook(forwarded)) return await ToolRanHookAsync(pipeName, forwarded, toolHookPatience ?? ToolHookPatience).ConfigureAwait(false);

        var deadline = DateTime.UtcNow + wait;
        var hook = ControlArguments.IsClaudeHook(forwarded);
        var (connectTimeout, replyTimeout) = hook ? (HookConnectTimeout, HookReplyTimeout) : (CommandConnectTimeout, ReplyTimeout);
        var reply = await Answered(pipeName, hook, await SendAsync(pipeName, forwarded, connectTimeout, replyTimeout).ConfigureAwait(false)).ConfigureAwait(false);
        while (reply.ExitCode == ControlReply.NothingMatched && DateTime.UtcNow + RetryInterval < deadline)
        {
            await Task.Delay(RetryInterval).ConfigureAwait(false);
            reply = await Answered(pipeName, hook, await SendAsync(pipeName, forwarded, connectTimeout, replyTimeout).ConfigureAwait(false)).ConfigureAwait(false);
        }
        return reply;
    }

    // A HOSTED SESSION'S CALL (remote sessions step 4, plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md, "The
    // central choice"). On a PC that runs sessions for another, such a session's hook or task command goes to the other PC,
    // and the pipe cannot wait for that: it has one instance (ControlPipeServer), so a call held open across the link would
    // make every other session's hook miss its connect. The pipe answers Pending at once, "<ticket> <budget ms>", and the
    // waiting is done here, in the caller's own process: `proxy-wait <ticket>` every ProxyPoll, each a quick request the
    // app answers without its UI thread, until a final answer, which comes wrapped (HostedCalls.Answered) so it cannot be
    // mistaken for a poll that broke on the way. Anything else (the pipe busy past the connect wait, a read that failed, a
    // reply that timed out) means ask again (review of PR A, finding 5). The server resolves every ticket by its deadline
    // and says the time left with every Pending, which may grow (a held call confirmed), so the wait follows it; ProxyGrace
    // past it is only for a server that stopped answering at all. Pending itself never leaves this method.
    static readonly TimeSpan ProxyPoll = TimeSpan.FromMilliseconds(150);
    static readonly TimeSpan ProxyGrace = TimeSpan.FromSeconds(2);
    static readonly TimeSpan ProxyStretch = TimeSpan.FromSeconds(10);

    static readonly ControlReply ProxyGaveUp = ControlReply.Fail(
        "Deskbar did not say whether the PC that owns this task took the command. It may have: check with `task show` before repeating it.");

    // A hook that gets no word gets the empty answer a hook gets from a Deskbar that is not running (ControlArguments.HookReply):
    // whatever a hook prints may reach the session's context or be read as a decision.
    static async Task<ControlReply> Answered(string pipeName, bool hook, ControlReply reply)
    {
        if (reply.ExitCode != ControlReply.Pending) return reply;
        var gaveUp = hook ? new ControlReply(ControlReply.Ok, "") : ProxyGaveUp;
        var words = reply.Output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 1) return gaveUp;
        var budget = Left(reply) ?? TimeSpan.FromSeconds(30);
        var deadline = DateTime.UtcNow + budget + ProxyGrace;
        // However often the server says there is more time, never past this: a server that kept saying Pending would
        // otherwise hold the caller for ever. A held call confirmed late needs a few seconds more than its first budget.
        var cap = deadline + ProxyStretch;
        IReadOnlyList<string> poll = [ControlArguments.ProxyWaitVerb, words[0]];
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(ProxyPoll).ConfigureAwait(false);
            var answer = await SendAsync(pipeName, poll, HookConnectTimeout, HookReplyTimeout).ConfigureAwait(false);
            if (answer.ExitCode == Core.Remote.HostedCalls.Answered)
                return ControlWire.DecodeReply(answer.Output).Match(decoded => decoded, _ => gaveUp);
            if (answer.ExitCode == ControlReply.Pending && Left(answer) is { } left && DateTime.UtcNow + left + ProxyGrace > deadline)
                deadline = new DateTime(Math.Min((DateTime.UtcNow + left + ProxyGrace).Ticks, cap.Ticks), DateTimeKind.Utc);
        }
        return gaveUp;
    }

    // The time a Pending answer says is left, or null when it says none that reads.
    static TimeSpan? Left(ControlReply pending)
    {
        var words = pending.Output.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 1 && long.TryParse(words[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ms)
            ? TimeSpan.FromMilliseconds(Math.Clamp(ms, 0, 600_000))
            : null;
    }

    // claude-wait's road (see WaiterPatience): the ordinary waits, and "not running" asked again until `patience` runs out.
    // The last answer is the one returned, so a Deskbar down for the whole minute still ends in "not running", which the
    // script turns into no waiter, as before.
    // Every ask carries `--asked`, the moment of the FIRST one, so Deskbar can refuse an ask that arrives after a newer
    // waiter registered (CommentInbox.Register; review of the branch: a late retry from a process that has since ended
    // would otherwise take the inbox from the resumed session's live waiter). An older Deskbar skips the option it does
    // not know (ControlArguments.HookOptions) and registers as before.
    //
    // It also carries `--claude <pid>:<started>`, the Claude process above this client (task adccefa9, ClaudeProcess.Above:
    // this client, the waiter script's cmd, Git Bash twice, then the session's claude.exe), so Deskbar can retire the
    // waiter once that process is gone (CommentInbox.Orphans). Read here, because only this end of the pipe is in that
    // process tree. Left off when no Claude is found, and an older Deskbar skips it as it skips any option it does not know.
    static async Task<ControlReply> RegisterWaiterAsync(string pipeName, IReadOnlyList<string> args, IProcessTree tree, TimeSpan patience)
    {
        IReadOnlyList<string> forwarded = [.. args, "--asked", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture),
            .. Core.Tasks.ClaudeProcess.Above(tree, Environment.ProcessId)
                .Map(claude => (IReadOnlyList<string>)["--claude", claude.Text])
                .GetValueOrDefault([])];
        var deadline = DateTime.UtcNow + patience;
        // Through Answered like any command: a registration that waits on a stalled UI thread past PipeHold is answered
        // Pending, and its answer is polled for (Deskbar-reports #110, #111).
        var reply = await Answered(pipeName, false, await SendAsync(pipeName, Stamped(forwarded), ConnectTimeout, ReplyTimeout).ConfigureAwait(false)).ConfigureAwait(false);
        while (reply.ExitCode == ControlReply.NotRunning && DateTime.UtcNow + WaiterRetryInterval < deadline)
        {
            await Task.Delay(WaiterRetryInterval).ConfigureAwait(false);
            reply = await Answered(pipeName, false, await SendAsync(pipeName, Stamped(forwarded), ConnectTimeout, ReplyTimeout).ConfigureAwait(false)).ConfigureAwait(false);
        }
        return reply;
    }

    // A PostToolUse hook's road (see ToolHookPatience): the ordinary connect wait and the hooks' reply wait, asked again
    // while the pipe is busy until `patience` runs out. A hook that still gets no answer ends as any hook does: "not
    // running", which ControlArguments.HookReply turns into an empty answer for the session.
    static async Task<ControlReply> ToolRanHookAsync(string pipeName, IReadOnlyList<string> args, TimeSpan patience)
    {
        var deadline = DateTime.UtcNow + patience;
        var reply = await Answered(pipeName, true, await SendAsync(pipeName, args, ConnectTimeout, HookReplyTimeout).ConfigureAwait(false)).ConfigureAwait(false);
        // Up once a try found the pipe busy; from then on a missing pipe is asked again as well.
        var up = IsBusy(reply);
        while ((IsBusy(reply) || (up && reply.ExitCode == ControlReply.NotRunning)) && DateTime.UtcNow + ToolHookRetryInterval < deadline)
        {
            await Task.Delay(ToolHookRetryInterval).ConfigureAwait(false);
            reply = await Answered(pipeName, true, await SendAsync(pipeName, args, ConnectTimeout, HookReplyTimeout).ConfigureAwait(false)).ConfigureAwait(false);
            up = up || IsBusy(reply);
        }
        return reply;
    }

    // The pipe was there but not free in time (Busy), as opposed to no pipe at all (NotRunning): both carry the exit code
    // NotRunning, and only the words tell them apart, NotRunning's being always the same.
    static bool IsBusy(ControlReply reply) => reply.ExitCode == ControlReply.NotRunning && reply != NotRunning;

    // EACH ATTEMPT SAYS WHEN IT WAS SENT (`--sent`, Deskbar task 2a40fdf5). This client stops listening ReplyTimeout after
    // it connects and exits with no waiter, but a Deskbar whose UI thread is stuck still handles the ask later and used to
    // register a waiter nobody runs: every comment then went into an inbox Deskbar believed was read. With the moment of
    // sending, Deskbar refuses an ask it reaches too late to answer in time (CommentInbox.Register). Stamped per attempt,
    // not once like --asked: a retry after "not running" is a fresh ask that can still be answered in time. An older
    // Deskbar skips the option, as it skips any it does not know.
    static IReadOnlyList<string> Stamped(IReadOnlyList<string> args) =>
        [.. args, "--sent", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture)];

    // "5 seconds", or "50 ms" for the short waits tests use, rather than "0 seconds".
    static string Wording(TimeSpan wait) =>
        wait.TotalSeconds >= 1 ? $"{wait.TotalSeconds:0} seconds" : $"{wait.TotalMilliseconds:0} ms";

    static readonly ControlReply NotRunning = new(ControlReply.NotRunning,
        "Deskbar is not running (nothing answered on its control pipe). Start it and try again.");

    // WHAT HELD IT, when the server says (PipeHolder, Deskbar-reports #110 and #111): the command at the front and since
    // when, or that the server's loop is stuck with no command at all. Without a note (an older Deskbar, off Windows) the
    // sentence is the one it always was.
    static ControlReply Busy(string pipeName, TimeSpan waited) => new(ControlReply.NotRunning,
        $"Deskbar is running, but its control pipe stayed busy for {Wording(waited)}. "
        + HolderOf(pipeName).Map(note => PipeHolder.Describe(note, DateTimeOffset.Now)).GetValueOrDefault("Another command held it, or Deskbar is stuck.")
        + " Nothing was sent; try again in a moment.");

    // The server's note on what holds its pipe, read from the shared-memory block it keeps (ControlPipeServer.Note). None
    // when there is no block or it does not read: the note is a diagnostic, and its absence changes nothing else.
    static Maybe<PipeHolder.Note> HolderOf(string pipeName)
    {
        if (!OperatingSystem.IsWindows()) return Maybe<PipeHolder.Note>.None;
        try
        {
            using var map = MemoryMappedFile.OpenExisting(PipeHolder.MapName(pipeName), MemoryMappedFileRights.Read);
            using var view = map.CreateViewAccessor(0, PipeHolder.Size, MemoryMappedFileAccess.Read);
            var bytes = new byte[PipeHolder.Size];
            view.ReadArray(0, bytes, 0, bytes.Length);
            var end = Array.IndexOf(bytes, (byte)0);
            return PipeHolder.Decode(Encoding.UTF8.GetString(bytes, 0, end < 0 ? bytes.Length : end));
        }
        catch (Exception e) when (e is FileNotFoundException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Maybe<PipeHolder.Note>.None;
        }
    }

    static readonly ControlReply ClosedWithoutReply = ControlReply.Fail(
        "Deskbar took the command but closed the connection without an answer, so it may have gone through: check with `task show` "
        + "(or `windows`, `workspaces`) before repeating it.");

    // One request, one reply. Every way of not getting an answer becomes a ControlReply rather than an
    // exception, so the caller has exactly one thing to print and one exit code to return. `replyTimeout`
    // defaults to ReplyTimeout.
    // `serverImage` and `ownImage` are seams for the tests of the permission verb's stricter check (PipeTrust's N1): how
    // the pipe's server process is read, and this client's own executable. Left null, the real ones.
    public static async Task<ControlReply> SendAsync(string pipeName, IReadOnlyList<string> args, TimeSpan connectTimeout, TimeSpan? replyTimeout = null,
        Func<SafeHandle, Result<string>>? serverImage = null, string? ownImage = null)
    {
        // Asked first, because .NET's ConnectAsync cannot tell "no such pipe" from "busy": on a name nobody serves
        // it retries until the timeout runs out (measured: 2 s every time, see PipeExistsAsync).
        if (!await PipeExistsAsync(pipeName).ConfigureAwait(false)) return NotRunning;

        // The client refuses a pipe of this name that is not this user's Deskbar, before it writes a byte, so a process
        // squatting on the name can neither hear the request nor answer in Deskbar's place (PipeTrust: the owner and the
        // mandatory label). Checked by hand rather than with PipeOptions.CurrentUserOnly, whose owner check failed a real
        // Deskbar (PR #423's CI) and knows nothing of labels (a Low-integrity squatter passed it).
        // Off Windows (the Linux host, design docs/superpowers/specs/2026-12-12-linux-session-host-design.md) the pipe is a Unix
        // domain socket and PipeOptions.CurrentUserOnly makes .NET refuse a server of another user at connect time, which
        // is the owner check there; Windows keeps the hand-made check below.
        await using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            OperatingSystem.IsWindows() ? PipeOptions.Asynchronous : PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync((int)connectTimeout.TotalMilliseconds).ConfigureAwait(false);
        }
        // The pipe exists (PipeExistsAsync said so) but was not free in time: Deskbar is running and busy with another
        // caller's command, or its UI thread is stuck. Said as that rather than "not running" (Deskbar-reports #43, where
        // a `start` was told twice that Deskbar was down while `workspaces` between the two answered normally). The exit
        // code stays NotRunning, because the hooks' silence and the comment waiter's retry key off it.
        catch (TimeoutException)
        {
            return Busy(pipeName, connectTimeout);
        }
        // An unexpected answer about the pipe is a refusal with a reason, never an unhandled exception: a hook's client
        // that threw died with exit 127 under Git Bash and said nothing in the session. Access denied is what a
        // non-elevated caller meets at an elevated Deskbar, whose pipe admits only elevated callers (ControlPipeServer),
        // so the message names that.
        catch (UnauthorizedAccessException e)
        {
            return ControlReply.Fail($"Could not connect to Deskbar's control pipe: {e.Message} Deskbar may be running as administrator; run this from an elevated prompt, or start Deskbar normally.");
        }
        catch (IOException e)
        {
            return ControlReply.Fail($"Could not connect to Deskbar's control pipe: {e.Message}");
        }

        // Reading the pipe's owner and label can fail too (security review M1). Whatever it throws is a refusal with its
        // reason, not a crash: this client is what every hook runs, and one that dies says nothing to anyone.
        Result trusted;
        try
        {
            trusted = OperatingSystem.IsWindows() ? PipeTrust.Check(pipe) : Result.Success();
        }
        catch (Exception e)
        {
            trusted = Result.Failure($"The control pipe's owner could not be read: {e.Message}");
        }
        if (trusted.IsFailure) return ControlReply.Fail(trusted.Error);

        // The permission hook's call must reach Deskbar itself, not merely a pipe of its name and user (PipeTrust's N1):
        // checked before a byte is written, since the request names the slot an answer would go into. A refusal is a
        // failure on stderr and nothing on stdout, so the hook script has no code and the terminal asks.
        if (ControlArguments.IsPermissionCall(args))
        {
            Result real;
            try
            {
                // Off Windows nothing reads the server's image yet, so the check fails closed and the terminal asks (the Linux
                // host brings its own reading, by the socket's peer credentials, in step 5 of its design).
                real = PipeTrust.CheckServerImage(
                    serverImage is not null ? serverImage(pipe.SafePipeHandle)
                    : OperatingSystem.IsWindows() ? PipeTrust.ServerImageOf(pipe.SafePipeHandle)
                    : Result.Failure<string>("the server's program is not read on this OS yet"),
                    ownImage ?? Environment.ProcessPath);
            }
            catch (Exception e)
            {
                real = Result.Failure($"The program serving Deskbar's control pipe could not be checked: {e.Message}");
            }
            if (real.IsFailure) return ControlReply.Fail(real.Error);
        }

        try
        {
            using var timeout = new CancellationTokenSource(replyTimeout ?? ReplyTimeout);
            var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            await using var writer = new StreamWriter(pipe, utf8, leaveOpen: true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, utf8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);

            await writer.WriteLineAsync(ControlWire.EncodeRequest(args).AsMemory(), timeout.Token).ConfigureAwait(false);
            var line = await reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            // END OF STREAM IS NOT A REPLY THAT COULD NOT BE READ (Deskbar-reports #68). Deskbar read the request and then
            // closed the connection without an answer, which happens AFTER the command ran (the server cancelled its own
            // write, or failed writing). "could not be read: empty message" made a session think its status line had not
            // been saved when it had, so this says the change may well have gone through and how to check.
            if (line is null) return ClosedWithoutReply;
            return ControlWire.DecodeReply(line).Match(
                reply => reply,
                error => ControlReply.Fail($"Deskbar sent a reply that could not be read: {error}"));
        }
        catch (OperationCanceledException)
        {
            return ControlReply.Fail($"Deskbar accepted the request but did not answer within {Wording(replyTimeout ?? ReplyTimeout)}.");
        }
        catch (IOException e)
        {
            return ControlReply.Fail($"The connection to Deskbar broke: {e.Message}");
        }
    }

    // WHETHER ANYONE SERVES THE PIPE, answered in well under a millisecond when nobody does.
    //
    // Measured on 2026-11-22 (docs/superpowers/notes/2026-11-22-claude-hook-probes.md): ConnectAsync(2000) on a name
    // nobody serves came back after 1989 to 2006 ms, every time, because .NET keeps retrying until the timeout. Every
    // `ctl` with Deskbar down cost 2 s, and a Claude Code hook would put that in front of every prompt.
    // WaitNamedPipeW on the same missing name returned false with ERROR_FILE_NOT_FOUND in 0.02 to 0.05 ms.
    //
    // "Not found" is not trusted on the first ask, because a running Deskbar can briefly have no pipe at all:
    //
    //   * an OLDER running Deskbar. Up to this pull request the server made a new pipe instance after every reply, so
    //     between two replies there was a moment with no pipe. Measured against such an app with eight real clients at
    //     once: one answer every 20 ms or so, and the pipe missing for up to 16 ms of each, so in a crowd "missing" was
    //     the usual answer. This build's client still has to work against that server (the client can be newer).
    //   * this build's server making its instance again after a Disconnect that failed (ControlPipeServer.ServeOn),
    //     which it does at once, but not in zero time;
    //   * an update: the new copy starts while the old one's pipe is going, and takes the name a moment later.
    //
    // So a missing pipe is asked about again for PipeGap. Any other answer (the pipe exists, or it exists and is busy,
    // ERROR_SEM_TIMEOUT) means someone is there, and ConnectAsync takes over with the connect timeout.
    //
    // ASKED AGAIN AT ONCE, NOT ON A TIMER. The first version paused with Task.Delay(5), which Windows' 15.6 ms timer turns
    // into about 21 ms: the same period as the server's cycle, so a client could land in the gap on every ask, six in a
    // row, and give up. Measured: 18 of 800 real clients were told Deskbar was down, and every log written showed five
    // or six "missing" answers 21 ms apart. Task.Yield asks again as soon as the thread pool comes round (a WaitNamedPipeW on a
    // missing name takes a few microseconds), so no gap the length of the measured ones can hide between two asks, and
    // a client waiting holds no pool thread the server might need. The cost is one busy core for at most PipeGap while
    // Deskbar is down, against .NET's ConnectAsync, which spins for the whole 2 s.
    //
    // Declared CharSet.Unicode with the W name: without it the call would be marshalled as ANSI and could ask about a
    // different name, the trap CLAUDE.md records for FindWindowW.
    //
    // OFF WINDOWS there is no WaitNamedPipeW. .NET serves a pipe name there as a Unix domain socket, at the name itself when it
    // is a full path and at <temp>/CoreFxPipe_<name> otherwise, so the socket file is what is asked about (the Linux host
    // measures this in step 5 of its design; an absent file is not asked about again, since nothing there recreates it
    // between replies).
    static async Task<bool> PipeExistsAsync(string pipeName)
    {
        if (!OperatingSystem.IsWindows())
            return File.Exists(Path.IsPathRooted(pipeName) ? pipeName : Path.Combine(Path.GetTempPath(), "CoreFxPipe_" + pipeName));
        var path = $@"\\.\pipe\{pipeName}";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            // 1 ms, not 0: 0 means "the pipe's default wait". This only asks; it does not wait for a busy pipe.
            if (WaitNamedPipeW(path, 1) || Marshal.GetLastPInvokeError() != ErrorFileNotFound) return true;
            if (clock.Elapsed >= PipeGap) return false;
            await Task.Yield();
        }
    }

    const int ErrorFileNotFound = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool WaitNamedPipeW(string name, uint timeout);
}
