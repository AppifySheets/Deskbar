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
//   * When the chosen address is not on this machine (Tailscale is not running, a cable is out), the server cannot
//     start: the status says so and the start is tried again every 30 s until it works, the setting changes, or the
//     host is disposed. A start that fails for another reason (the port is taken) is retried the same way.
//
// Threads: the settings stream is read where StateChanged fires, the work runs on the pool, and the two statuses are
// published from pool threads; Manage observes `Changed` on its dispatcher.
public sealed class RemoteLinkHost : IRemoteLink, IAsyncDisposable
{
    // How long to wait before trying to start the server again after it could not start.
    public static readonly TimeSpan RetryEvery = TimeSpan.FromSeconds(30);

    // The three settings that decide the server. A record, so DistinctUntilChanged compares by value.
    sealed record Settings(bool Server, string? Address, int? Port);

    // One thing to apply: the settings, and whether it is a retry of a start that failed. A retry does nothing when the
    // settings have moved on since (the change has its own entry) or a server is already running.
    sealed record Change(Settings Settings, bool IsRetry);

    // A server that is up, the address it is bound to (for the endpoint the other PC dials), and the subscription that
    // copies its status into ours.
    sealed record Running(LinkServer Server, IPAddress Address, IDisposable Watch);

    readonly WorkspaceManager manager;
    readonly ISecretStore secrets;
    readonly LinkIdentity identity;
    readonly LinkClient client;
    readonly IScheduler scheduler;
    readonly Func<IReadOnlyList<IPAddress>> addressesOnThisMachine;

    // Serialises applying a change against another and against disposal.
    readonly SemaphoreSlim applying = new(1, 1);
    readonly SerialDisposable retryTimer = new();
    readonly Subject<Change> retries = new();
    readonly Subject<Unit> changed = new();
    readonly IDisposable pipeline;
    readonly IDisposable clientWatch;

    // Written only while holding `applying` (running, applied) or from a status event; read from anywhere.
    volatile Running? running;
    volatile Settings? applied;
    volatile LinkStatus serverState = new(LinkState.Off);
    volatile LinkStatus clientState = new(LinkState.NotPaired);
    int disposed;

    // `scheduler` and `addressesOnThisMachine` are there for tests (a virtual-time retry, a fixed set of addresses);
    // the app leaves both out.
    public RemoteLinkHost(WorkspaceManager manager, ISecretStore secrets, string appVersion,
        IScheduler? scheduler = null, Func<IReadOnlyList<IPAddress>>? addressesOnThisMachine = null)
    {
        this.manager = manager;
        this.secrets = secrets;
        this.scheduler = scheduler ?? TaskPoolScheduler.Default;
        this.addressesOnThisMachine = addressesOnThisMachine ?? (() => ListenAddresses.OnThisMachine().Select(f => f.Item2).ToList());
        // Made before anything subscribes: MachineId() persists the first time, which pulses StateChanged.
        identity = new LinkIdentity(manager.MachineId(), Environment.MachineName, appVersion);

        // The client dials its stored pairing from its constructor, so nothing more is started here for it.
        client = new LinkClient(identity, secrets, LinkTimings.Default);
        clientWatch = client.Status.Subscribe(SetClient);

        // The settings now, and again on every state change, reduced to the three that matter. Each distinct value is
        // one unit of async work, run one after another (Concat) on the pool, never on the thread that pulsed.
        var fromSettings = manager.StateChanged
            .StartWith(Unit.Default)
            .Select(_ => ReadSettings())
            .DistinctUntilChanged()
            .Select(s => new Change(s, false));
        pipeline = fromSettings.Merge(retries)
            .Select(change => Observable.FromAsync(() => Task.Run(() => Apply(change))))
            .Concat()
            .Subscribe(_ => { });
    }

    public LinkStatus Server => serverState;
    public LinkStatus Client => clientState;

    // Either side changed. The statuses are read from the properties, so a subscriber redraws from current values.
    public IObservable<Unit> Changed => changed.AsObservable();

    Settings ReadSettings() =>
        new(manager.State.RemoteServer, manager.State.RemoteListenAddress, manager.State.RemotePort);

