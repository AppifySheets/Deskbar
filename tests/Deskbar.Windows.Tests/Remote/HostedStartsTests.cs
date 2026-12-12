using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.App.Remote;
using Deskbar.Core;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;

namespace Deskbar.Windows.Tests.Remote;

// HostedStarts, the client half of server-first placement (PR 3), driven on virtual time against a fake link and a fake
// git, so nothing here opens a window, a socket or a process. Each test names the review finding it holds.
public class HostedStartsTests
{
    static readonly DateTimeOffset Origin = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
    const string Folder = @"E:\repos\Work";
    const long Gb = 1L << 30;

    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // A clean, pushed GitHub checkout: every start of its folder can go to a server.
    sealed class CleanGit : IGit
    {
        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments) =>
            Task.FromResult(Result.Success(arguments switch
            {
                ["remote", "get-url", "origin"] => "https://github.com/owner/work.git",
                ["rev-parse", ..] => "origin/main",
                ["rev-list", ..] => "0",
                _ => "",
            }));

        public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments) => Run(repoOrWorktree, arguments);
    }

    sealed class FakeLink : IRemoteLink
    {
        public Subject<Unit> ChangedNow { get; } = new();
        public Subject<ServerMessage> Messages { get; } = new();
        public List<(Guid Server, Guid TaskId)> Sends { get; } = [];
        // Whether a send to this server goes through; every send does unless a test says otherwise.
        public Func<Guid, bool> Delivers { get; set; } = _ => true;

        public LinkStatus Server { get; } = new(LinkState.Off);
        public IReadOnlyList<ServerLink> Servers { get; set; } = [];
        public Maybe<string> PairingsProblem => Maybe<string>.None;
        public IObservable<Unit> Changed => ChangedNow;
        public Maybe<PairAttempt> LastPair => Maybe<PairAttempt>.None;
        public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() => Result.Failure<(string, string, DateTimeOffset)>("no");
        public Result BeginPair(string endpoint, string code) => Result.Failure("no");
        public Result Unpair(string server) => Result.Failure("no");
        public Result Forget() => Result.Failure("no");
        public IObservable<LinkMessage> FromClient => Observable.Never<LinkMessage>();
        public Task<Result> ToClient(LinkMessage message) => Task.FromResult(Result.Failure("no"));
        public IObservable<ServerMessage> FromServer => Messages;

        public Task<Result> ToServer(Guid server, LinkMessage message)
        {
            if (message is StartHosted start) Sends.Add((server, start.TaskId));
            return Task.FromResult(Delivers(server) ? Result.Success() : Result.Failure("the connection dropped"));
        }
    }

    sealed class Rig : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public WorkspaceManager Manager { get; }
        public TaskService Tasks { get; }
        public FakeLink Link { get; } = new();
        public ThisPcLoad ThisPc { get; set; } = new(5.0, 30.0, 0);
        public List<string> Traces { get; } = [];
        public HostedStarts Starts { get; }

        public Rig()
        {
            Clock.AdvanceTo(Origin.UtcTicks);
            var desktops = new PulsingDesktops { CurrentId = Guid.NewGuid() };
            desktops.Desktops.Add(new DesktopInfo(desktops.CurrentId, "Work"));
            Manager = new WorkspaceManager(desktops, new StubMonitor(), new StubTitles(), new StubStore());
            Assert.True(Manager.Start().IsSuccess);
            // Off unless a test turns it on, so a start no server takes waits instead of running here.
            Manager.SetOverflow(false);
            Tasks = new TaskService(new MemoryStore(), () => Clock.Now);
            Starts = new HostedStarts(Manager, Tasks, Link, new CleanGit(), () => ThisPc, Clock, Traces.Add);
        }

        public TaskItem Task(string title) => Tasks.AddNote(title, Maybe<Guid>.None).Value;

        // A connected server that takes starts, with a fresh report.
        public ServerLink Server(string machine, long usedGb = 4, int working = 0, int cap = 10, string? busy = null) =>
            new(Guid.NewGuid(), machine, new LinkStatus(LinkState.Connected, PeerMachine: machine) { PeerFeatures = [LinkFeatures.HostedStart] })
            {
                Load = new HostLoad(10, usedGb * Gb, 32 * Gb, 0, null, working, 0, cap, busy, Clock.Now) { ClaudeWorking = working },
                LoadAt = Clock.Now - TimeSpan.FromSeconds(1),
                LastSeen = Clock.Now,
            };

        public void Rows(ServerLink server, params HostedRow[] rows)
        {
            Link.Messages.OnNext(new ServerMessage(server.Id, new HostedRows(rows.ToValueList())));
            Step();
        }

        public static HostedRow Refused(Guid taskId, DateTimeOffset since) => new(taskId, HostedState.Refused, null, null, false, "at its cap", since);

        // The scheduler's own hop: ObserveOn and Schedule run their work one tick later.
        public void Step() => Clock.AdvanceBy(TimeSpan.FromMilliseconds(10).Ticks);

        public void Run(TimeSpan span) => Clock.AdvanceBy(span.Ticks);

        public void Dispose() => Starts.Dispose();
    }

    static Func<Task<Result<string>>> Counting(List<int> calls) => () =>
    {
        calls.Add(1);
        return Task.FromResult(Result.Success("started here"));
    };

    // Finding 1: refused rows from two servers renewed each other's two-minute skip for ever, because a refusal was
    // compared with whichever server refused last. Now a refusal counts only from the server the start is sent to.
    [Fact]
    public void Two_refusing_servers_do_not_renew_each_other_skips()
    {
        using var rig = new Rig();
        var a = rig.Server("A", usedGb: 4);
        var b = rig.Server("B", usedGb: 8);
        rig.Link.Servers = [a, b];
        var task = rig.Task("Two servers");

        Assert.True(rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([])).HasValue);
        Assert.Equal([(a.Id, task.Id)], rig.Link.Sends);

        var aRefused = rig.Clock.Now;
        rig.Rows(a, Rig.Refused(task.Id, aRefused));
        Assert.Equal((b.Id, task.Id), rig.Link.Sends[^1]);
        var bRefused = rig.Clock.Now;
        rig.Rows(b, Rig.Refused(task.Id, bRefused));
        var afterRefusals = rig.Link.Sends.Count;

        // Both keep listing their refusals every 15 s, as servers do; neither may count again.
        Enumerable.Range(0, 10).ToList().ForEach(_ =>
        {
            rig.Run(TimeSpan.FromSeconds(15));
            // Their load reports keep coming too, so neither is stale.
            rig.Link.Servers = rig.Link.Servers.Select(s => s with { LoadAt = rig.Clock.Now - TimeSpan.FromSeconds(1) }).ToList();
            rig.Rows(a, Rig.Refused(task.Id, aRefused));
            rig.Rows(b, Rig.Refused(task.Id, bRefused));
        });

        // The skips lapsed two minutes after the refusals, so the start was sent again.
        Assert.True(rig.Link.Sends.Count > afterRefusals);
    }

    // Finding 3: a click on a task whose start waits for a server did nothing. Now it makes the start a click, which
    // starts it here when no server can take it.
    [Fact]
    public void A_click_on_a_waiting_start_starts_it_here()
    {
        using var rig = new Rig();
        rig.Link.Servers = [rig.Server("A", busy: "CPU 95%")];
        var task = rig.Task("Waits");
        var first = new List<int>();
        var clicked = new List<int>();

        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting(first));
        Assert.True(rig.Starts.Waits(task.Id));
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: true, Counting(clicked));

        Assert.Single(clicked);
        Assert.Empty(first);
        Assert.False(rig.Starts.Waits(task.Id));
    }

    // Finding 4: a start the setting puts here is answered None at once, as before placement, and takes a waiting
    // start's place.
    [Fact]
    public void A_start_set_to_this_pc_is_this_pcs_even_while_one_waits()
    {
        using var rig = new Rig();
        rig.Link.Servers = [rig.Server("A", busy: "CPU 95%")];
        var task = rig.Task("Waits");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        Assert.True(rig.Starts.Waits(task.Id));

        Assert.True(rig.Manager.SetSessionHost(Folder, SessionHosting.Here).IsSuccess);

        Assert.True(rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([])).HasNoValue);
        Assert.False(rig.Starts.Waits(task.Id));
    }

    // Finding 4, second half: a hosted session of a server that is unpaired ends on the link's change, not only when
    // another server's rows arrive.
    [Fact]
    public void A_hosted_session_ends_when_its_server_is_unpaired()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Link.ChangedNow.OnNext(Unit.Default);
        rig.Step();
        var task = rig.Task("Ran on A");
        Assert.True(rig.Tasks.Join(task.Id, rig.Tasks.NewSession("hosted-1", Folder) with { Host = a.Id }).IsSuccess);

        rig.Link.Servers = [];
        rig.Link.ChangedNow.OnNext(Unit.Default);
        rig.Step();

        Assert.DoesNotContain(rig.Tasks.Board.Tasks.Single(t => t.Id == task.Id).Sessions, s => s.IsLive);
    }

    // Finding 7: a start sent since the server's last report counts as working there, on every pass until the next
    // report, so a server with one free slot gets one start.
    [Fact]
    public void A_server_with_one_free_slot_gets_one_start_until_it_reports()
    {
        using var rig = new Rig();
        var a = rig.Server("A", working: 1, cap: 2);
        rig.Link.Servers = [a];
        var first = rig.Task("First");
        var second = rig.Task("Second");

        rig.Starts.Take(first, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Starts.Take(second, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Run(TimeSpan.FromSeconds(20));

        Assert.Contains((a.Id, first.Id), rig.Link.Sends);
        Assert.DoesNotContain((a.Id, second.Id), rig.Link.Sends);
        Assert.True(rig.Starts.Waits(second.Id));
    }

    // Finding 9: a first send that failed pinned the start to that server. Now it is placed again, and that server is
    // skipped for a moment, so the start goes to the next one.
    [Fact]
    public void A_failed_first_send_places_the_start_again()
    {
        using var rig = new Rig();
        var a = rig.Server("A", usedGb: 4);
        var b = rig.Server("B", usedGb: 8);
        rig.Link.Servers = [a, b];
        rig.Link.Delivers = server => server != a.Id;
        var task = rig.Task("Failed send");

        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Step();

        Assert.Equal([(a.Id, task.Id), (b.Id, task.Id)], rig.Link.Sends);
        Assert.True(rig.Starts.WaitsFor(task.Id, b.Id));
    }
}
