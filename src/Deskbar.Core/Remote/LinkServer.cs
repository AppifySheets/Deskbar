using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Remote;

// The always-on PC's end of the link. It listens on one private address, speaks TLS with its own
// self-signed certificate, upgrades to a WebSocket by hand, and then either pairs a new client
// (PairRequest, checked against the code on screen) or welcomes a paired one (Hello, checked
// against the stored key hash). One client at a time; a newer authenticated connection replaces
// an older one, so a laptop that woke on another network takes over from its own stale socket.
//
// Threads: the accept loop and every connection run on the thread pool. State (the connected
// client, the pairing window, what Listening shows) lives behind one lock; status is published
// outside it through LatestStatus.
public sealed class LinkServer : IAsyncDisposable
{
    // The request head of the upgrade is a few hundred bytes; 8 KB is a ceiling against a peer that
    // streams headers forever.
    const int MaxHead = 8 * 1024;

    // Connections not yet past their first message (TLS, upgrade, Hello or PairRequest). Each may
    // sit for up to OpeningLimit, so without a cap anyone who can reach the port could hold
    // sockets and tasks open by the thousand without ever proving anything. One real client needs
    // one slot at a time; 16 leaves room for retries and a pairing at once.
    const int MaxOpening = 16;

    // The pause after a failed accept (see AcceptLoop).
    static readonly TimeSpan AcceptRetry = TimeSpan.FromMilliseconds(250);

    // How often a connected client's last-seen time is written to the store while it stays
    // connected. Every connect writes at once; heartbeats (every 20 s) write at most this often, so
    // a restart loses at most this much of "last seen" and the disk is not touched three times a minute.
    static readonly TimeSpan SeenWriteEvery = TimeSpan.FromMinutes(5);

    readonly TcpListener listener;
    readonly X509Certificate2 certificate;
    readonly LinkIdentity me;
    readonly ISecretStore secrets;
    readonly LinkTimings timings;
    readonly string endpoint;
    readonly CancellationTokenSource stopping = new();
    readonly LatestStatus status;
    readonly Task accepting;

    // Connections in flight, so DisposeAsync can wait for them. Keyed by a running number.
    readonly ConcurrentDictionary<long, Task> connections = new();
    long nextConnection;
    int opening;
    int disposed;

    // Guarded by gate.
    readonly object gate = new();
    PairingWindow? window;
    Peer? current;
    string? pairedMachine;
    DateTimeOffset? lastSeen;
    // When last seen was last written to the store (see SeenWriteEvery).
    DateTimeOffset seenWritten;

    // The client on the other end of an authenticated connection. Id tells two connections from
    // the same machine apart (a stale socket and its replacement). KeyHash names its stored record,
    // which is where its last-seen time is written.
    sealed record Peer(long Id, WebSocket Socket, string Machine, string Version, DateTimeOffset LastSeen, string KeyHash)
    {
        // What the client listed in its Hello (LinkFeatures).
        public ValueList<string> Features { get; init; } = [];

        // The connection's channel, set once its Welcome has gone out. Until then the peer is
        // current (it owns the key check and the replacement) but not yet Connected: Status shows
        // Connected and Send works only with a channel, so an app send can never race the Welcome
        // on the socket or reach the client before it (which would read as an unexpected first
        // answer and make it redial). Kept on the peer, not beside it, so whatever clears current
        // (a replacement, Forget, a new pairing) clears the channel with it.
        public LinkChannel? Channel { get; init; }
    }

    // App messages from the client (everything but Ping). Synchronized: during a replacement the old
    // and the new connection's receive loops may both deliver for a moment, and Rx subscribers must
    // not be called concurrently.
    readonly ISubject<LinkMessage> received = Subject.Synchronize(new Subject<LinkMessage>());

    LinkServer(TcpListener listener, X509Certificate2 certificate, LinkIdentity me, ISecretStore secrets, LinkTimings timings, string endpoint,
        PairedClient? paired)
    {
        this.listener = listener;
        this.certificate = certificate;
        this.me = me;
        this.secrets = secrets;
        this.timings = timings;
        this.endpoint = endpoint;
        // The paired client as stored, last-seen time included, so a restarted server still says
        // when it was last seen instead of "has not connected yet".
        pairedMachine = paired?.Machine;
        lastSeen = paired?.LastSeen;
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Fingerprint = LinkCertificate.Fingerprint(certificate);
        status = new LatestStatus(Snapshot);
        accepting = Task.Run(AcceptLoop);
    }