    // ---- the server side ----

    // A fresh pairing code and where the other PC should dial: the address the server is bound to and its real port.
    public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() =>
        running is { } r
            ? Result.Success(Compose(r))
            : Result.Failure<(string, string, DateTimeOffset)>(manager.State.RemoteServer
                ? $"The server is not running yet. {serverState.Problem ?? serverState.State.ToString()}"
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

    // ---- the client side ----

    // Starts pairing and returns at once; the outcome shows in Client. A pairing that fails changes nothing in
    // LinkClient (an earlier pairing keeps dialing), so the failure is put into the status here, or the person would see
    // nothing happen.
    public Result BeginPair(string endpoint, string code)
    {
        var parsed = LinkEndpoint.Parse(endpoint);
        if (parsed.IsFailure) return Result.Failure(parsed.Error);
        // Not awaited on purpose: PairAndReport catches everything and reports through the status.
        _ = PairAndReport(parsed.Value, code);
        return Result.Success();
    }

    async Task PairAndReport(LinkEndpoint endpoint, string code)
    {
        try
        {
            var paired = await client.Pair(endpoint, code).ConfigureAwait(false);
            if (paired.IsFailure) ShowPairFailure(paired.Error);
        }
        catch (Exception e)
        {
            // Pair is meant to return a Result; anything thrown is a bug, shown rather than lost on a pool thread.
            ShowPairFailure(e.Message);
        }
    }

    // Not paired: the whole line is the reason. Dialing an earlier pairing: the reason rides on that status. Any other
    // state (connected, refused) already says more than a failed second attempt would.
    void ShowPairFailure(string reason) =>
        SetClient(clientState switch
        {
            { State: LinkState.NotPaired or LinkState.Problem } => new LinkStatus(LinkState.Problem, Problem: reason),
            { State: LinkState.Connecting } s => s with { Problem = reason },
            var s => s,
        });

    public Result Unpair() => client.Unpair();

    // ---- applying settings ----

    async Task Apply(Change change)
    {
        await applying.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref disposed) == 1) return;
            if (change.IsRetry && (change.Settings != applied || running is not null)) return;

            applied = change.Settings;
            // Whatever retry was waiting belongs to the settings before this one.
            retryTimer.Disposable = Disposable.Empty;
            await StopServer().ConfigureAwait(false);

            if (!change.Settings.Server)
                SetServer(new LinkStatus(LinkState.Off));
            else
            {
                var started = Start(change.Settings);
                if (started.IsSuccess)
                    running = started.Value;
                else
                {
                    SetServer(new LinkStatus(LinkState.Problem, Problem: started.Error));
                    ScheduleRetry(change.Settings);
                }
            }
        }
        catch (Exception e)
        {
            // An unforeseen failure must not end the settings stream: say so and try again later.
            SetServer(new LinkStatus(LinkState.Problem, Problem: e.Message));
            ScheduleRetry(change.Settings);
        }
        finally
        {
            applying.Release();
        }
    }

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
            LinkServer.Start(address, s.Port ?? LinkEndpoint.DefaultPort, identity, secrets, LinkTimings.Default)
                .Map(server => new Running(server, address, server.Status.Subscribe(SetServer))));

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

    void ScheduleRetry(Settings s) =>
        retryTimer.Disposable = Observable.Timer(RetryEvery, scheduler).Subscribe(_ => retries.OnNext(new Change(s, true)));

    void SetServer(LinkStatus s)
    {
        serverState = s;
        changed.OnNext(Unit.Default);
    }

    void SetClient(LinkStatus s)
    {
        clientState = s;
        changed.OnNext(Unit.Default);
    }

    // Stops reacting to settings, waits for a change that is being applied, then closes both ends.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        pipeline.Dispose();
        retryTimer.Dispose();
        await applying.WaitAsync().ConfigureAwait(false);
        await StopServer().ConfigureAwait(false);
        clientWatch.Dispose();
        await client.DisposeAsync().ConfigureAwait(false);
        changed.OnCompleted();
    }
}
