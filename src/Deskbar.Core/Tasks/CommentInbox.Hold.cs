using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE WAITER WAITS INSIDE ITS CLIENT (task 10b92dfd), not in a cmd loop that starts a ping.exe every 2 seconds.
//
// Until this, claude-wait-hook.cmd registered once and then polled the inbox itself, sleeping with `ping -n 3 127.0.0.1`
// between looks. Measured on 2026-12-05: 29 such waiters were running, one per idle session, so about 870 ping.exe
// processes were started every minute. Petre picked the client over a cmd loop woken by `waitfor` (option B on the task),
// knowing the price measured then: a waiting `Deskbar.exe ctl` holds about 32 MB of private memory (78 MB working set),
// against about 5 MB for the cmd loop.
//
// The control pipe is NOT held while waiting: it serves one client at a time (ControlPipeServer), so one waiting session
// would stall every other command and hook. The client asks once, as before (ControlClient.RegisterWaiterAsync), lets go
// of the pipe, and then only reads files and asks Windows about two processes.
//
// Hold is the old script's loop, the same files and the same claim, so Deskbar's side (Register, Retire, Orphans, Take,
// RestoreClaims) needed no change:
//
//   1. The session's gen file gone (Retire, Forget) or holding another number (a later turn's waiter registered): ENDED,
//      and the inbox is left to the newer waiter.
//   2. The inbox there: claimed by renaming it to <inbox>.<generation> (a rename only one waiter can win), read and
//      deleted: WOKE, with its bytes, which the client writes to stderr unchanged (as `type` did) before it exits.
//   3. The Claude process this waiter belongs to has gone (task adccefa9): ENDED. Deskbar's minute sweep also retires
//      such a waiter, but the client sees it first now, and without Deskbar running at all.
//   4. The running Deskbar has gone (an update, a restart, a Debug build stopped to be rebuilt): AWAY. A waiting client
//      keeps its own exe file open, so it would otherwise keep an old release from being cleaned up, and a worktree's
//      Debug Deskbar.exe from being rebuilt, for as long as the session stays idle (review of the branch: watching the
//      deskbar.cmd shim for a change missed the rebuild, whose exe keeps its path). On AWAY the script waits for Deskbar
//      to be back and starts the client again through the shim, now whichever exe started, with the same session and
//      generation (`--held`), and nothing is registered again. Which Deskbar runs is in DeskbarMarkName, below.
//
// Between looks it waits for a change to one of the session's own files (a FileSystemWatcher on "<session>.*", turned
// into an observable) or for `tick`, whichever comes first. The tick stays as the safety net: a watcher can drop events
// when its buffer overflows, and the two process checks have no event of their own. Each look is a few file reads and
// two OpenProcess calls, with no process started.
public sealed partial class CommentInbox
{
    /// <summary>How a waiter's hold ended.</summary>
    public enum HoldEnd
    {
        /// <summary>Nothing to hand over, and nothing more to wait for: the client exits quietly.</summary>
        Ended,

        /// <summary>A message was claimed: the client writes it to stderr, and the script wakes the session with it.</summary>
        Woke,

        /// <summary>The running Deskbar has gone: the client steps aside, and the script starts it again once Deskbar is
        /// back.</summary>
        Away,
    }

    /// <summary>The end of a hold, and the claimed message's bytes when it <see cref="HoldEnd.Woke"/> (empty otherwise).
    /// <paramref name="Why"/> names which look ended an <see cref="HoldEnd.Ended"/> hold, for the client's trace line
    /// (Deskbar task 9beb03dc, see WaiterHold.Run): empty for the other ends.</summary>
    public sealed record Held(HoldEnd End, byte[] Words, string Why = "");

    /// <summary>The longest a hold goes between two looks without any change to the session's files.</summary>
    public static readonly TimeSpan HoldTick = TimeSpan.FromSeconds(2);

    // THE RUNNING DESKBAR'S MARK, in the inbox folder: "<pid>:<started>" (ClaudeProcess's text, the same pid-and-start pair
    // for the same reason: a pid alone could name another process once Windows reuses it). Deskbar writes it as it starts
    // and keeps it OPEN, shared for reading only, for as long as it runs (MarkRunning). So:
    //   * a holding client reads it (shared, never in the way of Deskbar's own open) and asks Windows whether that process
    //     still runs (RunningDeskbar);
    //   * the waiter script, which cannot ask about a process, tries to append to it: that fails while Deskbar holds it
    //     open, and works once Deskbar has gone, crashed or not (Windows closes a dead process's files).
    // The waiter script names it too (ClaudeSkill.WaitScript), so the name must not change.
    public const string DeskbarMarkName = "deskbar.running";

