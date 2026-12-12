using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Cryptography;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// This PC's end of the link. The client always dials, never the server: the client is the PC that
// sleeps and changes networks, so it is the one that knows when to try again.
//
// Pairing is trust on first use, guarded by the code: the first connection accepts whatever
// certificate the server shows, proves the code against that certificate's fingerprint, and pins
// the fingerprint only once the server has proved the code back (ServerProof in the grant, bound to
// a fresh nonce). Every later connection accepts only that certificate.
//
// One LinkClient talks to one server. A PC paired with several servers runs one per server (RemoteLinkHost), all
// sharing one PairingStore, so each client changes only its own entry in the stored list.
//
// Threads: dialing and the conversation run on the thread pool. State lives behind one lock and is
// published outside it through LatestStatus. Each dial loop carries a generation number; Pair and
// Unpair start a new generation, so a loop that is still winding down cannot overwrite the status
// of the one that replaced it.
public sealed class LinkClient : IAsyncDisposable
{
    const string CertificateChanged = "The server's certificate changed. If Deskbar on the server was reset, pair again.";
    const string ServerIdChanged = "The server's id changed. If Deskbar on the server was reset, pair again.";

    readonly LinkIdentity me;
    readonly PairingStore store;
    readonly LinkTimings timings;
    readonly CancellationTokenSource disposing = new();
    readonly LatestStatus status;
    int disposed;

    // Guarded by gate.
    readonly object gate = new();
    LinkStatus state = new(LinkState.NotPaired);
    // The pairing this client dials, if any: the entry it replaces in the store when it pairs again, and the one it
    // removes when it unpairs.
    Maybe<Pairing> current = Maybe<Pairing>.None;
    long generation;
    CancellationTokenSource? dialing;
    Task loops = Task.CompletedTask;

    // How one dial ended: Stop means do not dial again (only the person can fix it), otherwise
    // redial after the backoff. Welcomed resets the backoff: the server was fine a moment ago.
    // Slow: redial at RetryMax straight away (a refusal that only an update on the other PC lifts).
    sealed record Outcome(bool Stop, string? Problem, bool Welcomed)
    {
        public bool Slow { get; init; }
    }

    // The channel of this generation's connection once Welcome is in (guarded by gate). Null while
    // not connected; Send then fails with "not connected".
    LinkChannel? talking;

    // App messages from the server. Synchronized, as on the server: a loop winding down and its
    // replacement may overlap for a moment, and Rx subscribers must not be called concurrently.
    readonly ISubject<LinkMessage> received = Subject.Synchronize(new Subject<LinkMessage>());

    // A client on its own store that dials the first stored pairing: the one-server case, and the tests. Reading the
    // store can throw (see PairingList.From).
    public LinkClient(LinkIdentity me, ISecretStore secrets, LinkTimings timings)
        : this(me, new PairingStore(secrets), timings)
    {
    }

    LinkClient(LinkIdentity me, PairingStore store, LinkTimings timings)
        : this(me, store, store.Read().Items.TryFirst(), timings)
    {
    }

    // A client for one pairing read by the caller (RemoteLinkHost reads the list once and builds one client per entry),
    // or for none, to pair with a new server. Never reads the store, so it cannot throw.
    public LinkClient(LinkIdentity me, PairingStore store, Maybe<Pairing> pairing, LinkTimings timings)
    {
        this.me = me;
        this.store = store;
        this.timings = timings;
        status = new LatestStatus(Snapshot);
        // Paired before: start dialing at once. Not paired: the status already says so.
        pairing.Tap(p => Dial(p));
    }

    public IObservable<LinkStatus> Status => status.Observable;

    // App messages from the server, raised on the receive loop and never under a lock of ours.
    // Handlers must hand off at once (see LinkWire.Converse); the App observes on its dispatcher.
    public IObservable<LinkMessage> Received => received.AsObservable();