    // Loads the certificate (making and saving one the first time), binds, and starts accepting.
    // The only expected failures are a store that will not save and an address that will not bind.
    //
    // Everything that can THROW (reading the stored client keys and the certificate: a secret store may let an IO error
    // propagate) is done BEFORE the port is bound. A throw after Listen would leak the bound socket, and every retry
    // 30 s later would then report "in use" until a garbage collection. After Listen nothing here throws.
    public static Result<LinkServer> Start(IPAddress address, int port, LinkIdentity me, ISecretStore secrets, LinkTimings timings)
    {
        var paired = ClientKeys.From(secrets).Clients.FirstOrDefault();
        return LoadCertificate(secrets).Bind(certificate => Listen(address, port).Match(
            listener => Result.Success(new LinkServer(listener, certificate, me, secrets, timings,
                new LinkEndpoint(address.ToString(), ((IPEndPoint)listener.LocalEndpoint).Port).ToString(), paired)),
            error =>
            {
                certificate.Dispose();
                return Result.Failure<LinkServer>(error);
            }));
    }

    // The stored certificate, or a new one saved for next time. Bytes that no longer load (a
    // damaged file) are replaced rather than refused: the server must come up, and a paired client
    // then sees "certificate changed" and is told to pair again, which is the honest outcome.
    static Result<X509Certificate2> LoadCertificate(ISecretStore secrets)
    {
        var stored = secrets.Load(SecretNames.ServerCertificate).Bind(TryLoad);
        if (stored.HasValue) return stored.Value;
        var pfx = LinkCertificate.NewPfx();
        return secrets.Save(SecretNames.ServerCertificate, pfx).Map(() => LinkCertificate.Load(pfx));
    }

    static Maybe<X509Certificate2> TryLoad(byte[] pfx)
    {
        try { return LinkCertificate.Load(pfx); }
        catch (CryptographicException) { return Maybe<X509Certificate2>.None; }
    }

    // Binds the given address only, never "any": the link is offered on the private interface the
    // person picked and nowhere else.
    static Result<TcpListener> Listen(IPAddress address, int port)
    {
        var listener = new TcpListener(address, port);
        try
        {
            listener.Start();
            return listener;
        }
        catch (SocketException e)
        {
            listener.Dispose();
            return Result.Failure<TcpListener>($"{address}:{port} is in use or not on this machine: {e.Message}");
        }
    }

    // The bound port; differs from the one asked for only when that was 0. Read once at start,
    // because a stopped listener no longer reports it.
    public int Port { get; }

    public IObservable<LinkStatus> Status => status.Observable;

    // App messages from the connected client, raised on its receive loop and never under a lock of
    // ours. Handlers must hand off at once (see LinkWire.Converse); the App observes on its dispatcher.
    public IObservable<LinkMessage> Received => received.AsObservable();

    // Sends an app message to the connected client. Fails with "not connected" when no client is
    // past Welcome, and with the socket's error when the connection breaks under it. Safe from any
    // thread: the channel takes turns with the heartbeat.
    public Task<Result> Send(LinkMessage m)
    {
        LinkChannel? channel;
        lock (gate) channel = current?.Channel;
        return channel is null
            ? Task.FromResult(Result.Failure("not connected"))
            : channel.Send(m, stopping.Token);
    }

    // SHA-256 of the certificate, what a paired client pins and what the pairing proof signs.
    public byte[] Fingerprint { get; }

    // A new one-time code, valid for PairingLife from now. Any earlier code stops working at once,
    // so only the code on screen pairs. Code comes formatted for showing (XXXXX-XXXXX); the client
    // normalizes whatever is typed.
    public (string Code, DateTimeOffset Until) NewPairingCode(DateTimeOffset now)
    {
        var code = PairingCode.New();
        var until = now + timings.PairingLife;
        lock (gate) window = new PairingWindow(code, until);
        return (PairingCode.Format(code), until);
    }

    // Forgets the paired client: its key hash is deleted and its connection, if any, is cut. When it
    // dials again its Hello is refused with "key", which it shows as "pair again".
    public Result Forget()
    {
        Peer? dropped = null;
        Result deleted;
        // Under the lock so a Hello being checked right now cannot slip in between the delete and
        // the drop and stay connected with a key that no longer exists.
        lock (gate)
        {
            deleted = secrets.Delete(SecretNames.ClientKeys);
            if (deleted.IsSuccess)
            {
                dropped = current;
                current = null;
                pairedMachine = null;
                lastSeen = null;
            }
        }
        dropped?.Socket.Abort();
        status.Publish();
        return deleted;
    }

