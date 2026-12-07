using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.App.Remote;
using Deskbar.Core;
using Deskbar.Core.Remote;
using Microsoft.Reactive.Testing;

namespace Deskbar.Windows.Tests.Remote;

// The app's host for the remote link (docs/superpowers/specs/2026-12-07-remote-sessions-design.md): how it follows the
// settings, how it retries, and how it reports. The addresses "on this machine" are a list the test edits; the server
// really binds, but on loopback (bindAs), because a test machine has no 100.64.x.x address. The clock is a TestScheduler,
// so the 30 s retry takes no real time. The work itself runs on the pool, so the tests wait for its effects.
public sealed class RemoteLinkHostTests
{
    static readonly IPAddress Lan = IPAddress.Parse("192.168.1.5");
    static readonly IPAddress Tailscale = IPAddress.Parse("100.64.0.9");

    sealed class Harness : IAsyncDisposable
    {
        public WorkspaceManager Manager { get; } = new(new PulsingDesktops { CurrentId = Guid.NewGuid() }, new StubMonitor(), new StubTitles(), new StubStore());
        public TestScheduler Clock { get; } = new();
        public List<IPAddress> Here { get; }
        public List<string> Traces { get; } = [];
        public int Port { get; } = FreePort();
        public RemoteLinkHost Host { get; }

        public Harness(IEnumerable<IPAddress> here, ISecretStore? secrets = null)
        {
            Here = here.ToList();
            Host = new RemoteLinkHost(Manager, secrets ?? new MemorySecretStore(), "test", Clock,
                () => Here.ToList(), _ => IPAddress.Loopback, message => { lock (Traces) Traces.Add(message); });
        }