    // Sends an app message to the server. Fails with "not connected" unless a connection is past
    // Welcome, and with the socket's error when it breaks under it. Safe from any thread.
    public Task<Result> Send(LinkMessage m)
    {
        LinkChannel? channel;
        lock (gate) channel = talking;
        return channel is null
            ? Task.FromResult(Result.Failure("not connected"))
            : channel.Send(m, disposing.Token);
    }

    // Pairs with a server from its address and the code it shows. On success the pairing is stored
    // and normal dialing starts with it, replacing this client's earlier pairing (in the store too) and
    // the stored entry of the same server, if another client had one. On failure nothing changes: an
    // earlier pairing, if any, keeps dialing.
    public async Task<Result<Pairing>> Pair(LinkEndpoint endpoint, string typedCode)
    {
        var code = PairingCode.Normalize(typedCode);
        if (code.HasNoValue) return Result.Failure<Pairing>("That code is not 10 letters and digits.");
        if (Volatile.Read(ref disposed) == 1) return Result.Failure<Pairing>("The link is closed.");
        var uri = LinkUri(endpoint.ToString());
        if (uri.IsFailure) return Result.Failure<Pairing>(uri.Error);

        try
        {
            byte[]? seen = null;
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.Zero;
            // Any certificate, on this one connection only. That is safe because of what is sent
            // next: a proof bound to the fingerprint seen here. A man in the middle shows its own
            // certificate, so the proof it relays is wrong for the real server, and it cannot make
            // a right one without the code, which never crosses the wire.
            ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
            {
                seen = cert is null ? null : LinkCertificate.Fingerprint(cert);
                return seen is not null;
            };

            var connected = await Connect(ws, uri.Value, disposing.Token).ConfigureAwait(false);
            if (connected.IsFailure || seen is null) return Result.Failure<Pairing>(NoAnswer(endpoint.ToString()));

            // A fresh nonce per attempt, so the server's proof in the grant is good for this attempt
            // only and a proof recorded from an earlier pairing cannot be replayed (see PairingProof).
            var nonce = RandomNumberGenerator.GetBytes(16);
            var proof = Convert.ToBase64String(PairingProof.Client(code.Value, seen, nonce));
            var request = new PairRequest(LinkProtocol.Version, proof, Convert.ToBase64String(nonce), me.Machine, me.AppVersion);
            if ((await LinkWire.Send(ws, request, disposing.Token).ConfigureAwait(false)).IsFailure)
                return Result.Failure<Pairing>(NoAnswer(endpoint.ToString()));

            var answer = await ReceiveFirst(ws, disposing.Token).ConfigureAwait(false);
            await LinkWire.Close(ws, disposing.Token).ConfigureAwait(false);
            return (answer.IsSuccess ? answer.Value : null) switch
            {
                // The grant is kept only when it proves the code for THIS attempt's nonce, checked
                // before anything is stored. Accepting any certificate above only authenticated us
                // to the server; this is what authenticates the server to us.
                PairGranted g when ServerProved(g, code.Value, seen, nonce) =>
                    Keep(new Pairing(endpoint.ToString(), Convert.ToBase64String(seen), g.ClientKey, g.ServerId, g.Machine)),
                PairGranted => Result.Failure<Pairing>(ServerUnproved),
                Refused r => Result.Failure<Pairing>(Explain(r)),
                _ => Result.Failure<Pairing>($"{endpoint} did not answer the pairing."),
            };
        }
        catch (Exception e) when (LinkWire.IsExpected(e) || e is HttpRequestException)
        {
            return Result.Failure<Pairing>(NoAnswer(endpoint.ToString()));
        }
    }

