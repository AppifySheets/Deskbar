using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Deskbar.App.Remote;
using Deskbar.Hosting;
using Deskbar.Core;
using Deskbar.Core.Control;
using Deskbar.Core.Remote;

namespace Deskbar.Windows.Tests.Remote;

// What Manage's Servers tab (before server-first placement PR 4, the "Claude sessions on another PC" section) drives, end to end and without the window: two link hosts in one
// process, each with its own settings and secret store, talking over loopback with real TLS. It stands in for the live
// check the plan asked for (task 8, step 3), which would have meant starting a second Deskbar on the user's desktop.
// Every wait is bounded and polls for the condition, so a slow machine slows the test but does not fail it.
public sealed class RemoteLinkEndToEndTests
{
    // A host that believes this PC has one LAN address and binds on loopback, since a test machine has no private
    // address worth listening on. Its settings are its own WorkspaceManager's, as in the app.
    sealed class Pc : IAsyncDisposable
    {
        public WorkspaceManager Manager { get; } = new(new PulsingDesktops { CurrentId = Guid.NewGuid() }, new StubMonitor(), new StubTitles(), new StubStore());
        public RemoteLinkHost Host { get; }
        public RemoteControl Control { get; }

        public Pc(string name)
        {
            Host = new RemoteLinkHost(new WorkspaceHostSettings(Manager), new MemorySecretStore(), "test-" + name,
                addressesOnThisMachine: () => [IPAddress.Parse("192.168.1.5")], bindAs: _ => IPAddress.Loopback, trace: _ => { });
            Control = new RemoteControl(Manager, remote: Host);
        }

        // The `remote status` control command's JSON, the second witness next to the properties.
        public JsonElement Status() => JsonDocument.Parse(Control.Execute(["remote", "status"]).Output).RootElement.Clone();

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    static void Eventually(Func<bool> condition, string what)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for: {what}");
            Thread.Sleep(20);
        }
    }

    // The client side's one server, or "not paired" before there is one (several servers: IRemoteLink.Servers).
    static LinkStatus Dialling(Pc pc) => pc.Host.Servers.FirstOrDefault()?.Status ?? new LinkStatus(LinkState.NotPaired);

    [Fact]
    public async Task Two_hosts_pair_over_loopback_report_connected_and_the_client_notices_the_server_going_off()
    {
        await using var server = new Pc("server");
        await using var client = new Pc("client");
        var port = FreePort();

        // Turn the role on and show a code, as the section's checkbox and "Show pairing code" button do.
        server.Manager.SetRemoteListen(null, port);
        server.Manager.SetRemoteServer(true);
        Eventually(() => server.Host.NewPairingCode().IsSuccess, "the server to be listening");
        var code = server.Host.NewPairingCode().Value.Code;

        // Pair the client to loopback (not a listen candidate, but a client may dial it), as the Pair button does.
        Assert.True(client.Host.BeginPair($"127.0.0.1:{port}", code).IsSuccess);
        Eventually(() => Dialling(client).State == LinkState.Connected && server.Host.Server.State == LinkState.Connected,
            "both sides to connect");

        Assert.Equal(LinkState.Connected, Dialling(client).State);
        Assert.Equal(LinkState.Connected, server.Host.Server.State);
        Assert.StartsWith("Connected to ", LinkStatusText.Describe(Dialling(client), DateTimeOffset.Now));
        // One server paired, listed under the machine name it gave at pairing.
        Assert.Equal(Environment.MachineName, Assert.Single(client.Host.Servers).Machine);
        Assert.True(client.Host.LastPair.Value.Succeeded);

        // `remote status` must say the same as the properties on both PCs.
        var c = client.Status();
        Assert.Equal("connected", c.GetProperty("servers")[0].GetProperty("state").GetString());
        Assert.StartsWith("Connected to ", c.GetProperty("servers")[0].GetProperty("text").GetString());
        Assert.True(c.GetProperty("lastPair").GetProperty("succeeded").GetBoolean());
        var s = server.Status();
        Assert.Equal("connected", s.GetProperty("server").GetProperty("state").GetString());
        Assert.StartsWith("Connected to ", s.GetProperty("server").GetProperty("text").GetString());

        // Turn the role off: the client loses the server, keeps its pairing and goes back to dialling.
        server.Manager.SetRemoteServer(false);
        Eventually(() => Dialling(client) is { State: LinkState.Connecting, Problem: not null }, "the client to start reconnecting");
        Assert.Contains("No answer", Dialling(client).Problem);
        Assert.Contains("No answer", client.Status().GetProperty("servers")[0].GetProperty("text").GetString());
        Assert.Equal(LinkState.Off, server.Host.Server.State);
    }
}
