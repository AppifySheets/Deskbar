using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting.Control;

// `claude-hold`: THE COMMENT WAITER WAITS IN THIS PROCESS (task 10b92dfd). CommentInbox.Hold has the why and the loop; this
// is the client's half, shared by the GUI exe's `ctl` (ControlCommandLine) and the Store build's console client
// (ControlConsole), because the deskbar.cmd shim points at either.
//
//   claude-hold --inbox <folder> ...the claude-wait arguments...
//       registers the waiter by sending them as a `claude-wait` (the hook's JSON on stdin, ControlClient.RegisterWaiterAsync
//       with its minute of patience), then waits on the answer's session and generation.
//   claude-hold --inbox <folder> --held <session id> <generation> ...
//       waits on a waiter registered earlier, without asking Deskbar anything: the script's restart after AWAY.
//
// A verb of its own, never sent to Deskbar, rather than options on claude-wait (review of the branch): an older Deskbar
// behind the shim refuses it, so the script exits 0 and the session has no waiter, which Deskbar knows how to deal with.
// Options on claude-wait would have been skipped by an older parser, which registered and returned, leaving a waiter on
// the books that nobody ran.
//
// What it prints, and its exit code, is the script's whole protocol (ClaudeSkill.WaitScript). The codes sit above every
// code a reply carries (ControlReply's 0 to 3), so nothing else can pass for one:
//
//   "<session id> <generation>" on stdout as soon as the waiter is known, before the wait, so a script whose client was
//   killed can start another (ClaudeSkill.WaitScript), then:
//   10 (Woke), the claimed message's bytes on stderr, unchanged: wake the session with them. When they cannot be written
//      they go back to the inbox, and the end is 0.
//   11 (Away): Deskbar has gone; once it is back, start again through the shim with --held.
//   0 for everything else: a newer waiter, the session, its Claude process or the script gone, Deskbar not running for
//      the whole minute, a refusal, an answer that does not read (with nothing on stdout when no waiter was known).
//
// The folder comes from the script (%~dp0claude-inbox), where cmd fills in the script's own folder in whatever letters it
// has, for the reason ClaudeSkill.WriteHookScript gives.
public static class WaiterHold
{
    public const string Verb = "claude-hold";
    public const string InboxOption = "--inbox";
    public const string HeldOption = "--held";

    /// <summary>The exit code that tells the script to wake the session with what is on stderr.</summary>
    public const int Woke = 10;

    /// <summary>The exit code that tells the script Deskbar has gone: wait for it, then start the client again.</summary>
    public const int Away = 11;

    /// <summary>A waiter's hold: the inbox folder, the waiter when it was registered earlier (--held), and the claude-wait
    /// arguments for a registration.</summary>
    public sealed record Request(string Folder, Maybe<(string SessionId, long Generation)> Held, IReadOnlyList<string> Rest);

    /// <summary>A claude-hold with its inbox folder, or none for anything else (which then runs as it always did).</summary>
    public static Maybe<Request> Wants(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || !args[0].Equals(Verb, StringComparison.OrdinalIgnoreCase)) return Maybe<Request>.None;
        var inbox = IndexOf(args, InboxOption);
        if (inbox < 0 || inbox + 1 >= args.Count) return Maybe<Request>.None;
        var held = IndexOf(args, HeldOption);
        var waiter = held >= 0 && held + 2 < args.Count
                     && long.TryParse(args[held + 2], NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            ? Maybe.From((args[held + 1], generation))
            : Maybe<(string, long)>.None;
        // The verb becomes claude-wait, and the options and their values come out wherever they stood; the rest keeps its
        // order.
        var taken = new HashSet<int> { 0, inbox, inbox + 1 };
        if (held >= 0) Enumerable.Range(held, Math.Min(3, args.Count - held)).ToList().ForEach(i => taken.Add(i));
        return new Request(args[inbox + 1], waiter,
            [ControlArguments.ClaudeWaitVerb, .. args.Where((_, i) => !taken.Contains(i))]);
    }

    static int IndexOf(IReadOnlyList<string> args, string option) =>
        args.Select((arg, i) => (Arg: arg, Index: i))
            .Where(p => p.Arg.Equals(option, StringComparison.OrdinalIgnoreCase))
            .Select(p => p.Index)
            .DefaultIfEmpty(-1)
            .First();

