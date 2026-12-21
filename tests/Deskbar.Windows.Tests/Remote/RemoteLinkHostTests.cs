using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reactive.Linq;
using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.App.Remote;
using Deskbar.Hosting;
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
        readonly CountingScheduler counted;
        public List<IPAddress> Here { get; }
        public List<string> Traces { get; } = [];
        public int Port { get; } = FreePort();
        public RemoteLinkHost Host { get; }

        public Harness(IEnumerable<IPAddress> here, ISecretStore? secrets = null)
        {
            Here = here.ToList();
            counted = new CountingScheduler(Clock);
            Host = new RemoteLinkHost(new WorkspaceHostSettings(Manager), secrets ?? new MemorySecretStore(), "test", counted,
                () => Here.ToList(), _ => IPAddress.Loopback, message => { lock (Traces) Traces.Add(message); });
        }

        // The endpoint a pairing code would send the other PC to, or None while no server runs.
        public Maybe<string> Endpoint => Host.NewPairingCode() is { IsSuccess: true } made ? made.Value.Endpoint : Maybe<string>.None;

        // The host schedules its 30 s check on a pool thread just after the server comes up, and the virtual clock must
        // not be advanced before it has: an advance would find nothing to run. This waits until the host has asked the
        // scheduler for `total` timers so far, instead of sleeping and hoping.
        public void WaitForScheduled(int total) => Eventually(() => counted.Scheduled >= total, $"{total} timer(s) scheduled");

        public int Scheduled => counted.Scheduled;

        public ValueTask DisposeAsync() => Host.DisposeAsync();
    }

    // A scheduler that passes everything to another and counts the timers asked for.
    // Counted only once the inner scheduler holds the timer: counted before, WaitForScheduled could let the test advance the
    // clock in between, past a timer not queued yet, which then never fired (CI, 2026-12-20 and 2026-12-21).
    sealed class CountingScheduler(IScheduler inner) : IScheduler
    {
        int scheduled;
        public int Scheduled => Volatile.Read(ref scheduled);
        public DateTimeOffset Now => inner.Now;

        public IDisposable Schedule<TState>(TState state, Func<IScheduler, TState, IDisposable> action)
        {
            var timer = inner.Schedule(state, action);
            Interlocked.Increment(ref scheduled);
            return timer;
        }

        public IDisposable Schedule<TState>(TState state, TimeSpan dueTime, Func<IScheduler, TState, IDisposable> action)
        {
            var timer = inner.Schedule(state, dueTime, action);
            Interlocked.Increment(ref scheduled);
            return timer;
        }

        public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime, Func<IScheduler, TState, IDisposable> action)
        {
            var timer = inner.Schedule(state, dueTime, action);
            Interlocked.Increment(ref scheduled);
            return timer;
        }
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

    // Right after the role is switched on the server is still being brought up and its status is still Off, which read as
    // "not running yet. Off" and looked like the switch had not taken. The wording must say it is starting instead.
    [Fact]
    public async Task A_code_asked_for_just_after_switching_on_says_the_server_is_starting_not_off()
    {
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(null, h.Port);
        h.Manager.SetRemoteServer(true);

        var asked = h.Host.NewPairingCode();

        // The server may already be up on a fast machine; only a refusal has wording to check.
        if (asked.IsFailure)
        {
            Assert.DoesNotContain(". Off", asked.Error);
            Assert.Contains("starting", asked.Error);
        }
    }

    [Fact]
    public async Task A_server_on_a_lan_address_moves_to_tailscale_when_it_appears()
    {
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(null, h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Endpoint.GetValueOrDefault("").StartsWith($"{Lan}:"), "the server on the LAN address");
        h.WaitForScheduled(1);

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
        h.WaitForScheduled(1);

        // Two checks with nothing new: still on the LAN address, and the check keeps coming (the second one moves it).
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);
        h.WaitForScheduled(2);
        Assert.StartsWith($"{Lan}:", h.Endpoint.Value);

        h.Here.Insert(0, Tailscale);
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);

        Eventually(() => h.Endpoint.GetValueOrDefault("").StartsWith($"{Tailscale}:"), "the server moved to Tailscale on a later check");
    }

    [Fact]
    public async Task A_chosen_address_is_never_moved()
    {
        // First the same setup with NO address chosen, to prove that this setup (a LAN address, Tailscale appearing, the
        // clock advanced) does move a server, and how long that takes. Without it, "not moved" below could simply mean
        // that no check ever ran.
        var movedAfter = TimeSpan.Zero;
        await using (var control = new Harness([Lan]))
        {
            control.Manager.SetRemoteListen(null, control.Port);
            control.Manager.SetRemoteServer(true);
            control.WaitForScheduled(1);
            control.Here.Insert(0, Tailscale);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            control.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);
            Eventually(() => control.Endpoint.GetValueOrDefault("").StartsWith($"{Tailscale}:"), "the control server moved to Tailscale");
            movedAfter = watch.Elapsed;
        }

        // Now the address is chosen. Several ticks, then at least as long as the control needed (and 500 ms) for a
        // rebind that wrongly happens to show.
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(Lan.ToString(), h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Endpoint.GetValueOrDefault("").StartsWith($"{Lan}:"), "the server on the chosen address");
        // A wrongly scheduled check would be scheduled just after the server is up; give it time to be, so the advance
        // below has something to run (a correct host schedules nothing, so there is nothing to wait for by count).
        Thread.Sleep(300);
        h.Here.Insert(0, Tailscale);
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks * 3);
        Thread.Sleep(Math.Max(500, (int)(movedAfter.TotalMilliseconds * 3)));

        Assert.StartsWith($"{Lan}:", h.Endpoint.Value);
        Assert.Equal(LinkState.Listening, h.Host.Server.State);
        // A needless rebind onto the same chosen address would not change the endpoint, but the host says when it moves.
        lock (h.Traces) Assert.DoesNotContain(h.Traces, t => t.Contains("moving the server"));
    }

    [Fact]
    public async Task A_chosen_address_that_is_not_here_is_a_problem_and_starts_when_it_appears()
    {
        await using var h = new Harness([Lan]);
        h.Manager.SetRemoteListen(Tailscale.ToString(), h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Host.Server.State == LinkState.Problem, "the problem status");
        Assert.Equal("100.64.0.9 is not on this machine now. Is Tailscale running?", h.Host.Server.Problem);
        h.WaitForScheduled(1);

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
        h.WaitForScheduled(1);

        // The role goes off: no retry may start a server afterwards, even with the address present.
        h.Manager.SetRemoteServer(false);
        Eventually(() => h.Host.Server.State == LinkState.Off, "off");
        h.Here.Add(Tailscale);
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks * 3);
        Thread.Sleep(500);

        Assert.Equal(LinkState.Off, h.Host.Server.State);
    }

    [Fact]
    public async Task Changed_notifications_never_overlap_even_when_published_from_many_threads()
    {
        await using var h = new Harness([Lan]);
        var inside = 0;
        var overlapped = false;
        h.Host.Changed.Subscribe(_ =>
        {
            if (Interlocked.Increment(ref inside) > 1) overlapped = true;
            // Slow, so that publishes arriving from other threads meanwhile would collide if they were not serialized.
            Thread.Sleep(30);
            Interlocked.Decrement(ref inside);
        });

        // Each pairing to a port nobody listens on ends on its own pool thread with a LastPair publish: eight at once.
        var endpoint = $"127.0.0.1:{FreePort()}";
        Enumerable.Range(0, 8).ToList().ForEach(_ => h.Host.BeginPair(endpoint, PairingCode.Format(PairingCode.New())));
        Eventually(() => h.Host.LastPair.HasValue, "the first attempt's outcome");
        Thread.Sleep(600);

        Assert.False(overlapped);
    }

    [Fact]
    public async Task A_throwing_Changed_subscriber_does_not_stop_the_settings()
    {
        await using var h = new Harness([Lan]);
        h.Host.Changed.Subscribe(_ => throw new InvalidOperationException("subscriber failed"));

        h.Manager.SetRemoteListen(null, h.Port);
        h.Manager.SetRemoteServer(true);
        Eventually(() => h.Host.Server.State == LinkState.Listening, "listening despite the throwing subscriber");
        h.Manager.SetRemoteServer(false);
        Eventually(() => h.Host.Server.State == LinkState.Off, "off, so a later setting still applied");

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
        // The link's own status was not edited to carry it: still no server is paired.
        Assert.Empty(h.Host.Servers);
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

        Assert.Empty(h.Host.Servers);
        Assert.Contains("in use by another process", h.Host.PairingsProblem.Value);
        Assert.True(h.Host.BeginPair("127.0.0.1:50000", PairingCode.Format(PairingCode.New())).IsFailure);
        Assert.True(h.Host.Unpair("").IsFailure);

        store.Failing = false;
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);

        Assert.True(h.Host.PairingsProblem.HasNoValue);
        Assert.Empty(h.Host.Servers);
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
        h.WaitForScheduled(1);

        store.Failing = false;
        h.Clock.AdvanceBy(RemoteLinkHost.RetryEvery.Ticks);

        Eventually(() => h.Host.Server.State == LinkState.Listening, "the server once the secret could be read");
    }
}