    // Whoever answered the dial got any certificate accepted, so a grant on its own proves nothing:
    // a spoofed or mistyped address, or a hostile peer on the same network, could send one without
    // knowing the code and have its certificate pinned. Only a machine that was shown the code can
    // make ServerProof for our fingerprint and nonce (PairingProof.Server). A proof that is not even
    // base64 is as wrong as any other; ServerMatches compares in fixed time.
    static bool ServerProved(PairGranted g, string code, byte[] fingerprint, byte[] nonce) =>
        LinkWire.FromBase64(g.ServerProof).Match(
            proof => PairingProof.ServerMatches(proof, code, fingerprint, nonce, g),
            () => false);

    const string ServerUnproved = "That PC did not prove it showed this code. Check the address and try again.";

    // Stores the new pairing in place of this client's earlier one (a client paired again with a different server
    // dials only the new one, so the old entry would be dialled by nobody) and of any entry it supersedes (the same
    // server, or the same address: PairingList.Supersedes), then dials it. Other servers' entries are left alone.
    Result<Pairing> Keep(Pairing pairing)
    {
        var before = Current();
        // An earlier pairing that With would replace keeps its place in the list; only one it would not is taken out.
        return store.Change(list => before.Where(b => !PairingList.Supersedes(pairing, b))
                .Match(list.Without, () => list)
                .With(pairing))
            .Map(() => pairing)
            .Tap(p => Dial(p));
    }

    // Forgets the server: its stored pairing is removed (only this exact one, matched by id and key, so a newer pairing
    // of the same server stays), the link is closed, and Status says NotPaired. A client with no pairing has nothing to
    // remove.
    public Result Unpair() =>
        Current().Match(p => store.Change(list => list.Without(p)), () => Result.Success())
            .Tap(() => Dial(Maybe<Pairing>.None));

    Maybe<Pairing> Current()
    {
        lock (gate) return current;
    }

    // What a refusal means for the person, in the copy the spec fixes where it fixes one.
    internal static string Explain(Refused r) => r.Reason switch
    {
        "key" => "The server no longer knows this PC. Pair again.",
        "protocol" => $"{r.Machine} speaks link protocol {r.Protocol}, this Deskbar speaks {LinkProtocol.Version}. Update the older Deskbar.",
        "code" => $"That is not the code {r.Machine} shows. Check it and try again.",
        "expired" => $"That code has expired. Make a new one on {r.Machine}.",
        "locked" => $"Too many wrong codes. Make a new one on {r.Machine}.",
        "used" => $"That code was already used. Make a new one on {r.Machine}.",
        _ => $"{r.Machine} turned the link down ({r.Reason}).",
    };

    static string NoAnswer(string endpoint) =>
        $"No answer from {endpoint}. Is Deskbar running there with the role on, and does its firewall let Deskbar in?";

    LinkStatus Snapshot()
    {
        lock (gate) return state;
    }

    // Starts a new generation: stops whatever was dialing and, with a pairing, starts dialing it.
    void Dial(Maybe<Pairing> pairing)
    {
        CancellationTokenSource? old;
        lock (gate)
        {
            if (Volatile.Read(ref disposed) == 1) return;
            old = dialing;
            var gen = ++generation;
            // The old generation's channel stops taking sends now, not when its loop has wound down:
            // after Pair or Unpair nothing may still go to the server that was being talked to.
            talking?.Close();
            talking = null;
            current = pairing;
            if (pairing.TryGetValue(out var p))
            {
                state = new LinkStatus(LinkState.Connecting, p.Endpoint);
                var cts = CancellationTokenSource.CreateLinkedTokenSource(disposing.Token);
                dialing = cts;
                loops = Task.WhenAll(loops, Task.Run(() => DialLoop(p, gen, cts.Token)));
            }
            else
            {
                state = new LinkStatus(LinkState.NotPaired);
                dialing = null;
            }
        }
        // Cancelling ends the old loop's conversation too (Converse aborts its socket). The source
        // is not disposed: the old loop may still be reading its token while it winds down.
        old?.Cancel();
        status.Publish();
    }

