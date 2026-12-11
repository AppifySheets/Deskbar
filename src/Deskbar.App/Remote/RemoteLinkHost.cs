using System.Net;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Remote;

namespace Deskbar.App.Remote;

// THE APP'S HOST FOR THE REMOTE LINK (docs/superpowers/specs/2026-12-07-remote-sessions-design.md, plan
// docs/superpowers/plans/2026-12-07-remote-sessions-link.md task 7). Core has the two ends of the link (LinkServer,
// LinkClient) and knows nothing about the app's settings; this class is the glue that runs them from the settings:
//
//   * The server end runs while AppState.RemoteServer is on, on RemoteListenAddress (the Tailscale or first private
//     address when null) and RemotePort (LinkEndpoint.DefaultPort when null). Any change to those three disposes the
//     running server, which frees its port and certificate, and starts a new one. Changes are applied strictly one
//     after another (Concat of async work, plus the `applying` lock that DisposeAsync also takes), so two quick changes
//     cannot leave two servers on one port.
//   * The client end is one LinkClient for the life of the app. It dials the stored pairing by itself when it is
//     built, so this class never dials; it only forwards Pair and Unpair.
//   * Every 30 s (RetryEvery) a check runs while something is wanted of it: when the server could not start (the
//     chosen address is not on this machine, Tailscale is not up, the port is taken, a secret file was locked); when no
//     address is chosen and the server sits on a LAN address because Tailscale was not up yet (it moves to Tailscale's
//     address as soon as one appears, so a pairing made afterwards stores an endpoint that survives a restart); and when
//     the client could not be built because the stored pairing could not be read. An address the person CHOSE is never
//     moved. Each check stops when the settings change or the host is disposed.
//
// Reading a secret can throw (DpapiSecretStore lets a sharing violation propagate instead of reading it as "nothing
// there"): every such throw lands in a catch here, shows as a Problem and is tried again at the next check.
//
// Threads: the settings stream is read where StateChanged fires, the work runs on the pool, and the statuses are
// published from pool threads, one notification at a time (Changed is a synchronized subject); Manage observes
// `Changed` and hops to its dispatcher.
public sealed class RemoteLinkHost : IRemoteLink, IAsyncDisposable
{
    // How long to wait before looking again: after a start that failed, and between checks that Tailscale has come up.
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(30);

    // The three settings that decide the server. A record, so DistinctUntilChanged compares by value.
    sealed record Settings(bool Server, string? Address, int? Port);

    // One thing to apply: the settings, and whether it is the timed check (see the class comment). A check does nothing
    // when the settings have moved on since (the change has its own entry).
    sealed record Change(Settings Settings, bool IsRetry);

    // A server that is up, the address it is bound to (for the endpoint the other PC dials), and the subscription that
    // copies its status into ours.
    sealed record Running(LinkServer Server, IPAddress Address, IDisposable Watch);

    readonly WorkspaceManager manager;
    readonly ISecretStore secrets;
    readonly LinkIdentity identity;
    readonly IScheduler scheduler;
    readonly Func<IReadOnlyList<IPAddress>> addressesOnThisMachine;
    readonly Func<IPAddress, IPAddress> bindAs;
    readonly Action<string> trace;

    // Serialises applying a change against another and against disposal.
    readonly SemaphoreSlim applying = new(1, 1);
    readonly SerialDisposable retryTimer = new();
    readonly SerialDisposable clientRetryTimer = new();
    readonly Subject<Change> retries = new();
    // Synchronized: the Apply thread and both status threads publish, and Rx allows one OnNext at a time.
    readonly ISubject<Unit> changed = Subject.Synchronize(new Subject<Unit>());
    readonly IDisposable pipeline;

