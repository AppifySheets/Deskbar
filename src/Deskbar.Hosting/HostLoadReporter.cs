using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Hosting;

// THE SERVER TELLS ITS CLIENT HOW LOADED IT IS (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Host
// info and the load report (PR 2)"). Beside RemoteHosting, and like it free of Windows, so the Linux host (step 5) sends the
// same report from its own readings.
//
// A HostLoad goes to the connected client:
//   * every 15 s (Every), CPU and disk averaged over the readings since the last report (HostLoadReport.Of);
//   * at once when the busy verdict turns on or off, so the client's bar and placement do not wait out the interval to learn
//     the server is busy (checked once a second, the rate the verdict itself is computed at);
//   * at once when a client connects, so a fresh connection does not show the server unreachable for 15 s.
// Only to a client that listed LinkFeatures.HostLoad: an older client would skip an unknown message anyway, but there is no
// reason to send one.
//
// Everything about the machine comes in through the constructor, so this class reads nothing itself: the readings, the
// Claude count (ClaudeProcessList.Now on a real host), the cap and the busy verdict (ClaudeSessions.BusyHold in the app).
//
// Threads: the readings arrive on their source's thread and are only appended under `gate`. Every trigger is moved onto
// the scheduler (the pool by default) before it does any work, because IRemoteLink.Changed fires with the link's locks
// held and must be left at once. Reports are serialised by Rx (one subscriber, triggers merged), and the send itself runs
// on the pool; a failed send is traced and the next report replaces it.
public sealed class HostLoadReporter : IDisposable
{
    /// <summary>How often a report goes while a client is connected.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(15);

    // How often the busy verdict is looked at for a change: the hold itself moves at most once a second.
    static readonly TimeSpan BusyLook = TimeSpan.FromSeconds(1);

    // A report of readings older than this is not sent: the source has stopped (counters gone), and a load from minutes ago
    // would pass for current. The client greys the server out by itself once its last report is older than
    // ServerLoadViews.Stale (45 s, timed by the client's own clock on arrival), so silence here reads as "no load report".
    static readonly TimeSpan Stale = TimeSpan.FromMinutes(1);

    // The most readings a report averages: a minute's worth at one a second. A bound regardless of anything else, so the
    // window cannot grow however long reports do not go.
    const int MostReadings = 60;

    readonly IRemoteLink link;
    readonly Func<ClaudeTally> claude;
    readonly Func<int> working;
    readonly Func<int> cap;
    readonly Func<Maybe<string>> busy;
    readonly Action<string> trace;
    readonly IScheduler scheduler;
    readonly CompositeDisposable subscriptions = new();
    readonly object gate = new();

    // The readings since the last report (under gate), and the newest one with when it came, which a report reuses when
    // nothing new has arrived since the one before (a busy change a moment after a report).
    ImmutableList<LoadReading> window = [];
    (LoadReading Reading, DateTimeOffset At)? newest;

    /// <param name="link">The link; reports go to its client (ToClient).</param>
    /// <param name="readings">This machine's readings, one a second (ILoadReadings.Readings).</param>
    /// <param name="claude">The Claude sessions and their memory now (ClaudeProcessList.Now).</param>
    /// <param name="working">How many Claude sessions are in a turn now, as the cap counts them (ClaudeRunning.Count).</param>
    /// <param name="cap">The session cap now (IHostSettings.ClaudeMaxSessions).</param>
    /// <param name="busy">The machine-busy verdict now, its reason while it holds.</param>
    /// <param name="trace">Where a failed send is said.</param>
    /// <param name="scheduler">The clock and the thread the work runs on; the pool by default, a test's virtual time in tests.</param>
    public HostLoadReporter(IRemoteLink link, IObservable<LoadReading> readings, Func<ClaudeTally> claude, Func<int> working,
        Func<int> cap, Func<Maybe<string>> busy, Action<string> trace, IScheduler? scheduler = null)
    {
        this.link = link;
        this.claude = claude;
        this.working = working;
        this.cap = cap;
        this.busy = busy;
        this.trace = trace;
        this.scheduler = scheduler ?? TaskPoolScheduler.Default;

        subscriptions.Add(readings.Subscribe(Read));

        var interval = Observable.Interval(Every, this.scheduler).Select(_ => Unit.Default);
        // On and off only, not the reason's words: a reason that names a changing number would otherwise send every second.
        var busyTurned = Observable.Interval(BusyLook, this.scheduler)
            .Select(_ => this.busy().HasValue)
            .DistinctUntilChanged()
            .Skip(1)
            .Select(_ => Unit.Default);
        // Off the link's notifying thread at once (IRemoteLink.Changed), then only the moment a client that takes the report
        // appears.
        var clientCame = link.Changed.StartWith(Unit.Default)
            .ObserveOn(this.scheduler)
            .Select(_ => Takes())
            .DistinctUntilChanged()
            .Where(takes => takes)
            .Select(_ => Unit.Default);

        // No hop of its own: every source already runs on the scheduler, and Merge hands them on one at a time.
        subscriptions.Add(interval.Merge(busyTurned).Merge(clientCame)
            .Subscribe(_ => Report(), e => trace($"host load: the report stream ended with an error and no longer reports: {e}")));
    }

    // Whether a client is connected and takes the report.
    bool Takes() => link.Server.State == LinkState.Connected && link.Server.PeerFeatures.Contains(LinkFeatures.HostLoad);

    // The newest reading is always kept (a client that connects gets a report from it at once), but the window collects
    // only while a client takes the reports: a PC that serves no client (Petre's own, which builds the reporter too) must not
    // gather a reading a second for ever. And never more than MostReadings, the oldest going first.
    void Read(LoadReading reading)
    {
        var collect = Takes();
        lock (gate)
        {
            newest = (reading, scheduler.Now);
            window = !collect ? []
                : window.Count >= MostReadings ? window.RemoveAt(0).Add(reading)
                : window.Add(reading);
        }
    }

    // One report, if a client takes it and a recent reading exists. The window starts over only once its report is built,
    // so a report that is not sent (no client) does not lose readings the next one would average.
    void Report()
    {
        if (!Takes()) return;
        IReadOnlyList<LoadReading> readings;
        lock (gate)
        {
            if (newest is not { } last || scheduler.Now - last.At > Stale) return;
            readings = window.IsEmpty ? [last.Reading] : window;
            window = [];
        }
        // Outside the lock: counting Claude's processes reads every one of them, which takes a few milliseconds.
        if (HostLoadReport.Of(readings, claude(), working(), cap(), busy(), scheduler.Now).TryGetValue(out var load)) _ = Send(load);
    }

    async Task Send(HostLoad load)
    {
        var sent = await link.ToClient(load).ConfigureAwait(false);
        if (sent.IsFailure) trace($"host load: report not sent: {sent.Error}");
    }

    public void Dispose() => subscriptions.Dispose();
}