    // Changes state only while gen is the current generation, then publishes.
    void Set(long gen, Func<LinkStatus, LinkStatus> change)
    {
        lock (gate)
        {
            if (gen != generation) return;
            state = change(state);
        }
        status.Publish();
    }

    // Dials until told to stop or until a refusal only the person can fix. Never throws.
    async Task DialLoop(Pairing p, long gen, CancellationToken ct)
    {
        var wait = timings.RetryFirst;
        while (!ct.IsCancellationRequested)
        {
            Outcome outcome;
            try
            {
                outcome = await DialOnce(p, gen, ct).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // Unforeseen, so not worth stopping for: show it and try again later.
                outcome = new Outcome(false, e.Message, false);
            }
            if (ct.IsCancellationRequested) return;

            if (outcome.Stop)
            {
                Set(gen, _ => new LinkStatus(LinkState.Refused, p.Endpoint, Problem: outcome.Problem));
                return;
            }
            if (outcome.Welcomed) wait = timings.RetryFirst;
            if (outcome.Slow) wait = timings.RetryMax;
            Set(gen, _ => new LinkStatus(LinkState.Connecting, p.Endpoint, Problem: outcome.Problem));

            try
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            // Doubling, so a server that is off for the night is not hammered, up to RetryMax so a
            // server that comes back is found within a minute.
            wait = TimeSpan.FromTicks(Math.Min(wait.Ticks * 2, timings.RetryMax.Ticks));
        }
    }

    // One connection: TLS pinned to the paired fingerprint, Hello, then the conversation until it ends.
    async Task<Outcome> DialOnce(Pairing p, long gen, CancellationToken ct)
    {
        // A pairing whose fingerprint does not decode cannot match any certificate: same as changed.
        var pinned = LinkWire.FromBase64(p.Fingerprint);
        if (pinned.HasNoValue) return new Outcome(true, CertificateChanged, false);

        var changed = false;
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.Zero;
        // Only the pinned certificate. SslPolicyErrors are ignored on purpose: the certificate is
        // self-signed and the host is an address, so the chain and name checks always fail; the
        // pin is the check, and it is stronger than either.
        ws.Options.RemoteCertificateValidationCallback = (_, cert, _, _) =>
        {
            var ok = cert is not null && CryptographicOperations.FixedTimeEquals(LinkCertificate.Fingerprint(cert), pinned.Value);
            changed = !ok;
            return ok;
        };

        // A stored address that cannot be dialed at all will not get better by retrying.
        var uri = LinkUri(p.Endpoint);
        if (uri.IsFailure) return new Outcome(true, uri.Error, false);

        var connected = await Connect(ws, uri.Value, ct).ConfigureAwait(false);
        // A different certificate is either the server reset (new certificate) or someone in the
        // middle. Either way dialing again cannot help and must not send the key: stop, and say so.
        if (connected.IsFailure)
            return changed ? new Outcome(true, CertificateChanged, false) : new Outcome(false, NoAnswer(p.Endpoint), false);

        var hello = new Hello(LinkProtocol.Version, p.ClientKey, me.Machine, me.AppVersion) { Features = me.Features };
        if ((await LinkWire.Send(ws, hello, ct).ConfigureAwait(false)).IsFailure)
            return new Outcome(false, null, false);

        var answer = await ReceiveFirst(ws, ct).ConfigureAwait(false);
        switch (answer.IsSuccess ? answer.Value : null)
        {
            // A Welcome from a different machine id than the one paired: the server's Deskbar was reset (a new id) or
            // another Deskbar now answers with this certificate. Either way this pairing no longer names the machine that
            // answers, and the server id the host lists and the one sessions are marked with must never part, so it stops
            // like the key refusal: only pairing again fixes it.
            case Welcome w when w.ServerId != p.ServerId:
                await LinkWire.Close(ws, ct).ConfigureAwait(false);
                return new Outcome(true, ServerIdChanged, false);

            case Welcome w:
                // The channel exists before anyone is told Connected, so an app send that reacts to
                // Connected finds it. It is published only for this generation's connection.
                var channel = new LinkChannel(ws);
                lock (gate)
                    if (gen == generation) talking = channel;
                try
                {
                    Set(gen, _ => new LinkStatus(LinkState.Connected, p.Endpoint, w.Machine, w.AppVersion, DateTimeOffset.UtcNow)
                    {
                        // A JSON null inside the list would read as a null element; none reach the app.
                        PeerFeatures = w.Features.OfType<string>().ToValueList(),
                        PeerId = w.ServerId,
                        // What the server said about its machine (server-first placement PR 2); null from an older server.
                        PeerHost = w.Host,
                    });
                    await LinkWire.Converse(channel, timings,
                        () => Set(gen, s => s.State == LinkState.Connected ? s with { LastSeen = DateTimeOffset.UtcNow } : s),
                        m => Deliver(gen, m),
                        ct).ConfigureAwait(false);
                }
                finally
                {
                    channel.Close();
                    lock (gate)
                        if (talking == channel) talking = null;
                }
                return new Outcome(false, null, true);

            // "key" is for the person to fix (pair again); redialing would only be refused again.
            // "protocol" is fixed by updating the older Deskbar, which then answers without anyone
            // touching this PC: keep dialing, at the slow interval. Anything else may pass, so it is
            // retried with the reason shown.
            case Refused r:
                await LinkWire.Close(ws, ct).ConfigureAwait(false);
                return new Outcome(r.Reason is "key", Explain(r), false) { Slow = r.Reason is "protocol" };

            default:
                return new Outcome(false, null, false);
        }
    }

