using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The server and the client of the link over real loopback sockets, with real TLS and a real
// WebSocket. Timings are fast (heartbeat 100 ms, silence 400 ms, redial 50 ms doubling to 200 ms)
// so the whole class runs in seconds; every wait is on Status with a 5 s ceiling.
public class LinkLoopbackTests
{
    static readonly LinkTimings Fast = new(
        TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), TimeSpan.FromMinutes(10));

    static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(5);

    static readonly LinkIdentity ServerMe = new(Guid.NewGuid(), "BIGBOX", "2.6.200");
    static readonly LinkIdentity ClientMe = new(Guid.NewGuid(), "LAPTOP", "2.6.201");

    static LinkServer StartServer(ISecretStore secrets, int port = 0) =>
        LinkServer.Start(IPAddress.Loopback, port, ServerMe, secrets, Fast).Value;

    static LinkEndpoint EndpointOf(LinkServer server) => new("127.0.0.1", server.Port);

    static Task<LinkStatus> Reach(IObservable<LinkStatus> status, Func<LinkStatus, bool> wanted) =>
        status.FirstAsync(wanted).Timeout(Ceiling).ToTask();

    // Pairs a fresh client with the server and waits until both see the link up.
    static async Task<LinkClient> PairedClient(LinkServer server, ISecretStore clientSecrets)
    {
        var client = new LinkClient(ClientMe, clientSecrets, Fast);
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
        var stored = Pairing.From(clientSecrets);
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
        Assert.True(Pairing.From(clientSecrets).HasNoValue);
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
        var clientSecrets = new MemorySecretStore();
        await using var server = StartServer(new MemorySecretStore());
        await using var client = await PairedClient(server, clientSecrets);

        // Three different LastSeen values means it advanced at least twice.
        Task<IList<DateTimeOffset?>> ThreeLastSeens(IObservable<LinkStatus> status) =>
            status.Where(s => s.State == LinkState.Connected)
                .Select(s => s.LastSeen)
                .DistinctUntilChanged()
                .Take(3)
                .ToList()
                .Timeout(TimeSpan.FromSeconds(1))
                .ToTask();

        var seenByClient = await ThreeLastSeens(client.Status);
        var seenByServer = await ThreeLastSeens(server.Status);
        Assert.Equal(3, seenByClient.Count);
        Assert.Equal(3, seenByServer.Count);
        Assert.All(seenByClient.Concat(seenByServer), s => Assert.NotNull(s));
    }

    [Fact]
    public async Task Client_notices_a_silent_server_and_redials()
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
            "BIGBOX speaks link protocol 99, this Deskbar speaks 1. Update the older Deskbar.",
            LinkClient.Explain(new Refused("protocol", 99, "BIGBOX")));

    [Fact]
    public async Task A_proof_that_is_not_base64_counts_as_a_wrong_code()
    {
        await using var server = StartServer(new MemorySecretStore());
        server.NewPairingCode(DateTimeOffset.UtcNow);
        using var ws = await RawSocket(server);

        await Send(ws, new PairRequest(LinkProtocol.Version, "not base64 at all!", "STRANGER", "1.0"));

        Assert.Equal(new Refused("code", LinkProtocol.Version, ServerMe.Machine), await Receive(ws));
    }

    [Fact]
    public async Task A_hello_with_fields_missing_is_refused_not_thrown()
    {
        await using var server = StartServer(new MemorySecretStore());
        using var ws = await RawSocket(server);
        using var timeout = new CancellationTokenSource(Ceiling);

        await ws.SendAsync(Encoding.UTF8.GetBytes("{\"type\":\"hello\",\"protocol\":1}"), WebSocketMessageType.Text, true, timeout.Token);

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

        // A client that says Hello and then nothing at all, not even heartbeats.
        using var ws = await RawSocket(server);
        await Send(ws, new Hello(LinkProtocol.Version, key, "QUIET", "1.0"));
        Assert.IsType<Welcome>(await Receive(ws));
        await Reach(server.Status, s => s.State == LinkState.Connected && s.PeerMachine == "QUIET");

        // Listening names the client as it was paired (from ClientKeys), with its last-seen time.
        var dropped = await Reach(server.Status, s => s.State == LinkState.Listening);
        Assert.Equal(ClientMe.Machine, dropped.PeerMachine);
        Assert.NotNull(dropped.LastSeen);
    }

    [Fact]
    public async Task A_new_client_replaces_the_one_connected()
    {
        var clientSecrets = new MemorySecretStore();
        await using var server = StartServer(new MemorySecretStore());
        var key = await PairOnly(server, clientSecrets);

        using var first = await RawSocket(server);
        await Send(first, new Hello(LinkProtocol.Version, key, "FIRST", "1.0"));
        Assert.IsType<Welcome>(await Receive(first));
        using var second = await RawSocket(server);
        await Send(second, new Hello(LinkProtocol.Version, key, "SECOND", "1.0"));
        Assert.IsType<Welcome>(await Receive(second));

        await Reach(server.Status, s => s.State == LinkState.Connected && s.PeerMachine == "SECOND");
        // The first socket is dropped by the server: draining it ends in a close or an error.
        await Assert.ThrowsAnyAsync<Exception>(async () => { while (true) await Receive(first); });
    }

    [Fact]
    public async Task Unpair_forgets_the_server_and_stops()
    {
        var clientSecrets = new MemorySecretStore();
        await using var server = StartServer(new MemorySecretStore());
        await using var client = await PairedClient(server, clientSecrets);

        Assert.True(client.Unpair().IsSuccess);

        Assert.True(Pairing.From(clientSecrets).HasNoValue);
        await Reach(client.Status, s => s.State == LinkState.NotPaired);
        await Reach(server.Status, s => s.State == LinkState.Listening);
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
        return Pairing.From(clientSecrets).Value.ClientKey;
    }
}
