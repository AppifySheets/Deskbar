using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Microsoft.Reactive.Testing;

namespace Deskbar.Hosting.Tests;

// Server-first placement PR 2 on the server's side: the cap refuses a hosted start, and the load report goes to a client that
// takes it, every 15 s and at once when the busy verdict flips. Plain net10.0, so CI runs these on Linux too.
public sealed class HostLoadTests
{
    sealed class Settings(int cap, string root) : IHostSettings
    {
        public IObservable<Unit> Changed => Observable.Never<Unit>();
        public Guid MachineId() => Guid.Empty;
        public bool RemoteServer => true;
        public string? RemoteListenAddress => null;
        public int? RemotePort => null;
        public string? RemoteWorkRoot => root;
        public bool ClaudeTasksInEffect => true;
        public int ClaudeMaxSessions => cap;
    }

    static StartHosted Start() =>
        new(Guid.NewGuid(), "a task", new HostedFolder("repo", "https://github.com/o/r", null), ["--bg", "hi"], "", "");

    static Maybe<string> Refusal(int running, int cap, Maybe<string> busy) =>
        HostedRefusal.Of(new Settings(cap, "/work"), Start(), () => busy, () => running, _ => true);

    [Fact]
    public void A_start_below_the_cap_goes_ahead() => Assert.True(Refusal(3, 4, Maybe<string>.None).HasNoValue);

    [Fact]
    public void A_start_at_the_cap_is_refused_with_the_count_and_the_cap()
    {
        var refusal = Refusal(4, 4, Maybe<string>.None);
        Assert.Equal("This PC already has 4 Claude sessions in a turn, its cap of 4; the start is tried again later.", refusal.Value);
    }

    // Busy is said first: it is the reason that lifts by itself soonest, and it was the only one before the cap.
    [Fact]
    public void Busy_is_said_before_the_cap() =>
        Assert.StartsWith("This PC is busy now", Refusal(9, 4, "the machine is busy").Value);

    // ---- the report ----

    // A link whose client side is connected and listed the given features; it keeps what was sent.
    sealed class FakeLink(params string[] features) : IRemoteLink
    {
        public readonly List<LinkMessage> Sent = [];
        public readonly Subject<Unit> ChangedSubject = new();
        public LinkStatus Server { get; set; } = new(LinkState.Connected) { PeerFeatures = features.ToValueList() };
        public IReadOnlyList<ServerLink> Servers => [];
        public Maybe<string> PairingsProblem => Maybe<string>.None;
        public IObservable<Unit> Changed => ChangedSubject;
        public Maybe<PairAttempt> LastPair => Maybe<PairAttempt>.None;
        public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() => Result.Failure<(string, string, DateTimeOffset)>("no");
        public Result BeginPair(string endpoint, string code) => Result.Failure("no");
        public Result Unpair(string server) => Result.Failure("no");
        public Result Forget() => Result.Failure("no");
        public IObservable<LinkMessage> FromClient => Observable.Never<LinkMessage>();
        public IObservable<ServerMessage> FromServer => Observable.Never<ServerMessage>();
        public Task<Result> ToServer(Guid server, LinkMessage message) => Task.FromResult(Result.Failure("no"));

        public Task<Result> ToClient(LinkMessage message)
        {
            lock (Sent) Sent.Add(message);
            return Task.FromResult(Result.Success());
        }

        public IReadOnlyList<HostLoad> Loads
        {
            get { lock (Sent) return Sent.OfType<HostLoad>().ToList(); }
        }
    }

    sealed record Rig(TestScheduler Scheduler, FakeLink Link, Subject<LoadReading> Readings, HostLoadReporter Reporter);

    static Rig Make(FakeLink link, Func<Maybe<string>> busy)
    {
        var scheduler = new TestScheduler();
        var readings = new Subject<LoadReading>();
        var reporter = new HostLoadReporter(link, readings, () => new ClaudeTally(2, 1024), () => 1, () => 6, busy, _ => { }, scheduler);
        return new Rig(scheduler, link, readings, reporter);
    }

