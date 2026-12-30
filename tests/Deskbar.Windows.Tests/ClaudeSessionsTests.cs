using System.IO;
using System.Reactive.Concurrency;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;

namespace Deskbar.Windows.Tests;

// ClaudeSessions: the App side of "tasks open Claude sessions" (design
// docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md, "Which sessions are live", "Every live session
// has a task", "Keeping open tasks running", "Starting a session from a task", "The setting").
//
// Everything runs on virtual time (TestScheduler) against a fake `claude` that answers from a list the test controls,
// so no test starts Claude, and the assertions are on the exact moments and arguments of every call. The fake
// behaves the way the probes measured: a resumed session shows up in `claude agents --json` afterwards, and
// `claude --bg` prints "backgrounded · <short id> · <name>".
public partial class ClaudeSessionsTests
{
    // A fixed moment so the ledger's arithmetic (now minus ten minutes) has room: a TestScheduler starts at year 1.
    static readonly DateTimeOffset Origin = new(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);

    const string ContinueText = "Continue from where you left off. Note: this session was resumed by Deskbar after it stopped.";

    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    sealed record Call(DateTimeOffset At, IReadOnlyList<string> Arguments, string? Folder);

    // Kind is the row's "kind" ("background" for a `claude --bg` job, "interactive" for a terminal or a `claude -p` run);
    // Process says whether the row has a pid (ClaudeAgent.HasProcess). Every row so far was a running background job.
    sealed record Row(string SessionId, string Folder, string Name, string Kind = "background", bool Process = true);

    // `claude` as the probes found it, driven by the test.
    sealed class FakeCli(TestScheduler clock) : IClaudeCli
    {
        public List<Call> Calls { get; } = [];

        // What `claude agents --json` lists right now.
        public List<Row> Listed { get; } = [];

        // Overrides, for the failures.
        public Func<Result<string>>? Agents { get; set; }
        public Func<string, Result<string>>? Resume { get; set; }
        public Func<string, string?, Result<string>>? Start { get; set; }
        public Func<string, Result<string>>? Stop { get; set; }

        // The usage limit probe's answer (task e948b383, UsageLimitProbe); unscripted it is refused, the limit holds.
        public Func<Result<string>>? Probe { get; set; }

        // `claude -p --resume <id> /compact` before a resume (task c14566d4); unscripted it succeeds and writes nothing.
        public Func<string, string?, Result<string>>? Compact { get; set; }

        // Sessions the list shows busy; every other row is idle.
        public HashSet<string> Busy { get; } = [];

        // A slow `claude --bg --resume`: the virtual clock moves on this far while the call runs, without running what
        // was due meanwhile, which then runs late, the way a poll that fires during a slow call is handled after it.
        public TimeSpan ResumeTakes { get; set; }

        // How long after the resume the daemon lists the woken session; none means at once.
        public TimeSpan? ListedAfter { get; set; }

        // A slow `claude -p --resume <id> /compact` (task 7e59e27c): unlike ResumeTakes, the clock runs on while it does,
        // so a click can come in the middle of a message's compaction, as Petre's did. Its answer (Compact, or success)
        // arrives this long after the call.
        public TimeSpan CompactTakes { get; set; }

        // Calls that fault instead of answering, as an exception the CLI did not turn into a Result would.
        public Func<IReadOnlyList<string>, bool>? Throws { get; set; }

        public IReadOnlyList<Call> Resumes => Calls.Where(c => c.Arguments is ["--bg", "--resume", ..]).ToList();
        public IReadOnlyList<Call> Reads => Calls.Where(c => c.Arguments is ["agents", "--json"]).ToList();
        public IReadOnlyList<Call> Stops => Calls.Where(c => c.Arguments is ["stop", _]).ToList();
        public IReadOnlyList<Call> Probes => Calls.Where(c => c.Arguments is ["-p", ..] and not ["-p", "--resume", ..]).ToList();
        public IReadOnlyList<Call> Compactions => Calls.Where(c => c.Arguments is ["-p", "--resume", _, "/compact", ..]).ToList();

        public Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout)
        {
            Calls.Add(new Call(clock.Now, arguments.ToList(), workingDirectory));
            if (Throws?.Invoke(arguments) == true)
                return Task.FromException<Result<string>>(new AggregateException(new InvalidOperationException("the tree could not be killed")));
            if (arguments is ["--bg", "--resume", ..] && ResumeTakes > TimeSpan.Zero) clock.Sleep(ResumeTakes.Ticks);
            if (arguments is ["-p", "--resume", var compacted, "/compact", ..] && CompactTakes > TimeSpan.Zero)
            {
                var answer = new TaskCompletionSource<Result<string>>();
                clock.Schedule(CompactTakes, () => answer.SetResult(Compact?.Invoke(compacted, workingDirectory) ?? Result.Success("")));
                return answer.Task;
            }
            return Task.FromResult(arguments switch
            {
                ["agents", "--json"] => Agents?.Invoke() ?? Result.Success(Json()),
                ["--bg", "--resume", var id, ..] => Resume?.Invoke(id) ?? Woken(id, workingDirectory),
                // A resume that names its options, for a session with no job here (FirstResume, task 512f8981).
                ["--bg", "--model", .., "--resume", var id, _] => Resume?.Invoke(id) ?? Woken(id, workingDirectory),
                // The start, with its 400K auto-compaction window (tasks 1dd62279, bb2edec8) and its --name=<task title> (task
                // 3ed1c569) between the settings and the message.
                ["--bg", "--model", _, "--autocompact", _, "--settings", _, .., var message] => Start?.Invoke(message, workingDirectory) ?? Result.Failure<string>("no start scripted"),
                ["stop", var shortId] => Stop?.Invoke(shortId) ?? Stopped(shortId),
                ["-p", "--resume", var id, "/compact", ..] => Compact?.Invoke(id, workingDirectory) ?? Result.Success(""),
                ["-p", ..] => Probe?.Invoke() ?? Result.Failure<string>("claude exited with 1: You've hit your limit"),
                _ => Result.Failure<string>($"unexpected claude call: {string.Join(" ", arguments)}"),
            });
        }

        // A resumed session is running again, so the next list shows it. A row it had with no process (an ended background
        // session Claude Code went on listing, task 7e59e27c) is the same row, which now has one.
        Result<string> Woken(string id, string? folder)
        {
            var row = new Row(id, folder ?? "", "resumed");
            void Show()
            {
                Listed.RemoveAll(listed => listed.SessionId == id);
                Listed.Add(row);
            }
            if (ListedAfter is { } after) clock.Schedule(after, Show);
            else Show();
            return Result.Success($"backgrounded · {id[..8]} · resumed");
        }

        // `claude stop` as measured: the session leaves the list at once and the CLI prints "stopped <short id>".
        Result<string> Stopped(string shortId)
        {
            Listed.RemoveAll(row => row.SessionId.StartsWith(shortId, StringComparison.Ordinal));
            return Result.Success($"stopped {shortId}");
        }

