using System.Collections.Immutable;
using System.Net;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;

namespace Deskbar.Hosting;

// THE APP'S HOST FOR THE REMOTE LINK (docs/superpowers/specs/2026-12-07-remote-sessions-design.md, plan
// docs/superpowers/plans/2026-12-07-remote-sessions-link.md task 7). Core has the two ends of the link (LinkServer,
// LinkClient) and knows nothing about the app's settings; this class is the glue that runs them from the settings:
//
//   * The server end runs while AppState.RemoteServer is on, on RemoteListenAddress (the Tailscale or first private
//     address when null) and RemotePort (LinkEndpoint.DefaultPort when null). Any change to those three disposes the
//     running server, which frees its port and certificate, and starts a new one. Changes are applied strictly one
//     after another (Concat of async work, plus the `applying` lock that DisposeAsync also takes), so two quick changes
//     cannot leave two servers on one port.
//   * The client end is one LinkClient per paired server (docs/superpowers/specs/2026-12-12-server-first-placement-
//     design.md, "Several servers (PR 1)"), built from the stored list when the host starts. Each dials its own
//     pairing by itself, so this class never dials. Pairing uses a fresh LinkClient with no pairing, so a failed
//     attempt leaves every paired server as it was; on success that client joins the list, in place of the one for
//     the same server if there was one. Unpair stops and drops one client. All the clients share one PairingStore,
//     which writes the list under a lock, so none overwrites another's entry.
//   * Every 30 s (RetryEvery) a check runs while something is wanted of it: when the server could not start (the
//     chosen address is not on this machine, Tailscale is not up, the port is taken, a secret file was locked); when no
//     address is chosen and the server sits on a LAN address because Tailscale was not up yet (it moves to Tailscale's
//     address as soon as one appears, so a pairing made afterwards stores an endpoint that survives a restart); and when
//     the stored pairings could not be read. An address the person CHOSE is never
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

    // The settings that decide the server. A record, so DistinctUntilChanged compares by value. Labels (server-first
    // placement PR 3, `remote labels`) are here, joined into one string so the record still compares by value, because the
    // Welcome carries them and a client reads the Welcome only when it connects: a change restarts the listener, the
    // client redials within seconds and learns the new labels. Labels change rarely, and a hosted session's messages ride
    // out the short drop in the outbox (remote sessions step 4).
    sealed record Settings(bool Server, string? Address, int? Port, string Labels = "");

    // One thing to apply: the settings, and whether it is the timed check (see the class comment). A check does nothing
    // when the settings have moved on since (the change has its own entry).
    sealed record Change(Settings Settings, bool IsRetry);

    // A server that is up, the address it is bound to (for the endpoint the other PC dials), and the subscription that
    // copies its status into ours.
    sealed record Running(LinkServer Server, IPAddress Address, IDisposable Watch);

    // One paired server's client: its pairing (the id and machine Servers lists, even while not connected), the client,
    // and the subscriptions that copy its status here and forward its messages. The status is the one mutable part: the
    // client's own Status stream writes it from a pool thread and Servers reads it from anywhere, so it is volatile and
    // belongs to this object alone. A client replaced or unpaired may still publish once while it winds down; that lands
    // in its own Dialer, which nothing lists any more, never in its successor's.
    //
    // What it remembers across a dropped link (server-first placement PR 2, ServerLink's init properties): the server's last
    // HostInfo and the last moment it was heard, both taken from a Connected status as it passes (a redial's Connecting
    // status carries neither), and its last HostLoad, from the messages, with when it arrived on THIS PC's clock (the
    // report's own At is the server's clock, which need not agree). The arrival is cleared when a new connection begins,
    // so a report from before the reconnect never passes for current; the report itself stays for the tooltip's "last
    // seen" readings. One immutable record swapped whole, so a reader
    // on another thread never sees half of an update; the status thread and the receive loop both write it, and
    // Interlocked keeps the one from losing the other's field.
    sealed class Dialer(Pairing pairing, LinkClient client)
    {
        sealed record Memory(LinkStatus Status, HostInfo? Host, HostLoad? Load, DateTimeOffset? LoadAt, DateTimeOffset? LastSeen);

        Memory memory = new(new LinkStatus(LinkState.Connecting, pairing.Endpoint), null, null, null, null);

        public Pairing Pairing { get; } = pairing;
        public LinkClient Client { get; } = client;
        public SerialDisposable Watch { get; } = new();
        public Guid Id => Pairing.ServerId;
        public LinkStatus Status => Volatile.Read(ref memory).Status;

        // A Connected status after one that was not is a new Welcome: the last report's arrival goes (see above).
        public void Saw(LinkStatus now) =>
            Update(m => m with
            {
                Status = now,
                Host = now.PeerHost ?? m.Host,
                LastSeen = now.LastSeen ?? m.LastSeen,
                LoadAt = now.State == LinkState.Connected && m.Status.State != LinkState.Connected ? null : m.LoadAt,
            });

        public void Loaded(HostLoad load, DateTimeOffset at) => Update(m => m with { Load = load, LoadAt = at });

        void Update(Func<Memory, Memory> change)
        {
            while (true)
            {
                var was = Volatile.Read(ref memory);
                if (Interlocked.CompareExchange(ref memory, change(was), was) == was) return;
            }
        }

        public ServerLink Link => LinkOf(Volatile.Read(ref memory));

        ServerLink LinkOf(Memory m) =>
            new(Id, Pairing.ServerMachine, m.Status) { Host = m.Host.AsMaybe(), Load = m.Load.AsMaybe(), LoadAt = m.LoadAt, LastSeen = m.LastSeen };
    }

    readonly IHostSettings settings;
    readonly Func<string?> claudePath;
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
    // settings change or a client added, replaced or unpaired. Synchronized: several clients deliver at once, and an old
    // and a new end may overlap.
    readonly ISubject<LinkMessage> fromClient = Subject.Synchronize(new Subject<LinkMessage>());
    readonly ISubject<ServerMessage> fromServer = Subject.Synchronize(new Subject<ServerMessage>());

    // The paired servers' clients, in the stored order. Replaced whole (an immutable list) under clientGate and read
    // without it. Null until the stored list has been read (StartClients); then pairingsProblem is cleared.
    readonly object clientGate = new();
    readonly PairingStore pairings;
    volatile ImmutableList<Dialer>? dialers;
    volatile string? pairingsProblem;
    // Pairing attempts still running, each on a client of its own (guarded by clientGate), so disposal can stop them.
    ImmutableList<LinkClient> trials = [];

    // Written only while holding `applying` (running, applied) or from a status event; read from anywhere.
    volatile Running? running;
    volatile Settings? applied;
    volatile LinkStatus serverState = new(LinkState.Off);

    // The last pairing attempt's outcome, separate from the client's own status. Guarded by pairGate.
    readonly object pairGate = new();
    Maybe<PairAttempt> lastPair = Maybe<PairAttempt>.None;
    int disposed;

    // The optional parameters are for tests (a virtual-time clock, a fixed set of addresses, a translation to an address
    // that can really be bound, a trace sink); the app leaves the first three out and passes ClickTrace.Write as the trace.
    // `settings` is the host's (IHostSettings: the role switch, listen address, port, machine id and their changes), so
    // the link runs the same on the Windows app and the Linux host (docs/superpowers/specs/2026-12-12-linux-session-host-
    // design.md, step 2).
    public RemoteLinkHost(IHostSettings settings, ISecretStore secrets, string appVersion,
        IScheduler? scheduler = null, Func<IReadOnlyList<IPAddress>>? addressesOnThisMachine = null,
        Func<IPAddress, IPAddress>? bindAs = null, Action<string>? trace = null, Func<string?>? claudePath = null)
    {
        this.settings = settings;
        // Where claude.exe is on this machine, for the HostInfo a client's SSH terminal uses (SshAttach). Asked each time
        // the listener starts (WithLabels), so Claude Code installed after Deskbar started is found at the next start.
        this.claudePath = claudePath ?? (() => null);
        this.secrets = secrets;
        pairings = new PairingStore(secrets);
        this.scheduler = scheduler ?? TaskPoolScheduler.Default;
        this.addressesOnThisMachine = addressesOnThisMachine ?? (() => ListenAddresses.OnThisMachine().Select(f => f.Item2).ToList());
        this.bindAs = bindAs ?? (a => a);
        this.trace = trace ?? (_ => { });
        // Made before anything subscribes: MachineId() persists the first time, which pulses StateChanged.
        // This build can host sessions for a client (RemoteHosting, step 3). Only the server's Welcome is read for it; a
        // start the server's settings do not allow is refused with the reason, which says more than a missing feature would.
        // It also runs a hosted session's calls for its own tasks (HostedCallRunner, step 4): the server reads that from
        // the client's Hello before it proxies anything, and answers the session itself for a client without it. And it
        // keeps the outbox (part B): the server queues for it while it is away, and both sides read it from the other. And
        // it carries a hosted session's permission questions both ways (HostedQuestionRelay on the server, HostedQuestionMirror
        // on the client; plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md). And the client's comments, stops
        // and ends reach a hosted session (step 5, part A: HostedActs on the client, RemoteHosting.Act on the server). And a
        // hosted session's transcript is mirrored on the client (step 6: HostedTranscripts asks, RemoteHosting.Share answers).
        // And, from server-first placement PR 2, its Welcome says what machine it is (HostInfo, host-info) and it reports its
        // load (HostLoad, host-load): the server sends the report only to a client that listed host-load, and the client
        // lists it because it keeps the reports (ServerLink.Load). The labels are filled in when the listener starts (WithLabels).
        identity = new LinkIdentity(settings.MachineId(), Environment.MachineName, appVersion)
        {
            Features =
            [
                LinkFeatures.HostedStart, LinkFeatures.HostedProxy, LinkFeatures.HostedOutbox, LinkFeatures.HostedPermission, LinkFeatures.HostedActs,
                LinkFeatures.HostInfo, LinkFeatures.HostLoad, LinkFeatures.TranscriptMirror,
                // Server-first placement PR 3b: a session can be moved onto or off this server (TranscriptPut, StartHosted.
                // Resume, the leave act), and a hosted session's question can run its command here (RunCommand).
                LinkFeatures.SessionMove, LinkFeatures.RemoteRun,
                // Task e0324eb0: the answer to the MCP servers' question a hosted session waits on (HostedActKind.AnswerStart).
                LinkFeatures.AnswerStart,
                // Task 8495fd3e: that answer may pick servers one by one, and waiting rows name the servers (McpPending).
                LinkFeatures.AnswerStartPick,
                // Task 12bb31f2: a start from the client's main checkout gets a worktree of the task's own here.
                LinkFeatures.FreshStart,
                // Task pictures: the client's pictures are written here and its paths to them rewritten (HostedPictures).
                LinkFeatures.TaskPictures,
                // Task 3c74b7be: the client asks before it sends a picture, and sends only the ones this PC lacks.
                LinkFeatures.TaskPictureCheck,
                // Deskbar-reports #82: a private run's output stays here (RunCommand.Private).
                LinkFeatures.PrivateRun,
                // Deskbar task 3cd9ec44: a run over SSH is written here and started by the client's SSH terminal.
                LinkFeatures.AttendedRun,
                // Deskbar-reports #129: a run started here for the client's Run button can be stopped from its page (RunStop).
                LinkFeatures.RunStop,
                // Task 203b7362: a session's unpushed work moves with it (WorkWant, TranscriptPut.Work, StartHosted.CarriesWork).
                LinkFeatures.WorkCarry,
                // Task 02a17107: a hosted session's screen is read here on the client's asking (HostedActKind.Screen).
                LinkFeatures.ReadScreen,
                // Task a1580e20: the Screen act answers the screen's text, the ScreenPress act presses an answer in a
                // dialog, and the rows say which sessions wait on one (HostedRow.Waiting).
                LinkFeatures.ScreenPress,
                // Task c1c2d155: Remote Control is turned on in a hosted session here (HostedActKind.RemoteControl).
                LinkFeatures.RemoteControl,
                // Task 86347515: a hosted session's model is changed here (HostedActKind.SwitchModel).
                LinkFeatures.SwitchModel,
                // Deskbar-reports #140: a session's waiter here holds for its queued move (HostedActKind.HoldForMove), and
                // its leave hands back the words it had not read (HostedActDone.Unread).
                LinkFeatures.HoldForMove,
            ],
            Host = new HostInfo(HostOs.Current, Environment.MachineName, appVersion, []),
        };

        StartClients();

        // The settings now, and again on every state change, reduced to the three that matter. Each distinct value is
        // one unit of async work, run one after another (Concat) on the pool, never on the thread that pulsed. Apply
        // cannot throw, but if the stream ever ended with an error the settings would stop applying silently, so the
        // error is traced.
        var fromSettings = settings.Changed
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

    public IReadOnlyList<ServerLink> Servers => (dialers ?? []).Select(d => d.Link).ToList();

    public Maybe<string> PairingsProblem => pairingsProblem is { } problem ? problem : Maybe<string>.None;

    // Either side, the list of servers, or LastPair, changed. The values are read from the properties, so a subscriber redraws from current ones.
    // On pool threads, one at a time; see IRemoteLink.Changed.
    public IObservable<Unit> Changed => changed.AsObservable();

    public Maybe<PairAttempt> LastPair
    {
        get { lock (pairGate) return lastPair; }
    }

    Settings ReadSettings() =>
        new(settings.RemoteServer, settings.RemoteListenAddress, settings.RemotePort, string.Join(",", settings.RemoteLabels));

    // ---- the client side ----

    // Reads the stored pairings and builds one LinkClient per server; each dials its pairing from its own constructor.
    // Reading can throw (a file another program holds, see DpapiSecretStore.Load): then no server is dialled yet,
    // PairingsProblem says why, and the read is tried again in 30 s, so the app starts all the same and the link heals
    // itself.
    //
    // Only the read and the field are under clientGate. Building a client (which publishes its first status), subscribing
    // (which replays it) and publishing are outside it, so a Changed subscriber never runs while the gate is held, and a
    // client's status thread never waits on the gate while this thread waits on the client.
    void StartClients()
    {
        PairingList? read = null;
        Exception? failed = null;
        lock (clientGate)
        {
            if (Volatile.Read(ref disposed) == 1 || dialers is not null) return;
            try
            {
                read = pairings.Read();
            }
            catch (Exception e)
            {
                failed = e;
            }
        }

        if (read is not null)
        {
            var made = read.Items.Select(p => Watched(new Dialer(p, new LinkClient(identity, pairings, p, LinkTimings.Default)))).ToImmutableList();
            var kept = false;
            lock (clientGate)
                if (Volatile.Read(ref disposed) == 0 && dialers is null)
                {
                    dialers = made;
                    pairingsProblem = null;
                    kept = true;
                }
            // Disposed meanwhile: these clients belong to nobody, so they stop here.
            if (!kept) made.ForEach(Close);
            Publish();
        }
        else if (failed is not null)
        {
            trace($"remote link: the client could not start: {failed.Message}");
            pairingsProblem = $"Could not read the stored pairing: {failed.Message}";
            Publish();
            clientRetryTimer.Disposable = Observable.Timer(RetryEvery, scheduler).Subscribe(_ => StartClients());
        }
    }

    // Copies the client's status into its Dialer and its messages, marked with the server's id, into FromServer. The
    // status replays at once, so the Dialer is current from here on.
    Dialer Watched(Dialer d)
    {
        d.Watch.Disposable = new CompositeDisposable(
            d.Client.Status.Subscribe(s =>
            {
                d.Saw(s);
                Publish();
            }),
            d.Client.Received.Subscribe(m => Forward(fromServer, new ServerMessage(d.Id, m))),
            // The server's load report is kept on its Dialer (ServerLink.Load) and announced on Changed, so the bar and
            // `remote status` read the last one without a subscriber of their own; it still goes to FromServer above.
            d.Client.Received.OfType<HostLoad>().Subscribe(load =>
            {
                d.Loaded(load, scheduler.Now);
                Publish();
            }));
        return d;
    }

    // Stops a client that is no longer listed: its subscriptions first, so its last status reaches nobody, then the
    // client itself, on the pool (DisposeAsync waits a few seconds at most for its loops and never throws).
    static void Close(Dialer d)
    {
        d.Watch.Dispose();
        _ = d.Client.DisposeAsync().AsTask();
    }

    // The clients, or why there are none yet (the stored pairings could not be read).
    Result<ImmutableList<Dialer>> DialersOrReason() =>
        dialers is { } list
            ? list
            : Result.Failure<ImmutableList<Dialer>>(
                $"The link has not started: {pairingsProblem ?? "the stored pairing could not be read"}. It tries again every 30 seconds.");

    // Starts pairing and returns at once; the outcome shows in LastPair (and Servers, once paired). Parsing the address
    // fails here, in words; everything after is the attempt, so it is recorded however it ends.
    public Result BeginPair(string endpoint, string code)
    {
        var parsed = LinkEndpoint.Parse(endpoint);
        if (parsed.IsFailure) return Result.Failure(parsed.Error);
        var ready = DialersOrReason();
        if (ready.IsFailure) return Result.Failure(ready.Error);
        // Not awaited on purpose: PairAndRecord catches everything and reports through LastPair.
        _ = PairAndRecord(parsed.Value, code);
        return Result.Success();
    }

    // The attempt runs on a client of its own with no pairing: a failure then changes nothing for the servers already
    // paired, and a success stores the new pairing (in place of the same server's, see LinkClient.Keep) and leaves that
    // client dialling it, so it simply joins the list.
    async Task PairAndRecord(LinkEndpoint endpoint, string code)
    {
        PairAttempt attempt;
        var trial = new LinkClient(identity, pairings, Maybe<Pairing>.None, LinkTimings.Default);
        var tracked = false;
        lock (clientGate)
            if (Volatile.Read(ref disposed) == 0)
            {
                trials = trials.Add(trial);
                tracked = true;
            }
        // Disposed before the attempt began: the trial is closed at once, so Pair answers "The link is closed."
        if (!tracked) await trial.DisposeAsync().ConfigureAwait(false);
        try
        {
            var paired = await trial.Pair(endpoint, code).ConfigureAwait(false);
            if (paired.IsSuccess) Adopt(new Dialer(paired.Value, trial));
            else await trial.DisposeAsync().ConfigureAwait(false);
            attempt = new PairAttempt(endpoint.ToString(), paired.IsSuccess,
                paired.IsSuccess ? $"Paired with {paired.Value.ServerMachine}." : paired.Error, DateTimeOffset.UtcNow);
        }
        catch (Exception e)
        {
            // Pair is meant to return a Result; anything thrown is a bug, shown rather than lost on a pool thread.
            await trial.DisposeAsync().ConfigureAwait(false);
            attempt = new PairAttempt(endpoint.ToString(), false, e.Message, DateTimeOffset.UtcNow);
        }
        finally
        {
            lock (clientGate) trials = trials.Remove(trial);
        }
        lock (pairGate) lastPair = attempt;
        Publish();
    }

    // A newly paired server's client joins the list, in place of every client its pairing supersedes (the same server
    // paired again, or a reset server back on the same address, PairingList.Supersedes; the store already dropped their
    // entries in LinkClient.Keep). The first of them keeps its place and they are all stopped; with none it goes at the
    // end. Disposed meanwhile: the new client is stopped instead.
    void Adopt(Dialer d)
    {
        Watched(d);
        var replaced = ImmutableList<Dialer>.Empty;
        var kept = false;
        lock (clientGate)
            if (Volatile.Read(ref disposed) == 0 && dialers is { } list)
            {
                replaced = list.Where(x => PairingList.Supersedes(d.Pairing, x.Pairing)).ToImmutableList();
                var at = replaced.IsEmpty ? list.Count : list.IndexOf(replaced[0]);
                dialers = list.RemoveRange(replaced).Insert(at, d);
                kept = true;
            }
        if (!kept) Close(d);
        replaced.ForEach(Close);
        Publish();
    }

    // Drops one server's pairing: its client leaves the list, removes its own stored entry and stops dialing. See
    // ServerLinks.ToUnpair for which server `server` means; nothing paired and no name asked for is a success.
    public Result Unpair(string server) =>
        DialersOrReason().Bind(list => ServerLinks.ToUnpair(list.Select(d => d.Link).ToList(), server)
            .Bind(chosen => chosen.Match(link => UnpairOne(link.Id), () => Result.Success())));

    // The lookup and the removal happen together under clientGate, against the list as it is now rather than the snapshot
    // the choice was made from: a pairing that finished meanwhile (Adopt) may have replaced the client, and the client
    // that was chosen must not then be the one acted on. The client's own Unpair runs outside the gate (it publishes its
    // status, see StartClients) and removes only its exact pairing (PairingList.Without(Pairing)). If the store cannot
    // be written the client goes back on the list, unless something took its place meanwhile.
    Result UnpairOne(Guid id)
    {
        Dialer? d;
        lock (clientGate)
        {
            d = dialers?.FirstOrDefault(x => x.Id == id);
            if (d is not null) dialers = dialers!.Remove(d);
        }
        if (d is null) return Result.Failure("That server's pairing changed just now. Look at the list again and retry.");
        Publish();
        var unpaired = d.Client.Unpair();
        if (unpaired.IsSuccess)
            Close(d);
        else
        {
            var back = false;
            lock (clientGate)
                if (Volatile.Read(ref disposed) == 0 && dialers is { } list && list.All(x => x.Id != id))
                {
                    dialers = list.Add(d);
                    back = true;
                }
            if (!back) Close(d);
        }
        Publish();
        return unpaired;
    }

    // ---- the server side ----

    // A fresh pairing code and where the other PC should dial: the address the server is bound to and its real port.
    public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() =>
        running is { } r
            ? Result.Success(Compose(r))
            : Result.Failure<(string, string, DateTimeOffset)>(settings.RemoteServer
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
            LinkServer.Start(bindAs(address), s.Port ?? LinkEndpoint.DefaultPort, WithLabels(s), secrets, LinkTimings.Default)
                .Map(server => new Running(server, address, new CompositeDisposable(
                    server.Status.Subscribe(SetServer),
                    server.Received.Subscribe(m => Forward(fromClient, m))))));

    // The identity the listener answers with: its HostInfo carries the labels of these settings (see Settings).
    LinkIdentity WithLabels(Settings s) =>
        identity with
        {
            Host = (identity.Host ?? new HostInfo(HostOs.Current, Environment.MachineName, "", []))
                with
                {
                    Labels = s.Labels.Split(',', StringSplitOptions.RemoveEmptyEntries).ToValueList(),
                    // Remote sessions step 7: what a client needs to open `ssh ... claude attach` on this machine (SshAttach).
                    Login = SshAttach.ThisLogin(),
                    Claude = claudePath(),
                    // Deskbar-reports #173: which repositories' private packages this machine can restore (BuildNeeds).
                    EnvironmentNames = BuildNeeds.NamesHere().ToValueList(),
                },
        };

    public IObservable<LinkMessage> FromClient => fromClient.AsObservable();
    public IObservable<ServerMessage> FromServer => fromServer.AsObservable();

    public Task<Result> ToClient(LinkMessage message) =>
        running is { } r
            ? r.Server.Send(message)
            : Task.FromResult(Result.Failure("This PC does not run sessions for another PC now."));

    // To the client of that server; a server this PC is not paired with gets a failure in words, like one not connected.
    public Task<Result> ToServer(Guid server, LinkMessage message) =>
        DialersOrReason()
            .Bind(list => list.FirstOrDefault(d => d.Id == server) is { } d
                ? Result.Success(d)
                : Result.Failure<Dialer>("This PC is not paired with that server."))
            .Match(d => d.Client.Send(message), reason => Task.FromResult(Result.Failure(reason)));

    // One message on to the host's stream. A subscriber that throws must not unwind into the link's receive loop; it is
    // traced and the link carries on (the loop would swallow it anyway, but without saying so).
    void Forward<T>(ISubject<T> to, T m)
    {
        try
        {
            to.OnNext(m);
        }
        catch (Exception e)
        {
            trace($"remote link: a subscriber to {(m is ServerMessage sm ? sm.Message.GetType() : m?.GetType())?.Name} threw: {e.Message}");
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
        ImmutableList<Dialer> toClose;
        ImmutableList<LinkClient> attempts;
        lock (clientGate)
        {
            toClose = dialers ?? [];
            dialers = [];
            attempts = trials;
            trials = [];
        }
        toClose.ForEach(d => d.Watch.Dispose());
        // A pairing still running is cancelled with its client (its Pair then fails, and Adopt finds the host disposed).
        await Task.WhenAll(toClose.Select(d => d.Client.DisposeAsync().AsTask())
            .Concat(attempts.Select(t => t.DisposeAsync().AsTask()))).ConfigureAwait(false);
        changed.OnCompleted();
        fromClient.OnCompleted();
        fromServer.OnCompleted();
    }
}