    // App messages from either end, the host's own streams so a subscriber keeps hearing across a server rebuilt by a
    // settings change or a client rebuilt after a failed start. Synchronized: an old and a new end may overlap.
    readonly ISubject<LinkMessage> fromClient = Subject.Synchronize(new Subject<LinkMessage>());
    readonly ISubject<LinkMessage> fromServer = Subject.Synchronize(new Subject<LinkMessage>());

    // The client, built by StartClient (guarded by clientGate); null while its stored pairing cannot be read.
    readonly object clientGate = new();
    LinkClient? client;
    readonly SerialDisposable clientWatch = new();

    // Written only while holding `applying` (running, applied) or from a status event; read from anywhere.
    volatile Running? running;
    volatile Settings? applied;
    volatile LinkStatus serverState = new(LinkState.Off);
    volatile LinkStatus clientState = new(LinkState.NotPaired);

    // The last pairing attempt's outcome, separate from the client's own status. Guarded by pairGate.
    readonly object pairGate = new();
    Maybe<PairAttempt> lastPair = Maybe<PairAttempt>.None;
    int disposed;

    // The optional parameters are for tests (a virtual-time clock, a fixed set of addresses, a translation to an address
    // that can really be bound, a trace sink); the app leaves them all out and traces through ClickTrace.
    public RemoteLinkHost(WorkspaceManager manager, ISecretStore secrets, string appVersion,
        IScheduler? scheduler = null, Func<IReadOnlyList<IPAddress>>? addressesOnThisMachine = null,
        Func<IPAddress, IPAddress>? bindAs = null, Action<string>? trace = null)
    {
        this.manager = manager;
        this.secrets = secrets;
        this.scheduler = scheduler ?? TaskPoolScheduler.Default;
        this.addressesOnThisMachine = addressesOnThisMachine ?? (() => ListenAddresses.OnThisMachine().Select(f => f.Item2).ToList());
        this.bindAs = bindAs ?? (a => a);
        this.trace = trace ?? ClickTrace.Write;
        // Made before anything subscribes: MachineId() persists the first time, which pulses StateChanged.
        // This build can host sessions for a client (RemoteHosting, step 3). Only the server's Welcome is read for it; a
        // start the server's settings do not allow is refused with the reason, which says more than a missing feature would.
        // It also runs a hosted session's calls for its own tasks (HostedCallRunner, step 4): the server reads that from
        // the client's Hello before it proxies anything, and answers the session itself for a client without it. And it
        // keeps the outbox (part B): the server queues for it while it is away, and both sides read it from the other. And
        // it carries a hosted session's permission questions both ways (HostedQuestionRelay on the server, HostedQuestionMirror
        // on the client; plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md).
        identity = new LinkIdentity(manager.MachineId(), Environment.MachineName, appVersion)
            { Features = [LinkFeatures.HostedStart, LinkFeatures.HostedProxy, LinkFeatures.HostedOutbox, LinkFeatures.HostedPermission] };

        StartClient();

        // The settings now, and again on every state change, reduced to the three that matter. Each distinct value is
        // one unit of async work, run one after another (Concat) on the pool, never on the thread that pulsed. Apply
        // cannot throw, but if the stream ever ended with an error the settings would stop applying silently, so the
        // error is traced.
        var fromSettings = manager.StateChanged
            .StartWith(Unit.Default)
            .Select(_ => ReadSettings())
            .DistinctUntilChanged()
            .Select(s => new Change(s, false));
        pipeline = fromSettings.Merge(retries)
            .Select(change => Observable.FromAsync(() => Task.Run(() => Apply(change))))
            .Concat()
            .Subscribe(_ => { }, e => this.trace($"remote link: the settings stream ended with an error and no longer applies changes: {e}"));
    }

    public LinkStatus Server => serverState;
    public LinkStatus Client => clientState;

    // Either side, or LastPair, changed. The values are read from the properties, so a subscriber redraws from current ones.
    // On pool threads, one at a time; see IRemoteLink.Changed.
    public IObservable<Unit> Changed => changed.AsObservable();