        // A row with no process gets "pid": null, which the parser reads as no process, the same as the CLI's finished
        // background session with no "pid" at all (ClaudeAgentsTests covers that form).
        string Json() => JsonSerializer.Serialize(Listed.Select(row => new
        {
            pid = row.Process ? 1 : (int?)null,
            id = row.SessionId[..8],
            cwd = row.Folder,
            kind = row.Kind,
            sessionId = row.SessionId,
            name = row.Name,
            status = Busy.Contains(row.SessionId) ? "busy" : "idle",
            state = Busy.Contains(row.SessionId) ? "working" : "done",
        }));
    }

    sealed class Rig : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public WorkspaceManager Manager { get; }
        public TaskService Tasks { get; }
        public FakeCli Cli { get; }
        public string Home { get; } = Path.Combine(Path.GetTempPath(), "deskbar-claude-sessions-" + Guid.NewGuid().ToString("N"));
        public Func<string, Maybe<Guid>> WorkspaceOfFolder { get; set; } = _ => Maybe<Guid>.None;
        public Func<TaskItem, bool> WindowOpen { get; set; } = _ => false;
        // Whether the task's window is the one in front (task 2eeb5589), and the windows opened again after a restart.
        public Func<TaskItem, bool> WindowInFront { get; set; } = _ => false;
        public List<(Guid TaskId, string SessionId, DateTimeOffset At)> Reopened { get; } = [];
        // The manager session's folder, handed to ClaudeSessions; none, nothing is left out.
        public string? ManagerFolder { get; set; }
        public ClaudeSessions? Sessions { get; private set; }
        public List<string> Traces { get; } = [];

        // The waits after a stop that a resume follows (StopBeforeResume, task 07603ada), each as the number of cli calls
        // made when it ran, so a test can tell it came after the stop and before the resume. Returns at once: the app's
        // real wait is ClaudeStart.ResumeAfterStop.
        public List<int> Settles { get; } = [];
        // Folders that no longer exist (a removed worktree, task 0bdf74d0); every other made-up folder counts as there.
        public HashSet<string> GoneFolders { get; } = [];
        // Where the waiting starts' folders are kept across a restart (task 6ea4e6fb); none, in memory only, unless a test
        // gives a file. Set before Begin.
        public string? WaitingStartsFile { get; init; }
        // Folders that count as a throwaway's (the temp folder, a job's tmp folder; task 98a6378a); no other does.
        public HashSet<string> ThrowawayFolders { get; } = [];
        // Where a start goes when its repo runs on the paired server (HostedStarts.Take); none by default, every start is here.
        public Func<TaskItem, string, Maybe<string>, Func<System.Threading.Tasks.Task<Result<string>>>, Maybe<System.Threading.Tasks.Task<Result<string>>>>? ToServer { get; set; }

        // When Begin ran: the first read happens then.
        public DateTimeOffset T0 { get; private set; }

        public Rig()
        {
            Clock.AdvanceTo(Origin.UtcTicks);
            var desktops = new PulsingDesktops { CurrentId = Guid.NewGuid() };
            desktops.Desktops.Add(new DesktopInfo(desktops.CurrentId, "Work"));
            Manager = new WorkspaceManager(desktops, new StubMonitor(), new StubTitles(), new StubStore());
            Assert.True(Manager.Start().IsSuccess);
            Tasks = new TaskService(new MemoryStore(), () => Clock.Now);
            Cli = new FakeCli(Clock);
        }

        // Builds ClaudeSessions after the board is seeded, so the seeding is not raced by the first poll.
        public ClaudeSessions Begin()
        {
            T0 = Clock.Now;
            Sessions = new ClaudeSessions(Tasks, Manager, Cli, Clock, WorkspaceOfFolder, Home, background: Scheduler.Immediate, trace: Traces.Add,
                windowOpen: task => WindowOpen(task), managerFolder: ManagerFolder, folderExists: folder => !GoneFolders.Contains(folder),
                throwaway: folder => ThrowawayFolders.Contains(folder),
                toServer: ToServer is null ? null : (task, folder, model, _, here) => ToServer(task, folder, model, here),
                windowInFront: task => WindowInFront(task), reopenWindow: (task, agent) => Reopened.Add((task.Id, agent.SessionId, Clock.Now)),
                waitingStartsFile: WaitingStartsFile,
                settleAfterStop: () => { Settles.Add(Cli.Calls.Count); return System.Threading.Tasks.Task.CompletedTask; });
            return Sessions;
        }

        public void Run(TimeSpan span) => Clock.AdvanceBy(span.Ticks);

        // The TestScheduler puts work scheduled for "now" one tick later, so every hop between threads (the call goes out
        // on `background`, its answer comes back on the scheduler) adds a tick. RunTo runs half a second past the moment
        // named so whatever was due then has run, and Since rounds a call's time to the millisecond after Begin.
        public void RunTo(TimeSpan sinceBegin) => Clock.AdvanceTo((T0 + sinceBegin + TimeSpan.FromSeconds(0.5)).UtcTicks);

        public TimeSpan Since(Call call) => TimeSpan.FromMilliseconds(Math.Round((call.At - T0).TotalMilliseconds));

        // A task whose session `claude agents` does not list: dead, with a transcript on disk (unless told otherwise).
        // A second passes on the clock, so tasks made one after another have different times. Cut off by default: since
        // task 5c939199 the keeper resumes only a session killed mid-turn, and a finished one (cutOff: false) stays ended.
        public (Guid TaskId, string SessionId) Dead(string title, string folder = @"E:\repos\Work", bool cutOff = true, bool transcript = true)
        {
            var id = Guid.NewGuid().ToString();
            var task = Tasks.Create(title, Maybe<Guid>.None, Tasks.NewSession(id, folder)).Value;
            if (transcript) WriteTranscript(id, folder, cutOff);
            Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
            return (task.Id, id);
        }

        public void WriteTranscript(string sessionId, string folder, bool cutOff)
        {
            var path = ClaudeTranscript.PathOf(Home, folder, sessionId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // A finished turn, and for a cut-off one a prompt nothing answered (the measured crash).
            string[] lines =
            [
                """{"type":"user","message":{"role":"user","content":"start"}}""",
                """{"type":"assistant","message":{"role":"assistant","stop_reason":"end_turn"}}""",
                .. cutOff ? ["""{"type":"user","message":{"role":"user","content":"and then"}}"""] : Array.Empty<string>(),
            ];
            File.WriteAllLines(path, lines);
        }

        public TaskItem Task(Guid id) => Tasks.Board.Tasks.Single(t => t.Id == id);

        // A task whose background session `claude agents` lists, idle unless the test marks it busy.
        public (Guid TaskId, string SessionId) Running(string title, string folder = @"E:\repos\Work")
        {
            var id = Guid.NewGuid().ToString();
            var task = Tasks.Create(title, Maybe<Guid>.None, Tasks.NewSession(id, folder)).Value;
            Cli.Listed.Add(new Row(id, folder, title));
            Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
            return (task.Id, id);
        }

        public void Dispose()
        {
            Sessions?.Dispose();
            if (Directory.Exists(Home)) Directory.Delete(Home, recursive: true);
        }
    }

    static TimeSpan Seconds(double s) => TimeSpan.FromSeconds(s);

    // Ruling 18: nothing is resumed in the first two minutes after ClaudeSessions starts watching, so the first resume
    // of a session dead from the start comes with the poll at two minutes.
    static readonly TimeSpan Settle = SessionKeeper.Settle;

    // --- polling ---------------------------------------------------------------------------------

    // Spec, "Which sessions are live": the list is read on a timer while the feature is on. Off stops the timer; on again
    // reads at once rather than waiting out an interval.
    [Fact]
    public void It_polls_every_15_seconds_only_while_Claude_tasks_are_on()
    {
        using var rig = new Rig();
        rig.Begin();

        rig.RunTo(Seconds(45));
        Assert.Equal([Seconds(0), Seconds(15), Seconds(30), Seconds(45)], rig.Cli.Reads.Select(c => rig.Since(c)));

        Assert.True(rig.Manager.SetClaudeTasks(false).IsSuccess);
        rig.RunTo(Seconds(120));
        Assert.Equal(4, rig.Cli.Reads.Count);

        Assert.True(rig.Manager.SetClaudeTasks(true).IsSuccess);
        rig.Run(Seconds(0.1));
        Assert.Equal(5, rig.Cli.Reads.Count);
        rig.Run(Seconds(15.1));
        Assert.Equal(6, rig.Cli.Reads.Count);
    }

    // Global Constraints: an unreadable or unknown `claude agents --json` means "cannot tell". Nothing is ended,
    // nothing resumed, nothing adopted; the board is the very same object. The first good read then acts.
    [Fact]
    public void A_failed_or_unknown_read_changes_nothing()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Dead one");
        var answers = new Queue<Result<string>>(
        [
            Result.Failure<string>("claude exited with code 1."),
            Result.Success("""{"agents":[]}"""),
            Result.Success("""[{"id":"12345678"}]"""),
        ]);
        rig.Cli.Agents = () => answers.Count > 0 ? answers.Dequeue() : Result.Success("[]");
        var board = rig.Tasks.Board;
        rig.Begin();

        rig.RunTo(Seconds(30));

        Assert.Equal(3, rig.Cli.Reads.Count);
        Assert.Same(board, rig.Tasks.Board);
        Assert.Empty(rig.Cli.Resumes);

        // The fourth read is a real, empty list: now the session is known dead, and is woken once the two minutes since
        // the start have passed (Ruling 18).
        rig.RunTo(Seconds(45));
        Assert.True(rig.Task(taskId).Sessions.Single().Ended.HasValue);
        Assert.Empty(rig.Cli.Resumes);
        rig.RunTo(Settle);
        Assert.Equal(sessionId, rig.Cli.Resumes.Single().Arguments[2]);
    }

    // Ruling 12: with `claude` missing every read fails. The tasks keep what the hooks said, and the trace says so once
    // per run of failures, from the start or after a good read, rather than every 15 seconds.
    [Fact]
    public void An_unreadable_list_is_traced_once_per_run_of_failures()
    {
        using var rig = new Rig();
        var answers = new Queue<Result<string>>(
        [
            Result.Failure<string>("Could not run claude: not found."),
            Result.Failure<string>("Could not run claude: not found."),
            Result.Success("[]"),
            Result.Failure<string>("Could not run claude: not found."),
            Result.Failure<string>("Could not run claude: not found."),
        ]);
        rig.Cli.Agents = () => answers.Count > 0 ? answers.Dequeue() : Result.Success("[]");
        rig.Begin();

        rig.RunTo(Seconds(60));

        Assert.Equal(5, rig.Cli.Reads.Count);
        Assert.Equal(2, rig.Traces.Count(t => t.Contains("list not read")));
        Assert.Single(rig.Traces, t => t.Contains("list read again"));
    }

    // Ruling 11: a session started by hand joins or creates its own task on its first turn, through its hook, so a
    // stranger in the list is adopted only after it has been listed for two minutes. One that leaves the list and comes
    // back starts its two minutes again. Both were heard from as attended (Ruling 17, the next test).
    [Fact]
    public void A_session_is_adopted_only_after_two_minutes_listed()
    {
        using var rig = new Rig();
        var steady = Guid.NewGuid().ToString();
        var flaky = Guid.NewGuid().ToString();
        rig.Cli.Listed.Add(new Row(steady, @"E:\repos\Work", "Steady"));
        rig.Cli.Listed.Add(new Row(flaky, @"E:\repos\Work", "Flaky"));
        rig.Tasks.HeardAttended(steady);
        rig.Tasks.HeardAttended(flaky);
        rig.Begin();
        // The flaky one is gone for the reads at 60 s, then back from 75 s on.
        rig.Clock.Schedule(Seconds(50), () => rig.Cli.Listed.RemoveAll(r => r.SessionId == flaky));
        rig.Clock.Schedule(Seconds(70), () => rig.Cli.Listed.Add(new Row(flaky, @"E:\repos\Work", "Flaky")));

        bool Adopted(string id) => rig.Tasks.Board.Tasks.Any(t => t.Sessions.Any(s => s.Id == id));

        rig.RunTo(Seconds(105));
        Assert.False(Adopted(steady));
        Assert.False(Adopted(flaky));

        rig.RunTo(Seconds(120));
        Assert.True(Adopted(steady));
        Assert.True(rig.Tasks.Board.Tasks.Single(t => t.Sessions.Any(s => s.Id == steady)).Adopted);
        Assert.False(Adopted(flaky));

        rig.RunTo(Seconds(180));
        Assert.False(Adopted(flaky));
        rig.RunTo(Seconds(195));
        Assert.True(Adopted(flaky));
    }

    // Ruling 17: `claude agents` lists a `claude -p` run as "interactive", so the list cannot tell it from a person's
    // session. Only an interactive session whose hooks said a person is at it (TaskService.HeardAttended, from
    // SessionStart or UserPromptSubmit) is adopted, still after its two minutes; one never heard from that way never is.
    // (A background session needs no such word since task a1ebbf15: the next test.)
    [Fact]
    public void Only_an_interactive_session_heard_from_as_attended_is_adopted()
    {
        using var rig = new Rig();
        var person = Guid.NewGuid().ToString();
        var script = Guid.NewGuid().ToString();
        rig.Cli.Listed.Add(new Row(person, @"E:\repos\Work", "Person", Kind: "interactive"));
        rig.Cli.Listed.Add(new Row(script, @"E:\repos\Work", "claude -p", Kind: "interactive"));
        rig.Begin();
        // The person's next prompt comes a minute in, after Deskbar started.
        rig.Clock.Schedule(Seconds(60), () => rig.Tasks.HeardAttended(person));

        bool Adopted(string id) => rig.Tasks.Board.Tasks.Any(t => t.Sessions.Any(s => s.Id == id));

        rig.RunTo(Seconds(105));
        Assert.False(Adopted(person));
        rig.RunTo(Settle);
        Assert.True(Adopted(person));
        rig.RunTo(TimeSpan.FromMinutes(10));
        Assert.False(Adopted(script));
    }

    // Task a1ebbf15 ("have deskbar pick up all background claude processes and put on the tasks, even if they were not
    // started by deskbar"): a background session a process runs is adopted after its two minutes although its hooks never
    // said a word to this Deskbar (it started while Deskbar was closed, or before an update restarted it). Not one the
    // list shows with no process (finished work, listed for days), and not one in a throwaway folder (a probe).
    [Fact]
    public void A_running_background_session_is_adopted_unheard_unless_it_has_no_process_or_is_a_throwaway()
    {
        using var rig = new Rig();
        var started = Guid.NewGuid().ToString();
        var finished = Guid.NewGuid().ToString();
        var probe = Guid.NewGuid().ToString();
        rig.Cli.Listed.Add(new Row(started, @"E:\repos\Work", "Show usage limits"));
        rig.Cli.Listed.Add(new Row(finished, @"E:\repos\Work", "Old work", Process: false));
        rig.Cli.Listed.Add(new Row(probe, @"C:\Users\me\.claude\jobs\c4a2305e\tmp\probe", "Probe"));
        rig.ThrowawayFolders.Add(@"C:\Users\me\.claude\jobs\c4a2305e\tmp\probe");
        rig.Begin();

        bool Adopted(string id) => rig.Tasks.Board.Tasks.Any(t => t.Sessions.Any(s => s.Id == id));

        rig.RunTo(Seconds(105));
        Assert.False(Adopted(started));
        rig.RunTo(Seconds(120));
        var task = Assert.Single(rig.Tasks.Board.Tasks, t => t.Sessions.Any(s => s.Id == started));
        Assert.True(task.Adopted);
        Assert.Equal("Show usage limits", task.Title);

        rig.RunTo(TimeSpan.FromMinutes(10));
        Assert.False(Adopted(finished));
        Assert.False(Adopted(probe));
    }

    // --- resuming --------------------------------------------------------------------------------

    // Review Focus 2: after a reboot every open task's session is dead at once. They come back one at a time, five
    // seconds apart, each exactly once, from two minutes after the start (Ruling 18).
    [Fact]
    public void Resumes_run_one_at_a_time_five_seconds_apart()
    {
        using var rig = new Rig();
        var dead = Enumerable.Range(1, 20).Select(i => rig.Dead($"Task {i}")).ToList();
        rig.Begin();

        rig.RunTo(Settle + Seconds(150));

        var resumes = rig.Cli.Resumes;
        Assert.Equal(Enumerable.Range(0, 20).Select(i => Settle + Seconds(5 * i)), resumes.Select(c => rig.Since(c)));
        Assert.Equal(dead.Select(d => d.SessionId).Order(), resumes.Select(c => c.Arguments[2]).Order());
    }

    // Usage pacing step 4 (ClaudeSessions.Reloads.cs, Core's ReloadSpread): once a usage reading is in, cold resumes add up
    // to at most 10 points of the window per quarter hour. These sessions' transcripts hold no billed call, so each is of
    // unknown size, priced at 0.63 of a point (150K on Opus at the hour's write price, at the starting rate): 15 go, the next waits though a
    // slot is free, its task says why, and the trace says so once. The window resets half an hour on, so the pace allows
    // the whole cap and only the spread holds.
    [Fact]
    public void Cold_resumes_are_spread_once_a_usage_reading_is_in()
    {
        using var rig = new Rig();
        var dead = Enumerable.Range(1, 18).Select(i => rig.Dead($"Cold {i}")).ToList();
        rig.Cli.Probe = () => Result.Success(StreamAnswer.Replace("1795954200", "1795426200"));
        rig.Begin();

        // Two minutes: 18 resumes five seconds apart would all fit, so only the spread can hold the last three.
        rig.RunTo(Settle + TimeSpan.FromMinutes(2));

        Assert.Equal(15, rig.Cli.Resumes.Count);
        Assert.Equal(15, rig.Traces.Count(t => t.Contains("admitted as a cold reload (cold, size unknown")));
        Assert.Single(rig.Traces, t => t.Contains("waits, cold reloads took") && t.Contains("10% at most"));
        var resumed = rig.Cli.Resumes.Select(c => c.Arguments[2]).ToHashSet();
        Assert.All(dead.Where(d => !resumed.Contains(d.SessionId)),
            d => Assert.StartsWith("Waits to resume: cold reloads took", rig.Task(d.TaskId).StatusLine));
    }

    // Task 0bdf74d0: a session whose folder is gone (its worktree was removed) cannot be resumed, so it is not Resumable
    // (the thread then offers Start instead of an Open that fails) and the keeper never tries it. One beside it, whose
    // folder is there, is resumed as usual.
    [Fact]
    public void A_session_whose_folder_is_gone_is_not_resumable_and_never_resumed()
    {
        using var rig = new Rig();
        rig.GoneFolders.Add(@"E:\repos\Removed worktree");
        var gone = rig.Dead("Worktree removed", folder: @"E:\repos\Removed worktree");
        var there = rig.Dead("Folder still there", folder: @"E:\repos\Work");
        rig.Begin();

        rig.RunTo(Settle + Seconds(10));

        Assert.False(rig.Sessions!.Resumable(rig.Task(gone.TaskId).Sessions.Single()));
        Assert.True(rig.Sessions.Resumable(rig.Task(there.TaskId).Sessions.Single()));
        Assert.Equal(there.SessionId, Assert.Single(rig.Cli.Resumes).Arguments[2]);
    }

    // The keeper resumes only a session whose last turn was cut off, with the continue message; one that finished its turn
    // stays ended (task 5c939199). The arguments are exact, and the resume runs in the session's own folder (transcripts are
    // filed per folder). The resume says so in its task's thread.
    [Fact]
    public void Only_a_cut_off_turn_is_resumed_and_with_the_continue_message()
    {
        using var rig = new Rig();
        var cut = rig.Dead("Cut off", folder: @"E:\repos\Cut", cutOff: true);
        var done = rig.Dead("Finished", folder: @"E:\repos\Done", cutOff: false);
        rig.Begin();

        rig.RunTo(Settle + Seconds(10));

        var byId = rig.Cli.Resumes.ToDictionary(c => c.Arguments[2]);
        // B1 of the limit-resume fix: the message ends naming its task by the full id.
        Assert.Equal(["--bg", "--resume", cut.SessionId, ContinueText + "\nYour Deskbar task is " + cut.TaskId + "."], byId[cut.SessionId].Arguments);
        Assert.Equal(@"E:\repos\Cut", byId[cut.SessionId].Folder);
        Assert.False(byId.ContainsKey(done.SessionId));

        Assert.Contains(rig.Task(cut.TaskId).Comments, c => c.ByDeskbar
            && c.Markdown == "Resumed. Its last turn was cut off, so it was told to continue.");
        Assert.DoesNotContain(rig.Task(done.TaskId).Comments, c => c.ByDeskbar);
    }

    // Task c14566d4: a transcript whose last call sent `prompt` tokens at `at` (cut down from a 2026-11-29 line). It ends on
    // a prompt nothing answered (cut off) unless told otherwise, since the keeper resumes only such a session (task 5c939199).
    static void BigTranscript(Rig rig, string sessionId, long prompt, DateTimeOffset at, string model = "claude-opus-5-5", bool cutOff = true)
    {
        // Claude Code has a background job of it, as of every session Deskbar started here, so its resumes are bare; the
        // tests of FirstResume take it away.
        var job = FirstResume.JobFile(rig.Home, sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(job)!);
        File.WriteAllText(job, "{}");
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            """{"type":"user","message":{"role":"user","content":"start"}}""",
            "{\"type\":\"assistant\",\"timestamp\":\"" + at.ToString("O") + "\",\"requestId\":\"req_1\",\"message\":{\"id\":\"msg_1\",\"model\":\""
                + model + "\",\"role\":\"assistant\",\"stop_reason\":\"end_turn\",\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":0,"
                + "\"cache_read_input_tokens\":" + prompt + ",\"output_tokens\":300}}}",
            .. cutOff ? ["""{"type":"user","message":{"role":"user","content":"and then"}}"""] : Array.Empty<string>(),
        ]);
    }

    // What `/compact` appends to the transcript: its boundary, with the sizes before and after.
    static void AppendBoundary(Rig rig, string sessionId, DateTimeOffset at, long before, long after) =>
        File.AppendAllLines(ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId),
        [
            "{\"type\":\"system\",\"subtype\":\"compact_boundary\",\"timestamp\":\"" + at.ToString("O")
                + "\",\"compactMetadata\":{\"trigger\":\"manual\",\"preTokens\":" + before + ",\"postTokens\":" + after + "}}",
        ]);

    // Task c14566d4: the keeper's resume of a big session whose cache has gone cold compacts it first, in its own folder,
    // then resumes it as always, and the thread says how far it shrank.
    [Fact]
    public void A_big_cold_session_is_compacted_before_its_resume()
    {
        using var rig = new Rig();
        var big = rig.Dead("Big and cold", transcript: false);
        BigTranscript(rig, big.SessionId, 300_000, Origin - TimeSpan.FromHours(3));
        rig.Cli.Compact = (id, _) =>
        {
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();

        rig.RunTo(Settle + Seconds(10));

        var compaction = Assert.Single(rig.Cli.Compactions);
        Assert.Equal(["-p", "--resume", big.SessionId, "/compact", "--model", "sonnet"], compaction.Arguments);
        Assert.Equal(@"E:\repos\Work", compaction.Folder);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(big.SessionId, resume.Arguments[2]);
        Assert.True(rig.Cli.Calls.IndexOf(compaction) < rig.Cli.Calls.IndexOf(resume));
        Assert.Contains(rig.Task(big.TaskId).Comments, c => c.ByDeskbar
            && c.Markdown == "Resumed. Its last turn was cut off, so it was told to continue. Its conversation was compacted first, from 300K to 20K tokens, so the resume did not resend all of it.");
    }

    // Task d0f0c630 (51d42e54 on 2026-11-29): refused wakes during a usage hold appended more than the 256 KB tail after
    // the session's last billed call, mostly request copies. The tail alone held no call, so the session was resumed cold.
    // Now the whole transcript is read for it, the call found, and the session compacted first.
    [Fact]
    public void A_big_cold_session_whose_last_call_is_outside_the_tail_is_compacted()
    {
        using var rig = new Rig();
        var big = rig.Dead("Call far back", transcript: false);
        BigTranscript(rig, big.SessionId, 300_000, Origin - TimeSpan.FromHours(20), model: "claude-fable-5-2");
        File.AppendAllLines(ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", big.SessionId),
            Enumerable.Repeat("{\"type\":\"api-request-blob\",\"hash\":\"h\",\"message\":\"" + new string('y', 100_000) + "\"}", 4));
        rig.Cli.Compact = (id, _) =>
        {
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();

        rig.RunTo(Settle + Seconds(10));

        Assert.Single(rig.Cli.Compactions);
        Assert.Single(rig.Cli.Resumes);
    }

    // Task d0f0c630 (94d9e1ac): a session that never made a billed call, only wakes refused by the limit, each appending
    // hook output and instructions. Its transcript is read back to the start, found big by its size, and compacted.
    [Fact]
    public void A_session_built_up_by_refused_wakes_alone_is_compacted()
    {
        using var rig = new Rig();
        var big = rig.Dead("Never billed", transcript: false);
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", big.SessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            """{"type":"user","message":{"role":"user","content":"start"}}""",
            """{"type":"api-request","id":"r","params":{"model":"claude-opus-5-5"}}""",
            .. Enumerable.Range(0, 19).SelectMany(_ => new[]
            {
                "{\"type\":\"attachment\",\"attachment\":{\"type\":\"instructions\",\"content\":\"" + new string('x', 45_000) + "\"}}",
                """{"type":"assistant","isApiErrorMessage":true,"message":{"id":"e","model":"<synthetic>","usage":{"input_tokens":0}}}""",
            }),
            // A finished turn, then a prompt nothing answered: cut off, as the other dead sessions here end, since the
            // keeper resumes only such a session (task 5c939199).
            """{"type":"assistant","message":{"role":"assistant","stop_reason":"end_turn"}}""",
            """{"type":"user","message":{"role":"user","content":"and then"}}""",
        ]);
        rig.Cli.Compact = (id, _) =>
        {
            AppendBoundary(rig, id, rig.Clock.Now, 178_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();

        rig.RunTo(Settle + Seconds(10));

        Assert.Single(rig.Cli.Compactions);
        Assert.Single(rig.Cli.Resumes);
    }

    // Small, warm, or on a cheap model: resumed as always, with no compaction.
    [Fact]
    public void A_small_warm_or_cheap_session_is_resumed_without_compacting()
    {
        using var rig = new Rig();
        var small = rig.Dead("Small", transcript: false);
        BigTranscript(rig, small.SessionId, 80_000, Origin - TimeSpan.FromHours(3));
        var warm = rig.Dead("Warm", transcript: false);
        BigTranscript(rig, warm.SessionId, 300_000, Origin - TimeSpan.FromMinutes(20));
        var cheap = rig.Dead("Cheap", transcript: false);
        BigTranscript(rig, cheap.SessionId, 300_000, Origin - TimeSpan.FromHours(3), model: "claude-sonnet-5-5");
        rig.Begin();

        rig.RunTo(Settle + Seconds(30));

        Assert.Empty(rig.Cli.Compactions);
        Assert.Equal(3, rig.Cli.Resumes.Count);
    }

    // A compaction can take minutes: a session VS Code brought back meanwhile is not resumed after it, which would start a
    // copy (review of task c14566d4, item 2). The list is read again between the two steps.
    [Fact]
    public void A_session_listed_again_during_its_compaction_is_not_resumed()
    {
        using var rig = new Rig();
        var big = rig.Dead("Opened during compaction", transcript: false);
        BigTranscript(rig, big.SessionId, 300_000, Origin - TimeSpan.FromHours(3));
        rig.Cli.Compact = (id, folder) =>
        {
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "opened in VS Code"));
            return Result.Success("");
        };
        rig.Begin();

        rig.RunTo(Settle + Seconds(10));

        Assert.Single(rig.Cli.Compactions);
        Assert.Empty(rig.Cli.Resumes);
    }

    // A big session judged warm is resumed without compacting, and its first call checks the guess: one that found no
    // cache (wrote its prompt instead of reading it) is traced, so a change to the cache's lifetime shows in the log.
    [Fact]
    public void A_warm_guess_that_was_cold_is_traced()
    {
        using var rig = new Rig();
        var warm = rig.Dead("Judged warm", transcript: false);
        BigTranscript(rig, warm.SessionId, 300_000, Origin - TimeSpan.FromMinutes(20));
        rig.Cli.Resume = id =>
        {
            // The woken session's first call wrote nearly all of its prompt: the cache was gone after all.
            File.AppendAllLines(ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", id),
            [
                "{\"type\":\"assistant\",\"timestamp\":\"" + (rig.Clock.Now + Seconds(5)).ToString("O") + "\",\"requestId\":\"req_2\",\"message\":{\"id\":\"msg_2\","
                    + "\"model\":\"claude-opus-5-5\",\"role\":\"assistant\",\"usage\":{\"input_tokens\":2,\"cache_creation_input_tokens\":290000,"
                    + "\"cache_read_input_tokens\":10000,\"output_tokens\":300}}}",
            ]);
            rig.Cli.Listed.Add(new Row(id, @"E:\repos\Work", "resumed"));
            return Result.Success($"backgrounded · {id[..8]} · resumed");
        };
        rig.Begin();

        rig.RunTo(Settle + TimeSpan.FromMinutes(3));

        Assert.Empty(rig.Cli.Compactions);
        Assert.Single(rig.Cli.Resumes);
        Assert.Single(rig.Traces, line => line.Contains("was guessed warm and was cold", StringComparison.Ordinal));
    }

    // A compaction that fails (or times out, which ClaudeCli reports the same way) does not cost the session its wake.
    [Fact]
    public void A_failed_compaction_still_resumes_the_session()
    {
        using var rig = new Rig();
        var big = rig.Dead("Compaction fails", transcript: false);
        BigTranscript(rig, big.SessionId, 300_000, Origin - TimeSpan.FromHours(3));
        rig.Cli.Compact = (_, _) => Result.Failure<string>("claude timed out after 300 s and was ended.");
        rig.Begin();

        rig.RunTo(Settle + Seconds(10));

        Assert.Single(rig.Cli.Compactions);
        Assert.Equal(big.SessionId, Assert.Single(rig.Cli.Resumes).Arguments[2]);
        Assert.Contains(rig.Task(big.TaskId).Comments, c => c.ByDeskbar && c.Markdown == "Resumed. Its last turn was cut off, so it was told to continue.");
    }

    // Task 87f899ad (2026-11-24): a session that joined from the repo and then entered a worktree has its transcript
    // under the worktree's project folder, not the joined folder's. The keeper still finds it, resumes the session (in
    // the joined folder, from which `claude --bg --resume` found such a session when measured), reads its cut-off turn
    // from that file, and the thread's list calls it ended, not expired.
    [Fact]
    public void A_transcript_filed_under_a_worktree_still_counts()
    {
        using var rig = new Rig();
        var moved = rig.Dead("Went into a worktree", folder: @"E:\repos\Work", transcript: false);
        rig.WriteTranscript(moved.SessionId, @"E:\repos\Work\.claude\worktrees\fix", cutOff: true);
        rig.Begin();

        rig.RunTo(Settle + Seconds(10));

        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(["--bg", "--resume", moved.SessionId, SessionKeeper.Continue(moved.TaskId, afterLimit: false)], resume.Arguments);
        Assert.Equal(@"E:\repos\Work", resume.Folder);
        Assert.True(rig.Sessions!.TranscriptExists(rig.Task(moved.TaskId).Sessions.Single()));
    }

    // Task df64db4f (2026-12-12): a miss used to sweep every project folder on every ask, 50 to 65 ms on the UI thread
    // each time with 1,098 folders, which stalled the app. After a miss the sweep waits SweepEvery (30 s), but the joined
    // folder's own path is still tried on every ask, so a session that has just started is found the moment its file is
    // written; only a transcript filed under another folder (a worktree) can be found up to 30 s late.
    [Fact]
    public void After_a_miss_the_folder_sweep_waits_but_the_joined_folder_is_tried_every_time()
    {
        using var rig = new Rig();
        var moved = rig.Dead("Went into a worktree later", folder: @"E:\repos\Work", transcript: false);
        var fresh = rig.Dead("Starts writing later", folder: @"E:\repos\Work", transcript: false);
        var sessions = rig.Begin();
        TaskSession SessionOf(Guid task) => rig.Task(task).Sessions.Single();

        Assert.False(sessions.TranscriptExists(SessionOf(moved.TaskId)));
        Assert.False(sessions.TranscriptExists(SessionOf(fresh.TaskId)));

        rig.WriteTranscript(moved.SessionId, @"E:\repos\Work\.claude\worktrees\fix", cutOff: false);
        rig.WriteTranscript(fresh.SessionId, @"E:\repos\Work", cutOff: false);

        // The joined folder's own file is found at once; the worktree's waits for the next sweep.
        Assert.True(sessions.TranscriptExists(SessionOf(fresh.TaskId)));
        Assert.False(sessions.TranscriptExists(SessionOf(moved.TaskId)));

        rig.RunTo(Seconds(31));

        Assert.True(sessions.TranscriptExists(SessionOf(moved.TaskId)));
    }

    // Task 68ad3647 (2026-12-20): a found transcript is not asked of the disk again for ConfirmFor (5 s), since the board
    // and the ticks asked File.Exists for the same file hundreds of times a minute. A transcript deleted after it was found
    // therefore still counts for up to those 5 s, and no longer once they have passed.
    [Fact]
    public void A_found_transcript_is_taken_on_its_word_for_five_seconds()
    {
        using var rig = new Rig();
        var gone = rig.Dead("Worktree removed later", folder: @"E:\repos\Work", transcript: false);
        var sessions = rig.Begin();
        rig.WriteTranscript(gone.SessionId, @"E:\repos\Work", cutOff: false);
        var session = rig.Task(gone.TaskId).Sessions.Single();
        Assert.True(sessions.TranscriptExists(session));

        File.Delete(ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", gone.SessionId));

        Assert.True(sessions.TranscriptExists(session));
        rig.RunTo(Seconds(6));
        Assert.False(sessions.TranscriptExists(session));
    }

    // Task e7bad4ac: a session on a paired server keeps its transcript on that machine, so it is never looked for here.
    // A file under its folder on THIS PC (left from some other run) is not taken as its transcript, which is what shows
    // no disk lookup happened.
    [Fact]
    public void A_hosted_session_is_never_looked_up_on_this_pc()
    {
        using var rig = new Rig();
        var hosted = rig.Dead("Runs on the server", folder: @"E:\repos\Work", transcript: false);
        var sessions = rig.Begin();
        rig.WriteTranscript(hosted.SessionId, @"E:\repos\Work", cutOff: false);
        var session = rig.Task(hosted.TaskId).Sessions.Single();

        Assert.True(sessions.TranscriptExists(session));
        Assert.False(sessions.TranscriptExists(session with { Host = Guid.NewGuid() }));
    }

    // Global Constraints: `claude --bg --resume` on a listed session starts a COPY. A listed session is never resumed,
    // even when the board had it ended, and a queued resume whose session turns up in the list before its turn is dropped.
    [Fact]
    public void A_listed_session_is_never_resumed_even_when_its_task_wants_it()
    {
        using var rig = new Rig();
        var listedId = Guid.NewGuid().ToString();
        var listedTask = rig.Tasks.Create("Listed", Maybe<Guid>.None, rig.Tasks.NewSession(listedId, @"E:\repos\Work")).Value;
        rig.WriteTranscript(listedId, @"E:\repos\Work", cutOff: true);
        rig.Tasks.SessionEnded(listedId);
        rig.Cli.Listed.Add(new Row(listedId, @"E:\repos\Work", "Listed"));

        // Seven dead ones: the queue runs at 2:00, 2:05, 2:10, ... Just after the third, every session not yet woken
        // shows up in the list (woken by somebody else), so the fresh read before the one due at 2:15 drops it, and the
        // poll at 2:15 finds the rest listed.
        var dead = Enumerable.Range(1, 7).Select(i => rig.Dead($"Dead {i}")).ToList();
        rig.Begin();
        rig.Clock.Schedule(Settle + Seconds(12), () =>
            dead.Where(d => rig.Cli.Resumes.All(c => c.Arguments[2] != d.SessionId)).ToList()
                .ForEach(d => rig.Cli.Listed.Add(new Row(d.SessionId, @"E:\repos\Work", "woken elsewhere"))));

        rig.RunTo(Settle + Seconds(120));

        Assert.DoesNotContain(rig.Cli.Resumes, c => c.Arguments[2] == listedId);
        Assert.True(rig.Task(listedTask.Id).Sessions.Single().IsLive);
        Assert.Equal([Settle, Settle + Seconds(5), Settle + Seconds(10)], rig.Cli.Resumes.Select(c => rig.Since(c)));
    }

    // Review Focus 5: Petre closes a task while its resume waits in the queue. The resume is dropped.
    [Fact]
    public void A_queued_resume_for_a_task_closed_meanwhile_is_dropped()
    {
        using var rig = new Rig();
        var dead = Enumerable.Range(1, 3).Select(i => rig.Dead($"Dead {i}")).ToList();
        rig.Begin();

        rig.RunTo(Settle + Seconds(1));
        Assert.Single(rig.Cli.Resumes);
        var waiting = dead.Where(d => rig.Cli.Resumes.All(c => c.Arguments[2] != d.SessionId)).ToList();
        Assert.True(rig.Tasks.Close(waiting[0].TaskId).IsSuccess);

        rig.RunTo(Settle + Seconds(120));

        Assert.DoesNotContain(rig.Cli.Resumes, c => c.Arguments[2] == waiting[0].SessionId);
        Assert.Contains(rig.Cli.Resumes, c => c.Arguments[2] == waiting[1].SessionId);
        Assert.Equal(2, rig.Cli.Resumes.Count);
    }

    // Task 0b78269e, final review: a recurring task that starts waiting on its own repeat question while its resume waits in
    // the queue. The re-check before the resume goes out applies the keeper's own rule (SessionKeeper.LeftAlone), so the
    // resume is dropped, exactly as Plan would not have queued it. The other queued resume still goes out.
    [Fact]
    public void A_queued_resume_for_a_task_now_waiting_on_its_repeat_question_is_dropped()
    {
        using var rig = new Rig();
        var dead = Enumerable.Range(1, 3).Select(i => rig.Dead($"Dead {i}")).ToList();
        rig.Begin();

        rig.RunTo(Settle + Seconds(1));
        Assert.Single(rig.Cli.Resumes);
        var waiting = dead.Where(d => rig.Cli.Resumes.All(c => c.Arguments[2] != d.SessionId)).ToList();
        Assert.True(rig.Tasks.SetRepeat(waiting[0].TaskId, new TaskRepeat(TaskRepeats.Parse("every 1h").Value, TaskRepeat.DefaultModel, @"E:\repos\Work")).IsSuccess);
        Assert.True(rig.Tasks.Ask(waiting[0].TaskId, RecurringRuns.FolderGoneQuestion).IsSuccess);

        rig.RunTo(Settle + Seconds(120));

        Assert.DoesNotContain(rig.Cli.Resumes, c => c.Arguments[2] == waiting[0].SessionId);
        Assert.Contains(rig.Cli.Resumes, c => c.Arguments[2] == waiting[1].SessionId);
        Assert.Equal(2, rig.Cli.Resumes.Count);
    }

    // Ruling 13: `claude --bg --resume` can take longer than the keeper's 30 s grace, which counts from the issue. The polls
    // that come meanwhile see the session neither listed nor in grace; they must not queue it again, and once it answers
    // it is left alone for the grace from the ANSWER, since the list read before then does not show it yet. One resume.
    [Fact]
    public void A_session_is_not_resumed_twice_when_a_slow_resume_answers_after_the_grace()
    {
        using var rig = new Rig();
        rig.Cli.ResumeTakes = Seconds(35);
        // The daemon lists it 20 s after the answer, 55 s after the resume went out.
        rig.Cli.ListedAfter = Seconds(20);
        var dead = rig.Dead("Slow");
        rig.Begin();

        rig.RunTo(Settle + Seconds(120));

        Assert.Equal([dead.SessionId], rig.Cli.Resumes.Select(c => c.Arguments[2]));
        // The polls kept going through it.
        Assert.True(rig.Cli.Reads.Count >= 8);
    }

    // Ruling 13: a call that faults instead of answering (ClaudeCli's kill can throw an AggregateException) is traced,
    // never thrown onto the dispatcher, and neither the polling nor the resume queue stops behind it.
    [Fact]
    public void A_throwing_cli_neither_stops_resuming_nor_escapes()
    {
        using var rig = new Rig();
        var first = rig.Dead("First");
        var second = rig.Dead("Second");
        var readsThrown = 0;
        var resumesThrown = 0;
        rig.Cli.Throws = arguments => arguments switch
        {
            ["agents", "--json"] when rig.Cli.Reads.Count == 1 && readsThrown++ == 0 => true,
            ["--bg", "--resume", ..] when resumesThrown++ == 0 => true,
            _ => false,
        };
        rig.Begin();

        // Not thrown out of the scheduler: AdvanceTo would rethrow it here.
        rig.RunTo(Settle + Seconds(60));

        Assert.Equal(1, readsThrown);
        Assert.True(rig.Cli.Reads.Count >= 4);
        // The read at 0 threw; the one at 2:00 queued both; the first resume threw, and the queue still went on.
        var resumed = rig.Cli.Resumes.Select(c => c.Arguments[2]).ToList();
        Assert.True(resumed.Count >= 2);
        Assert.Contains(first.SessionId, resumed);
        Assert.Contains(second.SessionId, resumed);
        Assert.Contains(rig.Traces, t => t.Contains("list read threw"));
        Assert.Contains(rig.Traces, t => t.Contains("threw") && t.Contains("resume of"));
    }

    // Review Focus 4, Ruling 10: a folder that was never trusted makes the resume fail. One clear message in the task's
    // thread, the CLI's own words, the task waiting on Petre with the sticky ResumeFailed question, and no retry at all,
    // however long passes. Once he acts on the task (here: answers, which puts it back in progress), it is judged afresh.
    [Fact]
    public void A_failed_resume_asks_once_and_is_not_retried()
    {
        using var rig = new Rig();
        const string untrusted = "claude exited with code 1.\nWorkspace not trusted. Run `claude` in E:\\repos\\Work once and accept the trust prompt, then retry.";
        rig.Cli.Resume = _ => Result.Failure<string>(untrusted);
        var dead = rig.Dead("Untrusted");
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(45));

        Assert.Equal([Settle], rig.Cli.Resumes.Select(c => rig.Since(c)));
        var task = rig.Task(dead.TaskId);
        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal(SessionKeeper.ResumeFailed, task.Question.GetValueOrDefault(""));
        // Claude's own message, then Deskbar's question, which the ask writes into the thread too (task 968c2216).
        var comment = Assert.Single(task.Comments, c => !c.Asks);
        Assert.Contains("Workspace not trusted", comment.Markdown);
        Assert.Equal(SessionKeeper.ResumeFailed, Assert.Single(task.Comments, c => c.Asks).Markdown);

        // Petre trusts the folder and puts the task back in progress: the next poll tries again.
        rig.Cli.Resume = null;
        Assert.True(rig.Tasks.SetStatus(dead.TaskId, TaskStatus.InProgress).IsSuccess);
        rig.Run(Seconds(15));
        Assert.Equal(2, rig.Cli.Resumes.Count);
    }

    // The setting: with automatic resume off, the board still follows the list (a dead session shows ended) and an
    // unknown live session still gets a task, on the workspace of the editor showing its folder.
    [Fact]
    public void With_resume_off_nothing_is_resumed_but_adoption_and_liveness_still_run()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var workspace = Guid.NewGuid();
        rig.WorkspaceOfFolder = folder => folder == @"E:\repos\Other" ? workspace : Maybe<Guid>.None;
        var dead = rig.Dead("Dead");
        var strangerId = Guid.NewGuid().ToString();
        rig.Cli.Listed.Add(new Row(strangerId, @"E:\repos\Other", "Started in a terminal"));
        rig.Tasks.HeardAttended(strangerId);
        rig.Begin();

        rig.RunTo(Seconds(120));

        Assert.Empty(rig.Cli.Resumes);
        Assert.True(rig.Task(dead.TaskId).Sessions.Single().Ended.HasValue);
        var adopted = Assert.Single(rig.Tasks.Board.Tasks, t => t.Sessions.Any(s => s.Id == strangerId));
        Assert.Equal("Started in a terminal", adopted.Title);
        Assert.Equal(workspace, adopted.WorkspaceId.GetValueOrDefault());
    }

    // Final review, item 2: the queue was decided on a poll that can be minutes old by a resume's turn. Right before each
    // resume the list is read again, and a session it shows (VS Code brought it back, Petre opened it) is not resumed:
    // that would start a copy.
    [Fact]
    public void A_session_listed_between_the_poll_and_its_turn_is_not_resumed()
    {
        using var rig = new Rig();
        var first = rig.Dead("First");
        var second = rig.Dead("Second");
        rig.Begin();
        // The poll at 2:00 queues both; the first goes at once, the second is due at 2:05. At 2:02 the second is back.
        rig.RunTo(Settle + Seconds(1));
        var woken = Assert.Single(rig.Cli.Resumes).Arguments[2];
        var other = woken == first.SessionId ? second.SessionId : first.SessionId;
        rig.Cli.Listed.Add(new Row(other, @"E:\repos\Work", "back by itself"));

        rig.RunTo(Settle + Seconds(60));

        Assert.Equal([woken], rig.Cli.Resumes.Select(c => c.Arguments[2]));
        // The fresh read happened at 2:05, before any poll could have seen it (the next is at 2:15).
        Assert.Contains(rig.Cli.Reads, c => rig.Since(c) == Settle + Seconds(5));
    }

    // Item 2: a fresh read that fails is "cannot tell", so the resume does not go, and neither does the rest of the queue;
    // the next good poll queues them again.
    [Fact]
    public void A_failed_fresh_read_drops_the_queue()
    {
        using var rig = new Rig();
        var dead = Enumerable.Range(1, 3).Select(i => rig.Dead($"Dead {i}")).ToList();
        rig.Begin();
        rig.RunTo(Settle + Seconds(1));
        Assert.Single(rig.Cli.Resumes);
        // Every read fails from now (2:01) to 2:20: the fresh read at 2:05 and the poll at 2:15.
        rig.Cli.Agents = () => Result.Failure<string>("claude exited with code 1.");
        rig.Clock.Schedule(Seconds(19), () => rig.Cli.Agents = null);

        rig.RunTo(Settle + Seconds(29));
        Assert.Single(rig.Cli.Resumes);

        // The poll at 2:30 reads again and the two left are queued and woken.
        rig.RunTo(Settle + Seconds(60));
        Assert.Equal(dead.Select(d => d.SessionId).Order(), rig.Cli.Resumes.Select(c => c.Arguments[2]).Order());
    }

    // Ruling 18: VS Code restores and reloads its Claude panels by itself a little after a restart, so nothing is
    // resumed in the first two minutes after ClaudeSessions starts, and a session that was listed and then went missing
    // waits two minutes from the first read that missed it.
    [Fact]
    public void A_session_is_resumed_only_after_two_minutes_missing()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Comes and goes");
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "running"));
        rig.Begin();
        // It goes at 3:20, so the read at 3:30 is the first to miss it.
        rig.Clock.Schedule(Seconds(200), () => rig.Cli.Listed.RemoveAll(r => r.SessionId == sessionId));

        rig.RunTo(Seconds(325));
        Assert.Empty(rig.Cli.Resumes);
        Assert.False(rig.Task(taskId).HasLiveSession);

        rig.RunTo(Seconds(330));
        Assert.Equal([Seconds(330)], rig.Cli.Resumes.Select(c => rig.Since(c)));
    }

    // Ruling 18 again: one that comes back within the two minutes is never resumed, and its next absence starts the
    // two minutes afresh.
    [Fact]
    public void A_session_back_within_two_minutes_is_not_resumed()
    {
        using var rig = new Rig();
        var (_, sessionId) = rig.Dead("Reloaded");
        var row = new Row(sessionId, @"E:\repos\Work", "running");
        rig.Cli.Listed.Add(row);
        rig.Begin();
        // A window reload: gone from 2:30 to 3:30.
        rig.Clock.Schedule(Seconds(150), () => rig.Cli.Listed.Remove(row));
        rig.Clock.Schedule(Seconds(210), () => rig.Cli.Listed.Add(row));

        rig.RunTo(TimeSpan.FromMinutes(10));

        Assert.Empty(rig.Cli.Resumes);
    }

    // Ruling 20: a list that cannot be read is said on Manage, in one line, until a read works again.
    [Fact]
    public void An_unreadable_list_is_published_for_Manage_and_cleared_by_a_good_read()
    {
        using var rig = new Rig();
        var answers = new Queue<Result<string>>(
        [
            Result.Failure<string>("Could not run claude:\nThe system cannot find the file specified."),
            Result.Success("not json"),
            Result.Success("[]"),
        ]);
        rig.Cli.Agents = () => answers.Count > 0 ? answers.Dequeue() : Result.Success("[]");
        var sessions = rig.Begin();
        var seen = new List<Maybe<string>>();
        using var watch = sessions.ListProblem.Subscribe(seen.Add);

        rig.RunTo(Seconds(30));

        Assert.True(seen.Last().HasNoValue);
        var problems = seen.Where(p => p.HasValue).Select(p => p.Value).ToList();
        Assert.Contains(problems, p => p.Contains("The system cannot find the file specified.") && !p.Contains('\n'));
        Assert.True(problems.Count >= 1);

        // Turning the feature off clears it too.
        rig.Cli.Agents = () => Result.Failure<string>("gone");
        rig.RunTo(Seconds(45));
        Assert.True(seen.Last().HasValue);
        Assert.True(rig.Manager.SetClaudeTasks(false).IsSuccess);
        rig.Run(Seconds(1));
        Assert.True(seen.Last().HasNoValue);
    }

    // --- resuming at a click (Task 9) -------------------------------------------------------------

    // Going to a task whose session ended resumes it now (ClaudeSessions.ResumeNow), under the keeper's guards: a fresh
    // read first, one `claude --bg --resume` however many clicks come while it wakes, and once the list shows it, the
    // session as the list has it, so the caller can attach. A click on a session already listed resumes nothing (that
    // would start a copy). The click works with the automatic resume off: it is Petre asking, not the keeper.
    [Fact]
    public async Task Resuming_now_wakes_an_ended_session_once_and_hands_back_the_listed_one()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Dead one");
        rig.Cli.ListedAfter = Seconds(3);
        rig.Begin();
        rig.RunTo(Seconds(1));
        var session = rig.Task(taskId).Sessions.Single();

        var first = rig.Sessions!.ResumeNow(taskId, session);
        rig.Run(Seconds(1));
        // A second click while it wakes: no second resume.
        var second = rig.Sessions.ResumeNow(taskId, session);
        rig.Run(Seconds(10));

        Assert.True(first.IsCompleted && second.IsCompleted);
        Assert.Equal(sessionId, Assert.Single(rig.Cli.Resumes).Arguments[2]);
        Assert.Equal(sessionId, (await first).Value.SessionId);
        Assert.Equal(sessionId, (await second).Value.SessionId);
        Assert.Contains(rig.Task(taskId).Comments, c => c.Markdown.StartsWith("Resumed", StringComparison.Ordinal));

        // Listed now: a third click hands it back without resuming.
        var third = rig.Sessions.ResumeNow(taskId, session);
        rig.Run(Seconds(1));
        Assert.True(third.IsCompleted);
        Assert.True((await third).IsSuccess);
        Assert.Single(rig.Cli.Resumes);
    }

    // Task 9368d342, Petre's comment ("any interaction i have with the task that may cause it to spend a lot of tokens
    // should go through the keeper"): a click on a big, cold session compacts it before the resume, says so in the thread
    // first (the window is slow to come), and still hands back the listed session for the window.
    [Fact]
    public async Task Resuming_now_compacts_a_big_cold_session_first()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Big and cold, clicked", transcript: false);
        // A finished turn: the click's resume then carries no continue message.
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3), cutOff: false);
        rig.Cli.ListedAfter = Seconds(3);
        var saidFirst = false;
        rig.Cli.Compact = (id, _) =>
        {
            saidFirst = rig.Task(taskId).Comments.Any(c => c.ByDeskbar && c.Markdown.StartsWith("The session's conversation is 300K tokens", StringComparison.Ordinal)
                && c.Markdown.Contains("before it opens", StringComparison.Ordinal));
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var clicked = rig.Sessions!.ResumeNow(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        Assert.Equal(sessionId, (await clicked).Value.SessionId);
        Assert.True(saidFirst);
        var compaction = Assert.Single(rig.Cli.Compactions);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(["--bg", "--resume", sessionId], resume.Arguments);
        Assert.True(rig.Cli.Calls.IndexOf(compaction) < rig.Cli.Calls.IndexOf(resume));
        Assert.Contains(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown
            == "Resumed. Its conversation was compacted first, from 300K to 20K tokens, so the resume did not resend all of it.");
    }

    // Task a19a4516 (Petre picked "status line only"): while a click's compaction runs, the task's line says so, since the
    // click otherwise shows nothing for 20 to 60 seconds; once it ends the line the task had comes back.
    [Fact]
    public async Task Resuming_now_shows_compacting_on_the_task_line_and_gives_the_old_line_back()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Big and cold, clicked, with a line", transcript: false);
        Assert.True(rig.Tasks.SetStatusLine(taskId, "watching CI").IsSuccess);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3), cutOff: false);
        rig.Cli.ListedAfter = Seconds(3);
        var lineDuring = "";
        rig.Cli.Compact = (id, _) =>
        {
            lineDuring = rig.Task(taskId).StatusLine;
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var clicked = rig.Sessions!.ResumeNow(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        Assert.Equal(sessionId, (await clicked).Value.SessionId);
        Assert.Equal(ClaudeSessions.CompactingLine, lineDuring);
        Assert.Equal("watching CI", rig.Task(taskId).StatusLine);
    }

    // A compaction that fails takes its line back too (the resume still goes, as before). The task has a line of its own,
    // so "taken back" cannot be confused with the poll clearing a stale CompactingLine to empty.
    [Fact]
    public async Task Resuming_now_after_a_failed_compaction_takes_the_compacting_line_back()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Big and cold, compaction fails", transcript: false);
        Assert.True(rig.Tasks.SetStatusLine(taskId, "watching CI").IsSuccess);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3), cutOff: false);
        rig.Cli.ListedAfter = Seconds(3);
        var lineDuring = "";
        rig.Cli.Compact = (_, _) =>
        {
            lineDuring = rig.Task(taskId).StatusLine;
            return Result.Failure<string>("compaction broke");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var clicked = rig.Sessions!.ResumeNow(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        Assert.Equal(sessionId, (await clicked).Value.SessionId);
        Assert.Single(rig.Cli.Resumes);
        Assert.Equal(ClaudeSessions.CompactingLine, lineDuring);
        Assert.Equal("watching CI", rig.Task(taskId).StatusLine);
    }

    // Review of the branch: Deskbar's own record lines are not covered. The reserve's "Told to carry on" line is what its
    // carry-on memory is pruned against each poll; hidden during the compaction, a second "carry on" could go out.
    [Fact]
    public async Task Resuming_now_keeps_a_carry_on_line_through_the_compaction()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Big and cold, told to carry on", transcript: false);
        Assert.True(rig.Tasks.SetStatusLine(taskId, ReserveStop.CarryOnLine).IsSuccess);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3), cutOff: false);
        rig.Cli.ListedAfter = Seconds(3);
        var lineDuring = "";
        rig.Cli.Compact = (id, _) =>
        {
            lineDuring = rig.Task(taskId).StatusLine;
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var clicked = rig.Sessions!.ResumeNow(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        Assert.Equal(sessionId, (await clicked).Value.SessionId);
        Assert.Equal(ReserveStop.CarryOnLine, lineDuring);
    }

    // A "Compacting" line with no compaction behind it was left by a Deskbar that closed during one: the next poll clears it.
    [Fact]
    public void A_compacting_line_left_from_before_a_restart_is_cleared()
    {
        using var rig = new Rig();
        var (taskId, _) = rig.Dead("Left compacting");
        Assert.True(rig.Tasks.SetStatusLine(taskId, ClaudeSessions.CompactingLine).IsSuccess);
        rig.Begin();

        rig.RunTo(Seconds(10));

        Assert.Equal("", rig.Task(taskId).StatusLine);
    }

    // Opened by hand while the click's compaction ran: not resumed (a copy would start), but handed back as listed, so the
    // click still gets its window, and nothing is said as a failure.
    [Fact]
    public async Task Resuming_now_a_session_listed_again_after_its_compaction_is_handed_back_unresumed()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Clicked, opened during compaction", transcript: false);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3));
        rig.Cli.Compact = (id, folder) =>
        {
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "opened in VS Code"));
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var clicked = rig.Sessions!.ResumeNow(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        Assert.Equal(sessionId, (await clicked).Value.SessionId);
        Assert.Single(rig.Cli.Compactions);
        Assert.Empty(rig.Cli.Resumes);
        Assert.DoesNotContain(rig.Task(taskId).Comments, c => c.Markdown.StartsWith("Could not resume", StringComparison.Ordinal));
    }

    // TASK 7e59e27c ("opening the terminal from the task gave me this": a Windows Terminal window that printed "Waking
    // session 06834d9d ... Couldn't wake 06834d9d - Can't open - this session is running in another terminal"). Claude Code
    // goes on listing a background session whose process has ended, with no pid (ClaudeAgent.HasProcess). Such a row runs
    // nothing, so a click resumes it as it would an unlisted one, and hands back the row once it has a process; before,
    // the row was handed back as it was, and the window's `claude attach` had Claude Code wake the session itself.
    [Fact]
    public async Task Resuming_now_a_session_listed_without_a_process_resumes_it()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Ended, still listed", cutOff: false);
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "Ended, still listed", Process: false));
        rig.Begin();
        rig.RunTo(Seconds(1));

        var clicked = rig.Sessions!.ResumeNow(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(10));

        var agent = (await clicked).Value;
        Assert.Equal(sessionId, agent.SessionId);
        Assert.True(agent.HasProcess);
        Assert.Equal(["--bg", "--resume", sessionId], Assert.Single(rig.Cli.Resumes).Arguments);
    }

    // Task 7e59e27c, the same row and a comment: refused as "running or being resumed already", the user's comments went to
    // an inbox nobody read, for eight hours on 2026-12-01 (01:10 to 09:50). A row with no process is resumed with the comment.
    [Fact]
    public async Task Resuming_with_a_comment_a_session_listed_without_a_process_hands_it_the_comment()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Ended, still listed", cutOff: false);
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "Ended, still listed", Process: false));
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        rig.Run(Seconds(10));

        Assert.True((await woken).IsSuccess);
        Assert.Equal(["--bg", "--resume", sessionId, "hello"], Assert.Single(rig.Cli.Resumes).Arguments);
    }

    // Task 7e59e27c: Petre opened the terminal while Deskbar was taking his comment to the session, and its big, cold
    // conversation was being compacted first (35 seconds that morning). The click joins that wake: it resumes nothing of
    // its own (a copy would start) and waits for the message's resume however long the compaction takes, then hands back
    // the running session for the window. Before, the click looked for about ten seconds and gave up mid-compaction.
    [Fact]
    public async Task A_click_during_a_comments_compaction_waits_for_that_wake()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Big and cold, commented then clicked", transcript: false);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3), cutOff: false);
        rig.Cli.CompactTakes = Seconds(40);
        rig.Cli.Compact = (id, _) =>
        {
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));
        var session = rig.Task(taskId).Sessions.Single();

        var message = rig.Sessions!.ResumeWith(taskId, session, "hello");
        rig.Run(Seconds(5));
        Assert.Single(rig.Cli.Compactions);
        var clicked = rig.Sessions.ResumeNow(taskId, session);
        rig.Run(Seconds(60));

        Assert.True((await message).IsSuccess);
        Assert.Equal(["--bg", "--resume", sessionId, "hello"], Assert.Single(rig.Cli.Resumes).Arguments);
        var agent = (await clicked).Value;
        Assert.Equal(sessionId, agent.SessionId);
        Assert.True(agent.HasProcess);
        Assert.DoesNotContain(rig.Task(taskId).Comments, c => c.Markdown.Contains("no window was opened", StringComparison.Ordinal));
    }

    // A comment wakes its session (plan 2026-11-24-comment-wakes-session, Task 5): a session that does not run is resumed
    // WITH the comment as its message, in its own folder. One the list still shows is not resumed (a copy would start):
    // the call fails and the caller delivers to its inbox instead.
    [Fact]
    public async Task Resuming_with_a_comment_hands_the_session_the_comment()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        // Cut off, as the stalled asks' sessions were on 2026-11-28: the thread must still not say it was told to continue.
        var (taskId, sessionId) = rig.Dead("Dead one", cutOff: true);
        rig.Begin();
        rig.RunTo(Seconds(1));
        var session = rig.Task(taskId).Sessions.Single();

        var woken = rig.Sessions!.ResumeWith(taskId, session, "Deskbar: the user commented");
        rig.Run(Seconds(10));

        Assert.True((await woken).IsSuccess);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(["--bg", "--resume", sessionId, "Deskbar: the user commented"], resume.Arguments);
        Assert.Equal(@"E:\repos\Work", resume.Folder);
        // A5 of the limit-resume fix: it woke to the message, so the thread says that, not "cut off ... told to continue".
        Assert.Contains(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown == "Resumed with the message sent to it.");
        Assert.DoesNotContain(rig.Task(taskId).Comments, c => c.Markdown.Contains("told to continue", StringComparison.Ordinal));
    }

    // Final review, I4: the comment went with the resume once `claude --bg --resume` succeeded. The daemon listing it late
    // is no failure here, or the caller would put the comment in its inbox too and the session would read it twice.
    [Fact]
    public async Task Resuming_with_a_comment_counts_once_the_resume_ran()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, _) = rig.Dead("Slow to list");
        rig.Cli.ListedAfter = Seconds(60);
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        rig.Run(Seconds(30));

        Assert.True(woken.IsCompleted);
        Assert.True((await woken).IsSuccess);
        Assert.DoesNotContain(rig.Task(taskId).Comments, c => c.Markdown.Contains("no window was opened"));
    }

    // Task 573d3323: from the comment on, the session counts as taking a message (the task's mark shows Claude working),
    // through the resume and a tail of two polls after it. A second message refused meanwhile ("resumed a moment ago")
    // does not cut the first's tail short (review finding), and once the tail is over the list alone decides.
    [Fact]
    public async Task A_session_resumed_with_a_comment_counts_as_taking_it_until_the_tail_is_over()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Finished one");
        rig.Begin();
        rig.RunTo(Seconds(1));
        Assert.False(rig.Sessions!.TakingMessage(sessionId));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        // At once, before the list is read or anything resumed.
        Assert.True(rig.Sessions.TakingMessage(sessionId));
        rig.Run(Seconds(5));
        Assert.True((await woken).IsSuccess);
        Assert.True(rig.Sessions.TakingMessage(sessionId));

        // A second message straight after is refused (the session was resumed a moment ago); the tail stands.
        var second = rig.Sessions.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "and this");
        rig.Run(Seconds(5));
        Assert.True((await second).IsFailure);
        Assert.True(rig.Sessions.TakingMessage(sessionId));

        rig.Run(ClaudeSessions.MessageTail);
        Assert.False(rig.Sessions.TakingMessage(sessionId));
    }

    // Task 573d3323: a message that did not go out with a resume (the session runs, so it goes to its inbox) leaves no
    // working mark behind.
    [Fact]
    public async Task A_refused_comment_resume_leaves_the_session_not_taking_a_message()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Running one");
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "Running one"));
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        Assert.True(rig.Sessions.TakingMessage(sessionId));
        rig.Run(Seconds(1));

        Assert.True((await woken).IsFailure);
        Assert.False(rig.Sessions.TakingMessage(sessionId));
    }

    [Fact]
    public async Task Resuming_with_a_comment_a_running_session_resumes_nothing()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Running one");
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "Running one"));
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        rig.Run(Seconds(1));

        Assert.True((await woken).IsFailure);
        Assert.Empty(rig.Cli.Resumes);
    }

    // Task 9368d342: a comment that wakes a big session gone cold compacts it first, as the keeper's resume does. The
    // thread says so BEFORE the compaction (the wait for the reply is explained while it passes), then the session is
    // resumed with the comment, and the resume's line says how far the conversation shrank.
    [Fact]
    public async Task Resuming_with_a_comment_compacts_a_big_cold_session_first()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Big and cold", transcript: false);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3));
        var saidFirst = false;
        var lineDuring = "";
        rig.Cli.Compact = (id, _) =>
        {
            saidFirst = rig.Task(taskId).Comments.Any(c => c.ByDeskbar && c.Markdown.StartsWith("The session's conversation is 300K tokens", StringComparison.Ordinal));
            lineDuring = rig.Task(taskId).StatusLine;
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "Deskbar: the user commented");
        rig.Run(Seconds(10));

        Assert.True((await woken).IsSuccess);
        Assert.True(saidFirst);
        // Task a19a4516: a message's compaction shows on the task line as a click's does, and the line goes after it.
        Assert.Equal(ClaudeSessions.CompactingLine, lineDuring);
        Assert.Equal("", rig.Task(taskId).StatusLine);
        var compaction = Assert.Single(rig.Cli.Compactions);
        Assert.Equal(["-p", "--resume", sessionId, "/compact", "--model", "sonnet"], compaction.Arguments);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(["--bg", "--resume", sessionId, "Deskbar: the user commented"], resume.Arguments);
        Assert.True(rig.Cli.Calls.IndexOf(compaction) < rig.Cli.Calls.IndexOf(resume));
        Assert.Contains(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown
            == "Resumed with the message sent to it. Its conversation was compacted first, from 300K to 20K tokens, so the resume did not resend all of it.");
    }

    // Task 512f8981: a session Claude Code has no background job of here (moved from a server, or run in a terminal) is
    // resumed with a task session's options and the model it last ran on, or the job the resume makes keeps this
    // machine's default model and the next resume switches to it. The big Opus one is compacted first, so its last call
    // sits behind the boundary, and the Sonnet one is not: it costs about what it saves (CheaperModelOnly).
    [Theory]
    [InlineData("claude-sonnet-5-5", 0)]
    [InlineData("claude-opus-5-5", 1)]
    public async Task A_session_with_no_job_here_is_resumed_on_the_model_it_ran_on(string model, int compactions)
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("moved", transcript: false);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3), model);
        File.Delete(FirstResume.JobFile(rig.Home, sessionId));
        rig.Cli.Compact = (id, _) =>
        {
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        rig.Run(Seconds(10));

        Assert.True((await woken).IsSuccess);
        Assert.Equal(compactions, rig.Cli.Compactions.Count);
        var resume = Assert.Single(rig.Cli.Calls, call => call.Arguments[0] == "--bg");
        Assert.Equal(["--bg", .. FirstResume.Options(model), "--resume", sessionId, "hello"], resume.Arguments);
    }

    // Deskbar task 5d29f42c: a session a /clear began runs in the cleared one's job, so its resume names that job and keeps
    // the job's saved options; by its own id it would become a second job.
    [Fact]
    public async Task A_cleared_session_is_resumed_by_its_jobs_id()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("cleared", transcript: false);
        BigTranscript(rig, sessionId, 20_000, Origin - TimeSpan.FromHours(3));
        File.Delete(FirstResume.JobFile(rig.Home, sessionId));
        var job = FirstResume.JobFile(rig.Home, "0dd0b0b0-first");
        Directory.CreateDirectory(Path.GetDirectoryName(job)!);
        File.WriteAllText(job, $$"""{"sessionId":"0dd0b0b0-first","resumeSessionId":"{{sessionId}}"}""");
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        rig.Run(Seconds(10));

        Assert.True((await woken).IsSuccess);
        var resume = Assert.Single(rig.Cli.Calls, call => call.Arguments[0] == "--bg");
        Assert.Equal(["--bg", "--resume", "0dd0b0b0-first", "hello"], resume.Arguments);
        // The resume prints the job's id, which is not a copy's.
        Assert.DoesNotContain(rig.Traces, line => line.Contains("started a copy"));
    }

    // Small, or still warm: the comment wakes it at once, with no compaction and nothing extra said.
    [Fact]
    public async Task Resuming_with_a_comment_a_small_session_is_not_compacted()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, _) = rig.Dead("Small", transcript: false);
        BigTranscript(rig, rig.Task(taskId).Sessions.Single().Id, 80_000, Origin - TimeSpan.FromHours(3));
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        rig.Run(Seconds(10));

        Assert.True((await woken).IsSuccess);
        Assert.Empty(rig.Cli.Compactions);
        Assert.Single(rig.Cli.Resumes);
        Assert.DoesNotContain(rig.Task(taskId).Comments, c => c.Markdown.Contains("compacted", StringComparison.Ordinal));
    }

    // Brought back (VS Code, a click elsewhere) while it was being compacted: not resumed, which would start a copy. The
    // call fails, so the caller keeps the comment in the session's inbox, and no ResumeFailed question is asked.
    [Fact]
    public async Task Resuming_with_a_comment_a_session_listed_again_after_its_compaction_is_not_resumed()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Opened during compaction", transcript: false);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3));
        rig.Cli.Compact = (id, folder) =>
        {
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "opened in VS Code"));
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        rig.Run(Seconds(10));

        Assert.True((await woken).IsFailure);
        Assert.Single(rig.Cli.Compactions);
        Assert.Empty(rig.Cli.Resumes);
        Assert.DoesNotContain(rig.Task(taskId).Comments, c => c.Markdown.StartsWith("Could not resume", StringComparison.Ordinal));
    }

    // A compaction that fails or times out does not cost the comment its wake: the session is resumed with it as before.
    [Fact]
    public async Task Resuming_with_a_comment_after_a_failed_compaction_still_hands_it_the_comment()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Compaction fails", transcript: false);
        BigTranscript(rig, sessionId, 300_000, Origin - TimeSpan.FromHours(3));
        rig.Cli.Compact = (_, _) => Result.Failure<string>("claude timed out after 300 s and was ended.");
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "hello");
        rig.Run(Seconds(10));

        Assert.True((await woken).IsSuccess);
        Assert.Single(rig.Cli.Compactions);
        Assert.Equal(["--bg", "--resume", sessionId, "hello"], Assert.Single(rig.Cli.Resumes).Arguments);
        Assert.Contains(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown == "Resumed with the message sent to it.");
    }

    [Fact]
    public async Task Stopping_now_runs_claude_stop_with_the_short_id()
    {
        using var rig = new Rig();
        rig.Begin();

        var stopped = rig.Sessions!.StopNow("aaaaaaaa");
        rig.Run(Seconds(1));

        Assert.True(stopped.IsCompleted);
        Assert.Equal(["stop", "aaaaaaaa"], Assert.Single(rig.Cli.Stops).Arguments);
        await stopped;
    }

    // A STOP THAT NOTHING RESUMES does not wait (task 07603ada): "Stop Claude and close" has no resume after it.
    [Fact]
    public async Task Stopping_now_does_not_wait_for_a_resume()
    {
        using var rig = new Rig();
        rig.Begin();

        var stopped = rig.Sessions!.StopNow("aaaaaaaa");
        rig.Run(Seconds(1));
        await stopped;

        Assert.Empty(rig.Settles);
    }

    // THE COMMENT WAKER'S STOP (task 07603ada): its resume comes straight after, and a resume within a second of a stop
    // forks a copy that keeps only `--model opus`, so this stop returns only after the wait.
    [Fact]
    public async Task Stopping_for_a_resume_waits_after_the_stop()
    {
        using var rig = new Rig();
        rig.Begin();

        var stopped = rig.Sessions!.StopForResume("aaaaaaaa");
        rig.Run(Seconds(1));

        Assert.True((await stopped).IsSuccess);
        Assert.Equal(["stop", "aaaaaaaa"], Assert.Single(rig.Cli.Stops).Arguments);
        // Counted once the stop was made: the wait came after it.
        Assert.Equal(rig.Cli.Calls.IndexOf(rig.Cli.Stops[0]) + 1, Assert.Single(rig.Settles));
    }

    // A STOP THAT FAILED is no resume either, so there is nothing to wait for.
    [Fact]
    public async Task A_failed_stop_for_a_resume_does_not_wait()
    {
        using var rig = new Rig();
        rig.Cli.Stop = _ => Result.Failure<string>("claude exited with 1: no such session");
        rig.Begin();

        var stopped = rig.Sessions!.StopForResume("aaaaaaaa");
        rig.Run(Seconds(1));

        Assert.True((await stopped).IsFailure);
        Assert.Empty(rig.Settles);
    }

    // THE STOP BUTTON (task e58a63c4) stops the turn and resumes the session bare. The resume waits for the stop to
    // settle (task 07603ada), or it starts a copy under a new id that has lost the session's model and 400K window.
    [Fact]
    public async Task The_stop_button_waits_between_the_stop_and_the_bare_resume()
    {
        using var rig = new Rig();
        // The keeper is off and the session's work finished, so nothing but the button resumes it.
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, sessionId) = rig.Dead("Stop button", cutOff: false);
        rig.Begin();
        rig.RunTo(Seconds(1));

        var stopped = rig.Sessions!.StopTurn(taskId, rig.Task(taskId).Sessions.Single(), sessionId[..8]);
        rig.Run(Seconds(10));
        Assert.True((await stopped).IsSuccess);

        var stop = rig.Cli.Calls.IndexOf(Assert.Single(rig.Cli.Stops));
        var resume = rig.Cli.Calls.IndexOf(Assert.Single(rig.Cli.Resumes));
        Assert.Equal(["--bg", "--resume", sessionId], rig.Cli.Calls[resume].Arguments);
        var settle = Assert.Single(rig.Settles);
        Assert.True(stop < settle && settle <= resume, $"stop at {stop}, wait at {settle}, resume at {resume}");
    }

    // A list that cannot be read is "cannot tell" (Global Constraints): a click resumes nothing on it. A resume that
    // fails says so in the task's thread with Claude's words, as the keeper's own failed resume does.
    [Fact]
    public async Task Resuming_now_on_an_unreadable_list_or_a_failed_resume_says_why()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, _) = rig.Dead("Dead one");
        rig.Begin();
        rig.RunTo(Seconds(1));
        var session = rig.Task(taskId).Sessions.Single();

        rig.Cli.Agents = () => Result.Failure<string>("Could not run claude: not found.");
        var unreadable = rig.Sessions!.ResumeNow(taskId, session);
        rig.Run(Seconds(1));
        Assert.True(unreadable.IsCompleted);
        Assert.True((await unreadable).IsFailure);
        Assert.Empty(rig.Cli.Resumes);

        rig.Cli.Agents = null;
        rig.Cli.Resume = _ => Result.Failure<string>("Workspace not trusted. Run `claude` in E:\\repos\\Work once and accept the trust prompt, then retry.");
        var failed = rig.Sessions.ResumeNow(taskId, session);
        rig.Run(Seconds(1));
        Assert.True(failed.IsCompleted);
        Assert.Contains("Workspace not trusted", (await failed).Error);
        Assert.Contains(rig.Task(taskId).Comments, c => c.Markdown.Contains("Workspace not trusted"));
    }

    // Task 0bdf74d0: a resume failed (the session's worktree was gone), and Petre clicked again and again. Each click within
    // the grace used to look for the session in the list and say "was resumed, but Claude Code did not list it", five
    // times, though nothing had been resumed. Now a click within the grace of a failed resume hands the failure back and
    // says nothing more; once the grace is over, a click tries again.
    [Fact]
    public async Task Clicks_after_a_failed_resume_say_the_failure_once_and_never_claim_a_resume()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, _) = rig.Dead("Worktree gone");
        rig.Begin();
        rig.RunTo(Seconds(1));
        var session = rig.Task(taskId).Sessions.Single();
        rig.Cli.Resume = _ => Result.Failure<string>("Could not run claude: the folder E:\\gone no longer exists.");

        var first = rig.Sessions!.ResumeNow(taskId, session);
        rig.Run(Seconds(1));
        var again = Enumerable.Range(0, 4).Select(_ =>
        {
            var click = rig.Sessions.ResumeNow(taskId, session);
            rig.Run(Seconds(1));
            return click;
        }).ToList();
        rig.Run(Seconds(15));

        Assert.True(first.IsCompleted && again.All(click => click.IsCompleted));
        Assert.All(await Task.WhenAll(again), answer => Assert.Contains("no longer exists", answer.Error));
        Assert.Single(rig.Cli.Resumes);
        Assert.Single(rig.Task(taskId).Comments, c => c.Markdown.StartsWith("Could not resume", StringComparison.Ordinal));
        Assert.DoesNotContain(rig.Task(taskId).Comments, c => c.Markdown.Contains("did not list it"));

        // Past the grace, a click is a new try.
        rig.Run(SessionKeeper.Grace);
        var later = rig.Sessions.ResumeNow(taskId, session);
        rig.Run(Seconds(1));
        Assert.True(later.IsCompleted);
        Assert.Equal(2, rig.Cli.Resumes.Count);
    }

    // Clicks that come while a woken session is looked for in the list share that one look: however many there are, the
    // thread gets one "did not list it", not one per click.
    [Fact]
    public async Task Clicks_while_a_resumed_session_is_looked_for_share_one_look()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, _) = rig.Dead("Slow to list");
        rig.Cli.ListedAfter = Seconds(120);
        rig.Begin();
        rig.RunTo(Seconds(1));
        var session = rig.Task(taskId).Sessions.Single();

        var clicks = Enumerable.Range(0, 4).Select(_ =>
        {
            var click = rig.Sessions!.ResumeNow(taskId, session);
            rig.Run(Seconds(1));
            return click;
        }).ToList();
        rig.Run(Seconds(20));

        Assert.True(clicks.All(click => click.IsCompleted));
        Assert.All(await Task.WhenAll(clicks), answer => Assert.True(answer.IsFailure));
        Assert.Single(rig.Cli.Resumes);
        Assert.Single(rig.Task(taskId).Comments, c => c.Markdown.Contains("did not list it"));
    }

    // --- starting --------------------------------------------------------------------------------

    // Spec, "Starting a session from a task": `claude --bg "<first message>"` in the folder, the short id read from its
    // output, then the full id found in the list, and the task joined by ClaudeSessions itself. A background session's
    // hooks may come late (Task 1 note), so the join must not wait for them. The session is not adopted as a second task.
    [Fact]
    public async Task Start_runs_claude_bg_with_the_first_message_in_the_folder_and_joins_the_task_itself()
    {
        using var rig = new Rig();
        const string fullId = "6785e6b5-0d8f-4a51-9a3e-1c2b3d4e5f60";
        var note = rig.Tasks.AddNote("Fix the login page", Maybe<Guid>.None).Value;
        rig.Cli.Start = (_, folder) =>
        {
            // The daemon lists the new session a few seconds later.
            rig.Clock.Schedule(Seconds(3), () => rig.Cli.Listed.Add(new Row(fullId, folder ?? "", "Fix the login page")));
            return Result.Success("backgrounded · 6785e6b5 · Fix the login page");
        };
        var sessions = rig.Begin();

        var started = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(30));

        Assert.True(started.IsCompleted);
        Assert.Equal(fullId, (await started).Value);
        // Task e52e33cb: the start names its model, opus while the setting is unset. Task 3ed1c569: and the session after
        // its task.
        var start = Assert.Single(rig.Cli.Calls, c => c.Arguments is ["--bg", "--model", ..]);
        Assert.Equal(["--bg", "--model", "opus", "--autocompact", ClaudeStart.AutoCompactWindow, "--settings", ClaudeStart.TaskSettings, ClaudeStart.BypassInCycle, "--name=" + note.Title, ClaudeStart.FirstMessage(note)],
            start.Arguments);
        Assert.Equal(@"E:\repos\Work", start.Folder);
        var joined = rig.Task(note.Id).Sessions.Single();
        Assert.Equal((fullId, @"E:\repos\Work"), (joined.Id, joined.Folder));
        Assert.Single(rig.Tasks.Board.Tasks);
    }

    // Task 99dd709f: on a machine that never accepted the bypass disclaimer, Claude Code refuses a start carrying
    // ClaudeStart.BypassInCycle with exit code 1. The start is tried once more without the flag, and the session joins.
    [Fact]
    public async Task Start_refused_for_the_bypass_disclaimer_is_tried_again_without_the_bypass_flag()
    {
        using var rig = new Rig();
        const string fullId = "7a1b2c3d-0d8f-4a51-9a3e-1c2b3d4e5f60";
        var note = rig.Tasks.AddNote("Fix the login page", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            if (starts++ == 0)
                return Result.Failure<string>("claude exited with code 1.\n--bg with bypassPermissions requires accepting the disclaimer first. "
                    + "Run `claude --dangerously-skip-permissions` once interactively.");
            rig.Clock.Schedule(Seconds(3), () => rig.Cli.Listed.Add(new Row(fullId, folder ?? "", "Fix the login page")));
            return Result.Success("backgrounded · 7a1b2c3d · Fix the login page");
        };
        var sessions = rig.Begin();

        var started = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(30));

        Assert.Equal(fullId, (await started).Value);
        var tries = rig.Cli.Calls.Where(c => c.Arguments is ["--bg", "--model", ..]).ToList();
        Assert.Equal(2, tries.Count);
        Assert.Contains(ClaudeStart.BypassInCycle, tries[0].Arguments);
        Assert.Equal(ClaudeStart.WithoutBypass(tries[0].Arguments), tries[1].Arguments);
        Assert.Equal(fullId, rig.Task(note.Id).Sessions.Single().Id);
    }

    // Task 99dd709f: any other start failure is not tried again.
    [Fact]
    public async Task Start_failing_for_another_reason_is_not_tried_again()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Fix the login page", Maybe<Guid>.None).Value;
        rig.Cli.Start = (_, _) => Result.Failure<string>("claude exited with code 1.\nNot logged in.");
        var sessions = rig.Begin();

        var started = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(30));

        Assert.True((await started).IsFailure);
        Assert.Single(rig.Cli.Calls, c => c.Arguments is ["--bg", "--model", ..]);
    }

    // Task e52e33cb: the setting names the model of every start, and a model given for one start wins over it.
    [Fact]
    public void Start_names_the_model_from_the_setting_unless_one_is_given()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Fix the login page", Maybe<Guid>.None).Value;
        // A second task: two starts of ONE task in flight together launch once since task ef2b68c9.
        var other = rig.Tasks.AddNote("Fix the signup page", Maybe<Guid>.None).Value;
        rig.Cli.Start = (_, _) => Result.Failure<string>("not the point of this test");
        var sessions = rig.Begin();
        Assert.True(rig.Manager.SetClaudeTaskModel("sonnet").IsSuccess);

        sessions.Start(note, @"E:\repos\Work");
        sessions.Start(other, @"E:\repos\Work", "fable");
        rig.RunTo(Seconds(30));

        Assert.Equal(
            ["sonnet", "fable"],
            rig.Cli.Calls.Where(c => c.Arguments is ["--bg", "--model", ..]).Select(c => c.Arguments[2]));
    }

    // An untrusted folder: `claude --bg` exits 1 with its reason on stderr, and that reason is what Start returns.
    [Fact]
    public async Task Start_in_an_untrusted_folder_fails_with_Claude_s_message()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Fix the login page", Maybe<Guid>.None).Value;
        rig.Cli.Start = (_, _) => Result.Failure<string>(
            "claude exited with code 1.\nWorkspace not trusted. Run `claude` in E:\\repos\\New once and accept the trust prompt, then retry.");
        var sessions = rig.Begin();

        var started = sessions.Start(note, @"E:\repos\New");
        rig.RunTo(Seconds(30));

        Assert.True(started.IsCompleted);
        var result = await started;
        Assert.True(result.IsFailure);
        Assert.Contains("Workspace not trusted", result.Error);
        Assert.Empty(rig.Task(note.Id).Sessions);
    }
    // The manager session lives in its own folder and is started, resumed and stopped only by Petre's click. The keeper
    // must not take it for a stranger and adopt it as a task after the two minutes. A positive control runs beside it
    // (final review, item 8): the same row in another folder, heard from the same way, IS adopted in the same run, so the
    // test cannot pass because nothing was ever adopted.
    [Fact]
    public void Manager_session_is_never_adopted()
    {
        using var rig = new Rig { ManagerFolder = @"E:\state\manager" };
        var managerId = Guid.NewGuid().ToString();
        var strangerId = Guid.NewGuid().ToString();
        rig.Cli.Listed.Add(new Row(managerId, @"E:\state\manager", "Deskbar manager"));
        rig.Cli.Listed.Add(new Row(strangerId, @"E:\repos\elsewhere", "Deskbar manager"));
        rig.Tasks.HeardAttended(managerId);
        rig.Tasks.HeardAttended(strangerId);
        rig.Begin();

        rig.RunTo(Seconds(240));

        Assert.DoesNotContain(rig.Tasks.Board.Tasks, t => t.Sessions.Any(s => s.Id == managerId));
        Assert.Contains(rig.Tasks.Board.Tasks, t => t.Sessions.Any(s => s.Id == strangerId));
    }

    // Were the manager's session ever attached to a Done task, the done sweep would stop it; it is Petre's to stop.
    [Fact]
    public void Manager_session_is_never_stopped()
    {
        using var rig = new Rig { ManagerFolder = @"E:\state\manager" };
        var (taskId, _) = rig.Running("Finished work", @"E:\state\manager");
        Assert.True(rig.Tasks.SetStatus(taskId, TaskStatus.Done).IsSuccess);
        rig.Begin();

        rig.RunTo(SessionKeeper.StopAfter + Seconds(60));

        Assert.Empty(rig.Cli.Stops);
    }

    // --- stopping finished sessions (task 87f899ad) ----------------------------------------------------------------

    // Petre: "i want to not have a stagnant session". A Done task's background session is stopped once it has been idle
    // for a minute of reads, with its short id, and the thread says so. The keeper never wakes it again on its own.
    [Fact]
    public void A_done_tasks_idle_session_is_stopped_after_a_minute_and_the_thread_says_so()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("Finished work");
        Assert.True(rig.Tasks.SetStatus(taskId, TaskStatus.Done).IsSuccess);
        rig.Begin();

        rig.RunTo(Seconds(45));
        Assert.Empty(rig.Cli.Stops);

        rig.RunTo(SessionKeeper.StopAfter);
        var stop = Assert.Single(rig.Cli.Stops);
        Assert.Equal(["stop", sessionId[..8]], stop.Arguments);
        Assert.Equal(SessionKeeper.StopAfter, rig.Since(stop));
        Assert.Contains(rig.Task(taskId).Comments, c => c.Markdown.StartsWith("Stopped, since the task is finished"));

        // Gone from the list, and the task is Done: nothing resumes it, nothing stops it again.
        rig.RunTo(TimeSpan.FromMinutes(10));
        Assert.Single(rig.Cli.Stops);
        Assert.Empty(rig.Cli.Resumes);
        Assert.Equal(TaskStatus.Done, rig.Task(taskId).Status);
    }

    // A recurring task between runs (task 0b78269e, spec docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, "A run
    // ends"): its finished run's session is stopped like a Done task's, but the thread gets no line for it, since an
    // hourly job would add one an hour. The stop is traced. A plain Done task's stop still says so in its thread.
    [Fact]
    public void A_stop_between_runs_is_traced_but_not_said_in_the_thread()
    {
        using var rig = new Rig();
        var (recurring, recurringSession) = rig.Running("Hourly check");
        Assert.True(rig.Tasks.SetRepeat(recurring, new TaskRepeat(TaskRepeats.Parse("every 1h").Value, TaskRepeat.DefaultModel, @"E:\repos\Work")).IsSuccess);
        Assert.True(rig.Tasks.SetStatus(recurring, TaskStatus.Backlog).IsSuccess);
        Assert.True(rig.Task(recurring).IsBetweenRuns);
        var (done, doneSession) = rig.Running("Finished work");
        Assert.True(rig.Tasks.SetStatus(done, TaskStatus.Done).IsSuccess);
        rig.Begin();

        rig.RunTo(SessionKeeper.StopAfter);

        Assert.Equal(new[] { $"stop {doneSession[..8]}", $"stop {recurringSession[..8]}" }.Order(),
            rig.Cli.Stops.Select(stop => string.Join(" ", stop.Arguments)).Order());
        Assert.Contains(rig.Traces, t => t.Contains(recurringSession) && t.Contains("between runs"));
        Assert.DoesNotContain(rig.Task(recurring).Comments, c => c.ByDeskbar);
        Assert.Contains(rig.Task(done).Comments, c => c.Markdown.StartsWith("Stopped, since the task is finished"));
    }

    // "only those that have been finished": a session waiting on Petre, or working on any open task, is left running.
    [Theory]
    [InlineData(TaskStatus.Backlog)]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.WaitingOnYou)]
    public void An_open_tasks_idle_session_is_never_stopped(TaskStatus status)
    {
        using var rig = new Rig();
        var (taskId, _) = rig.Running("Still open");
        if (status != TaskStatus.InProgress) Assert.True(rig.Tasks.SetStatus(taskId, status).IsSuccess);
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(10));

        Assert.Empty(rig.Cli.Stops);
    }

    // The minute counts from the last read that saw it busy: a session that said `task done` is still finishing its turn.
    [Fact]
    public void A_busy_session_is_stopped_a_minute_after_it_goes_idle()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("Wrapping up");
        Assert.True(rig.Tasks.SetStatus(taskId, TaskStatus.Done).IsSuccess);
        rig.Cli.Busy.Add(sessionId);
        rig.Begin();

        rig.RunTo(Seconds(90));
        Assert.Empty(rig.Cli.Stops);

        // Idle from the read at 105 s on: stopped by the read a minute after that.
        rig.Clock.Schedule(Seconds(10), () => rig.Cli.Busy.Remove(sessionId));
        rig.RunTo(Seconds(150));
        Assert.Empty(rig.Cli.Stops);
        rig.RunTo(Seconds(165));
        Assert.Equal(Seconds(165), rig.Since(Assert.Single(rig.Cli.Stops)));
    }

    // A window Deskbar attached to the session (Petre reading the answer of a Done task he opened) keeps it running;
    // the first read after the window closes stops it.
    [Fact]
    public void A_session_with_a_window_open_is_stopped_once_the_window_closes()
    {
        using var rig = new Rig();
        var (taskId, _) = rig.Running("Being read");
        Assert.True(rig.Tasks.SetStatus(taskId, TaskStatus.Done).IsSuccess);
        var open = true;
        rig.WindowOpen = task => open && task.Id == taskId;
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(5));
        Assert.Empty(rig.Cli.Stops);

        open = false;
        rig.RunTo(TimeSpan.FromMinutes(5) + Seconds(15));
        Assert.Single(rig.Cli.Stops);
    }

    // A stop that fails leaves the session listed. It is traced, and sent again only after ten minutes, not every poll.
    [Fact]
    public void A_failed_stop_is_retried_after_ten_minutes_not_every_poll()
    {
        using var rig = new Rig();
        var (taskId, _) = rig.Running("Stubborn");
        Assert.True(rig.Tasks.SetStatus(taskId, TaskStatus.Done).IsSuccess);
        rig.Cli.Stop = _ => Result.Failure<string>("claude exited with code 1.");
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(10));
        Assert.Single(rig.Cli.Stops);
        Assert.Contains(rig.Traces, t => t.Contains("failed"));
        Assert.DoesNotContain(rig.Task(taskId).Comments, c => c.Markdown.StartsWith("Stopped, since the task is finished"));

        rig.RunTo(TimeSpan.FromMinutes(11) + Seconds(15));
        Assert.Equal(2, rig.Cli.Stops.Count);

        // Deskbar task 63f7757d: a row with a process is never given up on, since it holds memory; the retries go on.
        rig.RunTo(TimeSpan.FromMinutes(22));
        Assert.Equal(3, rig.Cli.Stops.Count);
        Assert.DoesNotContain(rig.Traces, t => t.Contains("gave up stopping"));
    }

    // Deskbar task 63f7757d, seen 2026-11-29 to 2026-12-06: `claude stop` answered "stopped" with exit 0 for a session
    // `claude agents` went on listing as working with no process (a scheduled wakeup left in flight in the daemon's
    // record). Every retry looked like a success, and the finished task got "Stopped, since the task is finished" every
    // ten minutes. Now the thread says it once, the stop is tried twice, and then the row is left alone with one trace line.
    // Resumed in place (the same session id, now with a process), it is a new session to stop: its record is gone, so
    // once its task is finished again it is stopped and said again.
    [Fact]
    public void A_ghost_row_the_stop_leaves_listed_is_said_once_given_up_after_two_and_stopped_again_once_resumed()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("Ghost");
        rig.Cli.Listed.RemoveAll(row => row.SessionId == sessionId);
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "Ghost", Process: false));
        Assert.True(rig.Tasks.SetStatus(taskId, TaskStatus.Done).IsSuccess);
        rig.Cli.Stop = shortId => Result.Success($"stopped {shortId}");
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(2));
        Assert.Single(rig.Cli.Stops);
        Assert.Single(rig.Task(taskId).Comments, c => c.Markdown.StartsWith("Stopped, since the task is finished"));

        rig.RunTo(TimeSpan.FromMinutes(12));
        Assert.Equal(2, rig.Cli.Stops.Count);
        Assert.Contains(rig.Traces, t => t.Contains(sessionId) && t.Contains("(stop 2)"));

        rig.RunTo(TimeSpan.FromHours(2));
        Assert.Equal(2, rig.Cli.Stops.Count);
        Assert.Single(rig.Task(taskId).Comments, c => c.Markdown.StartsWith("Stopped, since the task is finished"));
        Assert.Single(rig.Traces, t => t.Contains($"gave up stopping {sessionId}"));

        // Resumed in place: the same row now has a process. Still finished and idle, it is stopped and said once more.
        rig.Cli.Listed.RemoveAll(row => row.SessionId == sessionId);
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "Ghost"));
        rig.RunTo(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(5));
        Assert.Equal(3, rig.Cli.Stops.Count);
        Assert.Equal(2, rig.Task(taskId).Comments.Count(c => c.Markdown.StartsWith("Stopped, since the task is finished")));
    }

    // TASK daeaa26c, session 152ba85d: its turn died on the weekly limit and it stayed listed, idle, in the background,
    // "live" on the board, until Petre opened its window hours after the reset. Now the thread and the status line say it
    // stopped, and once the limit has reset it is stopped (a bare resume of a listed session starts a copy) and resumed
    // with the continue message.
    [Fact]
    public void A_listed_session_stopped_on_the_usage_limit_is_shown_stopped_and_restarted_after_the_reset()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("limits");
        var resetsAt = Origin + TimeSpan.FromHours(1);
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            """{"type":"user","message":{"role":"user","content":"start"}}""",
            "{\"type\":\"assistant\",\"timestamp\":\"" + (Origin - TimeSpan.FromMinutes(10)).ToString("O") + "\",\"isApiErrorMessage\":true,\"apiError\":\"usage_limit_reached\",\"apiErrorParams\":{\"rate_limit_info\":{\"resetsAt\":"
                + resetsAt.ToUnixTimeSeconds() + "}},\"message\":{\"role\":\"assistant\",\"stop_reason\":\"stop_sequence\",\"content\":[{\"type\":\"text\",\"text\":\"You've hit your weekly limit\"}]}}",
        ]);
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(30));
        Assert.Empty(rig.Cli.Stops);
        Assert.Empty(rig.Cli.Resumes);
        Assert.StartsWith("Stopped on the usage limit until ", rig.Task(taskId).StatusLine);
        Assert.Single(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown.StartsWith("Stopped on the usage limit. Deskbar resumes it", StringComparison.Ordinal));

        rig.RunTo(TimeSpan.FromHours(1) + SessionKeeper.LimitMargin + TimeSpan.FromMinutes(1));
        Assert.Equal(["stop", sessionId[..8]], Assert.Single(rig.Cli.Stops).Arguments);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(["--bg", "--resume", sessionId, SessionKeeper.Continue(taskId, afterLimit: true)], resume.Arguments);
        Assert.Contains(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown.StartsWith("Resumed, since the usage limit", StringComparison.Ordinal));
    }

    // A session stopped on a usage limit, its transcript ending on the limit's error with this reset moment. The error
    // carries its timestamp (an hour before the reset), as Claude Code writes it: without one the keeper cannot tell a
    // wake already made since the error, and wakes again after every grace.
    static void LimitedTranscript(Rig rig, string sessionId, DateTimeOffset resetsAt)
    {
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            """{"type":"user","message":{"role":"user","content":"start"}}""",
            "{\"type\":\"assistant\",\"timestamp\":\"" + (resetsAt - TimeSpan.FromHours(1)).ToString("O")
                + "\",\"isApiErrorMessage\":true,\"apiErrorParams\":{\"rate_limit_info\":{\"resetsAt\":"
                + resetsAt.ToUnixTimeSeconds() + "}},\"message\":{\"role\":\"assistant\",\"stop_reason\":\"stop_sequence\"}}",
        ]);
    }

    // TASK a7604100, 2026-11-29: the PC was off over the 04:10 reset and came on at 10:00. On Deskbar's first poll every
    // limit-stopped session was past its reset, so the A4 hold (reset still ahead) no longer covered it, and its task had
    // been quiet for nine hours: the stalled ask went out at once and woke three sessions itself, ahead of the keeper, outside
    // the cap, and asking what they waited on instead of saying the limit was over. A session the keeper still owes a
    // wake is held: no ask, and the keeper's resume with the limit's continue message is what wakes it.
    [Fact]
    public void A_session_past_its_limit_reset_when_Deskbar_starts_is_woken_by_the_keeper_not_asked_why_it_is_quiet()
    {
        using var rig = new Rig();
        // Listed, idle, in the background, as Claude Code's daemon listed them that morning. (An unlisted session would not
        // show the bug: the first poll marks it ended, which counts as news on the task and restarts its quiet clock.)
        var (taskId, sessionId) = rig.Running("limits");
        LimitedTranscript(rig, sessionId, Origin + TimeSpan.FromHours(3));
        // Nine hours with the PC off: the reset is six hours behind, and the task has been quiet all that time.
        rig.Run(TimeSpan.FromHours(9));
        var asked = new List<Guid>();
        using var asking = rig.Tasks.StalledNudges.Subscribe(asked.Add);
        rig.Begin();

        rig.RunTo(Settle + ClaudeSessions.Poll + SessionKeeper.Spacing + Seconds(1));
        Assert.Empty(asked);
        // A listed session is stopped first (a bare resume of a listed one starts a copy), then resumed.
        Assert.Single(rig.Cli.Stops);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(["--bg", "--resume", sessionId, SessionKeeper.Continue(taskId, afterLimit: true)], resume.Arguments);
    }

    // TASK baf83d68, 2026-11-30: the same race without a usage limit. Every claude process was killed at 23:15 the night
    // before, Deskbar was off from 02:29 and came back at 09:54. The killed sessions were no longer listed and the run
    // before had already marked them ended, so the first poll brought no news to restart their tasks' quiet clocks:
    // seventeen seconds into the run the stalled rule found them quiet for seven hours and, the pace holding the slots,
    // handed three of them to Petre under "Went quiet". Two minutes later the keeper queued their resumes, too late. A
    // session the keeper will wake is owed that wake while its Settle runs: no ask, no hand-back.
    [Fact]
    public void A_killed_session_ended_before_Deskbar_starts_is_left_to_the_keeper_not_asked()
    {
        using var rig = new Rig();
        // Cut off mid-turn by the kill, unlisted, and marked ended by the run before.
        var (taskId, sessionId) = rig.Dead("killed mid-turn", cutOff: true);
        rig.Tasks.SessionEnded(sessionId);
        rig.Run(TimeSpan.FromHours(7));
        var asked = new List<Guid>();
        using var asking = rig.Tasks.StalledNudges.Subscribe(asked.Add);
        rig.Begin();

        rig.RunTo(Settle - ClaudeSessions.Poll);
        Assert.Empty(asked);
        Assert.NotEqual(TaskStatus.WaitingOnYou, rig.Task(taskId).Status);

        rig.RunTo(Settle + ClaudeSessions.Poll + SessionKeeper.Spacing + Seconds(1));
        Assert.Empty(asked);
        Assert.NotEmpty(rig.Cli.Resumes);
    }

    // Review of task a7604100's branch: the hold above is only for a session the keeper WILL wake. A task whose older
    // session is still listed while its latest one stopped on the limit gets no step from the keeper (it skips any task
    // with a listed session), so holding it would keep it from ever being asked or handed back. It is asked as before.
    [Fact]
    public void A_limited_latest_session_beside_a_listed_older_one_is_still_asked_once_its_task_is_quiet()
    {
        using var rig = new Rig();
        var (taskId, _) = rig.Running("two sessions");
        var latest = Guid.NewGuid().ToString();
        Assert.True(rig.Tasks.Join(taskId, rig.Tasks.NewSession(latest, @"E:\repos\Work")).IsSuccess);
        LimitedTranscript(rig, latest, Origin + TimeSpan.FromHours(3));
        rig.Run(TimeSpan.FromHours(9));
        var asked = new List<Guid>();
        using var asking = rig.Tasks.StalledNudges.Subscribe(asked.Add);
        rig.Begin();

        rig.RunTo(StalledTasks.After + ClaudeSessions.Poll + Seconds(1));
        Assert.Contains(taskId, asked);
        Assert.Empty(rig.Cli.Resumes);
    }

    // With the window of Deskbar's on the task in front, Petre is in it and may be typing: `claude stop` would close it
    // under his hands, so the restart waits until he has left it (task 2eeb5589).
    [Fact]
    public void A_limited_session_whose_window_is_in_front_is_not_restarted_until_it_is_left()
    {
        using var rig = new Rig();
        var (_, sessionId) = rig.Running("limits");
        LimitedTranscript(rig, sessionId, Origin - TimeSpan.FromHours(1));
        var inFront = true;
        rig.WindowOpen = _ => true;
        rig.WindowInFront = _ => inFront;
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(5));
        Assert.Empty(rig.Cli.Stops);
        Assert.Empty(rig.Cli.Resumes);

        inFront = false;
        rig.RunTo(TimeSpan.FromMinutes(5) + ClaudeSessions.Poll + SessionKeeper.Spacing + Seconds(1));
        Assert.Single(rig.Cli.Stops);
        Assert.Single(rig.Cli.Resumes);
    }

    // TASK 2eeb5589, session 1e34bf27: the five-hour limit stopped it with its Deskbar window open behind other windows,
    // and it waited 17 minutes past the reset for Petre to notice. Now it is restarted at the reset like any other, and
    // the window the stop closed is opened again once the woken session is listed and the old window has gone.
    [Fact]
    public void A_limited_session_with_its_window_open_is_restarted_and_its_window_opened_again()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("limits");
        LimitedTranscript(rig, sessionId, Origin + TimeSpan.FromMinutes(30));
        var windowOpen = true;
        rig.WindowOpen = _ => windowOpen;
        // `claude stop` closes the attached window (measured 2026-11-25), a moment later than the stop answers.
        rig.Cli.Stop = shortId =>
        {
            rig.Cli.Listed.RemoveAll(row => row.SessionId.StartsWith(shortId, StringComparison.Ordinal));
            rig.Clock.Schedule(Seconds(20), () => windowOpen = false);
            return Result.Success($"stopped {shortId}");
        };
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(10));
        Assert.Single(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown.StartsWith("Stopped on the usage limit. Deskbar resumes it", StringComparison.Ordinal)
            && c.Markdown.EndsWith("and opens its window again.", StringComparison.Ordinal));

        rig.RunTo(TimeSpan.FromMinutes(30) + SessionKeeper.LimitMargin + TimeSpan.FromMinutes(1));
        Assert.Single(rig.Cli.Stops);
        Assert.Equal(["--bg", "--resume", sessionId, SessionKeeper.Continue(taskId, afterLimit: true)], Assert.Single(rig.Cli.Resumes).Arguments);
        var reopened = Assert.Single(rig.Reopened);
        Assert.Equal((taskId, sessionId), (reopened.TaskId, reopened.SessionId));
        // Not while the old window was still closing: it would only have been brought forward, and then closed.
        Assert.True(reopened.At >= rig.Cli.Stops[0].At + Seconds(20));

        rig.RunTo(TimeSpan.FromMinutes(40));
        Assert.Single(rig.Reopened);
    }

    // A restart of a session with no window open opens none.
    [Fact]
    public void A_limited_session_without_a_window_gets_none_after_its_restart()
    {
        using var rig = new Rig();
        var (_, sessionId) = rig.Running("limits");
        LimitedTranscript(rig, sessionId, Origin - TimeSpan.FromHours(1));
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(5));

        Assert.Single(rig.Cli.Resumes);
        Assert.Empty(rig.Reopened);
    }

    // TASK e948b383, 2026-11-28: the five-hour limit stopped sessions at 07:25 with "resets 14:10", Petre had it lifted at
    // about 07:28, and another session's transcript said so with a release note. The stopped session waited for 14:10.
    // Now any transcript's proof that the API answers again, newer than the stop, wakes it at the next poll.
    [Fact]
    public void A_limit_lifted_early_wakes_the_stopped_session_before_its_reset()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("limits");
        // Stopped ten minutes ago (LimitedTranscript puts the error an hour before the reset), reset in fifty.
        LimitedTranscript(rig, sessionId, Origin + TimeSpan.FromMinutes(50));
        // A release confirmed by the reply after it (A1 of the limit-resume fix).
        OtherTranscript(rig, Release(Origin - TimeSpan.FromMinutes(5)), Reply(Origin - TimeSpan.FromMinutes(5) + Seconds(4)));
        rig.Begin();

        rig.RunTo(ClaudeSessions.Poll + SessionKeeper.Spacing + Seconds(1));

        Assert.Equal(["stop", sessionId[..8]], Assert.Single(rig.Cli.Stops).Arguments);
        Assert.Equal(["--bg", "--resume", sessionId, SessionKeeper.Continue(taskId, afterLimit: true)], Assert.Single(rig.Cli.Resumes).Arguments);
        Assert.Contains(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown.StartsWith("Resumed, since the usage limit", StringComparison.Ordinal));
    }

    // Proof from before the stop is an earlier limit's story: it wakes nothing.
    [Fact]
    public void Proof_older_than_the_stop_does_not_wake_it()
    {
        using var rig = new Rig();
        var (_, sessionId) = rig.Running("limits");
        LimitedTranscript(rig, sessionId, Origin + TimeSpan.FromMinutes(50));
        OtherTranscript(rig, Release(Origin - TimeSpan.FromMinutes(20)), Reply(Origin - TimeSpan.FromMinutes(20) + Seconds(4)));
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(5));

        Assert.Empty(rig.Cli.Stops);
        Assert.Empty(rig.Cli.Resumes);
    }

    // Session 2c94ab8f, 2026-11-28: warned by Claude Code's wrap_up note, it finished its turn and stopped, with no API
    // error for the keeper to see. Its waiter is alive, so once the limit is over it is told to carry on through the
    // watch's quiet road, once, and the thread says so.
    [Fact]
    public void A_session_that_stopped_on_a_wrap_up_note_is_told_to_carry_on_once_the_limit_is_lifted()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("limits");
        var nudges = new List<WatchNudge>();
        using var watching = rig.Tasks.WatchNudges.Subscribe(nudges.Add);
        var stoppedAt = Origin - TimeSpan.FromMinutes(10);
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            """{"type":"user","message":{"role":"user","content":"start"}}""",
            "{\"type\":\"user\",\"isMeta\":true,\"usageLimitNote\":\"wrap_up\",\"timestamp\":\"" + stoppedAt.ToString("O") + "\",\"message\":{\"role\":\"user\",\"content\":\"[Usage limit reached]\"}}",
            "{\"type\":\"assistant\",\"timestamp\":\"" + (stoppedAt + Seconds(16)).ToString("O") + "\",\"message\":{\"model\":\"claude-opus-5-5\",\"role\":\"assistant\",\"stop_reason\":\"end_turn\",\"content\":[{\"type\":\"text\",\"text\":\"Stopped on the usage limit.\"}]}}",
        ]);
        OtherTranscript(rig, Release(Origin - TimeSpan.FromMinutes(5)), Reply(Origin - TimeSpan.FromMinutes(5) + Seconds(4)));
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(5));

        Assert.Equal((taskId, ClaudeSessions.NoteStopNudge), (Assert.Single(nudges).TaskId, nudges[0].Text));
        Assert.Single(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown.StartsWith("The usage limit it stopped on is over", StringComparison.Ordinal));
        Assert.Empty(rig.Cli.Stops);
        Assert.Empty(rig.Cli.Resumes);
    }

    // Petre: "deskbar should basically poll if there's still a limit and resume if not". With every session stopped no
    // transcript can prove the limit gone, so Deskbar asks Claude, every ProbeEvery while a session is stopped, and
    // wakes the stopped session on the first answer.
    [Fact]
    public void The_probe_runs_while_a_session_is_stopped_and_its_answer_wakes_it()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("limits");
        LimitedTranscript(rig, sessionId, Origin + TimeSpan.FromMinutes(50));
        rig.Begin();

        rig.RunTo(UsageLimitProbe.ProbeEvery + TimeSpan.FromMinutes(1));
        Assert.Equal(2, rig.Cli.Probes.Count);
        // Run under a session id of its own, chosen before it runs (UsageLimitProbe, "ITS OWN SESSION ID"), new each time.
        Assert.Equal(UsageLimitProbe.Arguments(rig.Cli.Probes[0].Arguments[5]), rig.Cli.Probes[0].Arguments);
        Assert.NotEqual(rig.Cli.Probes[0].Arguments[5], rig.Cli.Probes[1].Arguments[5]);
        Assert.Empty(rig.Cli.Resumes);

        rig.Cli.Probe = () => Result.Success("""{"type":"result","subtype":"success","is_error":false,"result":"OK"}""");
        rig.RunTo(2 * UsageLimitProbe.ProbeEvery + TimeSpan.FromMinutes(1));

        Assert.Equal(3, rig.Cli.Probes.Count);
        Assert.Equal(["stop", sessionId[..8]], Assert.Single(rig.Cli.Stops).Arguments);
        Assert.Equal(["--bg", "--resume", sessionId, SessionKeeper.Continue(taskId, afterLimit: true)], Assert.Single(rig.Cli.Resumes).Arguments);
    }

    // Second review, finding A: should the probe be wrong about the stopped session's limit (one Haiku does not share), it
    // would answer every five minutes and restart the session every time until the reset. The session hitting the SAME
    // limit again after a wake on a proof marks that limit as one proofs do not lift: no more probes, no more restarts.
    [Fact]
    public void A_session_that_hits_the_same_limit_after_a_wake_on_a_proof_waits_for_its_reset()
    {
        using var rig = new Rig();
        var (_, sessionId) = rig.Running("limits");
        var resetsAt = Origin + TimeSpan.FromHours(3);
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        void HitLimitAt(DateTimeOffset at) => File.WriteAllLines(path,
        [
            """{"type":"user","message":{"role":"user","content":"start"}}""",
            "{\"type\":\"assistant\",\"timestamp\":\"" + at.ToString("O") + "\",\"isApiErrorMessage\":true,\"apiErrorParams\":{\"rate_limit_info\":{\"resetsAt\":"
                + resetsAt.ToUnixTimeSeconds() + "}},\"message\":{\"role\":\"assistant\",\"stop_reason\":\"stop_sequence\"}}",
        ]);
        HitLimitAt(Origin - TimeSpan.FromMinutes(10));
        rig.Cli.Probe = () => Result.Success("""{"type":"result","subtype":"success","is_error":false,"result":"OK"}""");
        // The woken session hits the same limit again a little after its resume.
        rig.Cli.Resume = id =>
        {
            rig.Clock.Schedule(TimeSpan.FromSeconds(20), () => HitLimitAt(rig.Clock.Now));
            return Result.Success($"backgrounded · {id[..8]} · resumed");
        };
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(2));
        Assert.Single(rig.Cli.Resumes);
        var probes = rig.Cli.Probes.Count;

        rig.RunTo(TimeSpan.FromMinutes(40));

        Assert.Single(rig.Cli.Resumes);
        Assert.Equal(probes, rig.Cli.Probes.Count);
    }

    // Session a8c3dd64, 2026-11-28: its turn died on the limit naming 14:10, Deskbar's asks woke it and its replies went
    // through, yet it kept saying it waited for 14:10. Its own replies prove the limit gone, so it is told to carry on,
    // once, with no probe or transcript scan needed.
    [Fact]
    public void A_session_holding_itself_on_a_limit_its_replies_prove_gone_is_told_to_carry_on()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("limits");
        var nudges = new List<WatchNudge>();
        using var watching = rig.Tasks.WatchNudges.Subscribe(nudges.Add);
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            """{"type":"user","message":{"role":"user","content":"start"}}""",
            "{\"type\":\"assistant\",\"timestamp\":\"" + (Origin - TimeSpan.FromMinutes(60)).ToString("O") + "\",\"isApiErrorMessage\":true,\"apiErrorParams\":{\"rate_limit_info\":{\"resetsAt\":"
                + (Origin + TimeSpan.FromHours(5)).ToUnixTimeSeconds() + "}},\"message\":{\"role\":\"assistant\",\"stop_reason\":\"stop_sequence\"}}",
            """{"type":"user","message":{"role":"user","content":"Deskbar: no session has worked on your task"}}""",
            "{\"type\":\"assistant\",\"timestamp\":\"" + (Origin - TimeSpan.FromMinutes(5)).ToString("O") + "\",\"message\":{\"model\":\"claude-opus-5-5\",\"role\":\"assistant\",\"stop_reason\":\"end_turn\",\"content\":[{\"type\":\"text\",\"text\":\"Waiting for the usage limit to lift at 14:10.\"}]}}",
        ]);
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(5));

        Assert.Equal((taskId, ClaudeSessions.HeldNudge), (Assert.Single(nudges).TaskId, nudges[0].Text));
        Assert.Single(rig.Task(taskId).Comments, c => c.ByDeskbar && c.Markdown.StartsWith("It was waiting for the usage limit to reset", StringComparison.Ordinal));
        Assert.Empty(rig.Cli.Resumes);
        // Only the usage meter's reading at start (UsageMeter.Due): the replies proved the limit gone, so none for it.
        Assert.Single(rig.Cli.Probes);
    }

    // Second review, finding 2: after a Deskbar restart the session that was told already is not told again, though its
    // answer to the nudge is one more reply after the error and its reset is still ahead.
    [Fact]
    public void A_session_already_told_the_limit_is_over_is_not_told_again()
    {
        using var rig = new Rig();
        var (_, sessionId) = rig.Running("limits");
        var nudges = new List<WatchNudge>();
        using var watching = rig.Tasks.WatchNudges.Subscribe(nudges.Add);
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path,
        [
            "{\"type\":\"assistant\",\"timestamp\":\"" + (Origin - TimeSpan.FromMinutes(60)).ToString("O") + "\",\"isApiErrorMessage\":true,\"apiErrorParams\":{\"rate_limit_info\":{\"resetsAt\":"
                + (Origin + TimeSpan.FromHours(5)).ToUnixTimeSeconds() + "}},\"message\":{\"role\":\"assistant\",\"stop_reason\":\"stop_sequence\"}}",
            "{\"type\":\"user\",\"message\":{\"role\":\"user\",\"content\":\"Deskbar's watch, about your task: " + ClaudeSessions.HeldNudge + "\"}}",
            "{\"type\":\"assistant\",\"timestamp\":\"" + (Origin - TimeSpan.FromMinutes(5)).ToString("O") + "\",\"message\":{\"model\":\"claude-opus-5-5\",\"role\":\"assistant\",\"stop_reason\":\"end_turn\",\"content\":[{\"type\":\"text\",\"text\":\"Carrying on; the usage limit is over.\"}]}}",
        ]);
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(5));

        Assert.Empty(nudges);
    }

    // A3 of the limit-resume fix, 2026-11-28: a wrong proof woke 132 stopped sessions into a limit that still held. Now a
    // wake on a proof goes to ONE session, the canary; the others wait until its transcript shows a real reply written
    // after its wake, and then go.
    [Fact]
    public void A_wake_on_a_proof_goes_to_one_canary_first_and_the_rest_follow_once_it_is_answered()
    {
        using var rig = new Rig();
        var (_, first) = rig.Dead("one");
        var (_, second) = rig.Dead("two");
        LimitedTranscript(rig, first, Origin + TimeSpan.FromMinutes(50));
        LimitedTranscript(rig, second, Origin + TimeSpan.FromMinutes(50));
        rig.Cli.Probe = () => Result.Success("""{"type":"result","subtype":"success","is_error":false,"result":"OK"}""");
        rig.Begin();

        rig.RunTo(Settle + TimeSpan.FromMinutes(3));
        var canary = Assert.Single(rig.Cli.Resumes);
        var canaryId = canary.Arguments[2];
        var other = canaryId == first ? second : first;
        Assert.Contains(rig.Traces, t => t.Contains($"{canaryId} (task") && t.Contains("is the canary"));
        Assert.Single(rig.Traces, t => t.Contains($"wake of {other} on a proof waits for the canary"));

        // The canary's request is answered after its wake: the limit is gone, and the other session goes.
        File.AppendAllLines(ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", canaryId),
            [Reply(canary.At + TimeSpan.FromSeconds(30))]);
        rig.Run(ClaudeSessions.Poll + SessionKeeper.Spacing + Seconds(1));

        Assert.Equal([canaryId, other], rig.Cli.Resumes.Select(r => r.Arguments[2]));
    }

    // B5 of the limit-resume fix: a resume that printed a start's line naming ANOTHER short id started a copy under a new
    // session id. It is claimed for the task, so the poll that lists it joins it there although its hooks never said so.
    [Fact]
    public void A_copy_started_by_a_resume_joins_the_task()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Copied", cutOff: true);
        var copy = "c0ffee00-0000-4000-8000-000000000001";
        rig.Cli.Resume = _ =>
        {
            rig.Cli.Listed.Add(new Row(copy, @"E:\repos\Work", "Continue from where you left off."));
            return Result.Success("backgrounded · c0ffee00 · copied");
        };
        rig.Begin();

        rig.RunTo(Settle + ClaudeSessions.Poll + Seconds(10));

        Assert.Single(rig.Cli.Resumes);
        Assert.Contains(rig.Task(taskId).Sessions, s => s.Id == copy && s.IsLive);
        Assert.Contains(rig.Traces, t => t.Contains($"the resume of {sessionId} started a copy, c0ffee00"));
        // One task, not a second one adopted for the copy.
        Assert.Single(rig.Tasks.Board.Tasks);
    }

    // A resume that printed the session's own short id, or nothing of the kind, claims nothing.
    [Fact]
    public void A_resume_under_the_same_id_claims_nothing()
    {
        using var rig = new Rig();
        var (_, sessionId) = rig.Dead("Same", cutOff: true);
        rig.Begin();

        rig.RunTo(Settle + ClaudeSessions.Poll + Seconds(10));

        Assert.Single(rig.Cli.Resumes);
        Assert.DoesNotContain(rig.Traces, t => t.Contains("started a copy"));
    }

    // C3 and C4 of the limit-resume fix (2026-11-28: 132 resumes in nine minutes used up the five-hour limit in six). With
    // 101 stopped sessions on the board and the cap at 10, the first poll that may resume issues ten and holds the rest;
    // the eleventh goes only once a running session has finished its turn. The hold is traced once, not every poll.
    [Fact]
    public void With_101_stopped_sessions_and_a_cap_of_10_only_10_run_and_the_11th_waits_for_one_to_go_idle()
    {
        using var rig = new Rig();
        Enumerable.Range(1, 101).ToList().ForEach(i => rig.Dead($"Stopped {i}"));
        // A woken session works on its turn: listed busy until the test says it went idle.
        rig.Cli.Resume = id =>
        {
            rig.Cli.Listed.Add(new Row(id, @"E:\repos\Work", "resumed"));
            rig.Cli.Busy.Add(id);
            return Result.Success($"backgrounded · {id[..8]} · resumed");
        };
        rig.Begin();
        Assert.Equal(10, rig.Manager.State.ClaudeMaxSessionsInEffect);

        rig.RunTo(Settle + TimeSpan.FromMinutes(3));
        Assert.Equal(10, rig.Cli.Resumes.Count);
        Assert.Equal(10, rig.Cli.Resumes.Select(r => r.Arguments[2]).Distinct().Count());
        // The trace says how many run as measured, then the cap (task f9b7a6cc): it used to print the cap as the count.
        Assert.Single(rig.Traces, t => t.Contains("91 queued resumes wait, 10 task sessions are running, the cap is 10"));
        // The bar's footer reads the same count (task f9b7a6cc): ten running of a cap of ten.
        Assert.Equal(new ClaudeSlots(10, 10), rig.Sessions!.Slots());

        // One finishes its turn: the next poll lets one more go, and only one; the other ninety stay queued.
        rig.Cli.Busy.Remove(rig.Cli.Resumes[0].Arguments[2]);
        rig.Run(ClaudeSessions.Poll + SessionKeeper.Spacing + Seconds(1));
        Assert.Equal(11, rig.Cli.Resumes.Count);
        rig.Run(TimeSpan.FromMinutes(2));
        Assert.Equal(11, rig.Cli.Resumes.Count);

        // The other ninety are still queued: once every running session has gone idle, the next ten go, and no more.
        rig.Cli.Busy.Clear();
        rig.Run(TimeSpan.FromMinutes(2));
        Assert.Equal(21, rig.Cli.Resumes.Count);
        Assert.Equal(21, rig.Cli.Resumes.Select(r => r.Arguments[2]).Distinct().Count());
        rig.Run(TimeSpan.FromMinutes(2));
        Assert.Equal(21, rig.Cli.Resumes.Count);
    }

    // Task 777a8519 (2026-11-28, 23:10 to 00:10: 34 resumes held behind a cap of 5, nothing on their tasks said why, and
    // one slot was held by a session only waiting on a background job of its own). A resume the cap holds puts "Waits to
    // resume" on its task; a Stop hook frees the slot of a session the list still calls busy/working; and the line goes
    // once the task's resume is no longer queued. A session's own status line is never overwritten.
    [Fact]
    public void A_held_resume_says_so_and_a_stop_frees_the_slot_of_a_session_still_listed_working()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var first = rig.Dead("First");
        var second = rig.Dead("Second");
        var own = rig.Dead("Own line");
        Assert.True(rig.Tasks.SetStatusLine(own.TaskId, "watching CI").IsSuccess);
        // "First" is important, so the keeper's order resumes it first and the other two are the held ones.
        Assert.True(rig.Tasks.SetFlag(first.TaskId, TaskFlag.Important, true).IsSuccess);
        // A woken session is listed busy/working and stays so, as the waiting session was on 2026-11-28.
        rig.Cli.Resume = id =>
        {
            rig.Cli.Listed.Add(new Row(id, @"E:\repos\Work", "resumed"));
            rig.Cli.Busy.Add(id);
            return Result.Success($"backgrounded · {id[..8]} · resumed");
        };
        rig.Begin();

        rig.RunTo(Settle + TimeSpan.FromMinutes(3));
        Assert.Single(rig.Cli.Resumes);
        var woken = rig.Cli.Resumes[0].Arguments[2];
        Assert.Equal(first.SessionId, woken);
        Assert.StartsWith(ClaudeSessions.ResumeQueuedLine, rig.Task(second.TaskId).StatusLine);
        Assert.Equal("watching CI", rig.Task(own.TaskId).StatusLine);

        // Its Stop hook ran: the list still says busy/working, but the turn is over, so the next resume goes.
        rig.Tasks.TurnEnded(woken);
        rig.Run(ClaudeSessions.Poll + SessionKeeper.Spacing + Seconds(1));
        Assert.Equal(2, rig.Cli.Resumes.Count);

        // The task whose resume went loses Deskbar's line on the next poll; one still held keeps it.
        var went = new[] { second, own }.Single(dead => dead.SessionId == rig.Cli.Resumes[1].Arguments[2]);
        rig.Run(ClaudeSessions.Poll + Seconds(1));
        Assert.False(rig.Task(went.TaskId).StatusLine.StartsWith(ClaudeSessions.ResumeQueuedLine, StringComparison.Ordinal));
        if (went == own) Assert.StartsWith(ClaudeSessions.ResumeQueuedLine, rig.Task(second.TaskId).StatusLine);
    }

    // Task f60e7e6f (2026-12-05: the limit was back and two carry-ons still read "Usage limit"): a carry-on the cap keeps
    // back says so after its own words, the same reason a held resume gives, and loses it again once a slot is free. A
    // session's own line is never touched.
    [Fact]
    public void A_carry_on_the_cap_holds_names_the_cap_and_drops_it_once_a_slot_frees()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var busy = rig.Running("Busy");
        rig.Cli.Busy.Add(busy.SessionId);
        var told = rig.Dead("Told to carry on", cutOff: false);
        Assert.True(rig.Tasks.SetStatusLine(told.TaskId, ReserveStop.CarryOnLine).IsSuccess);
        var own = rig.Dead("Own line", cutOff: false);
        Assert.True(rig.Tasks.SetStatusLine(own.TaskId, "watching CI").IsSuccess);
        rig.Begin();

        rig.RunTo(ClaudeSessions.Poll + Seconds(1));
        var held = rig.Task(told.TaskId).StatusLine;
        var touched = rig.Task(told.TaskId).UpdatedAt;
        Assert.Equal(ReserveStop.CarryOnLine + CarryOnWait.Joint + "1 task sessions are running, the most Deskbar runs at once", held);
        Assert.Equal(Maybe.From(CarryOnHold.Turn), CarryOnWait.HoldOf(held));
        Assert.Equal("watching CI", rig.Task(own.TaskId).StatusLine);

        // The busy session's turn ends: a slot is free, so nothing holds the carry-on and the line is its own words again.
        rig.Cli.Busy.Remove(busy.SessionId);
        rig.Tasks.TurnEnded(busy.SessionId);
        rig.Run(ClaudeSessions.Poll + Seconds(1));
        Assert.Equal(ReserveStop.CarryOnLine, rig.Task(told.TaskId).StatusLine);
        // Reworded in place (review of the branch): the task does not count as touched, so held wakes keep their order.
        Assert.Equal(touched, rig.Task(told.TaskId).UpdatedAt);
    }

    // Deskbar-reports #215 (2026-12-30): the week reserve stopped four sessions, the user switched to an account at 0%, and
    // the pace then let their carry-ons out one at a time over 16 minutes. After a switch the tasks stopped until then
    // carry on past the pace, up to claude-max-sessions; without one, or for a task stopped by nothing, they do not.
    [Fact]
    public void After_an_account_switch_the_tasks_the_reserve_stopped_carry_on_past_the_pace()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        SignIn(rig, "old");
        var stopped = rig.Dead("Stopped at the reserve", cutOff: false);
        Assert.True(rig.Tasks.SetStatusLine(stopped.TaskId, ReserveStop.Line + "Thu 06:00").IsSuccess);
        var told = rig.Dead("Told to carry on", cutOff: false);
        Assert.True(rig.Tasks.SetStatusLine(told.TaskId, ReserveStop.CarryOnLine).IsSuccess);
        var other = rig.Dead("Own line", cutOff: false);
        Assert.True(rig.Tasks.SetStatusLine(other.TaskId, "watching CI").IsSuccess);
        var sessions = rig.Begin();
        sessions.AccountMayHaveChanged(force: true);
        Assert.False(sessions.CarriesPastPace(stopped.TaskId));

        SignIn(rig, "new");
        sessions.AccountMayHaveChanged(force: true);
        // Not before the new account's window is read: it could be inside its own reserve.
        Assert.False(sessions.CarriesPastPace(stopped.TaskId));
        rig.Manager.RecordUsage(new UsageReading(new UsageWindow(0, rig.Clock.Now + TimeSpan.FromHours(5), "allowed", rig.Clock.Now), null));

        Assert.True(sessions.CarriesPastPace(stopped.TaskId));
        Assert.True(sessions.CarriesPastPace(told.TaskId));
        Assert.False(sessions.CarriesPastPace(other.TaskId));

        // The setting's ceiling still holds them: one session runs, and one is all it allows.
        var busy = rig.Running("Busy");
        rig.Cli.Busy.Add(busy.SessionId);
        rig.Run(ClaudeSessions.Poll + Seconds(1));
        Assert.False(sessions.CarriesPastPace(told.TaskId));

        // Its session wrote its own line again: the carry-on arrived, so the task has nothing more owed.
        Assert.True(rig.Tasks.SetStatusLine(told.TaskId, "building").IsSuccess);
        rig.Cli.Busy.Remove(busy.SessionId);
        rig.Tasks.TurnEnded(busy.SessionId);
        rig.Run(ClaudeSessions.Poll + Seconds(1));
        Assert.False(sessions.CarriesPastPace(told.TaskId));
        // The other one is still owed its carry-on, so it was not the ceiling that answered.
        Assert.True(sessions.CarriesPastPace(stopped.TaskId));
    }

    // Deskbar task d93834c0: the rate each account taught survives a switch away and back, in what ClaudeSessions reckons
    // with too: the first reading after the switch writes its memory to state.json, and the account's own rate is in it.
    [Fact]
    public void A_switch_back_to_an_account_reckons_at_the_rate_it_taught()
    {
        using var rig = new Rig();
        var taught = new ReckoningRate(4.01m, "learned over 40 min and 9 points");
        rig.Manager.NoteUsageAccount("old/org");
        rig.Manager.RecordUsage(new UsageReading(new UsageWindow(0.5, rig.Clock.Now + TimeSpan.FromHours(3), "allowed", rig.Clock.Now), null),
            new ReckoningMemory([], null, taught));
        SignIn(rig, "old");
        var sessions = rig.Begin();
        sessions.AccountMayHaveChanged(force: true);

        SignIn(rig, "new");
        sessions.AccountMayHaveChanged(force: true);
        Assert.Null(rig.Manager.State.ReckoningMemory);
        Assert.Equal(taught, rig.Manager.State.UsageAccountRates!["old/org"]);

        SignIn(rig, "old");
        sessions.AccountMayHaveChanged(force: true);
        Assert.Equal(taught, rig.Manager.State.ReckoningMemory!.Before);
        rig.Run(Seconds(5));
        Assert.Equal(taught.DollarsPerPoint, sessions.Estimate!.Rate.DollarsPerPoint);
    }

    // Signs Claude Code in to a made-up account: the credentials file ClaudeSessions tells accounts apart by.
    static void SignIn(Rig rig, string account)
    {
        Directory.CreateDirectory(rig.Home);
        File.WriteAllText(Path.Combine(rig.Home, ".credentials.json"),
            "{\"claudeAiOauth\":{\"refreshToken\":\"r\",\"accountUuid\":\"" + account + "\",\"organizationUuid\":\"org\"}}");
    }

    // C3: a start nobody clicked for (a subtask's own session, a recurring run, `task start` through the pipe) waits for a
    // free slot, its task's status line says so, and it goes once a slot frees. The user's own click goes at once.
    [Fact]
    public async Task A_capped_start_waits_for_a_free_slot_and_a_click_does_not()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var note = rig.Tasks.AddNote("Start me", Maybe<Guid>.None).Value;
        var clicked = rig.Tasks.AddNote("Clicked", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"5{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        var waiting = sessions.Start(note, @"E:\repos\Work");
        var now = sessions.Start(clicked, @"E:\repos\Work", capped: false);
        rig.RunTo(Seconds(40));

        Assert.True(now.IsCompleted);
        Assert.False(waiting.IsCompleted);
        Assert.StartsWith(ClaudeSessions.StartQueuedLine, rig.Task(note.Id).StatusLine);
        Assert.Equal(1, starts);

        rig.Cli.Busy.Remove(busyId);
        rig.RunTo(Seconds(70));

        Assert.True(waiting.IsCompleted);
        Assert.True((await waiting).IsSuccess);
        Assert.Equal(2, starts);
        // The waiting line is gone; the started session's join may already have said "Working on it." (WorkingLine, task 4d3c26c6).
        Assert.Contains(rig.Task(note.Id).StatusLine, new[] { "", WorkingLine.Line });
    }

    // Task 54139aa1: pickup starts a Claude task nobody started once a slot is free, in its one folder, and the session's
    // first message carries the "Picked up" line, which the board never stores; a note of the user's never starts, nor
    // anything in the keeper's first two minutes or while the cap is full.
    [Fact]
    public void Pickup_starts_an_unstarted_claude_task_when_a_slot_frees_and_leaves_a_note_alone()
    {
        using var rig = new Rig();
        // Two slots: the busy session takes one, so the note would find the other free if pickup took notes.
        Assert.True(rig.Manager.SetClaudeMaxSessions(2).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var (_, otherId) = rig.Running("Busy two");
        rig.Cli.Busy.Add(otherId);
        // On a workspace: pickup guesses no folder for a task on none.
        var workspace = Maybe.From(Guid.NewGuid());
        var filed = rig.Tasks.AddNote("Filed by a session", workspace).Value;
        Assert.True(rig.Tasks.Assign(filed.Id, Assignee.Claude).IsSuccess);
        rig.Tasks.AddNote("treat hernia", workspace);
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"6{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        sessions.FoldersOf = _ => [@"E:\repos\Work"];
        sessions.PickUpTasks = true;

        // Both slots are taken: nothing is picked up, and no "Waits to start" line is written.
        rig.RunTo(Seconds(40));
        Assert.Equal(0, starts);
        Assert.Equal("", rig.Task(filed.Id).StatusLine);

        // A slot frees, but inside the keeper's settle (SessionKeeper.Settle) pickup still waits.
        rig.Cli.Busy.Remove(busyId);
        rig.RunTo(Seconds(100));
        Assert.Equal(0, starts);

        // Past it the Claude task goes; the note does not, though the second slot is free for it.
        rig.Cli.Busy.Remove(otherId);
        rig.RunTo(SessionKeeper.Settle + Seconds(60));

        var start = Assert.Single(rig.Cli.Calls, c => c.Arguments is ["--bg", "--model", ..]);
        Assert.Equal(@"E:\repos\Work", start.Folder);
        Assert.Contains(TaskPickup.PickedUpLine, start.Arguments[^1]);
        Assert.Contains("Filed by a session", start.Arguments[^1]);
        Assert.NotEqual(TaskPickup.PickedUpLine, rig.Task(filed.Id).StatusLine);
    }

    // Report Deskbar-reports#78, fault 1: a task whose start is on its way to the paired server stays in the backlog until
    // its session joins, and pickup gave it a second, local session ten seconds later. Pickup now leaves such a task alone,
    // and a task it does pick goes through the same server check as Start, so a repo set to run on the server goes there.
    [Fact]
    public void Pickup_leaves_a_task_waiting_for_the_server_alone_and_sends_its_own_starts_through_the_server_check()
    {
        using var rig = new Rig();
        var workspace = Maybe.From(Guid.NewGuid());
        var waiting = rig.Tasks.AddNote("Waits for the server", workspace).Value;
        Assert.True(rig.Tasks.Assign(waiting.Id, Assignee.Claude).IsSuccess);
        var hostedOne = rig.Tasks.AddNote("Its repo runs on the server", workspace).Value;
        Assert.True(rig.Tasks.Assign(hostedOne.Id, Assignee.Claude).IsSuccess);
        var sentToServer = new List<Guid>();
        rig.ToServer = (task, _, _, _) =>
        {
            sentToServer.Add(task.Id);
            return Maybe<System.Threading.Tasks.Task<Result<string>>>.From(System.Threading.Tasks.Task.FromResult(Result.Success("sent-to-server")));
        };
        var sessions = rig.Begin();
        sessions.FoldersOf = _ => [@"E:\repos\Work"];
        // As HostedStarts.Waits: the waiting task, and any task pickup sent to the server since.
        sessions.WaitsForServer = id => id == waiting.Id || sentToServer.Contains(id);
        // Server-first placement: the repo's starts go to the paired server, as HostedStarts.PlaceFor answers with one
        // connected and room on it. Without this the default answers "here" and pickup launches on this PC.
        sessions.PlaceFor = (_, _) => new Deskbar.Core.Remote.Placed.Server(Guid.NewGuid(), "server");
        sessions.PickUpTasks = true;

        rig.RunTo(SessionKeeper.Settle + Seconds(60));

        // No local start at all: the waiting task is skipped, the other one went to the server.
        Assert.DoesNotContain(rig.Cli.Calls, c => c.Arguments is ["--bg", ..]);
        Assert.DoesNotContain(waiting.Id, sentToServer);
        // Sent once: once on its way it waits like the other, so pickup does not send it again every poll.
        Assert.Equal(hostedOne.Id, Assert.Single(sentToServer));
    }

    // Review of the fix: one task with a start already waiting gets that same start back, not a second one.
    [Fact]
    public void A_second_capped_start_of_one_task_gets_the_waiting_one_back()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var note = rig.Tasks.AddNote("Start me", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"6{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        var first = sessions.Start(note, @"E:\repos\Work");
        var second = sessions.Start(note, @"E:\repos\Work");
        Assert.Same(first, second);

        rig.Cli.Busy.Remove(busyId);
        rig.RunTo(Seconds(70));
        Assert.True(first.IsCompleted);
        Assert.Equal(1, starts);
    }

    // Server-first placement, review finding 6: a start queued here behind the cap and then sent to a server (his click
    // went there) launched a second session once a slot freed. The click takes the queued start out, and a queued start
    // whose task waits for a server leaves the queue without launching.
    [Fact]
    public async System.Threading.Tasks.Task A_queued_start_does_not_launch_once_its_task_went_to_a_server()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var clickedOne = rig.Tasks.AddNote("Clicked to a server", Maybe<Guid>.None).Value;
        var placedOne = rig.Tasks.AddNote("Placed on a server", Maybe<Guid>.None).Value;
        var toServer = false;
        rig.ToServer = (_, _, _, _) => toServer
            ? Maybe<System.Threading.Tasks.Task<Result<string>>>.From(System.Threading.Tasks.Task.FromResult(Result.Success("sent-to-server")))
            : Maybe<System.Threading.Tasks.Task<Result<string>>>.None;
        var sessions = rig.Begin();
        var waitsForServer = new HashSet<Guid>();
        sessions.WaitsForServer = waitsForServer.Contains;
        rig.RunTo(Seconds(1));

        var clickedQueued = sessions.Start(clickedOne, @"E:\repos\Work");
        var placedQueued = sessions.Start(placedOne, @"E:\repos\Work");
        Assert.False(clickedQueued.IsCompleted);
        Assert.False(placedQueued.IsCompleted);

        // His click goes to a server: the queued start is answered by it and leaves the queue.
        toServer = true;
        _ = sessions.Start(clickedOne, @"E:\repos\Work", capped: false);
        Assert.True(clickedQueued.IsCompleted);
        Assert.Equal("sent-to-server", (await clickedQueued).Value);
        // The other task's start was placed on a server another way (HostedStarts.Waits).
        waitsForServer.Add(placedOne.Id);

        rig.Cli.Busy.Remove(busyId);
        rig.RunTo(Seconds(70));
        Assert.True(placedQueued.IsCompleted);
        Assert.DoesNotContain(rig.Cli.Calls, c => c.Arguments is ["--bg", ..]);
    }

    // Deskbar task fedb7f9c (2026-11-29, task a7604100): a start waited behind the cap, a session began work on the task
    // meanwhile, and when the start's turn came it launched a second session on it. Now the waiting start leaves the queue
    // as soon as a running session holds its task, launches nothing, takes its "Waits to start" line back and answers its
    // caller with the session already there. It does so without waiting for a slot: here the cap stays full throughout.
    [Fact]
    public async Task A_waiting_start_whose_task_gained_a_running_session_launches_nothing()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var note = rig.Tasks.AddNote("Start me", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"7{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        var waiting = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(20));
        Assert.False(waiting.IsCompleted);
        Assert.StartsWith(ClaudeSessions.StartQueuedLine, rig.Task(note.Id).StatusLine);

        // A session joins the task by itself (a terminal, `task join`), and the list shows it with a process.
        var joined = Guid.NewGuid().ToString();
        rig.Cli.Listed.Add(new Row(joined, @"E:\repos\Work", "joined", Kind: "interactive"));
        Assert.True(rig.Tasks.Join(note.Id, rig.Tasks.NewSession(joined, @"E:\repos\Work")).IsSuccess);
        rig.RunTo(Seconds(40));

        Assert.True(waiting.IsCompleted);
        Assert.Equal(joined, (await waiting).Value);
        Assert.Equal(0, starts);
        // The waiting line is gone; the started session's join may already have said "Working on it." (WorkingLine, task 4d3c26c6).
        Assert.Contains(rig.Task(note.Id).StatusLine, new[] { "", WorkingLine.Line });
        // The thread says why the start never came, naming the session.
        Assert.Contains(rig.Task(note.Id).Comments, entry => entry.ByDeskbar && entry.Markdown.Contains(joined[..8]) && entry.Markdown.Contains("launched nothing"));

        // The slot frees later: nothing is left in the queue to launch.
        rig.Cli.Busy.Remove(busyId);
        rig.RunTo(Seconds(70));
        Assert.Equal(0, starts);
    }

    // Task fedb7f9c: a capped start with a slot free goes at once, but not onto a task a running session already holds:
    // the caller gets that session back and nothing launches. His click (uncapped) asked first and still goes.
    [Fact]
    public async Task A_capped_start_on_a_task_a_running_session_holds_launches_nothing_and_a_click_still_does()
    {
        using var rig = new Rig();
        var (taskId, holder) = rig.Running("Held by a session");
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"8{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        var capped = sessions.Start(rig.Task(taskId), @"E:\repos\Work");
        Assert.True(capped.IsCompleted);
        Assert.Equal(holder, (await capped).Value);
        rig.RunTo(Seconds(20));
        Assert.Equal(0, starts);

        var clicked = sessions.Start(rig.Task(taskId), @"E:\repos\Work", capped: false);
        rig.RunTo(Seconds(40));
        Assert.True((await clicked).IsSuccess);
        Assert.Equal(1, starts);
    }

    // Task fedb7f9c: a session Claude Code still lists WITHOUT a process (a finished background session) takes no turn
    // until something resumes it, so it holds nothing: the capped start goes, as before.
    [Fact]
    public void A_session_listed_without_a_process_does_not_keep_a_capped_start_back()
    {
        using var rig = new Rig();
        var (taskId, ended) = rig.Running("Ended in the background");
        rig.Cli.Listed.RemoveAll(row => row.SessionId == ended);
        rig.Cli.Listed.Add(new Row(ended, @"E:\repos\Work", "ended", Process: false));
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"9{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(20));
        // Still live on the board (Reconcile keeps a listed row live, process or not), so it is the missing process alone
        // that lets the start through.
        Assert.True(rig.Task(taskId).HasLiveSession);

        sessions.Start(rig.Task(taskId), @"E:\repos\Work");
        rig.RunTo(Seconds(40));
        Assert.Equal(1, starts);
    }

    // Task fedb7f9c: a session that joined since the last poll is not in the list yet, and keeps the board's word, as the
    // pipe's `task start` has it: a capped start asked before the next poll launches nothing.
    [Fact]
    public async Task A_session_joined_since_the_last_poll_keeps_a_capped_start_back()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Joined just now", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"a{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        var joined = Guid.NewGuid().ToString();
        Assert.True(rig.Tasks.Join(note.Id, rig.Tasks.NewSession(joined, @"E:\repos\Work")).IsSuccess);
        var capped = sessions.Start(rig.Task(note.Id), @"E:\repos\Work");

        Assert.True(capped.IsCompleted);
        Assert.Equal(joined, (await capped).Value);
        Assert.Equal(0, starts);
    }

    // Review of the fix: a "Waits to start" line no waiting start stands behind (one held before a Deskbar restart) is
    // taken back at the first good poll. Since task baf83d68 (item 8) only when no single folder is known to start it in
    // (FoldersOf, none in the rig by default); the thread then says the start was dropped.
    [Fact]
    public void A_waits_to_start_line_left_from_before_a_restart_is_taken_back()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Held before the restart", Maybe<Guid>.None).Value;
        Assert.True(rig.Tasks.SetStatusLine(note.Id, ClaudeSessions.StartQueuedLine + "10 task sessions are running").IsSuccess);
        rig.Begin();

        rig.RunTo(Seconds(1));

        Assert.Equal("", rig.Task(note.Id).StatusLine);
        Assert.Contains(rig.Task(note.Id).Comments, c => c.Markdown.Contains("was dropped", StringComparison.Ordinal));
    }

    // Task baf83d68, item 8: "a held start keeps its place over a Deskbar restart". The line left from before the restart,
    // on a task with one folder to start in, puts the start back in the queue: it waits behind the cap, keeps its line, and
    // goes once a slot frees.
    [Fact]
    public void A_waiting_start_left_from_before_a_restart_goes_back_in_the_queue()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var note = rig.Tasks.AddNote("Held before the restart", Maybe<Guid>.None).Value;
        Assert.True(rig.Tasks.SetStatusLine(note.Id, ClaudeSessions.StartQueuedLine + "10 task sessions are running").IsSuccess);
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"7{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        sessions.FoldersOf = _ => [@"E:\repos\Work"];

        rig.RunTo(Seconds(40));

        Assert.Equal(0, starts);
        Assert.StartsWith(ClaudeSessions.StartQueuedLine, rig.Task(note.Id).StatusLine);
        Assert.True(sessions.WaitsToGo(rig.Task(note.Id)));

        rig.Cli.Busy.Remove(busyId);
        rig.RunTo(Seconds(70));

        Assert.Equal(1, starts);
        // The waiting line is gone; the started session's join may already have said "Working on it." (WorkingLine, task 4d3c26c6).
        Assert.Contains(rig.Task(note.Id).StatusLine, new[] { "", WorkingLine.Line });
    }

    // Task 6ea4e6fb (review of the branch): a waiting start's folder is kept in waiting-starts.json while it waits, and after
    // a restart the start comes back in that folder even where the task now has several folders to start in, which used
    // to drop it ("its folder is not known").
    [Fact]
    public void A_waiting_start_keeps_its_folder_over_a_restart()
    {
        var file = Path.Combine(Path.GetTempPath(), $"deskbar-waiting-starts-{Guid.NewGuid():N}.json");
        try
        {
            // Before the restart: a capped start waits behind the cap, and the poll saves its folder.
            using (var before = new Rig { WaitingStartsFile = file })
            {
                Assert.True(before.Manager.SetClaudeMaxSessions(1).IsSuccess);
                var (_, busyId) = before.Running("Busy one");
                before.Cli.Busy.Add(busyId);
                var note = before.Tasks.AddNote("Added past the reserve", Maybe<Guid>.None).Value;
                var sessions = before.Begin();
                before.RunTo(Seconds(1));
                _ = sessions.Start(note, @"E:\repos\Picked");
                before.RunTo(Seconds(20));

                Assert.StartsWith(ClaudeSessions.StartQueuedLine, before.Task(note.Id).StatusLine);
                Assert.Equal(@"E:\repos\Picked", WaitingStartsSaved.Read(file)[note.Id]);
            }

            // After it: the line is all the board carries, and the task could start in two folders now.
            using var rig = new Rig { WaitingStartsFile = file };
            var saved = WaitingStartsSaved.Read(file).Single();
            var task = rig.Tasks.AddNote("Added past the reserve", Maybe<Guid>.None).Value;
            Assert.True(WaitingStartsSaved.Write(file, new Dictionary<Guid, string> { [task.Id] = saved.Value }).IsSuccess);
            Assert.True(rig.Tasks.SetStatusLine(task.Id, ClaudeSessions.StartQueuedLine + "usage reserve").IsSuccess);
            var folders = new List<string>();
            rig.Cli.Start = (_, folder) =>
            {
                folders.Add(folder ?? "");
                var id = "7a000001-0000-4000-8000-000000000000";
                rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
                return Result.Success($"backgrounded · {id[..8]} · started");
            };
            var after = rig.Begin();
            after.FoldersOf = _ => [@"E:\repos\One", @"E:\repos\Two"];

            rig.RunTo(Seconds(40));

            Assert.Equal([@"E:\repos\Picked"], folders);
            Assert.DoesNotContain(rig.Task(task.Id).Comments, c => c.Markdown.Contains("was dropped", StringComparison.Ordinal));
            // Gone from the queue, so gone from the file.
            Assert.Empty(WaitingStartsSaved.Read(file));
        }
        finally
        {
            File.Delete(file);
        }
    }

    // Task 6ea4e6fb (review of the branch): with usage pacing off the pace is the setting's number even inside the reserve,
    // so a capped start used to launch on any free slot there, although the reserve question goes on asking (UsagePace.
    // Reserve holds "either way"). An add box's task Petre answered No for would have started at once. Now the reserve
    // holds the start queue by itself, the line names the reserve, and the start goes once the window has reset.
    [Fact]
    public void Inside_the_reserve_a_capped_start_waits_with_pacing_off()
    {
        using var rig = new Rig();
        rig.Manager.SetUsagePace(false);
        // Four hours before the reset, so the reserve is the full setting (it shrinks to 5% in the last hour, ReserveAt).
        var resets = Origin + TimeSpan.FromHours(4);
        rig.Manager.RecordUsage(new UsageReading(new UsageWindow(0.95, resets, "allowed_warning", Origin), null));
        var note = rig.Tasks.AddNote("Added past the reserve", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"7b{++starts:D6}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        Assert.True(sessions.InReserve().HasValue);

        _ = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(30));

        Assert.Equal(0, starts);
        Assert.StartsWith(ClaudeSessions.StartQueuedLine + "usage reserve", rig.Task(note.Id).StatusLine);
        Assert.True(sessions.WaitsToGo(rig.Task(note.Id)));

        // Past the reset (and the minute the hold outlasts the reserve by, ReserveHoldsStarts) it goes by itself.
        rig.RunTo(resets - rig.T0 + TimeSpan.FromMinutes(3));

        Assert.Equal(1, starts);
        // The waiting line is gone; the started session's join may already have said "Working on it." (WorkingLine, task 4d3c26c6).
        Assert.Contains(rig.Task(note.Id).StatusLine, new[] { "", WorkingLine.Line });
    }

    // Second review of task 6ea4e6fb: a task closed while its start waits inside the reserve leaves the queue at the next
    // poll, its line goes, and its caller hears the closed-task refusal then, not hours later when the reserve ends.
    [Fact]
    public async Task A_task_closed_while_its_start_waits_in_the_reserve_leaves_the_queue()
    {
        using var rig = new Rig();
        rig.Manager.SetUsagePace(false);
        rig.Manager.RecordUsage(new UsageReading(new UsageWindow(0.95, Origin + TimeSpan.FromHours(4), "allowed_warning", Origin), null));
        var note = rig.Tasks.AddNote("Closed while it waits", Maybe<Guid>.None).Value;
        var sessions = rig.Begin();
        var waiting = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(10));
        Assert.False(waiting.IsCompleted);

        Assert.True(rig.Tasks.Close(note.Id).IsSuccess);
        rig.RunTo(Seconds(30));

        Assert.True(waiting.IsCompleted);
        Assert.Equal(Deskbar.Core.Control.RemoteControl.ClosedTaskRefusal, (await waiting).Error);
        Assert.False(sessions.WaitsToGo(rig.Task(note.Id)));
    }

    // A start is counted from the moment it goes, under the key "start:<task id>" since its session id is not known yet.
    // When the session is found that entry moves to the session id (same time), so ClaudeRunning counts a listed working
    // session once, not as itself and as the key, until SessionKeeper.Grace has passed. One started session, listed busy
    // with a process, counts as 1 before, during and after the grace.
    [Fact]
    public async Task One_started_session_listed_working_counts_as_one_running_before_and_after_the_grace()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Start me", Maybe<Guid>.None).Value;
        rig.Cli.Start = (_, folder) =>
        {
            var id = "b0000001-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            rig.Cli.Busy.Add(id);
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        var started = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(5));

        Assert.True((await started).IsSuccess);
        Assert.True(rig.Task(note.Id).Sessions.Single().IsLive);
        // Well under the 30 s grace after the start (4 s, then 19 s): one task session is running. And once the grace is
        // over (the start was at about 1 s): still one. All three are read before asserting, so a failure shows each.
        var at5 = sessions.Slots().Running;
        rig.RunTo(Seconds(20));
        var at20 = sessions.Slots().Running;
        rig.RunTo(Seconds(45));
        var at45 = sessions.Slots().Running;

        Assert.Equal([1, 1, 1], new[] { at5, at20, at45 });
    }

    // The start is counted before the list shows its session (a burst of starts inside one poll must not all see a free
    // slot), and a start that failed outright holds no slot.
    [Fact]
    public void A_started_session_the_list_does_not_show_yet_counts_as_one_and_a_failed_start_counts_none()
    {
        using var rig = new Rig();
        var unlisted = rig.Tasks.AddNote("Not listed yet", Maybe<Guid>.None).Value;
        var failing = rig.Tasks.AddNote("Fails", Maybe<Guid>.None).Value;
        rig.Cli.Start = (message, _) => message.Contains("Fails")
            ? Result.Failure<string>("no session")
            : Result.Success("backgrounded · b0000002 · started");
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        _ = sessions.Start(unlisted, @"E:\repos\Work");
        rig.RunTo(Seconds(3));
        var withStart = sessions.Slots().Running;
        _ = sessions.Start(failing, @"E:\repos\Work");
        rig.RunTo(Seconds(5));
        var afterFailure = sessions.Slots().Running;

        Assert.Equal([1, 1], new[] { withStart, afterFailure });
    }

    // Task baf83d68, item 8: his own click on a task whose start waits takes that start's place, so the task gets one
    // session, not a second once the queue lets the waiting one go.
    [Fact]
    public async Task A_click_on_a_task_whose_start_waits_takes_its_place()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var note = rig.Tasks.AddNote("Start me", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"8{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        var waiting = sessions.Start(note, @"E:\repos\Work");
        var clicked = sessions.Start(rig.Task(note.Id), @"E:\repos\Work", capped: false);
        rig.RunTo(Seconds(40));

        Assert.True(clicked.IsCompleted);
        Assert.True(waiting.IsCompleted);
        Assert.Equal((await clicked).Value, (await waiting).Value);
        // The waiting line is gone; the started session's join may already have said "Working on it." (WorkingLine, task 4d3c26c6).
        Assert.Contains(rig.Task(note.Id).StatusLine, new[] { "", WorkingLine.Line });

        rig.Cli.Busy.Remove(busyId);
        rig.RunTo(Seconds(70));

        Assert.Equal(1, starts);
    }

    // Task ef2b68c9 ("why 2 sessions?"): the add box's background start opened the task's window, and a click on its
    // "Start Claude on this" three seconds later, while `claude --bg` had not been listed yet, launched a second session.
    // A start of a task whose start is in flight now gets that start's session, a capped one as much as a click, and
    // Starting says so until the session is found.
    [Fact]
    public async Task A_start_while_the_tasks_start_is_in_flight_gets_the_same_session()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Start me once", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"e{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));
        Assert.False(sessions.Starting(note.Id));

        var background = sessions.Start(rig.Task(note.Id), @"E:\repos\Work", capped: false);
        Assert.True(sessions.Starting(note.Id));
        var clicked = sessions.Start(rig.Task(note.Id), @"E:\repos\Work", capped: false);
        var queued = sessions.Start(rig.Task(note.Id), @"E:\repos\Work");
        Assert.Same(background, clicked);
        Assert.Same(background, queued);
        rig.RunTo(Seconds(30));

        Assert.True((await background).IsSuccess);
        Assert.Equal(1, starts);
        Assert.False(sessions.Starting(note.Id));
    }

    // Deskbar task 517b54c2 ("appeared at the top as pending and disappeared immediately"): once the list shows the new
    // session, Starting ends, but the Inbox calls the task Working now only once a turn of it is seen. AwaitsFirstTurn
    // bridges that gap, so the Inbox keeps the task under Starting until a turn of its session is seen, and never past
    // FirstTurnWait when none is. A fresh session's first prompt hook usually lands BEFORE the list shows it
    // (ClaudeActivity.TurnBeganSinceList), so the first task's hook fires inside the launch itself: it must still count.
    [Fact]
    public async Task A_start_that_went_awaits_its_first_turn_until_one_is_seen_or_the_wait_runs_out()
    {
        using var rig = new Rig();
        var early = rig.Tasks.AddNote("Turn comes before the listing", Maybe<Guid>.None).Value;
        var never = rig.Tasks.AddNote("Turn never comes", Maybe<Guid>.None).Value;
        var late = rig.Tasks.AddNote("Turn comes after the join", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"f{++starts:D7}-0000-4000-8000-000000000000";
            // The first session's prompt hook runs before the list shows its row, as it does on a real fresh start.
            if (starts == 1) rig.Tasks.TurnStarted(id);
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));
        Assert.False(sessions.AwaitsFirstTurn(rig.Task(early.Id)));

        var first = sessions.Start(rig.Task(early.Id), @"E:\repos\Work", capped: false);
        var second = sessions.Start(rig.Task(never.Id), @"E:\repos\Work", capped: false);
        var third = sessions.Start(rig.Task(late.Id), @"E:\repos\Work", capped: false);
        rig.RunTo(Seconds(30));
        Assert.True((await first).IsSuccess);
        Assert.True((await second).IsSuccess);
        var lateSession = (await third).Value;

        // Found and joined, so no longer Starting. The early hook already counts; the other two have seen no turn.
        Assert.False(sessions.Starting(never.Id));
        Assert.False(sessions.AwaitsFirstTurn(rig.Task(early.Id)));
        Assert.True(sessions.AwaitsFirstTurn(rig.Task(never.Id)));
        Assert.True(sessions.AwaitsFirstTurn(rig.Task(late.Id)));

        // A first prompt after the join ends the wait for its own task only.
        rig.Tasks.TurnStarted(lateSession);
        Assert.False(sessions.AwaitsFirstTurn(rig.Task(late.Id)));
        Assert.True(sessions.AwaitsFirstTurn(rig.Task(never.Id)));

        // No turn is ever reported for the second: it leaves Starting once FirstTurnWait has passed.
        rig.RunTo(Seconds(1) + ClaudeSessions.FirstTurnWait + Seconds(5));
        Assert.False(sessions.AwaitsFirstTurn(rig.Task(never.Id)));
    }

    // Task baf83d68, review of PR 2: a task he held starts nothing of Deskbar's. A capped start (the manager's `task
    // start`) is refused with how to go past it, and launches nothing even with a slot free; a recurring run is dropped
    // quietly, never completed, so RecurringRunner asks nothing. His own start goes, and ends the hold.
    [Fact]
    public async Task A_held_task_refuses_a_capped_start_and_his_own_start_ends_the_hold()
    {
        using var rig = new Rig();
        var note = rig.Tasks.AddNote("Held", Maybe<Guid>.None).Value;
        Assert.True(rig.Tasks.SetStatusLine(note.Id, ReserveStop.HeldLine).IsSuccess);
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"a{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));

        var capped = await sessions.Start(rig.Task(note.Id), @"E:\repos\Work");
        Assert.True(capped.IsFailure);
        Assert.Contains("--anyway", capped.Error);
        Assert.Equal(0, starts);
        Assert.Equal(ReserveStop.HeldLine, rig.Task(note.Id).StatusLine);

        var clicked = sessions.Start(rig.Task(note.Id), @"E:\repos\Work", capped: false);
        rig.RunTo(Seconds(30));

        Assert.True((await clicked).IsSuccess);
        Assert.Equal(1, starts);
        Assert.False(sessions.HeldByYou(note.Id));
    }

    // Task baf83d68, 2026-11-30: Start anyway says which road it took, so `task start <id> --anyway` can tell the manager
    // whether a session came up. A held task whose session has ended is asked to carry on (a reevaluate request, queued in
    // CommentWaker) and loses its held line; a task whose session is in a turn is already working.
    [Fact]
    public void Start_anyway_says_an_ended_session_is_asked_to_carry_on_and_a_busy_one_already_works()
    {
        using var rig = new Rig();
        var (busyTask, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var ended = rig.Tasks.Create("Ended one", Maybe<Guid>.None, rig.Tasks.NewSession(Guid.NewGuid().ToString(), @"E:\repos\Work")).Value;
        Assert.True(rig.Tasks.SetStatusLine(ended.Id, ReserveStop.HeldLine).IsSuccess);
        var sessions = rig.Begin();
        rig.RunTo(Seconds(20));

        var asked = sessions.StartAnyway(ended.Id);
        var working = sessions.StartAnyway(busyTask);

        Assert.Equal(StartedAnyway.AskedToCarryOn, asked.Value);
        Assert.Equal("", rig.Task(ended.Id).StatusLine);
        Assert.Contains(rig.Task(ended.Id).Comments, c => c.Markdown == TaskService.ReevaluateNote);
        Assert.Equal(StartedAnyway.AlreadyWorking, working.Value);
    }

    // Task baf83d68, item 4: Start anyway on a task whose start waits behind the cap lets it go at once.
    [Fact]
    public void Start_anyway_lets_a_waiting_start_go_at_once()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var note = rig.Tasks.AddNote("Start me", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, folder) =>
        {
            var id = $"9{++starts:D7}-0000-4000-8000-000000000000";
            rig.Cli.Listed.Add(new Row(id, folder ?? "", "started"));
            return Result.Success($"backgrounded · {id[..8]} · started");
        };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));
        var waiting = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(10));
        Assert.Equal(0, starts);

        var went = sessions.StartAnyway(note.Id);
        rig.RunTo(Seconds(40));

        Assert.Equal(StartedAnyway.WaitingStartWent, went.Value);
        Assert.Equal(1, starts);
        Assert.True(waiting.IsCompleted);
        // The waiting line is gone; the started session's join may already have said "Working on it." (WorkingLine, task 4d3c26c6).
        Assert.Contains(rig.Task(note.Id).StatusLine, new[] { "", WorkingLine.Line });
    }

    // A hold until the limits are back while nothing limits Deskbar's own work (no reading, so no reserve, and the pace
    // has its slot) is refused, naming the plain hold, and the menu does not offer it (task baf83d68, pick "a").
    [Fact]
    public void Hold_until_the_limits_are_back_is_refused_while_nothing_limits()
    {
        using var rig = new Rig();
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var note = rig.Tasks.AddNote("Start me", Maybe<Guid>.None).Value;
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));
        _ = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(10));

        Assert.False(sessions.CanHold(rig.Task(note.Id), untilLimits: true));
        var refused = sessions.Hold(note.Id, untilLimits: true);

        Assert.True(refused.IsFailure);
        Assert.Equal(ReserveStop.LimitsHoldRefusal, refused.Error);
        Assert.False(ReserveStop.IsHeld(rig.Task(note.Id).StatusLine));
    }

    // Task baf83d68, item 5: Hold on a task whose start waits drops the start, marks the task held, and offers Start
    // anyway, not Hold, on its menu. Its caller hears the start will not go.
    [Fact]
    public async Task Hold_drops_a_waiting_start_and_marks_the_task_held()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var (_, busyId) = rig.Running("Busy one");
        rig.Cli.Busy.Add(busyId);
        var note = rig.Tasks.AddNote("Start me", Maybe<Guid>.None).Value;
        var starts = 0;
        rig.Cli.Start = (_, _) => { starts++; return Result.Failure<string>("no start expected"); };
        var sessions = rig.Begin();
        rig.RunTo(Seconds(1));
        var waiting = sessions.Start(note, @"E:\repos\Work");
        rig.RunTo(Seconds(10));
        Assert.True(sessions.CanHold(rig.Task(note.Id)));

        var held = sessions.Hold(note.Id);
        rig.RunTo(Seconds(20));

        Assert.True(held.IsSuccess);
        Assert.True((await held.Value).IsSuccess);
        Assert.True((await waiting).IsFailure);
        // Since 2026-12-01 the line says when the hold was placed (task baf83d68, pick "a").
        Assert.True(ReserveStop.IsHeld(rig.Task(note.Id).StatusLine));
        Assert.StartsWith(ReserveStop.HeldSince, rig.Task(note.Id).StatusLine);
        Assert.True(sessions.HeldByYou(note.Id));
        Assert.True(sessions.WaitsToGo(rig.Task(note.Id)));
        Assert.False(sessions.CanHold(rig.Task(note.Id)));

        rig.Cli.Busy.Remove(busyId);
        rig.RunTo(Seconds(70));
        Assert.Equal(0, starts);
    }

    // Review of the fix (A3 with a fork): the canary's resume came up as a copy under a new id, and the reply is in the
    // copy's transcript. The copy joins the task, the canary is answered through it, and the other wake goes.
    [Fact]
    public void A_canary_whose_resume_forked_is_answered_through_the_copy()
    {
        using var rig = new Rig();
        var (firstTask, first) = rig.Dead("one");
        var (_, second) = rig.Dead("two");
        LimitedTranscript(rig, first, Origin + TimeSpan.FromMinutes(50));
        LimitedTranscript(rig, second, Origin + TimeSpan.FromMinutes(50));
        rig.Cli.Probe = () => Result.Success("""{"type":"result","subtype":"success","is_error":false,"result":"OK"}""");
        var forks = new Dictionary<string, string>();
        rig.Cli.Resume = id =>
        {
            var fork = $"f{forks.Count:D7}-0000-4000-8000-000000000000";
            forks[id] = fork;
            rig.Cli.Listed.Add(new Row(fork, @"E:\repos\Work", "copy"));
            return Result.Success($"backgrounded · {fork[..8]} · copy");
        };
        rig.Begin();

        rig.RunTo(Settle + TimeSpan.FromMinutes(3));
        var canary = Assert.Single(rig.Cli.Resumes);
        var canaryId = canary.Arguments[2];
        var canaryTask = canaryId == first ? firstTask : rig.Tasks.Board.Tasks.Single(t => t.Sessions.Any(s => s.Id == second)).Id;
        Assert.Contains(rig.Task(canaryTask).Sessions, s => s.Id == forks[canaryId]);

        // The copy's transcript, not the original's, shows the answer.
        var copyPath = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", forks[canaryId]);
        Directory.CreateDirectory(Path.GetDirectoryName(copyPath)!);
        File.WriteAllLines(copyPath, ["""{"type":"user","message":{"role":"user","content":"go"}}""", Reply(canary.At + TimeSpan.FromSeconds(30))]);
        rig.Run(ClaudeSessions.Poll + SessionKeeper.Spacing + Seconds(1));

        Assert.Equal(2, rig.Cli.Resumes.Count);
        Assert.Contains(rig.Traces, t => t.Contains($"the canary on task {canaryTask} was answered"));
    }

    // Review of the fix: a comment resumed a Done task's session and the resume forked. The copy rejoins the task and the
    // task stays Done, as the prompt hook leaves it.
    [Fact]
    public async Task A_resume_copy_of_a_done_tasks_session_keeps_the_task_done()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeResume(false).IsSuccess);
        var (taskId, _) = rig.Dead("Finished");
        Assert.True(rig.Tasks.MarkDone(taskId).IsSuccess);
        var copy = "d0d0d0d0-0000-4000-8000-000000000001";
        rig.Cli.Resume = _ =>
        {
            rig.Cli.Listed.Add(new Row(copy, @"E:\repos\Work", "copy"));
            return Result.Success("backgrounded · d0d0d0d0 · copy");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var woken = rig.Sessions!.ResumeWith(taskId, rig.Task(taskId).Sessions.Single(), "Deskbar: the user commented on your task");
        rig.RunTo(Seconds(40));

        Assert.True((await woken).IsSuccess);
        Assert.Contains(rig.Task(taskId).Sessions, s => s.Id == copy && s.IsLive);
        Assert.Equal(TaskStatus.Done, rig.Task(taskId).Status);
    }

    // C3, the wrap_up wakes: only as many as there are free slots under the cap; the rest wait, unmarked, and go once a
    // slot is free.
    [Fact]
    public void Wrap_up_wakes_go_only_as_many_as_there_are_free_slots()
    {
        using var rig = new Rig();
        Assert.True(rig.Manager.SetClaudeMaxSessions(1).IsSuccess);
        var nudges = new List<WatchNudge>();
        using var watching = rig.Tasks.WatchNudges.Subscribe(nudges.Add);
        var stoppedAt = Origin - TimeSpan.FromMinutes(10);
        new[] { rig.Running("one").SessionId, rig.Running("two").SessionId }.ToList().ForEach(sessionId =>
        {
            var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllLines(path,
            [
                """{"type":"user","message":{"role":"user","content":"start"}}""",
                "{\"type\":\"user\",\"isMeta\":true,\"usageLimitNote\":\"wrap_up\",\"timestamp\":\"" + stoppedAt.ToString("O") + "\",\"message\":{\"role\":\"user\",\"content\":\"[Usage limit reached]\"}}",
                Reply(stoppedAt + Seconds(16)),
            ]);
        });
        // The limit error that names this limit's reset, already passed: the wakes are due by the reset, not on a proof.
        OtherTranscript(rig,
            "{\"type\":\"assistant\",\"timestamp\":\"" + (stoppedAt - TimeSpan.FromMinutes(1)).ToString("O") + "\",\"isApiErrorMessage\":true,\"apiErrorParams\":{\"rate_limit_info\":{\"resetsAt\":"
                + (Origin - TimeSpan.FromMinutes(5)).ToUnixTimeSeconds() + "}},\"message\":{\"model\":\"<synthetic>\",\"role\":\"assistant\",\"stop_reason\":\"stop_sequence\"}}");
        rig.Begin();

        rig.RunTo(Seconds(20));
        Assert.Single(nudges);
        Assert.Contains(rig.Traces, t => t.Contains("wait for a free slot to be told to carry on"));

        rig.RunTo(Seconds(60));
        Assert.Equal(2, nudges.Count);
        Assert.Equal(2, nudges.Select(n => n.TaskId).Distinct().Count());
    }

    // A real reply, as a session answered after a wake writes it.
    static string Reply(DateTimeOffset at) =>
        "{\"type\":\"assistant\",\"timestamp\":\"" + at.ToString("O") + "\",\"message\":{\"model\":\"claude-opus-5-5\",\"role\":\"assistant\",\"stop_reason\":\"end_turn\",\"content\":[{\"type\":\"text\",\"text\":\"Carrying on.\"}]}}";

    // What the probe printed with stream-json on 2026-11-29 (cut down), as in the Core tests' UsageLimitSignsTests: an
    // answer, and the meter at 25% of the five-hour window and 4% of the week.
    const string StreamAnswer =
        """
        {"type":"system","subtype":"init","session_id":"6cca6e6d-db0b-457e-9db1-9f841303fc6c","tools":[]}
        {"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1795954200,"rateLimitType":"five_hour","unifiedWindows":{"five_hour":{"utilization":0.25,"resetsAt":1795954200,"status":"allowed"},"seven_day":{"utilization":0.04,"resetsAt":1796425200,"status":"allowed"}}},"session_id":"6cca6e6d-db0b-457e-9db1-9f841303fc6c"}
        {"type":"result","subtype":"success","is_error":false,"result":"OK","session_id":"6cca6e6d-db0b-457e-9db1-9f841303fc6c"}
        """;

    // THE USAGE METER (usage pacing step 1, UsageMeter.Due). The probe is also the meter now: it reads once when Deskbar
    // starts, then every minute while a session works (every ten until 2026-11-29), and not at all while nothing runs or
    // waits (a request at a quiet moment would start the next five-hour window early, for nothing). Two and a half
    // minutes hold the start and two more.
    [Fact]
    public void The_meter_reads_at_start_and_every_minute_while_a_session_works()
    {
        using var rig = new Rig();
        var (_, sessionId) = rig.Running("working");
        rig.Cli.Busy.Add(sessionId);
        rig.Begin();

        rig.RunTo(TimeSpan.FromSeconds(150));

        Assert.Equal(3, rig.Cli.Probes.Count);
    }

    [Fact]
    public void With_nothing_running_the_meter_reads_only_at_start()
    {
        using var rig = new Rig();
        rig.Running("idle");
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(40));

        Assert.Single(rig.Cli.Probes);
    }

    // The reading lands in state.json (AppState.Usage), where the bar's line and `deskbar.cmd usage` read it.
    [Fact]
    public void The_meter_keeps_its_reading_in_the_state()
    {
        using var rig = new Rig();
        rig.Running("idle");
        rig.Cli.Probe = () => Result.Success(StreamAnswer);
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(1));

        Assert.Equal((25, 4), (rig.Manager.State.Usage!.FiveHour!.Percent, rig.Manager.State.Usage.SevenDay!.Percent));
    }

    // `claude agents` lists a running probe as a busy session. Left out by the id it ran under, it is no running session:
    // here the daemon goes on listing it busy, and the meter still reads only at start, which it would not if the probe
    // counted as a session at work (and it would hold a slot of the cap the same way, ClaudeRunning).
    [Fact]
    public void The_probes_own_session_is_not_a_running_session()
    {
        using var rig = new Rig();
        rig.Running("idle");
        rig.Cli.Probe = () =>
        {
            var probeId = rig.Cli.Probes[^1].Arguments[5];
            rig.Cli.Listed.Add(new Row(probeId, Path.GetTempPath(), "probe"));
            rig.Cli.Busy.Add(probeId);
            return Result.Success(StreamAnswer.Replace("6cca6e6d-db0b-457e-9db1-9f841303fc6c", probeId));
        };
        rig.Begin();

        rig.RunTo(TimeSpan.FromMinutes(25));

        Assert.Single(rig.Cli.Probes);
        Assert.Single(rig.Tasks.Board.Tasks);
    }

    // A transcript of some other session in another folder, as the scan of every recent transcript finds it.
    static void OtherTranscript(Rig rig, params string[] lines)
    {
        var path = ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Other", Guid.NewGuid().ToString());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, lines);
    }

    // Task 3c321bab: a comment that mentions @browser resumes its session with --chrome, which gives it Claude in
    // Chrome's tools (measured on claude 2.1.332: --bg --chrome --resume parses and resumes); any other comment does not.
    [Fact]
    public void A_browser_comment_resumes_with_chrome()
    {
        Assert.Equal(["--bg", "--chrome", "--resume", "s1", "hi"], ClaudeSessions.MessageArguments("s1", "hi", chrome: true));
        Assert.Equal(["--bg", "--resume", "s1", "hi"], ClaudeSessions.MessageArguments("s1", "hi", chrome: false));
    }

    // Task 3cd6deba, the Compact button on a RUNNING idle session: stop it, read the list until it is gone, compact it in its
    // folder, then resume it bare (no message, so no model call). The order matters: a compaction run against a session
    // still listed would fork a copy, and a resume before the compaction would compact nothing.
    [Fact]
    public async Task Compact_on_a_running_session_stops_compacts_then_resumes_it_bare()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Running, compacted by the button");
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "running"));
        rig.Cli.Compact = (id, _) =>
        {
            AppendBoundary(rig, id, rig.Clock.Now, 300_000, 20_000);
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var answer = rig.Sessions!.CompactSession(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        var done = (await answer).Value;
        Assert.True(done.Resumed);
        Assert.Equal((300_000L, 20_000L), done.Sizes.Value);
        var stop = Assert.Single(rig.Cli.Stops);
        Assert.Equal(["stop", sessionId[..8]], stop.Arguments);
        var compaction = Assert.Single(rig.Cli.Compactions);
        Assert.Equal(["-p", "--resume", sessionId, "/compact", "--model", "sonnet"], compaction.Arguments);
        Assert.Equal(@"E:\repos\Work", compaction.Folder);
        var resume = Assert.Single(rig.Cli.Resumes);
        Assert.Equal(["--bg", "--resume", sessionId], resume.Arguments);
        // A fresh read first (it decides running or not), then stop, a read until it is gone, the compaction, a read until
        // it is gone again, then the resume.
        var calls = rig.Cli.Calls;
        Assert.True(calls.IndexOf(stop) < calls.IndexOf(compaction) && calls.IndexOf(compaction) < calls.IndexOf(resume));
        Assert.Contains(calls.Skip(calls.IndexOf(stop)).TakeWhile(c => c != compaction), c => c.Arguments is ["agents", "--json"]);
        Assert.Contains(calls.Skip(calls.IndexOf(compaction)).TakeWhile(c => c != resume), c => c.Arguments is ["agents", "--json"]);
        Assert.Contains(calls.Take(calls.IndexOf(stop)).Skip(1), c => c.Arguments is ["agents", "--json"]);
    }

    // A session that is working (busy, state working) is refused after the fresh read: nothing is stopped, compacted or
    // resumed, and its turn is not lost.
    [Fact]
    public async Task Compact_on_a_working_session_is_refused_and_touches_nothing()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Working, compact refused");
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "running"));
        rig.Cli.Busy.Add(sessionId);
        rig.Begin();
        rig.RunTo(Seconds(1));

        var answer = rig.Sessions!.CompactSession(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        Assert.True((await answer).IsFailure);
        Assert.Empty(rig.Cli.Stops);
        Assert.Empty(rig.Cli.Compactions);
        Assert.Empty(rig.Cli.Resumes);
    }

    // An ENDED session is only compacted: nothing to stop, and it stays ended (no resume), costing nothing until a comment
    // or a click resumes it small.
    [Fact]
    public async Task Compact_on_an_ended_session_runs_only_the_compaction()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Ended, compacted by the button");
        rig.Cli.Compact = (id, _) =>
        {
            AppendBoundary(rig, id, rig.Clock.Now, 150_000, 9_000);
            return Result.Success("");
        };
        rig.Begin();
        rig.RunTo(Seconds(1));

        var answer = rig.Sessions!.CompactSession(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        var done = (await answer).Value;
        Assert.False(done.Resumed);
        Assert.Equal((150_000L, 9_000L), done.Sizes.Value);
        Assert.Single(rig.Cli.Compactions);
        Assert.Empty(rig.Cli.Stops);
        Assert.Empty(rig.Cli.Resumes);
    }

    // A compaction that fails must still bring a running session back: it was stopped for it, and must not stay down.
    [Fact]
    public async Task A_failed_compact_on_a_running_session_still_resumes_it()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Dead("Running, compaction fails");
        rig.Cli.Listed.Add(new Row(sessionId, @"E:\repos\Work", "running"));
        rig.Cli.Compact = (_, _) => Result.Failure<string>("claude exited with 1: boom");
        rig.Begin();
        rig.RunTo(Seconds(1));

        var answer = rig.Sessions!.CompactSession(taskId, rig.Task(taskId).Sessions.Single());
        rig.Run(Seconds(15));

        Assert.True((await answer).IsFailure);
        Assert.Single(rig.Cli.Resumes);
    }

    // Task 3cd6deba, the Clear button's stop: every listed session of the task is stopped, and the answer is success once
    // each has left the list.
    [Fact]
    public async Task Stop_task_sessions_stops_every_listed_session_of_the_task()
    {
        using var rig = new Rig();
        var (taskId, first) = rig.Dead("Two sessions");
        var second = Guid.NewGuid().ToString();
        Assert.True(rig.Tasks.Join(taskId, rig.Tasks.NewSession(second, @"E:\repos\Work")).IsSuccess);
        rig.Cli.Listed.Add(new Row(first, @"E:\repos\Work", "one"));
        rig.Cli.Listed.Add(new Row(second, @"E:\repos\Work", "two"));
        rig.Begin();
        rig.RunTo(Seconds(1));

        var answer = rig.Sessions!.StopTaskSessions(taskId);
        rig.Run(Seconds(15));

        Assert.True((await answer).IsSuccess);
        Assert.Equal(new[] { first[..8], second[..8] }.Order(), rig.Cli.Stops.Select(c => c.Arguments[1]).Order());
        Assert.Empty(rig.Cli.Listed);
    }

    // A session of the task that is working makes the whole stop refuse, so no session is stopped half way.
    [Fact]
    public async Task Stop_task_sessions_is_refused_while_one_is_working()
    {
        using var rig = new Rig();
        var (taskId, first) = rig.Dead("One idle, one working");
        var second = Guid.NewGuid().ToString();
        Assert.True(rig.Tasks.Join(taskId, rig.Tasks.NewSession(second, @"E:\repos\Work")).IsSuccess);
        rig.Cli.Listed.Add(new Row(first, @"E:\repos\Work", "one"));
        rig.Cli.Listed.Add(new Row(second, @"E:\repos\Work", "two"));
        rig.Cli.Busy.Add(second);
        rig.Begin();
        rig.RunTo(Seconds(1));

        var answer = rig.Sessions!.StopTaskSessions(taskId);
        rig.Run(Seconds(15));

        Assert.True((await answer).IsFailure);
        Assert.Empty(rig.Cli.Stops);
        Assert.Equal(2, rig.Cli.Listed.Count);
    }

    static string Release(DateTimeOffset at) =>
        "{\"type\":\"user\",\"isMeta\":true,\"usageLimitNote\":\"release\",\"timestamp\":\"" + at.ToString("O")
        + "\",\"message\":{\"role\":\"user\",\"content\":\"[Earlier usage-limit notes no longer apply.]\"}}";
}