    // What Status shows, read from state. Called by LatestStatus under no lock of ours.
    LinkStatus Snapshot()
    {
        lock (gate)
            return current is { Channel: not null } c
                ? new LinkStatus(LinkState.Connected, endpoint, c.Machine, c.Version, c.LastSeen) { PeerFeatures = c.Features }
                : new LinkStatus(LinkState.Listening, endpoint, pairedMachine, null, pairedMachine is null ? null : lastSeen);
    }

    async Task AcceptLoop()
    {
        while (!stopping.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await listener.AcceptTcpClientAsync(stopping.Token).ConfigureAwait(false);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                // Stopping. Whatever the accept threw: cancellation, a disposed socket, or the
                // InvalidOperationException of a listener that DisposeAsync stopped between the
                // loop's check and this call.
                return;
            }
            catch (Exception)
            {
                // A connection reset before we accepted it, or something unforeseen. The next
                // accept may be fine, and one bad caller must never stop the listener. The pause
                // keeps an error that repeats on every accept from spinning a core on the
                // always-on server.
                try
                {
                    await Task.Delay(AcceptRetry, stopping.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                continue;
            }

            // Over the cap: closed at once, before TLS costs anything.
            if (Interlocked.Increment(ref opening) > MaxOpening)
            {
                Interlocked.Decrement(ref opening);
                tcp.Dispose();
                continue;
            }

            var id = Interlocked.Increment(ref nextConnection);
            var serving = Task.Run(() => Serve(tcp));
            connections[id] = serving;
            _ = serving.ContinueWith(_ => connections.TryRemove(id, out var _), TaskScheduler.Default);
        }
    }

    // One connection from start to end. Never throws: whatever goes wrong here ends this connection
    // only, never the accept loop or the process. It holds one of the MaxOpening slots until its
    // first message is in (or it ends), so a paired client in a long conversation holds none.
    async Task Serve(TcpClient tcp)
    {
        var released = 0;
        void Release()
        {
            if (Interlocked.Exchange(ref released, 1) == 0) Interlocked.Decrement(ref opening);
        }

        try
        {
            using (tcp)
            await using (var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false))
            {
                var opened = await Open(ssl).ConfigureAwait(false);
                if (opened.IsFailure) return;
                using var ws = opened.Value;
                await Converse(ws, Release).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // Expected network failures (TLS refused by a client that pins another certificate, a
            // reset mid-handshake) and anything unforeseen alike: the connection is over, the
            // server is not. There is no log in Core; the client side shows what went wrong.
        }
        finally
        {
            Release();
        }
    }

    // TLS, the HTTP upgrade and the WebSocket, all within OpeningLimit.
    async Task<Result<WebSocket>> Open(SslStream ssl)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
        limit.CancelAfter(LinkWire.OpeningLimit);

        // No client certificate: the client proves itself inside the link, with the pairing proof
        // or its key, so TLS only has to authenticate the server and encrypt.
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate,
            ClientCertificateRequired = false,
        }, limit.Token).ConfigureAwait(false);

        var head = await ReadHead(ssl, limit.Token).ConfigureAwait(false);
        var key = head.Bind(WebSocketUpgrade.ReadKey);
        if (key.IsFailure) return Result.Failure<WebSocket>(key.Error);

        await ssl.WriteAsync(Encoding.ASCII.GetBytes(WebSocketUpgrade.Answer(key.Value)), limit.Token).ConfigureAwait(false);
        await ssl.FlushAsync(limit.Token).ConfigureAwait(false);

        // KeepAliveInterval zero: the link runs its own heartbeat, which also measures silence.
        return WebSocket.CreateFromStream(ssl, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
    }

    // The HTTP request head, up to the blank line, without it. Read one byte at a time so not a
    // byte of what follows is consumed (SslStream buffers underneath, so this is not a syscall per
    // byte). Fails past MaxHead or when the peer closes first.
    static async Task<Result<string>> ReadHead(SslStream ssl, CancellationToken ct)
    {
        var bytes = new List<byte>(512);
        var one = new byte[1];
        while (bytes.Count < MaxHead)
        {
            if (await ssl.ReadAsync(one, ct).ConfigureAwait(false) == 0)
                return Result.Failure<string>("closed before the request ended");
            bytes.Add(one[0]);
            if (bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray(), 0, bytes.Count - 4);
        }
        return Result.Failure<string>("request head too long");
    }

    // The first message decides what this connection is. It must come within OpeningLimit.
    // firstMessageIn frees the connection's opening slot: from here on it is either answered at once
    // (a refusal, a pairing) or authenticated.
    async Task Converse(WebSocket ws, Action firstMessageIn)
    {
        Result<string> first;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token))
        {
            limit.CancelAfter(LinkWire.OpeningLimit);
            // The opening limit, not the conversation's: nobody has proved anything yet.
            first = await LinkWire.ReceiveText(ws, LinkWire.OpeningFrame, limit.Token).ConfigureAwait(false);
        }
        firstMessageIn();
        if (first.IsFailure) return;

        // The protocol number is checked before anything else is looked at, before the message is
        // even parsed: a peer on another protocol may send messages this version cannot read, and
        // "protocol" is the one refusal a person can act on (update the older Deskbar).
        if (LinkJson.PeekProtocol(first.Value) is { HasValue: true } protocol && protocol.Value != LinkProtocol.Version)
        {
            await Refuse(ws, "protocol").ConfigureAwait(false);
            return;
        }

        var message = LinkJson.Read(first.Value);
        var handling = (message.IsSuccess ? message.Value : null) switch
        {
            PairRequest p => Pair(ws, p),
            Hello h => Welcome(ws, h),
            // Unreadable, missing fields, or a message that has no business coming first.
            _ => Refuse(ws, "message"),
        };
        await handling.ConfigureAwait(false);
    }

    Task Refuse(WebSocket ws, string reason) =>
        LinkWire.SendAndClose(ws, new Refused(reason, LinkProtocol.Version, me.Machine), stopping.Token);

    // A client that wants to pair. Its proof is the code over "client", the fingerprint it saw and
    // its nonce (PairingProof); checking it against OUR fingerprint is what defeats a man in the
    // middle, who would have shown the client a different certificate. The window counts wrong
    // tries and locks after five, so the 50-bit code cannot be guessed online.
    async Task Pair(WebSocket ws, PairRequest request)
    {
        PairingWindow? open;
        lock (gate) open = window;
        // No code on screen means no code can be right; "expired" tells the person to make one.
        if (open is null)
        {
            await Refuse(ws, "expired").ConfigureAwait(false);
            return;
        }

        // A proof that is not base64 is still a try with the code, and a wrong one: it counts
        // against the window like any other wrong proof (an empty array never matches). Check must
        // not get a null array, and the reader guarantees Proof is not null.
        var proof = LinkWire.FromBase64(request.Proof).GetValueOrDefault([]);
        // The same for a nonce that is not base64: the client signed whatever bytes it sent, so a
        // nonce we cannot read makes its proof unverifiable, which is a wrong proof.
        var nonce = LinkWire.FromBase64(request.Nonce).GetValueOrDefault([]);
        var checkedProof = open.Check(proof, Fingerprint, nonce, DateTimeOffset.UtcNow);
        if (checkedProof.IsFailure)
        {
            await Refuse(ws, checkedProof.Error).ConfigureAwait(false);
            return;
        }

        // 32 random bytes from the OS generator. Only its hash is stored here; the client keeps the key.
        var key = RandomNumberGenerator.GetBytes(32);
        Peer? replaced = null;
        Result saved;
        lock (gate)
        {
            saved = ClientKeys.From(secrets).Pair(request.Machine, key, DateTimeOffset.UtcNow).SaveTo(secrets);
            if (saved.IsSuccess)
            {
                // The new pairing replaces the old one, whose key is now gone: drop its connection.
                replaced = current;
                current = null;
                pairedMachine = request.Machine;
                lastSeen = null;
            }
        }
        replaced?.Socket.Abort();
        status.Publish();

        if (saved.IsFailure)
        {
            await Refuse(ws, "store").ConfigureAwait(false);
            return;
        }
        // The grant carries our half of the proof: the code over our fingerprint, the client's nonce
        // and every field of the grant, so the client can tell this answer came from the PC that
        // shows the code (see PairingProof). It is made over the grant with an empty proof and then
        // filled in; Server ignores the ServerProof field, so the two agree.
        var unsigned = new PairGranted(me.MachineId, me.Machine, me.AppVersion, Convert.ToBase64String(key), "");
        var grant = unsigned with { ServerProof = Convert.ToBase64String(open.ServerProof(Fingerprint, nonce, unsigned)) };
        // The client closes this connection after storing the key, then dials again with Hello.
        await LinkWire.SendAndClose(ws, grant, stopping.Token).ConfigureAwait(false);
    }

    // A paired client coming back. Its key is checked against the stored hash; a match makes this
    // the connected client, replacing any older connection.
    async Task Welcome(WebSocket ws, Hello hello)
    {
        var key = LinkWire.FromBase64(hello.ClientKey);
        Peer? peer = null;
        Peer? replaced = null;
        // The key check and becoming current happen under one lock, so Forget cannot run between them.
        lock (gate)
        {
            var keys = ClientKeys.From(secrets);
            if (key.HasValue && keys.Find(key.Value).TryGetValue(out var known))
            {
                peer = new Peer(Interlocked.Increment(ref nextConnection), ws, hello.Machine, hello.AppVersion, DateTimeOffset.UtcNow, known.KeyHash)
                {
                    // A JSON null inside the list would read as a null element; none reach the app.
                    Features = hello.Features.OfType<string>().ToValueList(),
                };
                replaced = current;
                current = peer;
                lastSeen = peer.LastSeen;
                // Every connect is written at once: it is rare, and it is the moment a restart must not lose.
                WriteSeen(keys, peer);
            }
        }
        if (peer is null)
        {
            await Refuse(ws, "key").ConfigureAwait(false);
            return;
        }

        replaced?.Socket.Abort();
        var channel = new LinkChannel(ws);
        try
        {
            // Welcome first, through the channel, and only then does the peer get its channel (see
            // Peer.Channel): nothing may reach the client before its Welcome. Connected is published
            // after that, so whoever reacts to Connected by sending finds the channel.
            var welcome = new Welcome(me.MachineId, me.Machine, me.AppVersion) { Features = me.Features, Host = me.Host };
            if ((await channel.Send(welcome, stopping.Token).ConfigureAwait(false)).IsSuccess)
            {
                lock (gate)
                    if (current?.Id == peer.Id) current = current with { Channel = channel };
                // Inside the try: if a subscriber throws here, the finally below still clears
                // current, so Status cannot be left showing a Connected client that is gone.
                status.Publish();
                await LinkWire.Converse(channel, timings, () => Heard(peer.Id), m => Deliver(peer.Id, m), stopping.Token).ConfigureAwait(false);
            }
        }
        finally
        {
            // Over, by silence, by the client leaving, by replacement or by Forget. Only the peer
            // that is still current changes state; a replaced one has nothing left to say. The
            // channel is closed either way, so a send that picked it up a moment ago fails at once.
            channel.Close();
            lock (gate)
                if (current?.Id == peer.Id)
                {
                    lastSeen = current.LastSeen;
                    current = null;
                }
            status.Publish();
        }
    }

    // An app message from a connection: passed on only while that connection is the current client,
    // so a replaced socket's last words do not reach the app as if the new one had said them.
    // Raised outside the lock.
    void Deliver(long id, LinkMessage m)
    {
        bool live;
        lock (gate) live = current?.Id == id;
        if (live) received.OnNext(m);
    }

    void Heard(long id)
    {
        lock (gate)
            if (current?.Id == id)
            {
                current = current with { LastSeen = DateTimeOffset.UtcNow };
                // A heartbeat writes only once SeenWriteEvery has passed since the last write.
                if (current.LastSeen - seenWritten >= SeenWriteEvery) WriteSeen(ClientKeys.From(secrets), current);
            }
        status.Publish();
    }

    // Writes the peer's last-seen time into its stored record. Called under gate, so it cannot race
    // Forget or a new pairing: a record that is gone by now (Seen gives None) is not written back.
    // Best effort: a store that will not save, or will not read (DPAPI may let an IO error through),
    // only costs the time after a restart, so it must not end the connection that is being served.
    void WriteSeen(ClientKeys keys, Peer peer)
    {
        try
        {
            keys.Seen(peer.KeyHash, peer.LastSeen).Tap(k => k.SaveTo(secrets));
            seenWritten = peer.LastSeen;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Tried again at the next heartbeat past SeenWriteEvery, or at the next connect.
        }
    }

    // Stops listening (the port is free when this returns), cuts every connection, and waits a few
    // seconds at most for them to finish. Safe to call twice.
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        stopping.Cancel();
        listener.Stop();
        Peer? connected;
        lock (gate) connected = current;
        connected?.Socket.Abort();

        // The accept loop first: until it has returned it may still add a connection, which the
        // second wait would then miss.
        var deadline = Task.Delay(TimeSpan.FromSeconds(5));
        try
        {
            await Task.WhenAny(accepting, deadline).ConfigureAwait(false);
            await Task.WhenAny(Task.WhenAll(connections.Values), deadline).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // WhenAny does not throw for its tasks; this is only so DisposeAsync never throws.
            // A connection stuck past every cancellation is left behind: its socket dies with the
            // process, and the listener is already closed, so the port is free regardless.
        }

        // The PFX import wrote the private key to a temporary key file; Dispose deletes it.
        certificate.Dispose();
        status.Complete();
        received.OnCompleted();
        // stopping is deliberately not disposed: a connection that outlived the wait above may
        // still read stopping.Token, which throws on a disposed source. Cancelled and timer-free,
        // it holds nothing that needs releasing.
    }
}
