using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Since protocol 2 a client refused with "protocol" keeps dialing at the slow interval instead of stopping, so it
// reconnects by itself once the other PC is updated (remote sessions step 3, plan PR A, R6). And a closed channel
// takes no more sends.
public class LinkProtocolRefusalTests
{
    static readonly LinkTimings Fast = new(
        TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), TimeSpan.FromMinutes(10));

    static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(5);

    // Stands in for a Deskbar on an older protocol: it answers every Hello with a "protocol" refusal and counts them.
    sealed class OldServer : IAsyncDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly X509Certificate2 certificate = LinkCertificate.Load(LinkCertificate.NewPfx());
        readonly CancellationTokenSource stopping = new();
        readonly Task serving;
        int hellos;

        public OldServer()
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Fingerprint = LinkCertificate.Fingerprint(certificate);
            serving = Task.Run(Serve);
        }

        public int Port { get; }
        public byte[] Fingerprint { get; }
        public int Hellos => Volatile.Read(ref hellos);

        async Task Serve()
        {
            try
            {
                while (true)
                {
                    using var tcp = await listener.AcceptTcpClientAsync(stopping.Token);
                    await using var ssl = new SslStream(tcp.GetStream());
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, stopping.Token);
                    var key = WebSocketUpgrade.ReadKey(await ReadHead(ssl)).Value;
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes(WebSocketUpgrade.Answer(key)), stopping.Token);
                    await ssl.FlushAsync(stopping.Token);
                    using var ws = WebSocket.CreateFromStream(ssl, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
                    if ((await LinkWire.Receive(ws, stopping.Token)).Value is Hello) Interlocked.Increment(ref hellos);
                    await LinkWire.SendAndClose(ws, new Refused("protocol", 1, "OLDBOX"), stopping.Token);
                }
            }
            catch (Exception e) when (LinkWire.IsExpected(e))
            {
                // Stopped.
            }
        }

        async Task<string> ReadHead(SslStream ssl)
        {
            var bytes = new List<byte>();
            var one = new byte[1];
            while (!(bytes.Count >= 4 && bytes[^4] == '\r' && bytes[^3] == '\n' && bytes[^2] == '\r' && bytes[^1] == '\n'))
            {
                if (await ssl.ReadAsync(one, stopping.Token) == 0) throw new IOException("closed before the request ended");
                bytes.Add(one[0]);
            }
            return Encoding.ASCII.GetString(bytes.ToArray(), 0, bytes.Count - 4);
        }

        public async ValueTask DisposeAsync()
        {
            stopping.Cancel();
            listener.Stop();
            try { await serving; } catch (Exception) { }
            certificate.Dispose();
        }
    }

    [Fact]
    public async Task A_client_refused_for_protocol_keeps_dialing()
    {
        await using var old = new OldServer();
        var secrets = new MemorySecretStore();
        // Paired with the old server as if before its protocol fell behind: its certificate pinned, any key.
        Assert.True(new PairingList([new Pairing($"127.0.0.1:{old.Port}", Convert.ToBase64String(old.Fingerprint), "a2V5", Guid.NewGuid(), "OLDBOX")])
            .SaveTo(secrets).IsSuccess);

        await using var client = new LinkClient(new LinkIdentity(Guid.NewGuid(), "LAPTOP", "2.6.300"), secrets, Fast);
        var seen = new List<LinkStatus>();
        using var watch = client.Status.Subscribe(s => { lock (seen) seen.Add(s); });

        // Two Hellos means it dialed again after the first refusal.
        using var timeout = new CancellationTokenSource(Ceiling);
        while (old.Hellos < 2) await Task.Delay(20, timeout.Token);

        lock (seen)
        {
            Assert.DoesNotContain(seen, s => s.State == LinkState.Refused);
            Assert.Contains(seen, s => s.State == LinkState.Connecting && s.Problem == LinkClient.Explain(new Refused("protocol", 1, "OLDBOX")));
        }
    }

    [Fact]
    public async Task A_closed_channel_takes_no_more_sends()
    {
        // Never connected: a closed channel must answer without touching its socket at all.
        using var ws = new ClientWebSocket();
        var channel = new LinkChannel(ws);
        channel.Close();

        Assert.Equal("not connected", (await channel.Send(new Ping(DateTimeOffset.UnixEpoch), CancellationToken.None)).Error);
    }
}