    // The quiet ends, each saying which look ended it (Deskbar task 9beb03dc): on 2026-12-11 a waiter that had registered
    // went missing without a word, and nothing could tell which of these it was.
    static readonly Held NotTheSessions = new(HoldEnd.Ended, [], "the session's gen file names another waiter, or none (retired or replaced)");
    static readonly Held ClaudeGone = new(HoldEnd.Ended, [], "the session's Claude process or the waiter script has gone");
    static readonly Held Cancelled = new(HoldEnd.Ended, [], "cancelled");
    static readonly Held NotAName = new(HoldEnd.Ended, [], "the session id is not one the inbox takes");

    string DeskbarMarkPath => Path.Combine(folder, DeskbarMarkName);

    /// <summary>
    /// Waits as the session's waiter of <paramref name="generation"/> until a message arrives, a newer waiter takes over,
    /// the session's Claude process goes (<paramref name="claudeRuns"/>) or Deskbar does (<paramref name="deskbarRuns"/>).
    /// </summary>
    // `claudeRuns` and `deskbarRuns` are asked on every look; the client hands in the real checks, the tests their own.
    public async Task<Held> Hold(string sessionId, long generation, Func<bool> claudeRuns, Func<bool> deskbarRuns, TimeSpan tick,
        CancellationToken token = default)
    {
        if (Named(sessionId) is not { IsSuccess: true, Value: var name }) return NotAName;

        // Released once per change; a burst of changes only means a few extra looks, each of which is cheap. Never
        // disposed (review of the branch): a watcher's callback already running as the subscription goes (the claim's own
        // rename and delete raise events at exactly that moment) would release a disposed semaphore, and the exception on
        // the pool thread would end the process after the message was claimed but before it was written. Without
        // AvailableWaitHandle a SemaphoreSlim holds no handle, so leaving it to the collector costs nothing.
        var changed = new SemaphoreSlim(0);
        using var watching = Changes(name).Subscribe(_ => changed.Release());
        try
        {
            while (true)
            {
                if (Look(name, generation, claudeRuns, deskbarRuns) is { } end) return end;
                await changed.WaitAsync(tick, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return Cancelled;
        }
    }

    // One look, in the order the header gives. Null: nothing has happened yet, wait on. The gen file is read SHARED, as
    // Orphans reads it (its comment has the measurement): a plain read holds it against Register's write and Retire's
    // delete, and a hold looks on every change, so it would collide with exactly the write that set it off.
    // A session leaving this machine once its turn ends (CommentInbox.Leaving.cs, Deskbar-reports #140) is not woken here:
    // its inbox is left for the move, and only the process checks go on, so the leave act's End still ends this hold. The
    // hold is bounded (LeaveGrace), and the tick brings the next look once it is up, which claims as before.
    Held? Look(string name, long generation, Func<bool> claudeRuns, Func<bool> deskbarRuns) =>
        !SharedGenerationOf(GenPath(name)).Map(found => found == generation).GetValueOrDefault(false) ? NotTheSessions
        : !HeldForMove(name, generation, now()) && Claimed(name, generation) is { HasValue: true } words ? new Held(HoldEnd.Woke, words.Value)
        : !claudeRuns() ? ClaudeGone
        : !deskbarRuns() ? new Held(HoldEnd.Away, [])
        : null;

    static Maybe<long> SharedGenerationOf(string genPath) =>
        SharedRead(genPath).Bind(text => long.TryParse(text.Trim(), out var g) ? Maybe.From(g) : Maybe<long>.None);

    // The inbox taken the way the old script took it: renamed to <inbox>.<generation>, then read and deleted (the script's
    // `move /y` overwrote a claim left behind; see below why this does not). A rename that fails (Deskbar still
    // writing the file, which it opens without delete sharing) is tried again at the next look; a read that fails puts the
    // file back when nothing new has arrived meanwhile, so the words are never stranded under the claimed name. Once read,
    // the words are handed over whether the delete works or not, as the script's `type` was followed by a `del` whose
    // failure changed nothing (review of the branch: a failed delete counted as a failed claim, and the next claim's
    // rename then overwrote the unread words). An empty file is nothing to wake a session for: it goes, and the hold
    // goes on.
    //
    // A claim of this generation already there comes FIRST (second review of the branch): this waiter's own client
    // before a restart, killed after its claim and before its words were out, or a read that failed above while a newer
    // inbox had arrived. Moving the inbox over it would destroy those words, so they are handed over now, and the inbox
    // waits for the session's next waiter.
    Maybe<byte[]> Claimed(string name, long generation)
    {
        var inbox = InboxPath(name);
        var claimed = $"{inbox}.{generation}";
        if (!File.Exists(claimed))
        {
            if (!File.Exists(inbox)) return Maybe<byte[]>.None;
            if (Result.Try(() => File.Move(inbox, claimed, overwrite: false)).IsFailure) return Maybe<byte[]>.None;
        }
        return Result.Try(() => File.ReadAllBytes(claimed))
            .Tap(_ => Result.Try(() => File.Delete(claimed)))
            .TapError(_ => Result.Try(() => { if (!File.Exists(inbox)) File.Move(claimed, inbox); }))
            .Map(words => words.Length > 0 ? Maybe.From(words) : Maybe<byte[]>.None)
            .GetValueOrDefault(Maybe<byte[]>.None);
    }

    // Every change to one of the session's own files (its gen file, its inbox, its claims), and the watcher's own error
    // (an overflowed buffer), as one stream of ticks. A folder that cannot be watched gives no ticks, and the hold falls
    // back on its timer alone.
    IObservable<Unit> Changes(string name) =>
        Observable.Create<Unit>(observer =>
        {
            var watcher = Result.Try(() => new FileSystemWatcher(folder, name + ".*")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            });
            if (watcher.IsFailure) return Disposable.Empty;
            var w = watcher.Value;
            var subscription = Observable.Merge(
                    Observable.FromEventPattern<FileSystemEventHandler, FileSystemEventArgs>(h => w.Created += h, h => w.Created -= h).Select(_ => Unit.Default),
                    Observable.FromEventPattern<FileSystemEventHandler, FileSystemEventArgs>(h => w.Changed += h, h => w.Changed -= h).Select(_ => Unit.Default),
                    Observable.FromEventPattern<FileSystemEventHandler, FileSystemEventArgs>(h => w.Deleted += h, h => w.Deleted -= h).Select(_ => Unit.Default),
                    Observable.FromEventPattern<RenamedEventHandler, RenamedEventArgs>(h => w.Renamed += h, h => w.Renamed -= h).Select(_ => Unit.Default),
                    Observable.FromEventPattern<ErrorEventHandler, ErrorEventArgs>(h => w.Error += h, h => w.Error -= h).Select(_ => Unit.Default))
                .Subscribe(observer);
            // Raising only once every handler is on, so no change slips between the two; a failure here leaves the timer.
            Result.Try(() => w.EnableRaisingEvents = true);
            return new CompositeDisposable(subscription, w);
        });

    /// <summary>
    /// Puts claimed words back as the session's inbox, when no newer message is there, for a waiter that could not hand
    /// them over; true when they are back.
    /// </summary>
    // A newer inbox is left alone (CreateNew), and these words then stay lost: the same as a read that failed in Claimed,
    // and rarer still, since it needs both a failed write and a message that arrived in the same instant.
    public bool PutBack(string sessionId, byte[] words) =>
        Named(sessionId).Bind(name => Result.Try(() =>
        {
            using var file = new FileStream(InboxPath(name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(words);
        })).IsSuccess;

    /// <summary>The Deskbar that last marked itself running here (<see cref="DeskbarMarkName"/>), or none when no mark
    /// reads.</summary>
    public Maybe<ClaudeProcess> RunningDeskbar() => SharedRead(DeskbarMarkPath).Bind(ClaudeProcess.Parse);

    /// <summary>
    /// Marks <paramref name="self"/> as the running Deskbar and keeps the mark open until the returned handle is
    /// disposed (or the process ends). Keep the handle referenced: a collected one closes the mark.
    /// </summary>
    // Tried until it opens (review of the branch: a mark given up on left every waiter that had stepped aside waiting for a
    // Deskbar it could not see): a waiter script's append can hold the file for an instant, and the copy of Deskbar before
    // this one holds it until it exits; Deskbar's open, which allows readers only, fails while a writer has it. Every
    // tenth failure is told to `trace`, with its reason. Ends only when `token` is cancelled.
    public async Task<IDisposable> MarkRunning(ClaudeProcess self, Action<string> trace, CancellationToken token = default)
    {
        for (var tries = 1; ; tries++)
        {
            var opened = Result.Try(() =>
            {
                Directory.CreateDirectory(folder);
                var stream = new FileStream(DeskbarMarkPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                var text = System.Text.Encoding.ASCII.GetBytes(self.Text);
                stream.Write(text);
                stream.Flush();
                return (IDisposable)stream;
            });
            if (opened.IsSuccess) return opened.Value;
            if (tries % 10 == 0) trace($"comment waiters: the running mark is not written yet ({tries} tries): {opened.Error}");
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, 100 * tries)), token).ConfigureAwait(false);
        }
    }
}
