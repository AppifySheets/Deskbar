using System.Net;
using System.Net.Sockets;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// What LinkServer.Start leaves behind when it fails.
public class LinkServerStartTests
{
    static readonly LinkIdentity Me = new(Guid.NewGuid(), "BIGBOX", "2.6.200");

    // Reads of the client keys fail, like a file an antivirus scan holds (DpapiSecretStore lets that propagate).
    sealed class KeysLockedStore : ISecretStore
    {
        readonly MemorySecretStore inner = new();
        public Result Save(string name, byte[] bytes) => inner.Save(name, bytes);
        public Maybe<byte[]> Load(string name) =>
            name == SecretNames.ClientKeys ? throw new IOException("in use by another process") : inner.Load(name);
        public Result Delete(string name) => inner.Delete(name);
    }

    static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    // A start that fails because a secret cannot be read must not leave its socket bound: the host retries on the same
    // port 30 s later, and a leaked listener would make every retry say "in use" until a garbage collection.
    [Fact]
    public async Task A_start_that_fails_reading_the_client_keys_leaves_the_port_free()
    {
        var port = FreePort();

        Assert.ThrowsAny<IOException>(() => LinkServer.Start(IPAddress.Loopback, port, Me, new KeysLockedStore(), LinkTimings.Default));

        var second = LinkServer.Start(IPAddress.Loopback, port, Me, new MemorySecretStore(), LinkTimings.Default);
        Assert.True(second.IsSuccess, second.IsFailure ? second.Error : "");
        await second.Value.DisposeAsync();
    }
}
