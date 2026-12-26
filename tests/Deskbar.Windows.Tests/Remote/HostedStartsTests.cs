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
        // Sessions of this PC with words waiting in their inbox here (HostedStarts' waitsHere).
        public HashSet<string> WaitingHere { get; } = [];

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
                settled: () => Settled,
                waitsHere: id => WaitingHere.Contains(id));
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

        // A refusal that is not "not now" (StartRefusals.NotNow): the start cannot go there.
        public static HostedRow Refused(Guid taskId, DateTimeOffset since) => new(taskId, HostedState.Refused, null, null, false, "no access to the repo", since);

        // A "not now" refusal, as a server at its cap words it (HostedRefusal).
        public static HostedRow Full(Guid taskId, DateTimeOffset since) =>
            new(taskId, HostedState.Refused, null, null, false, "This PC already has 10 Claude sessions in a turn, its cap of 10; the start is tried again later.", since);

        // The scheduler's own hop: ObserveOn and Schedule run their work one tick later.
        public void Step() => Clock.AdvanceBy(TimeSpan.FromMilliseconds(10).Ticks);

        public void Run(TimeSpan span) => Clock.AdvanceBy(span.Ticks);

        // A folder a test gave the mover, removed with the rig.
        public string? Scratch { get; set; }

        public void Dispose()
        {
            Starts.Dispose();
            if (Directory.Exists(Scratch)) Directory.Delete(Scratch, true);
        }
    }

    static Func<Task<Result<string>>> Counting(List<int> calls) => () =>
    {
        calls.Add(1);
        return Task.FromResult(Result.Success("started here"));
    };

    // Finding 1: refused rows from two servers renewed each other's two-minute skip for ever, because a refusal was
    // compared with whichever server refused last. Now a refusal counts only from the server the start is sent to, and
    // (Deskbar task b98773f1) a start every server refused no longer waits for them at all: it starts on this PC, even
    // with overflow off, and stays there however long the servers keep listing their refusals.
    [Fact]
    public void A_start_both_servers_refuse_starts_here_and_is_not_sent_again()
    {
        using var rig = new Rig();
        var a = rig.Server("A", usedGb: 4);
        var b = rig.Server("B", usedGb: 8);
        rig.Link.Servers = [a, b];
        rig.Hear(a, b);
        var task = rig.Task("Two servers");
        var here = new List<int>();

        Assert.True(rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting(here)).HasValue);
        Assert.Equal([(a.Id, task.Id)], rig.Link.Sends);

        var aRefused = rig.Clock.Now;
        rig.Rows(a, Rig.Refused(task.Id, aRefused));
        // Another server with room still takes it first.
        Assert.Equal((b.Id, task.Id), rig.Link.Sends[^1]);
        Assert.Empty(here);
        var bRefused = rig.Clock.Now;
        rig.Rows(b, Rig.Refused(task.Id, bRefused));
        Assert.Single(here);
        Assert.False(rig.Starts.Waits(task.Id));
        Assert.StartsWith("Started on this PC: B did not start it", rig.Tasks.Board.Tasks.First(t => t.Id == task.Id).StatusLine);
        var afterRefusals = rig.Link.Sends.Count;

        // Both keep listing their refusals every 15 s, as servers do; neither counts again, and nothing is sent again.
        Enumerable.Range(0, 10).ToList().ForEach(_ =>
        {
            rig.Run(TimeSpan.FromSeconds(15));
            rig.Link.Servers = rig.Link.Servers.Select(s => s with { LoadAt = rig.Clock.Now - TimeSpan.FromSeconds(1) }).ToList();
            rig.Rows(a, Rig.Refused(task.Id, aRefused));
            rig.Rows(b, Rig.Refused(task.Id, bRefused));
        });
        Assert.Equal(afterRefusals, rig.Link.Sends.Count);
        Assert.Single(here);
    }

    // Deskbar task b98773f1: each refusal is filed as a task on Claude, related to the refused task, and a second start
    // refused for the same cause is a comment on that task, not a second one.
    [Fact]
    public void A_refusal_is_filed_once_per_cause_and_related_to_the_refused_task()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var first = rig.Task("First");
        var second = rig.Task("Second");

        Assert.True(rig.Starts.Take(first, Folder, Maybe<string>.None, clicked: false, Counting([])).HasValue);
        Assert.True(rig.Starts.Take(second, Folder, Maybe<string>.None, clicked: false, Counting([])).HasValue);
        rig.Rows(a, Rig.Refused(first.Id, rig.Clock.Now), Rig.Refused(second.Id, rig.Clock.Now));

        var filed = Assert.Single(rig.Tasks.Board.Tasks, t => t.Title == StartRefusals.Title("A"));
        Assert.Equal(Assignee.Claude, filed.Assignee);
        Assert.Contains("no access to the repo", filed.Description);
        Assert.Contains(filed.Comments, c => c.Markdown.Contains("Second"));
        // Each refused task carries a note naming the filed one, and is not related to it (review finding 3: pickup reads
        // Related as the tasks a task was filed from).
        new[] { first.Id, second.Id }.ToList().ForEach(id =>
        {
            var refused = rig.Tasks.Board.Tasks.First(t => t.Id == id);
            Assert.Contains(refused.Comments, c => c.Markdown.Contains(filed.Id.ToString()[..8]));
            Assert.DoesNotContain(filed.Id, refused.Related);
        });
    }

    // Review finding 2: a server at its cap means "not now". The start keeps its old way (skipped, placed again, sent again
    // once the skip lapses), it does not start here with overflow off, and nothing is filed.
    [Fact]
    public void A_not_now_refusal_waits_and_is_sent_again_and_files_nothing()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Full server");
        var here = new List<int>();

        Assert.True(rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting(here)).HasValue);
        rig.Rows(a, Rig.Full(task.Id, rig.Clock.Now));
        Assert.Empty(here);
        Assert.True(rig.Starts.Waits(task.Id));
        var sends = rig.Link.Sends.Count;

        rig.Run(SessionPlacement.SkipAfterRefusal + TimeSpan.FromSeconds(20));
        rig.Link.Servers = rig.Link.Servers.Select(s => s with { LoadAt = rig.Clock.Now - TimeSpan.FromSeconds(1) }).ToList();
        rig.Run(TimeSpan.FromSeconds(20));
        Assert.True(rig.Link.Sends.Count > sends);
        Assert.Empty(here);
        Assert.DoesNotContain(rig.Tasks.Board.Tasks, t => t.Title == StartRefusals.Title("A"));
    }

    // A task pinned to the server that refused it still starts here (Deskbar task b98773f1): "start on the local pc".
    [Fact]
    public void A_refused_start_pinned_to_that_server_starts_here()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var made = rig.Task("Pinned");
        Assert.True(rig.Tasks.SetStartOn(made.Id, "A").IsSuccess);
        var task = rig.Tasks.Board.Tasks.First(t => t.Id == made.Id);
        var here = new List<int>();

        Assert.True(rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting(here)).HasValue);
        Assert.Equal([(a.Id, task.Id)], rig.Link.Sends);
        rig.Rows(a, Rig.Refused(task.Id, rig.Clock.Now));

        Assert.Single(here);
        Assert.False(rig.Starts.Waits(task.Id));
    }

    // ---- restart on another machine (server-first placement PR 3b, second review) ----

    const string Moved = "0a1b2c3d-1111-2222-3333-444455556666";

    // A task whose session ran on `from` and is now on its way to `target`, as SessionMover leaves it: the session's entries
    // name the target, the task is pinned there, and the resume waits in HostedStarts.
    static TaskItem Resuming(Rig rig, ServerLink from, ServerLink target)
    {
        var task = rig.Task("Moves");
        Assert.True(rig.Tasks.Join(task.Id, rig.Tasks.NewSession(Moved, Folder) with { Host = from.Id }).IsSuccess);
        rig.Tasks.SessionEnded(Moved);
        Assert.True(rig.Tasks.MovedTo(task.Id, Moved, target.Id).IsSuccess);
        Assert.True(rig.Tasks.SetStartOn(task.Id, target.Id.ToString()).IsSuccess);
        var pinned = rig.Tasks.Board.Tasks.First(t => t.Id == task.Id);
        rig.Starts.Resume(pinned, Folder, new HostedFolder(null, "https://github.com/owner/work.git", "main"),
            Moved, ["--bg", "--resume", Moved, "moved"], target.Id, from.Id);
        return pinned;
    }

    static TaskSession SessionOf(Rig rig, Guid taskId) => rig.Tasks.Board.Tasks.First(t => t.Id == taskId).Sessions.Single(s => s.Id == Moved);

    // Finding 1: a target that keeps refusing would hold the restart, and every message of its task, for good. Since
    // Deskbar task b98773f1 the first refusal gives it up (it was three, four minutes of waiting): the session is back on
    // the machine it left, nothing waits, the thread says how to retry, and the refusal is filed as a task.
    [Fact]
    public void A_restart_its_target_refuses_goes_back_where_it_ran()
    {
        using var rig = new Rig();
        var from = rig.Server("A");
        var target = rig.Server("B");
        rig.Link.Servers = [from, target];
        rig.Hear(from, target);
        var task = Resuming(rig, from, target);
        Assert.Equal((target.Id, task.Id), rig.Link.Sends[^1]);
        Assert.True(rig.Starts.Resuming(task.Id));

        rig.Rows(target, Rig.Refused(task.Id, rig.Clock.Now));
        Assert.All(rig.Link.Sends, send => Assert.Equal(target.Id, send.Server));

        Assert.False(rig.Starts.Resuming(task.Id));
        Assert.False(rig.Starts.Waits(task.Id));
        Assert.Equal(from.Id, SessionOf(rig, task.Id).Host.Value);
        Assert.Empty(rig.StartedHere);
        Assert.Contains(rig.Tasks.Board.Tasks.First(t => t.Id == task.Id).Comments, c => c.Markdown.Contains("was given up") && c.Markdown.Contains("Restart on again"));
        Assert.Contains(rig.Tasks.Board.Tasks, t => t.Title == StartRefusals.Title("B") && t.Description.Contains("its session was to resume there"));
    }

    // Finding 2: a Running row of another session of the task on the target is not the restart's answer, and must not join
    // that session in its place.
    [Fact]
    public void A_running_row_of_another_session_does_not_answer_a_restart()
    {
        using var rig = new Rig();
        var from = rig.Server("A");
        var target = rig.Server("B");
        rig.Link.Servers = [from, target];
        rig.Hear(from, target);
        var task = Resuming(rig, from, target);

        rig.Rows(target, new HostedRow(task.Id, HostedState.Running, "99999999", "99999999-aaaa-bbbb-cccc-dddddddddddd", false, null,
            rig.Clock.Now - TimeSpan.FromHours(1)));
        // Nor a row of A, where the session ran, still listing it running.
        rig.Rows(from, new HostedRow(task.Id, HostedState.Running, "0a1b2c3d", Moved, false, null, rig.Clock.Now - TimeSpan.FromHours(1)));

        Assert.True(rig.Starts.Resuming(task.Id));
        Assert.DoesNotContain(rig.Tasks.Board.Tasks.First(t => t.Id == task.Id).Sessions, s => s.Id.StartsWith("99999999"));
        Assert.Equal(target.Id, SessionOf(rig, task.Id).Host.Value);

        // Its own record answers it.
        rig.Rows(target, new HostedRow(task.Id, HostedState.Running, "0a1b2c3d", Moved, false, null, rig.Clock.Now));
        Assert.False(rig.Starts.Resuming(task.Id));
        Assert.True(SessionOf(rig, task.Id).IsLive);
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

    // ---- why a hosted session ended (Deskbar task 16e20e78) ----

    static HostedRow Ended(Guid taskId, string sessionId, DateTimeOffset since, HostedOutcome? outcome) =>
        new(taskId, HostedState.Ended, sessionId[..8], sessionId, false, null, since) { Outcome = outcome };

    static string LineOf(Rig rig, Guid taskId) => rig.Tasks.Board.Tasks.Single(t => t.Id == taskId).StatusLine;

    // The case that asked for it: a start whose session was over before it was ever seen running read only "Ran on A and
    // ended." Now the line carries what its job recorded.
    [Fact]
    public void A_session_over_before_it_ran_says_why_it_ended()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Inbox task");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));

        rig.Rows(a, Ended(task.Id, "04cf0613-08bb-43c4-b122-ecf32558f212", rig.Clock.Now,
            new HostedOutcome("failed", "stuck on a startup dialog", null)));

        Assert.Equal("Ran on A and ended: failed: stuck on a startup dialog.", LineOf(rig, task.Id));
    }

    // An older server sends no reason: the line reads as it did before.
    [Fact]
    public void Without_a_reason_the_line_is_as_before()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Old server");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));

        rig.Rows(a, Ended(task.Id, "04cf0613-08bb-43c4-b122-ecf32558f212", rig.Clock.Now, null));

        Assert.Equal("Ran on A and ended.", LineOf(rig, task.Id));
    }

    // The job writes its last state a moment after the process goes, so the row that ended the session may carry no
    // reason; the next row's reason still reaches the line, once.
    [Fact]
    public void A_reason_that_comes_a_row_late_still_reaches_the_line()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Late reason");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));
        var at = rig.Clock.Now;
        rig.Rows(a, Ended(task.Id, "04cf0613-08bb-43c4-b122-ecf32558f212", at, null));

        rig.Rows(a, Ended(task.Id, "04cf0613-08bb-43c4-b122-ecf32558f212", at, new HostedOutcome("done", "x", "Nothing to review: the PR is a draft.")));

        Assert.Equal("Ran on A and ended: Nothing to review: the PR is a draft.", LineOf(rig, task.Id));
    }

    // A running session that ends while its task still reads "Running on A." heard nothing from it: the line says why it
    // ended. One that set its own line keeps it, since that is the session's last word.
    [Fact]
    public void A_running_session_that_ends_silently_says_why_and_one_that_spoke_keeps_its_line()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var silent = rig.Task("Silent");
        var spoke = rig.Task("Spoke");
        new[] { silent, spoke }.ToList().ForEach(t => rig.Starts.Take(t, Folder, Maybe<string>.None, clicked: false, Counting([])));
        const string silentId = "11111111-0000-0000-0000-000000000001";
        const string spokeId = "22222222-0000-0000-0000-000000000002";
        rig.Rows(a,
            new HostedRow(silent.Id, HostedState.Running, silentId[..8], silentId, true, null, rig.Clock.Now),
            new HostedRow(spoke.Id, HostedState.Running, spokeId[..8], spokeId, true, null, rig.Clock.Now));
        Assert.Equal("Running on A.", LineOf(rig, silent.Id));
        Assert.True(rig.Tasks.SetStatusLine(spoke.Id, "PR 12 open, waiting on CI").IsSuccess);

        var failed = new HostedOutcome("failed", "exit 4", null);
        rig.Rows(a, Ended(silent.Id, silentId, rig.Clock.Now, failed), Ended(spoke.Id, spokeId, rig.Clock.Now, failed));

        Assert.Equal("Ran on A and ended: failed: exit 4.", LineOf(rig, silent.Id));
        Assert.Equal("PR 12 open, waiting on CI", LineOf(rig, spoke.Id));
    }

    // Deskbar-reports #172: a session already on the task when its rows say running (its own first call put it there) ran on
    // under "Starting on A…", which read as a start that hung. The rows put the line right; one the session wrote stays.
    [Fact]
    public void A_live_session_does_not_keep_the_starting_line()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Already live");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        const string id = "33333333-0000-0000-0000-000000000003";
        var running = new HostedRow(task.Id, HostedState.Running, id[..8], id, true, null, rig.Clock.Now);
        rig.Rows(a, running);
        Assert.True(rig.Tasks.SetStatusLine(task.Id, "Starting on A…").IsSuccess);

        rig.Rows(a, running);

        Assert.Equal("Running on A.", LineOf(rig, task.Id));
        Assert.True(rig.Tasks.SetStatusLine(task.Id, "PR 12 open, waiting on CI").IsSuccess);
        rig.Rows(a, running);
        Assert.Equal("PR 12 open, waiting on CI", LineOf(rig, task.Id));
    }

    // Deskbar-reports #203: a repeating task's run reads where the last one stopped from the status line its session wrote.
    // The waiting start's lines cover it, and it is back once the session is on the task, by its rows or its first call.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_hosted_start_gives_back_the_line_a_session_wrote(bool firstCallJoins)
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Hourly");
        Assert.True(rig.Tasks.SetSessionLine(task.Id, "Last reminder 09:00; 3 new PRs").IsSuccess);
        rig.Starts.Take(rig.Tasks.Board.Tasks.Single(t => t.Id == task.Id), Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));
        Assert.Equal("Starting on A…", LineOf(rig, task.Id));
        const string id = "33333333-0000-0000-0000-000000000004";

        if (firstCallJoins) rig.Starts.JoinEarly(task.Id, id, a.Id);
        else rig.Rows(a, new HostedRow(task.Id, HostedState.Running, id[..8], id, true, null, rig.Clock.Now));

        Assert.Equal("Last reminder 09:00; 3 new PRs", LineOf(rig, task.Id));
    }

    // The kept line is an earlier run's, so a run that ends without a word still asks where to start it again, and the line
    // stays for the next run. A run that repeats the same line has spoken, and asks nothing.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_silent_run_under_a_kept_line_asks_and_keeps_the_line(bool speaks)
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Hourly");
        Assert.True(rig.Tasks.SetSessionLine(task.Id, "Last reminder 09:00; 3 new PRs").IsSuccess);
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        const string id = "33333333-0000-0000-0000-000000000005";
        rig.Rows(a, new HostedRow(task.Id, HostedState.Running, id[..8], id, true, null, rig.Clock.Now));
        if (speaks) Assert.True(rig.Tasks.SetSessionLine(task.Id, "Last reminder 09:00; 3 new PRs").IsSuccess);

        rig.Rows(a, Ended(task.Id, id, rig.Clock.Now, new HostedOutcome("failed", "exit 4", null)));

        Assert.Equal("Last reminder 09:00; 3 new PRs", LineOf(rig, task.Id));
        Assert.Equal(!speaks, StartAgainQuestion.Asks(rig.Tasks.Board.Tasks.Single(t => t.Id == task.Id)));
    }

    // A run that has not begun, or that stopped on the limit, still says so over an earlier run's line, and the line is back
    // once a session works again.
    [Fact]
    public void A_start_question_and_a_limit_stop_show_over_a_kept_line()
    {
        using var rig = new Rig();
        var limit = LimitHit(rig);
        rig.Starts.LimitOf = _ => limit;
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Hourly");
        Assert.True(rig.Tasks.SetSessionLine(task.Id, "Last reminder 09:00").IsSuccess);
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        const string id = "33333333-0000-0000-0000-000000000006";
        var running = new HostedRow(task.Id, HostedState.Running, id[..8], id, true, null, rig.Clock.Now);
        rig.Rows(a, running);

        rig.Rows(a, running with { Problem = HostedBook.WaitingProblem });
        Assert.StartsWith("Waits on a question at its start on A", LineOf(rig, task.Id));
        rig.Rows(a, running);
        Assert.Equal("Last reminder 09:00", LineOf(rig, task.Id));

        rig.Rows(a, Ended(task.Id, id, rig.Clock.Now, new HostedOutcome("stopped", "idle", null)));
        Assert.True(HostedLimitResume.IsLine(LineOf(rig, task.Id)), LineOf(rig, task.Id));
    }

    // Review finding 1: the first ended row can carry the job's mid-turn record, whose detail is a progress line. It is no
    // reason, so the line stays bare and the final record that follows still fills it.
    [Fact]
    public void A_mid_turn_record_is_no_reason_and_the_final_one_still_lands()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Mid turn");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));
        var at = rig.Clock.Now;
        const string id = "04cf0613-08bb-43c4-b122-ecf32558f212";
        rig.Rows(a, Ended(task.Id, id, at, new HostedOutcome("working", "checking Loki errors, 11 edits so far", null)));
        Assert.Equal("Ran on A and ended.", LineOf(rig, task.Id));

        rig.Rows(a, Ended(task.Id, id, at, new HostedOutcome("failed", "exit 4", null)));

        Assert.Equal("Ran on A and ended: failed: exit 4.", LineOf(rig, task.Id));
    }

    // Review finding 2: once the task is started again, a late reason of the old run leaves its line alone, even an empty one.
    [Fact]
    public void A_late_reason_leaves_a_task_started_again_alone()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Started again");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));
        var at = rig.Clock.Now;
        const string id = "04cf0613-08bb-43c4-b122-ecf32558f212";
        rig.Rows(a, Ended(task.Id, id, at, null));
        Assert.True(rig.Tasks.SetStatusLine(task.Id, "").IsSuccess);

        rig.Rows(a, Ended(task.Id, id, at, new HostedOutcome("failed", "exit 4", null)));

        Assert.Equal("", LineOf(rig, task.Id));
    }

    // ---- start again here or on the server after a silent end (Deskbar task 6841a606) ----

    static TaskItem TaskOf(Rig rig, Guid taskId) => rig.Tasks.Board.Tasks.Single(t => t.Id == taskId);

    // A start whose session ended before it was seen running, with the job's reason: the task asks where to start again.
    static (Rig Rig, ServerLink A, TaskItem Task) EndedSilently(HostedOutcome? outcome = null)
    {
        var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Silent end");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));
        rig.Rows(a, Ended(task.Id, "04cf0613-08bb-43c4-b122-ecf32558f212", rig.Clock.Now, outcome ?? new HostedOutcome("failed", "exit 4", null)));
        return (rig, a, TaskOf(rig, task.Id));
    }

    // The task asked for it: the silent end leaves a choice with two buttons, and the task waits on the person instead of
    // reading In progress with nothing running.
    [Fact]
    public void A_silent_end_asks_where_to_start_again()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;

        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal(["Start again on this PC", "Start again on A"], task.QuestionOptions);
        Assert.Equal("This task's Claude session on A ended without a status line, question or comment of its own (failed: exit 4). "
                     + "Start it again on this PC or on A?", task.Question.Value);
        Assert.True(StartAgainQuestion.Asks(task));
    }

    // A session that set its own line said something: nothing is asked, and the task keeps the session's line.
    [Fact]
    public void A_session_that_spoke_is_not_asked_about()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Spoke");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        const string id = "22222222-0000-0000-0000-000000000002";
        rig.Rows(a, new HostedRow(task.Id, HostedState.Running, id[..8], id, true, null, rig.Clock.Now));
        Assert.True(rig.Tasks.SetStatusLine(task.Id, "PR 12 open, waiting on CI").IsSuccess);

        rig.Rows(a, Ended(task.Id, id, rig.Clock.Now, new HostedOutcome("done", null, "PR 12 open")));

        Assert.False(TaskOf(rig, task.Id).Question.HasValue);
    }

    // The reason that comes a row late rewords the question asked without one, in place.
    [Fact]
    public void A_late_reason_rewords_the_question()
    {
        using var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Late reason");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));
        var at = rig.Clock.Now;
        const string id = "04cf0613-08bb-43c4-b122-ecf32558f212";
        rig.Rows(a, Ended(task.Id, id, at, null));
        Assert.Contains("of its own. Start", TaskOf(rig, task.Id).Question.Value);

        rig.Rows(a, Ended(task.Id, id, at, new HostedOutcome("failed", "exit 4", null)));

        Assert.Contains("of its own (failed: exit 4). Start", TaskOf(rig, task.Id).Question.Value);
        Assert.True(StartAgainQuestion.Asks(TaskOf(rig, task.Id)));
    }

    // "Start again on this PC" pins the task here, settles the question and starts it, with the pin already on the task
    // the start reads. No comment of the person's is posted, so nothing sends the words to the server.
    [Fact]
    public void Start_again_on_this_PC_pins_it_here_and_starts_it()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;
        var started = new List<TaskItem>();

        var answer = rig.Starts.AnswerStartAgain(task.Id, StartAgainQuestion.HereOption, t => { started.Add(t); return Result.Success(); });

        Assert.True(answer.HasValue);
        Assert.True(answer.Value.IsSuccess);
        var now = TaskOf(rig, task.Id);
        Assert.Equal(SessionHosting.Here, now.StartOn.Value);
        Assert.Equal(TaskStatus.InProgress, now.Status);
        Assert.False(now.Question.HasValue);
        Assert.Equal(SessionHosting.Here, Assert.Single(started).StartOn.Value);
        Assert.DoesNotContain(now.Comments, c => c.SessionId.HasNoValue);
    }

    // "Start again on A" pins it to that server by the word Move to uses, its name.
    [Fact]
    public void Start_again_on_the_server_pins_it_there()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;

        var answer = rig.Starts.AnswerStartAgain(task.Id, "Start again on A", _ => Result.Success());

        Assert.True(answer.Value.IsSuccess);
        Assert.Equal("A", TaskOf(rig, task.Id).StartOn.Value);
        Assert.Contains(TaskOf(rig, task.Id).Comments, c => c.ByDeskbar && c.Markdown.Contains("start it again on A"));
    }

    // A server no longer paired cannot be pinned: the click is refused with why, and the question stays.
    [Fact]
    public void Start_again_on_a_server_no_longer_paired_is_refused()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;
        rig.Link.Servers = [];

        var answer = rig.Starts.AnswerStartAgain(task.Id, "Start again on A", _ => Result.Success());

        Assert.True(answer.Value.IsFailure);
        Assert.True(StartAgainQuestion.Asks(TaskOf(rig, task.Id)));
    }

    // Any other question's answer is not Deskbar's to take: it goes on as the person's comment.
    [Fact]
    public void Another_questions_answer_is_left_to_the_comment()
    {
        using var rig = new Rig();
        var task = rig.Task("Other question");
        Assert.True(rig.Tasks.Ask(task.Id, "Merge it?", options: ["Start again on this PC", "No"]).IsSuccess);

        Assert.False(rig.Starts.AnswerStartAgain(task.Id, "Start again on this PC", _ => Result.Success()).HasValue);
    }

    // A start by another road (his Start click) answers the question, so the task no longer waits on it.
    [Fact]
    public void Another_start_settles_the_question()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;

        rig.Starts.Take(TaskOf(rig, task.Id), Folder, Maybe<string>.None, clicked: true, Counting([]));

        Assert.False(TaskOf(rig, task.Id).Question.HasValue);
        Assert.Contains(TaskOf(rig, task.Id).Comments, c => c.ByDeskbar && c.Markdown == StartAgainQuestion.StartedOtherwise);
    }

    // ---- a comment the server's waiter took is read (Deskbar task e27d08ab) ----

    // "why still not read - it is working on the remote, doesn't show locally": a comment that went into a hosted session's
    // inbox stayed "sent, not read yet" for good. Now the server's rows say the inbox is empty, and once they do, past the
    // grace, the comment is Read.
    const string ReaderId = "33333333-0000-0000-0000-000000000003";

    static (Rig Rig, ServerLink Server, TaskItem Task, Guid Comment) SentToServer()
    {
        var rig = new Rig();
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Hosted comment");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, Reading(task.Id, rig.Clock.Now, null));
        Assert.True(rig.Tasks.Comment(task.Id, Maybe<string>.None, "carry on").IsSuccess);
        var comment = TaskOf(rig, task.Id).Comments.Last().Id;
        // As HostedActSender marks it when the server answers that it went into the inbox.
        rig.Tasks.MarkComments([comment], CommentMark.Sent);
        return (rig, a, task, comment);
    }

    static HostedRow Reading(Guid taskId, DateTimeOffset since, bool? unread) =>
        new HostedRow(taskId, HostedState.Running, ReaderId[..8], ReaderId, true, null, since) { Unread = unread };

    static CommentMark MarkOf(Rig rig, Guid taskId, Guid comment) =>
        TaskOf(rig, taskId).Comments.Single(c => c.Id == comment).Delivery.Value.Mark;

    [Fact]
    public void A_comment_the_servers_waiter_took_is_read()
    {
        var (rig, a, task, comment) = SentToServer();
        using var owned = rig;

        rig.Run(TimeSpan.FromSeconds(20));
        rig.Rows(a, Reading(task.Id, rig.Clock.Now, false));

        Assert.Equal(CommentMark.Read, MarkOf(rig, task.Id, comment));
    }

    // Still waiting in the inbox, or a server older than the field (null): it stays Sent.
    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void A_comment_still_waiting_or_from_an_older_server_stays_sent(bool? unread)
    {
        var (rig, a, task, comment) = SentToServer();
        using var owned = rig;

        rig.Run(TimeSpan.FromSeconds(20));
        rig.Rows(a, Reading(task.Id, rig.Clock.Now, unread));

        Assert.Equal(CommentMark.Sent, MarkOf(rig, task.Id, comment));
    }

    // Review: a comment on a batch's subtask goes to the batch's session, so the batch's row reads it too.
    [Fact]
    public void A_comment_on_a_batchs_subtask_is_read_by_the_batchs_row()
    {
        var (rig, a, batch, _) = SentToServer();
        using var owned = rig;
        var sub = rig.Task("Subtask");
        Assert.True(rig.Tasks.SetParent(sub.Id, batch.Id).IsSuccess);
        Assert.True(rig.Tasks.SetBatch(batch.Id, true).IsSuccess);
        Assert.True(rig.Tasks.Comment(sub.Id, Maybe<string>.None, "and this one").IsSuccess);
        var comment = TaskOf(rig, sub.Id).Comments.Last().Id;
        rig.Tasks.MarkComments([comment], CommentMark.Sent);

        rig.Run(TimeSpan.FromSeconds(20));
        rig.Rows(a, Reading(batch.Id, rig.Clock.Now, false));

        Assert.Equal(CommentMark.Read, MarkOf(rig, sub.Id, comment));
    }

    // Review: words a session of this PC still holds in its inbox here (the task moved to the server before it took them)
    // are not read because the server's inbox is empty.
    [Fact]
    public void Words_still_waiting_for_a_session_of_this_pc_stay_sent()
    {
        var (rig, a, task, comment) = SentToServer();
        using var owned = rig;
        const string localId = "44444444-0000-0000-0000-000000000004";
        Assert.True(rig.Tasks.Join(task.Id, rig.Tasks.NewSession(localId, Folder)).IsSuccess);
        rig.Tasks.SessionEnded(localId);
        rig.WaitingHere.Add(localId);

        rig.Run(TimeSpan.FromSeconds(20));
        rig.Rows(a, Reading(task.Id, rig.Clock.Now, false));

        Assert.Equal(CommentMark.Sent, MarkOf(rig, task.Id, comment));
    }

    // A row put together on the server just before the comment went into the inbox can arrive just after its Sent mark:
    // within the grace it marks nothing, and the next rows settle it.
    [Fact]
    public void A_row_right_after_the_comment_went_waits_for_the_next()
    {
        var (rig, a, task, comment) = SentToServer();
        using var owned = rig;

        rig.Rows(a, Reading(task.Id, rig.Clock.Now, false));
        Assert.Equal(CommentMark.Sent, MarkOf(rig, task.Id, comment));

        rig.Run(TimeSpan.FromSeconds(15));
        rig.Rows(a, Reading(task.Id, rig.Clock.Now, false));
        Assert.Equal(CommentMark.Read, MarkOf(rig, task.Id, comment));
    }

    // ---- start again by itself after the usage limit (Deskbar task 9c6fceac, HostedLimitResume) ----

    // The weekly limit hit on the server: the session's mirror ends on a usage-limit error that resets in four days.
    static readonly TimeSpan ResetIn = TimeSpan.FromDays(4);

    static TurnError LimitHit(Rig rig) => new(rig.Clock.Now + ResetIn) { At = rig.Clock.Now, Code = "rate_limit", ApiError = "usage_limit_reached" };

    // The task that asked for it: a session that stopped on the limit no longer asks where to start again; its line says
    // it stopped on the limit and when it starts again.
    [Fact]
    public void A_session_stopped_on_the_limit_asks_nothing_and_says_when_it_starts_again()
    {
        using var rig = new Rig();
        var limit = LimitHit(rig);
        rig.Starts.LimitOf = _ => limit;
        var a = rig.Server("A");
        rig.Link.Servers = [a];
        rig.Hear(a);
        var task = rig.Task("Limit");
        rig.Starts.Take(task, Folder, Maybe<string>.None, clicked: false, Counting([]));
        rig.Rows(a, new HostedRow(task.Id, HostedState.Starting, null, null, false, null, rig.Clock.Now));

        rig.Rows(a, Ended(task.Id, "04cf0613-08bb-43c4-b122-ecf32558f212", rig.Clock.Now, new HostedOutcome("stopped", "idle", null)));

        var now = TaskOf(rig, task.Id);
        Assert.False(now.Question.HasValue);
        Assert.True(HostedLimitResume.IsLine(now.StatusLine), now.StatusLine);
        Assert.Contains("on A", now.StatusLine);
    }

    // It starts again by itself once the reset is behind, once only, however many rounds follow.
    [Fact]
    public void A_task_stopped_on_the_limit_starts_again_once_after_the_reset()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;
        var limit = LimitHit(rig);
        var started = new List<Guid>();
        rig.Starts.LimitOf = _ => limit;
        rig.Starts.StartAfterLimit = (t, _) => { started.Add(t.Id); return Result.Success(); };

        rig.Run(TimeSpan.FromMinutes(2));
        Assert.Empty(started);
        // The question asked before the mirror caught the error is settled: there is nothing to choose.
        Assert.False(TaskOf(rig, task.Id).Question.HasValue);
        Assert.True(HostedLimitResume.IsLine(LineOf(rig, task.Id)));

        rig.Run(ResetIn + HostedLimitResume.AfterReset + TimeSpan.FromMinutes(1));
        rig.Run(TimeSpan.FromMinutes(5));

        Assert.Equal([task.Id], started);
    }

    // A live session on the same server answered after the limit was hit (the account there works again): the task starts
    // at once instead of waiting days for the reset, and that early start is taken once per server and reset.
    [Fact]
    public void A_lift_seen_on_the_server_starts_it_before_the_reset()
    {
        var (rig, a, task) = EndedSilently();
        using var owned = rig;
        var limit = LimitHit(rig);
        var started = new List<Guid>();
        var asked = new List<(Guid Server, DateTimeOffset Since)>();
        rig.Starts.LimitOf = _ => limit;
        rig.Starts.AnsweredOn = (server, since) => { asked.Add((server, since)); return true; };
        rig.Starts.StartAfterLimit = (t, _) => { started.Add(t.Id); return Result.Success(); };

        rig.Run(TimeSpan.FromMinutes(2));

        Assert.Equal([task.Id], started);
        // Proved from half an hour after the limit, past the grace replies (review finding 3), not from the error itself.
        Assert.Equal((a.Id, limit.At.Value + TimeSpan.FromMinutes(30)), Assert.Single(asked));
        Assert.False(TaskOf(rig, task.Id).Question.HasValue);
    }

    // A session that ended on anything else is asked about as before.
    [Fact]
    public void A_silent_end_not_on_the_limit_still_asks()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;
        var started = new List<Guid>();
        rig.Starts.LimitOf = _ => Maybe<TurnError>.None;
        rig.Starts.StartAfterLimit = (t, _) => { started.Add(t.Id); return Result.Success(); };

        rig.Run(TimeSpan.FromMinutes(5));

        Assert.True(StartAgainQuestion.Asks(TaskOf(rig, task.Id)));
        Assert.Empty(started);
    }

    // A task Petre held by hand stays held: its line is left and it does not start at the reset (review finding 1).
    [Fact]
    public void A_held_task_is_neither_rewritten_nor_started()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;
        var limit = LimitHit(rig);
        var started = new List<Guid>();
        rig.Tasks.SettleQuestion(new Settlement(task.Id, TaskOf(rig, task.Id).Question.Value, "settled", []));
        var held = ReserveStop.HeldSinceLine("20 Dec 10:00");
        Assert.True(rig.Tasks.SetStatusLine(task.Id, held).IsSuccess);
        rig.Starts.LimitOf = _ => limit;
        rig.Starts.StartAfterLimit = (t, _) => { started.Add(t.Id); return Result.Success(); };

        rig.Run(ResetIn + HostedLimitResume.AfterReset + TimeSpan.FromMinutes(2));

        Assert.Equal(held, LineOf(rig, task.Id));
        Assert.Empty(started);
    }

    // A line the session set itself before it hit the limit is its last word: kept, while the task still starts again.
    [Fact]
    public void A_sessions_own_line_is_kept_and_the_task_still_starts()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;
        var limit = LimitHit(rig);
        var started = new List<Guid>();
        rig.Tasks.SettleQuestion(new Settlement(task.Id, TaskOf(rig, task.Id).Question.Value, "settled", []));
        Assert.True(rig.Tasks.SetStatusLine(task.Id, "PR 12 open, waiting on CI").IsSuccess);
        rig.Starts.LimitOf = _ => limit;
        rig.Starts.StartAfterLimit = (t, _) => { started.Add(t.Id); return Result.Success(); };

        rig.Run(TimeSpan.FromMinutes(2));
        Assert.Equal("PR 12 open, waiting on CI", LineOf(rig, task.Id));

        rig.Run(ResetIn + HostedLimitResume.AfterReset);
        Assert.Equal([task.Id], started);
    }

    // A restart that fails says so on the line and asks again where to start it, instead of promising a start for ever.
    [Fact]
    public void A_restart_that_fails_asks_again()
    {
        var (rig, _, task) = EndedSilently();
        using var owned = rig;
        var limit = LimitHit(rig);
        rig.Starts.LimitOf = _ => limit;
        rig.Starts.AnsweredOn = (_, _) => true;
        rig.Starts.StartAfterLimit = (_, _) => Result.Failure("no folder");

        rig.Run(TimeSpan.FromMinutes(2));

        Assert.Equal(HostedLimitResume.NotStartedOpening + "no folder", LineOf(rig, task.Id));
        Assert.True(StartAgainQuestion.Asks(TaskOf(rig, task.Id)));
    }

    // ---- a move queued for the end of the turn that does not happen (SessionMover, Deskbar-reports #205) ----

    // No `claude` on this machine: the sessions' list is never read.
    sealed class NoClaude : IClaudeCli
    {
        public Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout) =>
            Task.FromResult(Result.Failure<string>("no claude"));
    }

    // A session live on server A that asks (or whose user asks) to move here, the nudges sent, and the mover. `leave` is A's
    // answer to its leave act (a failure unless given); every other act succeeds.
    static (Rig Rig, TaskItem Task, List<WatchNudge> Nudges, SessionMover Mover) Leaving(Func<bool> inTurn, Task<Result<HostedActDone>>? leave = null)
    {
        var rig = new Rig();
        var server = rig.Server("A");
        rig.Link.Servers = [server with { Status = server.Status with { PeerFeatures = [LinkFeatures.HostedStart, LinkFeatures.SessionMove] } }];
        var task = rig.Task("Needs this PC");
        // A real folder: a move here needs the session's folder on this PC.
        Assert.True(rig.Tasks.Join(task.Id, rig.Tasks.NewSession(Moved, Path.GetTempPath()) with { Host = server.Id }).IsSuccess);
        var nudges = new List<WatchNudge>();
        rig.Tasks.WatchNudges.Subscribe(nudges.Add);
        var state = Path.Combine(Path.GetTempPath(), "deskbar-mover-" + Guid.NewGuid().ToString("N"));
        rig.Scratch = state;
        var sessions = new Deskbar.App.ClaudeSessions(rig.Tasks, rig.Manager, new NoClaude(), rig.Clock, _ => Maybe<Guid>.None, state);
        var mover = new SessionMover(rig.Tasks, rig.Link, new CleanGit(), rig.Starts, new HostedTranscripts(rig.Tasks, rig.Link, state, rig.Clock, rig.Traces.Add),
            sessions, (_, _, kind, _, _) => kind == HostedActKind.Leave
                ? leave ?? Task.FromResult(Result.Failure<HostedActDone>("its link dropped"))
                : Task.FromResult(Result.Success(new HostedActDone(Guid.NewGuid(), HostedActRoad.Held, null))),
            (_, _) => inTurn(), () => null, () => "opus", state, state, rig.Traces.Add, rig.Clock);
        return (rig, TaskOf(rig, task.Id), nudges, mover);
    }

    [Fact]
    public void A_session_whose_own_move_gives_up_on_its_turn_is_told()
    {
        var (rig, task, nudges, mover) = Leaving(() => true);
        using var owned = rig;
        using var moves = mover;

        Assert.StartsWith("Queued", mover.RestartAfterTurn(task, "here").Value);
        rig.Run(TimeSpan.FromMinutes(29));
        Assert.Empty(nudges);
        Assert.True(mover.Moving(task.Id));

        rig.Run(TimeSpan.FromMinutes(2));

        var nudge = Assert.Single(nudges);
        Assert.Equal(task.Id, nudge.TaskId);
        Assert.Contains("you still run on A", nudge.Text);
        Assert.Contains("did not end within 30 minutes", nudge.Text);
        Assert.Contains($"task restart {task.Id} --on here --after-turn", nudge.Text);
        Assert.False(mover.Moving(task.Id));
    }

    [Fact]
    public void A_session_its_server_does_not_let_go_is_told()
    {
        var turn = true;
        var (rig, task, nudges, mover) = Leaving(() => turn);
        using var owned = rig;
        using var moves = mover;
        Assert.True(mover.RestartAfterTurn(task, "here").IsSuccess);

        turn = false;
        rig.Run(TimeSpan.FromSeconds(10));

        Assert.Contains("A did not let it go: its link dropped", Assert.Single(nudges).Text);
    }

    // The user's restart just after the turn ended takes the queued one's place: the poll must not call the queued one failed
    // while it runs. The session is told once, when that restart fails.
    [Fact]
    public void A_restart_that_overtakes_the_queued_move_replaces_it()
    {
        var turn = true;
        var leave = new TaskCompletionSource<Result<HostedActDone>>();
        var (rig, task, nudges, mover) = Leaving(() => turn, leave.Task);
        using var owned = rig;
        using var moves = mover;
        Assert.True(mover.RestartAfterTurn(task, "here").IsSuccess);

        turn = false;
        Assert.StartsWith("Restarting", mover.RestartAfterTurn(task, "here", byUser: true).Value);
        rig.Run(TimeSpan.FromSeconds(20));
        Assert.Empty(nudges);
        Assert.DoesNotContain(TaskOf(rig, task.Id).Comments, c => c.Markdown.Contains("was not restarted"));

        leave.SetResult(Result.Failure<HostedActDone>("its link dropped"));
        Assert.Single(nudges);
    }

    // The user's own click: the thread's line is for them, and the session never knew of a move.
    [Fact]
    public void A_move_the_user_asked_for_is_not_told_to_the_session()
    {
        var (rig, task, nudges, mover) = Leaving(() => true);
        using var owned = rig;
        using var moves = mover;
        Assert.True(mover.RestartAfterTurn(task, "here", byUser: true).IsSuccess);

        rig.Run(TimeSpan.FromMinutes(31));

        Assert.Empty(nudges);
        Assert.Contains(TaskOf(rig, task.Id).Comments, c => c.Markdown.Contains("did not end within 30 minutes"));
    }
}
