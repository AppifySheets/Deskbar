using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Pairing must authenticate the server as well as the client. Whoever answers the dial (a spoofed
// address on the LAN, a mistyped address, a hostile peer on the same tailnet) completes TLS with its
// own certificate, because the client accepts any certificate while pairing. If such a machine
// could answer PairGranted without knowing the code, the client would pin its certificate as "the
// server". These tests stand a fake server on loopback in exactly that position and check that the
// client keeps nothing unless the grant proves the code for this attempt's nonce.
public class LinkServerProofTests
{
    static readonly LinkTimings Fast = new(
        TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(400),
        TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200), TimeSpan.FromMinutes(10));

    static readonly LinkIdentity ClientMe = new(Guid.NewGuid(), "LAPTOP", "2.6.201");
    static readonly Guid FakeId = Guid.NewGuid();

    // A grant from a fake that never saw the code: its proof is random bytes of the right length.
    [Fact]
    public async Task A_server_that_does_not_know_the_code_is_not_kept()
    {
        var clientSecrets = new MemorySecretStore();
        await using var fake = new FakePairingServer((_, _) =>
            Grant(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))));
        await using var client = new LinkClient(ClientMe, clientSecrets, Fast);

        var paired = await client.Pair(new LinkEndpoint("127.0.0.1", fake.Port), PairingCode.New());

        Assert.True(paired.IsFailure);
        Assert.Equal("That PC did not prove it showed this code. Check the address and try again.", paired.Error);
        Assert.True(PairingList.From(clientSecrets).Items.TryFirst().HasNoValue);
    }

    // A fake that has a server proof recorded from another pairing attempt, made with the right code
    // but for a different nonce, and replays it. The client's fresh nonce makes it worthless.
    [Fact]
    public async Task A_server_proof_replayed_from_another_attempt_is_not_kept()
    {
        var code = PairingCode.New();
        var clientSecrets = new MemorySecretStore();
        await using var fake = new FakePairingServer((_, fingerprint) =>
        {
            var unsigned = Grant("");
            var recorded = PairingProof.Server(code, fingerprint, RandomNumberGenerator.GetBytes(16), unsigned);
            return unsigned with { ServerProof = Convert.ToBase64String(recorded) };
        });
        await using var client = new LinkClient(ClientMe, clientSecrets, Fast);

        var paired = await client.Pair(new LinkEndpoint("127.0.0.1", fake.Port), code);

        Assert.True(paired.IsFailure);
        Assert.Contains("did not prove", paired.Error);
        Assert.True(PairingList.From(clientSecrets).Items.TryFirst().HasNoValue);
    }

    // The control: the same fake, given the code and the request's own nonce, IS kept. Without this
    // the two tests above could pass because the fake is broken rather than because the proof is checked.
    [Fact]
    public async Task A_server_that_proves_the_code_for_this_nonce_is_kept()
    {
        var code = PairingCode.New();
        var clientSecrets = new MemorySecretStore();
        await using var fake = new FakePairingServer((request, fingerprint) =>
        {
            var unsigned = Grant("");
            var proof = PairingProof.Server(code, fingerprint, Convert.FromBase64String(request.Nonce), unsigned);
            return unsigned with { ServerProof = Convert.ToBase64String(proof) };
        });
        await using var client = new LinkClient(ClientMe, clientSecrets, Fast);

        var paired = await client.Pair(new LinkEndpoint("127.0.0.1", fake.Port), code);

        Assert.True(paired.IsSuccess, paired.IsFailure ? paired.Error : "");
        Assert.Equal(fake.Fingerprint, Convert.FromBase64String(PairingList.From(clientSecrets).Items.TryFirst().Value.Fingerprint));
    }

    static PairGranted Grant(string serverProof) =>
        new(FakeId, "IMPOSTOR", "9.9.9", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)), serverProof);

    // Just enough of a Deskbar server to answer one pairing: TLS with its own self-signed
    // certificate, the WebSocket upgrade by hand, one PairRequest read, and whatever answer the test
    // makes from it (the request and the fake's fingerprint) sent back.
    sealed class FakePairingServer : IAsyncDisposable
    {
        readonly TcpListener listener = new(IPAddress.Loopback, 0);
        readonly X509Certificate2 certificate = LinkCertificate.Load(LinkCertificate.NewPfx());
        readonly CancellationTokenSource stopping = new(TimeSpan.FromSeconds(10));
        readonly Task serving;

        public FakePairingServer(Func<PairRequest, byte[], LinkMessage> answer)
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            Fingerprint = LinkCertificate.Fingerprint(certificate);
            serving = Task.Run(() => ServeOne(answer));
        }

        public int Port { get; }
        public byte[] Fingerprint { get; }

        async Task ServeOne(Func<PairRequest, byte[], LinkMessage> answer)
        {
            using var tcp = await listener.AcceptTcpClientAsync(stopping.Token);
            await using var ssl = new SslStream(tcp.GetStream());
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, stopping.Token);

            var key = WebSocketUpgrade.ReadKey(await ReadHead(ssl)).Value;
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(WebSocketUpgrade.Answer(key)), stopping.Token);
            await ssl.FlushAsync(stopping.Token);

            using var ws = WebSocket.CreateFromStream(ssl, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.Zero });
            var request = (PairRequest)(await LinkWire.Receive(ws, stopping.Token)).Value;
            await LinkWire.SendAndClose(ws, answer(request, Fingerprint), stopping.Token);
        }

        // The HTTP request head up to the blank line, one byte at a time so nothing after it is eaten.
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
            try { await serving; }
            catch (Exception) { /* the fake's own failures show up as the client's failed pairing */ }
            certificate.Dispose();
            listener.Dispose();
            stopping.Dispose();
        }
    }
}