    public Maybe<PairAttempt> LastPair
    {
        get { lock (pairGate) return lastPair; }
    }

    Settings ReadSettings() =>
        new(manager.State.RemoteServer, manager.State.RemoteListenAddress, manager.State.RemotePort);

    // ---- the client side ----

    // Builds the one LinkClient, which dials its stored pairing from its own constructor. Reading that pairing can throw
    // (a file another program holds, see DpapiSecretStore.Load): then there is no client yet, the status says why, and
    // the build is tried again in 30 s, so the app starts all the same and the link heals itself.
    //
    // Only the building and the field are under clientGate. Subscribing (which replays the status at once) and
    // publishing are outside it, so a Changed subscriber never runs while the gate is held.
    void StartClient()
    {
        LinkClient? made = null;
        Exception? failed = null;
        lock (clientGate)
        {
            if (Volatile.Read(ref disposed) == 1 || client is not null) return;
            try
            {
                made = new LinkClient(identity, secrets, LinkTimings.Default);
                client = made;
            }
            catch (Exception e)
            {
                failed = e;
            }
        }

        if (made is not null)
            // Replays the current status at once, so clientState is set from here on. A SerialDisposable, so a dispose
            // that came in meanwhile also ends this subscription.
            clientWatch.Disposable = new CompositeDisposable(
                made.Status.Subscribe(SetClient),
                made.Received.Subscribe(m => Forward(fromServer, m)));
        else if (failed is not null)
        {
            trace($"remote link: the client could not start: {failed.Message}");
            SetClient(new LinkStatus(LinkState.Problem, Problem: $"Could not read the stored pairing: {failed.Message}"));
            clientRetryTimer.Disposable = Observable.Timer(RetryEvery, scheduler).Subscribe(_ => StartClient());
        }
    }

    // The client when it exists, else the reason there is none.
    Result<LinkClient> ClientOrReason()
    {
        lock (clientGate)
            return client is { } c ? c : Result.Failure<LinkClient>(
                $"The link has not started: {clientState.Problem ?? "the stored pairing could not be read"}. It tries again every 30 seconds.");
    }

    // Starts pairing and returns at once; the outcome shows in LastPair (and Client, once paired). Parsing the address
    // fails here, in words; everything after is the attempt, so it is recorded however it ends.
    public Result BeginPair(string endpoint, string code)
    {
        var parsed = LinkEndpoint.Parse(endpoint);
        if (parsed.IsFailure) return Result.Failure(parsed.Error);
        var linkClient = ClientOrReason();
        if (linkClient.IsFailure) return Result.Failure(linkClient.Error);
        // Not awaited on purpose: PairAndRecord catches everything and reports through LastPair.
        _ = PairAndRecord(linkClient.Value, parsed.Value, code);
        return Result.Success();
    }

    async Task PairAndRecord(LinkClient linkClient, LinkEndpoint endpoint, string code)
    {
        PairAttempt attempt;
        try
        {
            var paired = await linkClient.Pair(endpoint, code).ConfigureAwait(false);
            attempt = new PairAttempt(endpoint.ToString(), paired.IsSuccess,
                paired.IsSuccess ? $"Paired with {paired.Value.ServerMachine}." : paired.Error, DateTimeOffset.UtcNow);
        }
        catch (Exception e)
        {
            // Pair is meant to return a Result; anything thrown is a bug, shown rather than lost on a pool thread.
            attempt = new PairAttempt(endpoint.ToString(), false, e.Message, DateTimeOffset.UtcNow);
        }
        lock (pairGate) lastPair = attempt;
        Publish();
    }

    public Result Unpair() =>
        ClientOrReason().Bind(c => c.Unpair());

    // ---- the server side ----

