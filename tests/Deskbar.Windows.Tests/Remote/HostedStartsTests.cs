using System.IO;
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
        // The restore path: what was asked for again, and whether this PC's first list read has settled.
        public List<(Guid TaskId, string Folder, bool Clicked)> Restarted { get; } = [];
        public List<Guid> StartedHere { get; } = [];
        public bool Settled { get; set; } = true;

        public Rig(string? savedFile = null, Func<Rig, IReadOnlyList<ServerLink>>? servers = null)
        {
            Clock.AdvanceTo(Origin.UtcTicks);
            var desktops = new PulsingDesktops { CurrentId = Guid.NewGuid() };
            desktops.Desktops.Add(new DesktopInfo(desktops.CurrentId, "Work"));
            Manager = new WorkspaceManager(desktops, new StubMonitor(), new StubTitles(), new StubStore());
            Assert.True(Manager.Start().IsSuccess);
            // Off unless a test turns it on, so a start no server takes waits instead of running here.
            Manager.SetOverflow(false);
            Tasks = new TaskService(new MemoryStore(), () => Clock.Now);
            // Seeded before HostedStarts is made, so a restore test can write its saved file against them.
            Link.Servers = servers?.Invoke(this) ?? [];
            Starts = new HostedStarts(Manager, Tasks, Link, new CleanGit(), () => ThisPc, Clock, Traces.Add, savedFile,
                restart: (task, folder, clicked) => Restarted.Add((task.Id, folder, clicked)),
                hereAgain: (task, _, _) =>
                {
                    StartedHere.Add(task.Id);
                    return System.Threading.Tasks.Task.FromResult(Result.Success("started here"));
                },
                settled: () => Settled);
        }

        // The server's first rows of this run, with nothing in them: sends to it may go from here (second review, finding 5).
        public void Hear(params ServerLink[] servers) => servers.ToList().ForEach(server => Rows(server));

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
        rig.Hear(a, b);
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
        rig.Hear(a);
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
        rig.Hear(a, b);
        var task = rig.Task("Failed send");

        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Step();

        Assert.Equal([(a.Id, task.Id), (b.Id, task.Id)], rig.Link.Sends);
        Assert.True(rig.Starts.WaitsFor(task.Id, b.Id));
    }

    // Second review, finding 5: nothing goes to a server before its first rows of this run, which tell the refused record
    // it already lists, so that record is never taken for the answer to this send.
    [Fact]
    public void Nothing_is_sent_to_a_server_before_its_first_rows()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        var task = rig.Task("Unheard");

        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        Assert.Empty(rig.Link.Sends);
        Assert.True(rig.Starts.Waits(task.Id));

        rig.Hear(a);
        Assert.Equal([(a.Id, task.Id)], rig.Link.Sends);
    }

    // Second review, finding 3: his click on a task he held goes to a server; only a start nobody clicked for is dropped.
    [Fact]
    public void His_click_on_a_held_task_goes_to_a_server()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Held");
        Assert.True(rig.Tasks.SetStatusLine(task.Id, ReserveStop.HeldLine).IsSuccess);
        task = rig.Tasks.Board.Tasks.Single(t => t.Id == task.Id);

        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: true, Counting([]));

        Assert.Equal([(a.Id, task.Id)], rig.Link.Sends);
    }

    // Second review, finding 1: a start that waited for a server before the restart is held, so nothing else starts its
    // task, and asked for again only once this PC's first list read has settled and the servers have reported.
    [Fact]
    public void A_restored_waiting_start_waits_for_the_first_read_and_the_servers_reports()
    {
        var file = Path.Combine(Path.GetTempPath(), "deskbar-hosted-starts-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var taskId = Guid.Empty;
            using var rig = new Rig(file, r =>
            {
                taskId = r.Task("Waited before the restart").Id;
                Assert.True(new HostedStartsSaved([new SavedHostedStart(taskId, Folder, Clicked: false)], []).Write(file).IsSuccess);
                // Paired, not reported yet this run.
                return [r.Server("A") with { Load = Maybe<HostLoad>.None, LoadAt = null }];
            });
            rig.Settled = false;

            Assert.True(rig.Starts.Waits(taskId));
            rig.Run(TimeSpan.FromSeconds(16));
            Assert.Empty(rig.Restarted);

            // The first read settled; the server has still not reported.
            rig.Settled = true;
            rig.Run(TimeSpan.FromSeconds(15));
            Assert.Empty(rig.Restarted);

            // It reports: the start is asked for again, once.
            rig.Link.Servers = [rig.Server("A")];
            rig.Link.ChangedNow.OnNext(Unit.Default);
            rig.Step();
            rig.Run(TimeSpan.FromSeconds(30));
            Assert.Equal([(taskId, Folder, false)], rig.Restarted);
            Assert.False(rig.Starts.Waits(taskId));
        }
        finally
        {
            File.Delete(file);
        }
    }

    // Second review, finding 2: a start sent before the restart comes back pinned to its server, is sent there again once
    // its rows come, and a refusal from it places the start again, here to the other server.
    [Fact]
    public void A_restored_sent_start_is_sent_again_and_placed_again_on_a_refusal()
    {
        var file = Path.Combine(Path.GetTempPath(), "deskbar-hosted-starts-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var taskId = Guid.Empty;
            ServerLink a = null!, b = null!;
            using var rig = new Rig(file, r =>
            {
                taskId = r.Task("Sent before the restart").Id;
                a = r.Server("A", usedGb: 4);
                b = r.Server("B", usedGb: 8);
                var pinned = new SavedHostedPinned(taskId, Folder, Clicked: false, a.Id, r.Clock.Now - TimeSpan.FromMinutes(1),
                    Delivered: true, Starting: false, SawRows: true, RefusedBefore: null, "Sent before the restart", null,
                    "https://github.com/owner/work.git", "main", ["--bg"], "", "");
                Assert.True((HostedStartsSaved.Empty with { Pinned = [pinned] }).Write(file).IsSuccess);
                return [a, b];
            });

            Assert.True(rig.Starts.WaitsFor(taskId, a.Id));
            rig.Hear(a, b);
            Assert.Equal([(a.Id, taskId)], rig.Link.Sends);

            rig.Rows(a, Rig.Refused(taskId, rig.Clock.Now));
            Assert.Equal((b.Id, taskId), rig.Link.Sends[^1]);
            Assert.True(rig.Starts.WaitsFor(taskId, b.Id));
        }
        finally
        {
            File.Delete(file);
        }
    }
}