        // The endpoint a pairing code would send the other PC to, or None while no server runs.
        public Maybe<string> Endpoint => Host.NewPairingCode() is { IsSuccess: true } made ? made.Value.Endpoint : Maybe<string>.None;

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
        var until = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, $"Timed out waiting for: {what}");
            Thread.Sleep(20);
        }
    }

    // The retry is scheduled on a pool thread just after the server comes up; the virtual clock must not be advanced
    // before it is, or the advance finds nothing to run.
    static void LetTheCheckBeScheduled() => Thread.Sleep(300);

    [Fact]
    public async Task A_server_on_a_lan_address_moves_to_tailscale_when_it_appears()
    {
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(null, h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Endpoint.GetValueOrDefault("").StartsWith($"{Lan}:"), "the server on the LAN address");
        LetTheCheckBeScheduled();

        h.Here.Insert(0, Tailscale);
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);

        Eventually(() => h.Endpoint.GetValueOrDefault("").StartsWith($"{Tailscale}:"), "the server moved to Tailscale");
        Eventually(() => h.Host.Server.State == LinkState.Listening, "listening again");
    }

    [Fact]
    public async Task A_server_waits_on_the_lan_address_while_tailscale_is_still_down()
    {
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(null, h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Endpoint.HasValue, "the server");
        LetTheCheckBeScheduled();

        // Two checks with nothing new: still on the LAN address, and the check keeps coming (the second one moves it).
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);
        LetTheCheckBeScheduled();
        Assert.StartsWith($"{Lan}:", h.Endpoint.Value);

        h.Here.Insert(0, Tailscale);
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);

        Eventually(() => h.Endpoint.GetValueOrDefault("").StartsWith($"{Tailscale}:"), "the server moved to Tailscale on a later check");
    }

    [Fact]
    public async Task A_chosen_address_is_never_moved()
    {
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(Lan.ToString(), h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Endpoint.GetValueOrDefault("").StartsWith($"{Lan}:"), "the server on the chosen address");
        LetTheCheckBeScheduled();

        h.Here.Insert(0, Tailscale);
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks * 3);
        Thread.Sleep(500);

        Assert.StartsWith($"{Lan}:", h.Endpoint.Value);
    }

    [Fact]
    public async Task A_chosen_address_that_is_not_here_is_a_problem_and_starts_when_it_appears()
    {
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(Tailscale.ToString(), h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Host.Server.State == LinkState.Problem, "the problem status");
        Assert.Equal("100.64.0.9 is not on this machine now. Is Tailscale running?", h.Host.Server.Problem);
        LetTheCheckBeScheduled();

        h.Here.Add(Tailscale);
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);

        Eventually(() => h.Host.Server.State == LinkState.Listening, "the server after the address appeared");
    }

    [Fact]
    public async Task A_changed_setting_stops_the_retry_of_the_old_one()
    {
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(Tailscale.ToString(), h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Host.Server.State == LinkState.Problem, "the problem status");
        LetTheCheckBeScheduled();

        // The role goes off: no retry may start a server afterwards, even with the address present.
        h.Manager.SetRemoteServer(false);
        Eventually(() => h.Host.Server.State == LinkState.Off, "off");
        h.Here.Add(Tailscale);
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks * 3);
        Thread.Sleep(500);

        Assert.Equal(LinkState.Off, h.Host.Server.State);
    }

    [Fact]
    public async Task Changed_never_runs_two_notifications_at_once_and_a_throwing_subscriber_does_not_stop_the_settings()
    {
        await using var h = new Harness([Lan]);
        var inside = 0;
        var overlapped = false;
        h.Host.Changed.Subscribe(_ =>
        {
            if (Interlocked.Increment(ref inside) > 1) overlapped = true;
            Thread.Sleep(2);
            Interlocked.Decrement(ref inside);
            // Every notification throws: the host must trace it and carry on.
            throw new InvalidOperationException("subscriber failed");
        });

        h.Manager.SetRemoteListen(null, h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Host.Server.State == LinkState.Listening, "listening despite the throwing subscriber");
        h.Manager.SetRemoteServer(false);
        Eventually(() => h.Host.Server.State == LinkState.Off, "off, so a later setting still applied");

        Assert.False(overlapped);
        lock (h.Traces) Assert.Contains(h.Traces, t => t.Contains("a Changed subscriber threw"));
    }

    [Fact]
    public async Task A_failed_pairing_is_kept_in_LastPair_whatever_the_client_state()
    {
        await using var h = new Harness([Lan]);
        Assert.True(h.Host.LastPair.HasNoValue);
        var endpoint = $"127.0.0.1:{FreePort()}";

        Assert.True(h.Host.BeginPair(endpoint, PairingCode.Format(PairingCode.New())).IsSuccess);

        Eventually(() => h.Host.LastPair.HasValue, "the attempt's outcome");
        var attempt = h.Host.LastPair.Value;
        Assert.False(attempt.Succeeded);
        Assert.Equal(endpoint, attempt.Endpoint);
        Assert.Contains("No answer from", attempt.Text);
        // The link's own status was not edited to carry it.
        Assert.Equal(LinkState.NotPaired, h.Host.Client.State);
    }

    // A secret store whose reads fail while `Failing`, like a file an antivirus scan holds.
    sealed class FlakyStore : ISecretStore
    {
        readonly MemorySecretStore inner = new();
        public volatile bool Failing = true;
        public Result Save(string name, byte[] bytes) => inner.Save(name, bytes);
        public Maybe<byte[]> Load(string name) => Failing ? throw new IOException("in use by another process") : inner.Load(name);
        public Result Delete(string name) => inner.Delete(name);
    }

    [Fact]
    public async Task A_stored_pairing_that_cannot_be_read_does_not_stop_the_app_and_is_tried_again()
    {
        var store = new FlakyStore();
        await using var h = new Harness([Lan], store);

        Assert.Equal(LinkState.Problem, h.Host.Client.State);
        Assert.Contains("in use by another process", h.Host.Client.Problem);
        Assert.True(h.Host.BeginPair("127.0.0.1:50000", PairingCode.Format(PairingCode.New())).IsFailure);
        Assert.True(h.Host.Unpair().IsFailure);

        store.Failing = false;
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);

        Assert.Equal(LinkState.NotPaired, h.Host.Client.State);
    }

    [Fact]
    public async Task A_secret_that_cannot_be_read_when_the_server_starts_is_a_problem_that_heals()
    {
        var store = new FlakyStore { Failing = false };
        await using var h = new Harness([Lan], store);
        h.Manager.SetRemoteListen(null, h.Port);
        store.Failing = true;
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Host.Server.State == LinkState.Problem, "the problem status");
        Assert.Contains("in use by another process", h.Host.Server.Problem);
        LetTheCheckBeScheduled();

        store.Failing = false;
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);

        Eventually(() => h.Host.Server.State == LinkState.Listening, "the server once the secret could be read");
    }
}