    // A fresh pairing code and where the other PC should dial: the address the server is bound to and its real port.
    public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() =>
        running is { } r
            ? Result.Success(Compose(r))
            : Result.Failure<(string, string, DateTimeOffset)>(manager.State.RemoteServer
                ? serverState.Problem is { } problem
                    ? $"The server is not running yet. {problem}"
                    // Status is still Off for a moment after the switch, while the server is brought up: say so, not "Off".
                    : "The server is starting. Try again in a moment."
                : "Turn on \"Run Claude sessions for another PC\" first, so this PC listens for the other one.");

    (string Code, string Endpoint, DateTimeOffset Until) Compose(Running r)
    {
        var (code, until) = r.Server.NewPairingCode(DateTimeOffset.UtcNow);
        // LinkEndpoint puts an IPv6 address in brackets, so the port stays readable.
        return (code, new LinkEndpoint(r.Address.ToString(), r.Server.Port).ToString(), until);
    }

    public Result Forget() =>
        running is { } r
            ? r.Server.Forget()
            : Result.Failure("No server is running on this PC, so there is nobody to forget.");

    // ---- applying settings ----

    // Never throws (the settings stream must not end): every failure becomes a Problem status and, where a later look
    // can help, a timed check.
    async Task Apply(Change change)
    {
        try
        {
            await applying.WaitAsync().ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref disposed) == 1) return;
                // A timed check for settings that were replaced meanwhile: the replacement has its own entry.
                if (change.IsRetry && change.Settings != applied) return;
                // A timed check with a server up: leave it alone unless Tailscale has appeared for a server that took
                // a LAN address because no address was chosen.
                if (change.IsRetry && running is { } up)
                {
                    if (!WantsTailscale(change.Settings, up.Address))
                    {
                        // Still no Tailscale: the check was one-shot, so line up the next one.
                        if (OnStopgapAddress(change.Settings, up.Address)) ScheduleCheck(change.Settings);
                        return;
                    }
                    trace($"remote link: Tailscale is up now, moving the server from {up.Address} to it");
                }

                applied = change.Settings;
                // Whatever check was waiting belongs to the settings before this one.
                retryTimer.Disposable = Disposable.Empty;
                await StopServer().ConfigureAwait(false);