    // An app message from this generation's connection; one from a loop that is winding down after
    // Pair or Unpair replaced it is dropped. Raised outside the lock.
    void Deliver(long gen, LinkMessage m)
    {
        bool live;
        lock (gate) live = gen == generation;
        if (live) received.OnNext(m);
    }

    // wss://endpoint/deskbar-link, or a failure when the endpoint is not something a URI can hold.
    // LinkEndpoint.Parse already refuses such hosts, but a LinkEndpoint can be built without Parse
    // and a stored pairing may predate that check; new Uri would throw UriFormatException out of
    // Pair's Result contract, so this asks first.
    static Result<Uri> LinkUri(string endpoint) =>
        Uri.TryCreate($"wss://{endpoint}{LinkProtocol.Path}", UriKind.Absolute, out var uri)
        && uri.HostNameType != UriHostNameType.Unknown
            ? uri
            : Result.Failure<Uri>(InvalidAddress);

    const string InvalidAddress = "That server address is not valid.";

    // The WebSocket handshake over TLS, within OpeningLimit. Failures of any network kind are a
    // failure result; the certificate callback has already recorded whether the pin was the cause.
    static async Task<Result> Connect(ClientWebSocket ws, Uri uri, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LinkWire.OpeningLimit);
        try
        {
            await ws.ConnectAsync(uri, limit.Token).ConfigureAwait(false);
            return Result.Success();
        }
        catch (Exception e) when (LinkWire.IsExpected(e) || e is HttpRequestException)
        {
            return Result.Failure(e.Message);
        }
    }

    // The server's answer to Hello or PairRequest, within OpeningLimit.
    static async Task<Result<LinkMessage>> ReceiveFirst(WebSocket ws, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(LinkWire.OpeningLimit);
        return await LinkWire.Receive(ws, limit.Token).ConfigureAwait(false);
    }

    // Stops dialing, closes the link, and waits a few seconds at most for the loops to end.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        disposing.Cancel();
        Task running;
        lock (gate) running = loops;
        try
        {
            await running.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Timeout: a loop stuck past cancellation, whose socket dies with the process. Any
            // other exception can only be a Status subscriber that threw inside a loop; a dispose
            // must not throw either way.
        }
        status.Complete();
        received.OnCompleted();
    }
}