    /// <summary>
    /// Registers (unless the request is --held), waits, writes what the script reads and returns its exit code.
    /// </summary>
    // `register` sends the claude-wait and returns the reply, shaped as for any hook. `claudeRuns`, `deskbarRuns` and `tick`
    // are seams for the tests; left null, the real checks: the Claude process above this one (ClaudeProcess.Above, the same
    // walk the registration makes), and the Deskbar that marked itself running in the inbox folder.
    //
    // `trace` (Deskbar task 9beb03dc) gets one line per end: a registration that was refused, and how the hold ended and
    // why. On 2026-12-11 a session's waiter registered with a Deskbar that had just updated itself and then went missing:
    // the watch's nudge, the stalled ask and the manager's comment all went into an inbox nobody read for an hour, and no
    // log said whether the client ended quietly, stepped aside or never held at all. The GUI exe's `ctl` passes
    // ClickTrace.Write (so the line lands in the same trace log, only while tracing is on); the Store console passes none.
    // `tree` reads the machine's processes (IProcessTree: ProcessTree in Deskbar.Windows on Windows; the Linux host brings its
    // own), handed in since this client moved to Deskbar.Hosting (design docs/superpowers/specs/2026-12-12-linux-session-host-
    // design.md, step 2).
    public static int Run(Request request, Func<IReadOnlyList<string>, ControlReply> register, Func<Stream> stdout, Func<Stream> stderr,
        IProcessTree tree, Func<bool>? claudeRuns = null, Func<bool>? deskbarRuns = null, TimeSpan? tick = null, Action<string>? trace = null)
    {
        var waiter = request.Held.HasValue ? request.Held : Registered(register(request.Rest), trace);
        if (waiter.HasNoValue) return 0;
        var (sessionId, generation) = waiter.Value;

        // The waiter goes to stdout FIRST, before the wait (second review of the branch): a client killed while it waits (a
        // Store update closing the package's processes, Task Manager) then leaves the script what it needs to start a new
        // one, which it does for any end but a quiet one (ClaudeSkill.WaitScript). Away then exits with nothing more to say.
        Written(stdout, System.Text.Encoding.ASCII.GetBytes($"{sessionId} {generation.ToString(CultureInfo.InvariantCulture)}\n"));

        var inbox = new CommentInbox(request.Folder, () => DateTimeOffset.UtcNow);
        // Which of the two process checks said no, for the trace line: the hold itself only knows that one did.
        var gone = "";
        var runs = claudeRuns ?? Both(Named(ClaudeRuns(tree), () => gone = "its Claude process"), Named(ScriptRuns(tree), () => gone = "its waiter script"));
        var deskbar = deskbarRuns ?? (() => DeskbarRuns(inbox, tree));
        TrimMemory();
        // Again every minute for as long as the hold lasts (TrimMemory has why), on a pool thread beside the hold's own.
        using var trims = Observable.Interval(TrimEvery, TaskPoolScheduler.Default).Subscribe(_ => TrimMemory());

        var held = Task.Run(() => inbox.Hold(sessionId, generation, runs, deskbar, tick ?? CommentInbox.HoldTick))
            .GetAwaiter().GetResult();

        // Words that cannot be written go back to the inbox, and the session is not woken with nothing: the claim already
        // deleted them, so a write that failed would otherwise lose them.
        var code = held.End switch
        {
            CommentInbox.HoldEnd.Woke => Written(stderr, held.Words) ? Woke : PutBack(inbox, sessionId, held.Words),
            CommentInbox.HoldEnd.Away => Away,
            _ => 0,
        };
        trace?.Invoke($"claude-hold {sessionId} waiter {generation.ToString(CultureInfo.InvariantCulture)}"
                      + (request.Held.HasValue ? " (held again)" : "")
                      + $": {EndWords(held, code, gone)}, exit {code.ToString(CultureInfo.InvariantCulture)}");
        return code;
    }

    // The trace line's account of an end (Run's `trace`). Never the claimed words themselves: they are the user's comment.
    static string EndWords(CommentInbox.Held held, int code, string gone) => held.End switch
    {
        CommentInbox.HoldEnd.Woke when code == Woke => $"woke the session with {held.Words.Length} bytes",
        CommentInbox.HoldEnd.Woke => "claimed a message but could not write it, so it went back to the inbox",
        CommentInbox.HoldEnd.Away => "Deskbar went away, stepping aside until it is back",
        _ when gone.Length > 0 && held.Why.StartsWith("the session's Claude process", StringComparison.Ordinal) => $"ended, {gone} has gone",
        _ => $"ended, {held.Why}",
    };

    // A check that also says, once, that it was the one to answer no.
    static Func<bool> Named(Func<bool> check, Action said) => () =>
    {
        var runs = check();
        if (!runs) said();
        return runs;
    };

    static int PutBack(CommentInbox inbox, string sessionId, byte[] words)
    {
        inbox.PutBack(sessionId, words);
        return 0;
    }

    static Func<bool> Both(Func<bool> first, Func<bool> second) => () => first() && second();