                if (!change.Settings.Server)
                    SetServer(new LinkStatus(LinkState.Off));
                else
                {
                    var started = Start(change.Settings);
                    if (started.IsSuccess)
                    {
                        running = started.Value;
                        // On a LAN address only because no Tailscale one existed: look again later.
                        if (OnStopgapAddress(change.Settings, started.Value.Address))
                            ScheduleCheck(change.Settings);
                    }
                    else
                    {
                        SetServer(new LinkStatus(LinkState.Problem, Problem: started.Error));
                        ScheduleCheck(change.Settings);
                    }
                }
            }
            finally
            {
                applying.Release();
            }
        }
        catch (Exception e)
        {
            // An unforeseen failure (a secret that could not be read, a subscriber that threw) must not end the
            // settings stream: say so, and look again later.
            trace($"remote link: applying the settings failed: {e}");
            try
            {
                SetServer(new LinkStatus(LinkState.Problem, Problem: e.Message));
                ScheduleCheck(change.Settings);
            }
            catch (Exception inner)
            {
                trace($"remote link: could not even report that: {inner.Message}");
            }
        }
    }

    // No address was chosen and the server sits on a non-Tailscale one: a stopgap, worth looking at again. A chosen
    // address is never one.
    static bool OnStopgapAddress(Settings s, IPAddress bound) =>
        s.Address is null && !ListenAddresses.IsTailscale(bound);

    // A stopgap address, and a Tailscale address is on this machine now.
    bool WantsTailscale(Settings s, IPAddress bound) =>
        OnStopgapAddress(s, bound)
        &&ListenAddresses.Default(ListenAddresses.Candidates(addressesOnThisMachine().Select(a => ("", a)))) is { HasValue: true } best
        && ListenAddresses.IsTailscale(best.Value);

    // Disposes the running server (freeing its port and certificate) before any new one binds the same port. Only called
    // while holding `applying`.
    async Task StopServer()
    {
        if (running is not { } r) return;
        running = null;
        // Unsubscribed first, so the server's last status cannot overwrite what the caller publishes next.
        r.Watch.Dispose();
        await r.Server.DisposeAsync().ConfigureAwait(false);
    }

    Result<Running> Start(Settings s) =>
        ChooseAddress(s.Address).Bind(address =>
            LinkServer.Start(bindAs(address), s.Port ?? LinkEndpoint.DefaultPort, identity, secrets, LinkTimings.Default)
                .Map(server => new Running(server, address, new CompositeDisposable(
                    server.Status.Subscribe(SetServer),
                    server.Received.Subscribe(m => Forward(fromClient, m))))));

    public IObservable<LinkMessage> FromClient => fromClient.AsObservable();
    public IObservable<LinkMessage> FromServer => fromServer.AsObservable();

    public Task<Result> ToClient(LinkMessage message) =>
        running is { } r
            ? r.Server.Send(message)
            : Task.FromResult(Result.Failure("This PC does not run sessions for another PC now."));

    public Task<Result> ToServer(LinkMessage message) =>
        ClientOrReason().Match(c => c.Send(message), reason => Task.FromResult(Result.Failure(reason)));

    // One message on to the host's stream. A subscriber that throws must not unwind into the link's receive loop; it is
    // traced and the link carries on (the loop would swallow it anyway, but without saying so).
    void Forward(ISubject<LinkMessage> to, LinkMessage m)
    {
        try
        {
            to.OnNext(m);
        }
        catch (Exception e)
        {
            trace($"remote link: a subscriber to {m.GetType().Name} threw: {e.Message}");
        }
    }

    // The chosen address when it is on this machine now; with none chosen, the default one (Tailscale, else the first
    // private one). The words are for a person to act on.
    Result<IPAddress> ChooseAddress(string? chosen)
    {
        var here = addressesOnThisMachine();
        return chosen is null
            ? ListenAddresses.Default(ListenAddresses.Candidates(here.Select(a => ("", a)))).ToResult(
                "This PC has no Tailscale or private network address now. Is Tailscale running?")
            : IPAddress.TryParse(chosen, out var wanted) && here.Any(a => a.Equals(wanted))
                ? wanted
                : Result.Failure<IPAddress>($"{chosen} is not on this machine now. Is Tailscale running?");
    }

    // One look again after RetryEvery, for these settings, unless the settings change first.
    void ScheduleCheck(Settings s) =>
        retryTimer.Disposable = Observable.Timer(RetryEvery, scheduler).Subscribe(_ => retries.OnNext(new Change(s, true)));

    void SetServer(LinkStatus s)
    {
        serverState = s;
        Publish();
    }

    void SetClient(LinkStatus s)
    {
        clientState = s;
        Publish();
    }

    // One notification. A subscriber that throws must not unwind into the link's own threads (a status thread, Apply):
    // it is traced and the link carries on.
    void Publish()
    {
        try
        {
            changed.OnNext(Unit.Default);
        }
        catch (Exception e)
        {
            trace($"remote link: a Changed subscriber threw: {e.Message}");
        }
    }

    // Stops reacting to settings, waits for a change that is being applied, then closes both ends.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        pipeline.Dispose();
        retryTimer.Dispose();
        clientRetryTimer.Dispose();
        await applying.WaitAsync().ConfigureAwait(false);
        await StopServer().ConfigureAwait(false);
        LinkClient? toClose;
        lock (clientGate)
        {
            toClose = client;
            client = null;
        }
        clientWatch.Dispose();
        if (toClose is not null) await toClose.DisposeAsync().ConfigureAwait(false);
        changed.OnCompleted();
        fromClient.OnCompleted();
        fromServer.OnCompleted();
    }
}