    // The first report goes as the client is seen connected (here at once), the next 15 s later, each averaged over the
    // readings since the one before.
    [Fact]
    public void A_report_goes_on_connecting_and_every_fifteen_seconds_averaged_over_its_readings()
    {
        var rig = Make(new FakeLink(LinkFeatures.HostLoad), () => Maybe<string>.None);
        rig.Readings.OnNext(new LoadReading(20, 1, 4, 10, null));
        rig.Readings.OnNext(new LoadReading(40, 2, 4, 30, null));
        rig.Scheduler.AdvanceBy(1);

        var first = Assert.Single(rig.Link.Loads);
        Assert.Equal((30d, 20d, 2L, 2, 1, 1024L, 6),
            (first.Cpu, first.Disk, first.MemoryUsed, first.ClaudeSessions, first.ClaudeWorking, first.ClaudeMemory, first.Cap));

        rig.Readings.OnNext(new LoadReading(60, 3, 4, 50, null));
        rig.Scheduler.AdvanceBy(HostLoadReporter.Every.Ticks);

        Assert.Equal(2, rig.Link.Loads.Count);
        Assert.Equal((60d, 50d), (rig.Link.Loads[1].Cpu, rig.Link.Loads[1].Disk));
    }

    [Fact]
    public void Nothing_goes_to_a_client_that_did_not_list_the_feature()
    {
        var rig = Make(new FakeLink(LinkFeatures.HostedStart), () => Maybe<string>.None);
        rig.Readings.OnNext(new LoadReading(20, 1, 4, 10, null));

        rig.Scheduler.AdvanceBy(HostLoadReporter.Every.Ticks * 2);

        Assert.Empty(rig.Link.Loads);
    }

    [Fact]
    public void A_busy_verdict_that_turns_on_goes_at_once()
    {
        var busy = Maybe<string>.None;
        var rig = Make(new FakeLink(LinkFeatures.HostLoad), () => busy);
        rig.Readings.OnNext(new LoadReading(95, 1, 4, 10, null));
        rig.Scheduler.AdvanceBy(TimeSpan.FromSeconds(2).Ticks);
        Assert.Single(rig.Link.Loads);

        busy = "the machine is busy";
        rig.Scheduler.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal(2, rig.Link.Loads.Count);
        Assert.Equal("the machine is busy", rig.Link.Loads[1].Busy);
    }

    [Fact]
    public void A_client_that_connects_gets_a_report_at_once()
    {
        var link = new FakeLink(LinkFeatures.HostLoad) { Server = new LinkStatus(LinkState.Listening) };
        var rig = Make(link, () => Maybe<string>.None);
        rig.Readings.OnNext(new LoadReading(20, 1, 4, 10, null));
        rig.Scheduler.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Empty(link.Loads);

        link.Server = new LinkStatus(LinkState.Connected) { PeerFeatures = [LinkFeatures.HostLoad] };
        link.ChangedSubject.OnNext(Unit.Default);
        rig.Scheduler.AdvanceBy(1);

        Assert.Single(link.Loads);
    }

    // A PC that serves no client keeps only the newest reading, never a growing window: the report on connecting is that
    // one reading, not an average of everything since start.
    [Fact]
    public void Readings_are_not_collected_while_no_client_takes_them()
    {
        var link = new FakeLink(LinkFeatures.HostLoad) { Server = new LinkStatus(LinkState.Listening) };
        var rig = Make(link, () => Maybe<string>.None);
        Enumerable.Range(0, 100).ToList().ForEach(i => rig.Readings.OnNext(new LoadReading(i % 2 == 0 ? 0 : 100, 1, 4, 0, null)));
        rig.Readings.OnNext(new LoadReading(42, 1, 4, 7, null));

        link.Server = new LinkStatus(LinkState.Connected) { PeerFeatures = [LinkFeatures.HostLoad] };
        link.ChangedSubject.OnNext(Unit.Default);
        rig.Scheduler.AdvanceBy(1);

        Assert.Equal((42d, 7d), (Assert.Single(link.Loads).Cpu, link.Loads[0].Disk));
    }

    // Readings that stopped coming (counters gone) are not passed off as current: reports go while the newest reading is
    // at most a minute old (at 0, 15, 30, 45 and 60 s), then none.
    [Fact]
    public void Readings_that_stopped_a_minute_ago_send_nothing()
    {
        var rig = Make(new FakeLink(LinkFeatures.HostLoad), () => Maybe<string>.None);
        rig.Readings.OnNext(new LoadReading(20, 1, 4, 10, null));

        rig.Scheduler.AdvanceBy(TimeSpan.FromMinutes(3).Ticks);

        Assert.Equal(5, rig.Link.Loads.Count);
    }
}