    // The registration's answer, "<session id> <generation>" (RemoteControl.ClaudeWait); none for anything else.
    // A refusal, or an answer that does not read, is traced (Run's `trace`) with the first line of what Deskbar said.
    static Maybe<(string SessionId, long Generation)> Registered(ControlReply reply, Action<string>? trace)
    {
        var waiter = reply.ExitCode == ControlReply.Ok
                     && reply.Output.Split((char[])[' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries) is [var session, var number]
                     && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            ? Maybe.From((session, generation))
            : Maybe<(string, long)>.None;
        if (waiter.HasNoValue)
            trace?.Invoke($"claude-hold: not registered, Deskbar answered {reply.ExitCode.ToString(CultureInfo.InvariantCulture)}: "
                          + FirstLine(reply.Output));
        return waiter;
    }

    static string FirstLine(string text) => text.Split('\n', 2)[0].Trim() switch
    {
        { Length: > 160 } line => line[..160] + "...",
        var line => line,
    };

    // Whether the session's Claude process still runs. A waiter with none found above it (an older Claude Code, a hand-run
    // claude-hold) is held as the script held it: until a newer waiter or Deskbar's retire ends it.
    static Func<bool> ClaudeRuns(IProcessTree tree)
    {
        var claude = ClaudeProcess.Above(tree, Environment.ProcessId);
        return () => claude.Map(process => process.RunsIn(tree)).GetValueOrDefault(true);
    }

    // Whether the Deskbar marked as running still runs, read again at every look, since a Deskbar that started meanwhile
    // writes its own mark. No mark that reads (a folder Deskbar could not write): it counts as running, and the client
    // holds as the script did, never stepping aside.
    static bool DeskbarRuns(CommentInbox inbox, IProcessTree tree) =>
        inbox.RunningDeskbar().Map(deskbar => deskbar.RunsIn(tree)).GetValueOrDefault(true);

    // Whether the script that started this client still runs: its process, the cmd that runs the script and `call`s the
    // shim, is this one's parent. Claude Code kills the script when the hook's month is up, and TerminateProcess leaves
    // its children running (second review of the branch), so an orphaned client would claim the next message for a script
    // that can no longer pass it on. A parent that cannot be read (the Store build's alias may start the client through
    // a launcher of its own) counts as running, and the Claude process check still ends the wait in time.
    static Func<bool> ScriptRuns(IProcessTree tree)
    {
        var script = tree.Of(Environment.ProcessId)
            .Bind(self => tree.Of(self.ParentProcessId))
            .Bind(parent => parent.Started is { } started
                ? Maybe.From(new ClaudeProcess(parent.ProcessId, started.ToUnixTimeMilliseconds()))
                : Maybe<ClaudeProcess>.None);
        return () => script.Map(process => process.RunsIn(tree)).GetValueOrDefault(true);
    }

    static bool Written(Func<Stream> stream, byte[] bytes) =>
        Result.Try(() =>
        {
            using var output = stream();
            output.Write(bytes);
            output.Flush();
        }).IsSuccess;

    /// <summary>How often a holding client gives its memory back again (see <see cref="TrimMemory"/>).</summary>
    public static readonly TimeSpan TrimEvery = TimeSpan.FromMinutes(1);

    // The hold is long and idle, so what starting the client took (the runtime's start-up, the registration's pipe and
    // JSON) is given back first, and then again every TrimEvery while it holds: an AGGRESSIVE full collection, then the
    // working set handed to Windows, which pages back in only what the loop touches.
    //
    // Why aggressive, and why again (task 46e9b000, measured on 2026-12-08 against the installed 2.6.185): a plain
    // GC.Collect frees the objects but keeps the memory they took COMMITTED for the next allocations, so a client that had
    // just registered sat at about 34 MB private, and every look (a few file reads, two process reads, the watcher's
    // events) then allocated until the collector's gen0 budget was committed too: 50 MB private an hour later, steady, for
    // each of about twenty idle sessions. Nudged with file changes so it looked many times a second, the same client
    // reached that 45 to 50 MB within 15 seconds and stayed there, which is the budget, not a leak. GCCollectionMode.
    // Aggressive decommits what the heap no longer uses (the DOTNET_GC environment knobs, conserve memory and gen0 size
    // among them, changed nothing measured). Measured with this change, a published single-file build side by side with
    // 2.6.185 for five minutes at the real 2-second tick: this one stayed at 26.4 to 26.9 MB private and about 6 MB working
    // set, flat, while 2.6.185 climbed from 29.0 to 30.2 MB private with a 33 MB working set, on its way to the 50; nudged,
    // each minute's trim took it from 45 back to 27. What is left, about 27 MB, is the single-file exe's own floor: the
    // compressed bundle's assemblies, unpacked into private memory (the same build published uncompressed held 9 to 11 MB).
    // A full collection of a heap this small, once a minute, costs well under a millisecond.
    static void TrimMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        // Handing the working set back is a Windows call; elsewhere the collection alone is what this does (the Linux host's
        // waiters are measured in step 5 of the Linux host design).
        if (!OperatingSystem.IsWindows()) return;
        using var self = Process.GetCurrentProcess();
        SetProcessWorkingSetSize(self.Handle, -1, -1);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);
}
