using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The server and the client of the link over real loopback sockets, with real TLS and a real
// WebSocket. Timings are fast (heartbeat 100 ms, silence 400 ms, redial 50 ms doubling to 200 ms)
// so the whole class runs in seconds; waits on Status have a 5 s ceiling.
public class LinkLoopbackTests
{
    static readonly LinkTimings Fast = new(
        TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), TimeSpan.FromMinutes(10));

    // For the tests about app messages rather than heartbeats. Fast's 400 ms silence limit is what
    // the heartbeat tests measure, but on a loaded CI runner (50 sends queued on the thread pool at
    // once) a heartbeat can arrive late, the link is dropped as silent, and the sends after it fail
    // with "not connected" (Deskbar-reports #67). A minute of allowed silence takes that drop out of
    // the tests that never meant to test it; the heartbeat itself still goes every 100 ms, which is
    // why Heartbeats_keep_last_seen_moving uses it too (Deskbar-reports #99).
    static readonly LinkTimings Steady = Fast with { SilenceLimit = TimeSpan.FromMinutes(1) };

    static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(5);

    static readonly LinkIdentity ServerMe = new(Guid.NewGuid(), "BIGBOX", "2.6.200");
    static readonly LinkIdentity ClientMe = new(Guid.NewGuid(), "LAPTOP", "2.6.201");

    static LinkServer StartServer(ISecretStore secrets, int port = 0, LinkTimings? timings = null) =>
        LinkServer.Start(IPAddress.Loopback, port, ServerMe, secrets, timings ?? Fast).Value;

    static LinkEndpoint EndpointOf(LinkServer server) => new("127.0.0.1", server.Port);

    static Task<LinkStatus> Reach(IObservable<LinkStatus> status, Func<LinkStatus, bool> wanted) =>
        status.FirstAsync(wanted).Timeout(Ceiling).ToTask();

    // Pairs a fresh client with the server and waits until both see the link up.
    static async Task<LinkClient> PairedClient(LinkServer server, ISecretStore clientSecrets, LinkTimings? timings = null)
    {
        var client = new LinkClient(ClientMe, clientSecrets, timings ?? Fast);
        var (code, _) = server.NewPairingCode(DateTimeOffset.UtcNow);
        var paired = await client.Pair(EndpointOf(server), code);
        Assert.True(paired.IsSuccess, paired.IsFailure ? paired.Error : "");
        await Reach(client.Status, s => s.State == LinkState.Connected);
        await Reach(server.Status, s => s.State == LinkState.Connected);
        return client;
    }

    // A WebSocket that accepts any certificate, for talking to the server as a stranger would.
    static async Task<ClientWebSocket> RawSocket(LinkServer server)
    {
        var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        using var timeout = new CancellationTokenSource(Ceiling);
        await ws.ConnectAsync(new Uri($"wss://127.0.0.1:{server.Port}{LinkProtocol.Path}"), timeout.Token);
        return ws;
    }

    static async Task Send(ClientWebSocket ws, LinkMessage m)
    {
        using var timeout = new CancellationTokenSource(Ceiling);
        await ws.SendAsync(Encoding.UTF8.GetBytes(LinkJson.Write(m)), WebSocketMessageType.Text, true, timeout.Token);
    }

    static async Task<LinkMessage> Receive(ClientWebSocket ws)
    {
        using var timeout = new CancellationTokenSource(Ceiling);
        var buffer = new byte[64 * 1024];
        var r = await ws.ReceiveAsync(buffer, timeout.Token);
        Assert.Equal(WebSocketMessageType.Text, r.MessageType);
        return LinkJson.Read(Encoding.UTF8.GetString(buffer, 0, r.Count)).Value;
    }

    [Fact]
    public async Task Loopback_pairs_then_connects()
    {
        var serverSecrets = new MemorySecretStore();
        var clientSecrets = new MemorySecretStore();
        await using var server = StartServer(serverSecrets);
        await using var client = new LinkClient(ClientMe, clientSecrets, Fast);
        Assert.Equal(LinkState.Listening, (await Reach(server.Status, _ => true)).State);
        Assert.Equal(LinkState.NotPaired, (await Reach(client.Status, _ => true)).State);

        var (code, until) = server.NewPairingCode(DateTimeOffset.UtcNow);
        Assert.True(until > DateTimeOffset.UtcNow);
        var paired = await client.Pair(EndpointOf(server), code);

        Assert.True(paired.IsSuccess, paired.IsFailure ? paired.Error : "");
        var stored = PairingList.From(clientSecrets).Items.TryFirst();
        Assert.True(stored.HasValue);
        Assert.Equal(server.Fingerprint, Convert.FromBase64String(stored.Value.Fingerprint));
        Assert.Equal(ServerMe.MachineId, stored.Value.ServerId);

        var onClient = await Reach(client.Status, s => s.State == LinkState.Connected);
        var onServer = await Reach(server.Status, s => s.State == LinkState.Connected);
        Assert.Equal(ServerMe.Machine, onClient.PeerMachine);
        Assert.Equal(ServerMe.AppVersion, onClient.PeerVersion);
        Assert.Equal(ClientMe.Machine, onServer.PeerMachine);
        Assert.Equal(ClientMe.AppVersion, onServer.PeerVersion);
    }

    [Fact]
    public async Task Loopback_wrong_code_is_refused()
    {
        var clientSecrets = new MemorySecretStore();
        await using var server = StartServer(new MemorySecretStore());
        await using var client = new LinkClient(ClientMe, clientSecrets, Fast);
        var (code, _) = server.NewPairingCode(DateTimeOffset.UtcNow);
        var other = PairingCode.Format(PairingCode.New());
        Assert.NotEqual(code, other);

        var paired = await client.Pair(EndpointOf(server), other);

        Assert.True(paired.IsFailure);
        Assert.Contains("code", paired.Error);
        Assert.True(PairingList.From(clientSecrets).Items.TryFirst().HasNoValue);
    }

    [Fact]
    public async Task A_code_that_is_not_ten_letters_and_digits_never_dials()
    {
        await using var client = new LinkClient(ClientMe, new MemorySecretStore(), Fast);
        var paired = await client.Pair(new LinkEndpoint("127.0.0.1", 1), "ABC");
        Assert.Equal("That code is not 10 letters and digits.", paired.Error);
    }

    [Fact]
    public async Task Heartbeats_keep_last_seen_moving()
    {
        // Steady, not Fast: the heartbeat still goes every 100 ms, but a late one on a loaded CI
        // runner no longer drops the link as silent. A drop and redial would also move LastSeen, so
        // with Fast the test could pass without a single heartbeat arriving, and it could fail when
        // the redial took longer than the wait (Deskbar-reports #99). The silence limit has its own
        // tests below.
        await using var server = StartServer(new MemorySecretStore(), timings: Steady);
        await using var client = await PairedClient(server, new MemorySecretStore(), Steady);

        // Three different LastSeen values means it advanced at least twice. That takes about 200 ms
        // on an idle machine; the wait is the class's 5 s ceiling, not the 1 s it once was, which a
        // loaded runner overran (Deskbar-reports #99). Both sides are watched at once, so the two
        // waits overlap instead of adding up.
        Task<IList<DateTimeOffset?>> ThreeLastSeens(IObservable<LinkStatus> status) =>
            status.Where(s => s.State == LinkState.Connected)
                .Select(s => s.LastSeen)
                .DistinctUntilChanged()
                .Take(3)
                .ToList()
                .Timeout(Ceiling)
                .ToTask();

        var clientWatch = ThreeLastSeens(client.Status);
        var serverWatch = ThreeLastSeens(server.Status);
        var seenByClient = await clientWatch;
        var seenByServer = await serverWatch;
        Assert.Equal(3, seenByClient.Count);
        Assert.Equal(3, seenByServer.Count);
        Assert.All(seenByClient.Concat(seenByServer), s => Assert.NotNull(s));
    }

    // The server closing its end (here by being disposed) is noticed at once, not after the silence limit.
    [Fact]
    public async Task Client_notices_a_server_that_closes_and_redials()
    {
        var serverSecrets = new MemorySecretStore();
        var clientSecrets = new MemorySecretStore();
        var server = StartServer(serverSecrets);
        var port = server.Port;
        await using var client = await PairedClient(server, clientSecrets);

        await server.DisposeAsync();
        var left = await Reach(client.Status, s => s.State != LinkState.Connected);
        Assert.Equal(LinkState.Connecting, left.State);

        await using var again = StartServer(serverSecrets, port);
        var back = await Reach(client.Status, s => s.State == LinkState.Connected);
        Assert.Equal(ServerMe.Machine, back.PeerMachine);
        await Reach(again.Status, s => s.State == LinkState.Connected);
    }

    // The sleep or pulled-cable case: both sockets stay open, nothing more arrives. A relay between
    // client and server is frozen (it keeps reading but forwards nothing), so no close or reset
    // ever reaches the client; only its silence watchdog can notice.
    [Fact]
    public async Task Client_notices_a_silent_server_and_redials()
    {
        await using var server = StartServer(new MemorySecretStore());
        await using var relay = new FreezableRelay(server.Port);
        await using var client = new LinkClient(ClientMe, new MemorySecretStore(), Fast);
        var (code, _) = server.NewPairingCode(DateTimeOffset.UtcNow);
        Assert.True((await client.Pair(new LinkEndpoint("127.0.0.1", relay.Port), code)).IsSuccess);
        await Reach(client.Status, s => s.State == LinkState.Connected);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        relay.Freeze();
        var left = await Reach(client.Status, s => s.State != LinkState.Connected);
        var noticedAfter = clock.Elapsed;

        Assert.Equal(LinkState.Connecting, left.State);
        // Not before the silence limit could have run (the last message heard came at most one
        // heartbeat before the freeze), and not long after it.
        Assert.InRange(noticedAfter, Fast.SilenceLimit - Fast.HeartbeatEvery * 2, Fast.SilenceLimit + TimeSpan.FromSeconds(1));

        // The network comes back: the redial that was waiting in the relay goes through.
        relay.Thaw();
        var back = await Reach(client.Status, s => s.State == LinkState.Connected);
        Assert.Equal(ServerMe.Machine, back.PeerMachine);
    }

    // A server address that LinkEndpoint.Parse would refuse can still reach Pair through the
    // record's constructor; it must come back as a failure, not a UriFormatException.
    [Fact]
    public async Task A_server_address_a_uri_cannot_hold_is_a_failure_not_a_throw()
    {
        await using var client = new LinkClient(ClientMe, new MemorySecretStore(), Fast);
        var paired = await client.Pair(new LinkEndpoint("my pc", 47821), PairingCode.Format(PairingCode.New()));
        Assert.Equal("That server address is not valid.", paired.Error);
    }

    [Fact]
    public async Task Client_refuses_a_changed_certificate()
    {
        var serverSecrets = new MemorySecretStore();
        var clientSecrets = new MemorySecretStore();
        var server = StartServer(serverSecrets);
        var port = server.Port;
        await using var client = await PairedClient(server, clientSecrets);

        await server.DisposeAsync();
        serverSecrets.Delete(SecretNames.ServerCertificate);
        await using var reset = StartServer(serverSecrets, port);

        var refused = await Reach(client.Status, s => s.State == LinkState.Refused);
        Assert.Equal("The server's certificate changed. If Deskbar on the server was reset, pair again.", refused.Problem);

        // No further dials: a dial would publish Connecting. Wait well past RetryMax and check
        // nothing at all was published after Refused.
        var after = new List<LinkStatus>();
        using var watch = client.Status.Skip(1).Subscribe(after.Add);
        await Task.Delay(Fast.RetryMax * 4);
        Assert.Empty(after);
    }

    [Fact]
    public async Task A_forgotten_client_is_told_to_pair_again()
    {
        await using var server = StartServer(new MemorySecretStore());
        await using var client = await PairedClient(server, new MemorySecretStore());

        Assert.True(server.Forget().IsSuccess);

        var refused = await Reach(client.Status, s => s.State == LinkState.Refused);
        Assert.Equal("The server no longer knows this PC. Pair again.", refused.Problem);
        var onServer = await Reach(server.Status, s => s.State == LinkState.Listening);
        Assert.Null(onServer.PeerMachine);
    }

    [Fact]
    public async Task Server_frees_its_port_when_disposed()
    {
        var secrets = new MemorySecretStore();
        var first = StartServer(secrets);
        var port = first.Port;
        await first.DisposeAsync();

        var second = LinkServer.Start(IPAddress.Loopback, port, ServerMe, secrets, Fast);
        Assert.True(second.IsSuccess, second.IsFailure ? second.Error : "");
        await second.Value.DisposeAsync();
    }

    [Fact]
    public async Task A_port_in_use_is_a_failure_not_a_throw()
    {
        await using var first = StartServer(new MemorySecretStore());
        var second = LinkServer.Start(IPAddress.Loopback, first.Port, ServerMe, new MemorySecretStore(), Fast);
        Assert.StartsWith($"127.0.0.1:{first.Port} is in use or not on this machine: ", second.Error);
    }

    [Fact]
    public async Task A_protocol_mismatch_is_refused_plainly()
    {
        await using var server = StartServer(new MemorySecretStore());
        using var ws = await RawSocket(server);

        await Send(ws, new Hello(99, "a2V5", "STRANGER", "9.9.9"));

        Assert.Equal(new Refused("protocol", LinkProtocol.Version, ServerMe.Machine), await Receive(ws));
    }

    // A server that speaks protocol 99 is not available, so the client side of the wording is
    // checked against a hand-made refusal such a server would send.
    [Fact]
    public void A_client_on_another_protocol_hears_which_one() =>
        Assert.Equal(
            $"BIGBOX speaks link protocol 99, this Deskbar speaks {LinkProtocol.Version}. Update the older Deskbar.",
            LinkClient.Explain(new Refused("protocol", 99, "BIGBOX")));

    [Fact]
    public async Task A_proof_that_is_not_base64_counts_as_a_wrong_code()
    {
        await using var server = StartServer(new MemorySecretStore());
        server.NewPairingCode(DateTimeOffset.UtcNow);
        using var ws = await RawSocket(server);

        await Send(ws, new PairRequest(LinkProtocol.Version, "not base64 at all!", "AAAAAAAAAAAAAAAAAAAAAA==", "STRANGER", "1.0"));

        Assert.Equal(new Refused("code", LinkProtocol.Version, ServerMe.Machine), await Receive(ws));
    }

    [Fact]
    public async Task A_hello_with_fields_missing_is_refused_not_thrown()
    {
        await using var server = StartServer(new MemorySecretStore());
        using var ws = await RawSocket(server);
        using var timeout = new CancellationTokenSource(Ceiling);

        await ws.SendAsync(Encoding.UTF8.GetBytes($"{{\"type\":\"hello\",\"protocol\":{LinkProtocol.Version}}}"), WebSocketMessageType.Text, true, timeout.Token);

        Assert.Equal(new Refused("message", LinkProtocol.Version, ServerMe.Machine), await Receive(ws));
    }

    [Fact]
    public async Task Garbage_on_one_connection_does_not_stop_the_server()
    {
        await using var server = StartServer(new MemorySecretStore());

        // Plain text where TLS is expected: that connection fails, the listener must not.
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
            await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n\r\n"));
        }

        // TLS, then a request head that is not an upgrade.
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync("127.0.0.1");
            await ssl.WriteAsync(Encoding.ASCII.GetBytes("GET /elsewhere HTTP/1.1\r\n\r\n"));
        }

        await using var client = await PairedClient(server, new MemorySecretStore());
    }

    [Fact]
    public async Task Server_drops_a_client_that_goes_quiet()
    {
        var clientSecrets = new MemorySecretStore();
        await using var server = StartServer(new MemorySecretStore());
        var key = await PairOnly(server, clientSecrets);

        // A client that says Hello and then nothing at all, not even heartbeats. The wait for its
        // Connected is subscribed BEFORE the Hello: the server drops it after 400 ms, and a test
        // thread that stalled that long would otherwise only ever see the Listening after it.
        using var ws = await RawSocket(server);
        var connected = Reach(server.Status, s => s.State == LinkState.Connected && s.PeerMachine == "QUIET");
        await Send(ws, new Hello(LinkProtocol.Version, key, "QUIET", "1.0"));
        Assert.IsType<Welcome>(await Receive(ws));
        await connected;

        // Listening names the client as it was paired (from ClientKeys), with its last-seen time.
        var dropped = await Reach(server.Status, s => s.State == LinkState.Listening);
        Assert.Equal(ClientMe.Machine, dropped.PeerMachine);
        Assert.NotNull(dropped.LastSeen);
    }

    // The server is the always-on PC, and it reboots for updates. Its last-seen time must survive
    // that, or Manage says "<PC> has not connected yet" about a client that connected an hour ago.
    [Fact]
    public async Task A_restarted_server_remembers_when_its_client_was_last_seen()
    {
        var serverSecrets = new MemorySecretStore();
        var before = DateTimeOffset.UtcNow;
        await using (var first = StartServer(serverSecrets))
        await using (await PairedClient(first, new MemorySecretStore()))
        {
        }
        var after = DateTimeOffset.UtcNow;

        await using var second = StartServer(serverSecrets);
        var listening = await Reach(second.Status, s => s.State == LinkState.Listening);

        Assert.Equal(ClientMe.Machine, listening.PeerMachine);
        Assert.NotNull(listening.LastSeen);
        Assert.InRange(listening.LastSeen.Value, before, after);
    }

    // Last seen is written on connect, not on every heartbeat: a client that stays connected
    // through a dozen heartbeats costs the store one write for the pairing and one for the connect.
    // Steady on both sides, as for Heartbeats_keep_last_seen_moving: Fast's 400 ms silence limit let a
    // loaded runner drop the link as silent during the 1.2 s wait, so the server read Listening and
    // main's Release failed on an unrelated merge (run 49611977990). Heartbeats still go every 100 ms,
    // so the dozen the test counts against still happen.
    [Fact]
    public async Task Last_seen_is_written_on_connect_not_on_every_heartbeat()
    {
        var serverSecrets = new CountingStore(new MemorySecretStore());
        await using var server = StartServer(serverSecrets, timings: Steady);
        await using var client = await PairedClient(server, new MemorySecretStore(), Steady);

        await Task.Delay(TimeSpan.FromMilliseconds(1200));

        Assert.Equal(LinkState.Connected, (await Reach(server.Status, _ => true)).State);
        Assert.Equal(2, serverSecrets.Saves(SecretNames.ClientKeys));
    }

    // Counts the saves per name, to see how often the server writes to disk.
    sealed class CountingStore(ISecretStore inner) : ISecretStore
    {
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> saves = new();

        public int Saves(string name) => saves.GetValueOrDefault(name);

        public CSharpFunctionalExtensions.Result Save(string name, byte[] bytes)
        {
            saves.AddOrUpdate(name, 1, (_, n) => n + 1);
            return inner.Save(name, bytes);
        }

        public CSharpFunctionalExtensions.Maybe<byte[]> Load(string name) => inner.Load(name);
        public CSharpFunctionalExtensions.Result Delete(string name) => inner.Delete(name);
    }

    [Fact]
    public async Task A_new_client_replaces_the_one_connected()
    {
        // A long heartbeat and silence limit, so neither a ping nor the watchdog can explain what
        // happens to the first socket in the next two seconds: only the replacement can.
        var slow = Fast with { HeartbeatEvery = TimeSpan.FromSeconds(20), SilenceLimit = TimeSpan.FromSeconds(60) };
        var clientSecrets = new MemorySecretStore();
        await using var server = LinkServer.Start(IPAddress.Loopback, 0, ServerMe, new MemorySecretStore(), slow).Value;
        var key = await PairOnly(server, clientSecrets);

        using var first = await RawSocket(server);
        var firstConnected = Reach(server.Status, s => s.State == LinkState.Connected && s.PeerMachine == "FIRST");
        await Send(first, new Hello(LinkProtocol.Version, key, "FIRST", "1.0"));
        Assert.IsType<Welcome>(await Receive(first));
        await firstConnected;

        using var second = await RawSocket(server);
        var secondConnected = Reach(server.Status, s => s.State == LinkState.Connected && s.PeerMachine == "SECOND");
        await Send(second, new Hello(LinkProtocol.Version, key, "SECOND", "1.0"));
        Assert.IsType<Welcome>(await Receive(second));
        await secondConnected;

        Assert.True(await EndsWithin(first, TimeSpan.FromSeconds(2)), "the replaced socket stayed open");
        Assert.Equal(WebSocketState.Open, second.State);
    }

    // True when the socket is closed or cut by the other side within the time; false when it is
    // still open at the end (our own timeout is told apart from the peer's close or abort).
    static async Task<bool> EndsWithin(ClientWebSocket ws, TimeSpan within)
    {
        using var timeout = new CancellationTokenSource(within);
        var buffer = new byte[64 * 1024];
        try
        {
            while (true)
                if ((await ws.ReceiveAsync(buffer, timeout.Token)).MessageType == WebSocketMessageType.Close)
                    return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (WebSocketException)
        {
            return !timeout.IsCancellationRequested;
        }
    }

    [Fact]
    public async Task Pre_pairing_connections_beyond_sixteen_are_closed_at_once()
    {
        await using var server = StartServer(new MemorySecretStore());

        // Sixteen connections that never start TLS hold every slot for the opening limit.
        var idle = new List<TcpClient>();
        try
        {
            for (var i = 0; i < 16; i++)
            {
                var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
                idle.Add(tcp);
            }

            // The seventeenth is accepted by the OS and closed by the server straight away: a read
            // sees the end (0 bytes or a reset) before the opening limit would end it.
            //
            // The wait is long because the accept loop runs on the thread pool, which the whole test
            // run shares. The close normally takes under a millisecond, but with every pool thread of
            // a 4-core process blocked it took 4.6 s (measured 2026-12-22, after a 2 s wait failed on
            // CI). It still has to stay under OpeningLimit: a server that wrongly let the seventeenth
            // in would close it only then, and that is what this test must catch. The clock starts
            // before the connect, so it always runs out before the server's own limit does.
            using var timeout = new CancellationTokenSource(LinkWire.OpeningLimit - TimeSpan.FromSeconds(2));
            using var extra = new TcpClient();
            await extra.ConnectAsync(IPAddress.Loopback, server.Port);
            try
            {
                Assert.Equal(0, await extra.GetStream().ReadAsync(new byte[1], timeout.Token));
            }
            catch (IOException)
            {
                // A reset is a close too.
            }
            catch (OperationCanceledException)
            {
                Assert.Fail("the seventeenth connection was still open near the opening limit");
            }
        }
        finally
        {
            idle.ForEach(t => t.Dispose());
        }

        // The idle ones gone, their slots free again and pairing works. The server notices each
        // close asynchronously, so the first tries may still meet a full house.
        await using var client = new LinkClient(ClientMe, new MemorySecretStore(), Fast);
        var (code, _) = server.NewPairingCode(DateTimeOffset.UtcNow);
        var deadline = DateTime.UtcNow + Ceiling;
        var paired = await client.Pair(EndpointOf(server), code);
        while (paired.IsFailure && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
            paired = await client.Pair(EndpointOf(server), code);
        }
        Assert.True(paired.IsSuccess, paired.IsFailure ? paired.Error : "");
    }

    [Fact]
    public async Task Unpair_forgets_the_server_and_stops()
    {
        var clientSecrets = new MemorySecretStore();
        await using var server = StartServer(new MemorySecretStore());
        await using var client = await PairedClient(server, clientSecrets);

        Assert.True(client.Unpair().IsSuccess);

        Assert.True(PairingList.From(clientSecrets).Items.TryFirst().HasNoValue);
        await Reach(client.Status, s => s.State == LinkState.NotPaired);
        await Reach(server.Status, s => s.State == LinkState.Listening);
    }

    // ---- app messages (remote sessions step 3, plan PR A) ----
    //
    // No app message exists yet, so these carry a Refused: any LinkMessage other than Ping counts as one after Welcome,
    // and what is tested is the plumbing, not the meaning.

    static Task<LinkMessage> Next(IObservable<LinkMessage> received) =>
        received.FirstAsync().Timeout(Ceiling).ToTask();

    [Fact]
    public async Task App_messages_cross_in_both_directions()
    {
        await using var server = StartServer(new MemorySecretStore(), timings: Steady);
        await using var client = await PairedClient(server, new MemorySecretStore(), Steady);

        var atServer = Next(server.Received);
        Assert.True((await client.Send(new Refused("to the server", 0, "X"))).IsSuccess);
        Assert.Equal(new Refused("to the server", 0, "X"), await atServer);

        var atClient = Next(client.Received);
        Assert.True((await server.Send(new Refused("to the client", 0, "Y"))).IsSuccess);
        Assert.Equal(new Refused("to the client", 0, "Y"), await atClient);
    }

    // The heartbeat and the app share one socket, which allows one send at a time: many sends at once must all
    // arrive, whole, instead of one of them throwing.
    [Fact]
    public async Task Many_sends_at_once_all_arrive()
    {
        await using var server = StartServer(new MemorySecretStore(), timings: Steady);
        await using var client = await PairedClient(server, new MemorySecretStore(), Steady);

        var all = server.Received.Take(50).ToList().Timeout(Ceiling).ToTask();
        var sends = await Task.WhenAll(Enumerable.Range(0, 50).Select(i => Task.Run(() => client.Send(new Refused($"m{i}", i, "X")))));

        Assert.All(sends, s => Assert.True(s.IsSuccess, s.IsFailure ? s.Error : ""));
        Assert.Equal(
            Enumerable.Range(0, 50).Select(i => $"m{i}").Order(),
            (await all).Cast<Refused>().Select(r => r.Reason).Order());
    }

    // After Welcome a frame may be far bigger than the 64 KB a first frame is allowed.
    [Fact]
    public async Task A_large_message_after_welcome_arrives()
    {
        await using var server = StartServer(new MemorySecretStore(), timings: Steady);
        await using var client = await PairedClient(server, new MemorySecretStore(), Steady);
        var big = new string('x', 300 * 1024);

        var atServer = Next(server.Received);
        Assert.True((await client.Send(new Refused(big, 0, "X"))).IsSuccess);

        Assert.Equal(big, ((Refused)await atServer).Reason);
    }

    [Fact]
    public async Task Send_without_a_connection_fails_plainly()
    {
        await using var server = StartServer(new MemorySecretStore());
        await using var client = new LinkClient(ClientMe, new MemorySecretStore(), Fast);

        Assert.Equal("not connected", (await client.Send(new Refused("x", 0, "X"))).Error);
        Assert.Equal("not connected", (await server.Send(new Refused("x", 0, "X"))).Error);
    }

    // A newer peer's message this build cannot read is skipped, and the link stays up: the message after it still
    // arrives. Spoken by hand as the paired client, so the frame can be one no LinkMessage writes.
    // Steady, not Fast: this hand-made client sends no heartbeats, so with Fast's 400 ms silence limit a
    // loaded runner that stalled between Welcome and the next send got the link dropped as silent, and
    // "after it" never arrived (Deskbar-reports #126, run 49725213628). The test is about skipping an
    // unknown frame, not about silence; Server_drops_a_client_that_goes_quiet covers that.
    [Fact]
    public async Task A_message_of_an_unknown_type_is_skipped_and_the_link_stays()
    {
        await using var server = StartServer(new MemorySecretStore(), timings: Steady);
        var key = await PairOnly(server, new MemorySecretStore());
        using var ws = await RawSocket(server);
        await Send(ws, new Hello(LinkProtocol.Version, key, "LAPTOP", "2.6.201"));
        Assert.IsType<Welcome>(await Receive(ws));

        var atServer = Next(server.Received);
        using var timeout = new CancellationTokenSource(Ceiling);
        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"from-the-future\",\"anything\":[1,2,3]}"), WebSocketMessageType.Text, true, timeout.Token);
        await Send(ws, new Refused("after it", 0, "X"));

        Assert.Equal(new Refused("after it", 0, "X"), await atServer);
    }

    [Fact]
    public async Task Each_side_learns_the_features_the_other_has()
    {
        var serverMe = ServerMe with { Features = ["server-thing"] };
        var clientMe = ClientMe with { Features = ["client-thing", "other"] };
        await using var server = LinkServer.Start(IPAddress.Loopback, 0, serverMe, new MemorySecretStore(), Fast).Value;
        await using var client = new LinkClient(clientMe, new MemorySecretStore(), Fast);
        var (code, _) = server.NewPairingCode(DateTimeOffset.UtcNow);
        Assert.True((await client.Pair(EndpointOf(server), code)).IsSuccess);

        var onClient = await Reach(client.Status, s => s.State == LinkState.Connected);
        var onServer = await Reach(server.Status, s => s.State == LinkState.Connected);

        Assert.Equal(["server-thing"], onClient.PeerFeatures);
        Assert.Equal(["client-thing", "other"], onServer.PeerFeatures);
    }

    // Pairs through a real client, then disposes it, so a test can speak as that client by hand.
    static async Task<string> PairOnly(LinkServer server, ISecretStore clientSecrets)
    {
        await using (var client = new LinkClient(ClientMe, clientSecrets, Fast))
        {
            var (code, _) = server.NewPairingCode(DateTimeOffset.UtcNow);
            Assert.True((await client.Pair(EndpointOf(server), code)).IsSuccess);
        }
        await Reach(server.Status, s => s.State == LinkState.Listening);
        return PairingList.From(clientSecrets).Items.TryFirst().Value.ClientKey;
    }
}
