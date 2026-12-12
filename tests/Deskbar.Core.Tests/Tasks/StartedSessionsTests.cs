using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A SESSION ANOTHER SESSION STARTS IS THAT SESSION'S HELPER (Deskbar task 2cac9192, Core's StartedSessions has the story).
// The idle compaction trial's session started two probes with `claude --bg`; Deskbar adopted each as a task of its own,
// woke them with a stalled ask and handed both to Petre under "Went quiet". Now the starter's PostToolUse names them, the
// started session's next hook puts it on a helper subtask of the starter's task, Deskbar leaves it alone, and it closes
// once its session is gone. These run the hooks through the pipe as Claude Code calls them.
public sealed class StartedSessionsTests
{
    DateTimeOffset clock = new(2026, 12, 12, 10, 22, 0, TimeSpan.Zero);

    readonly TaskService tasks;

    public StartedSessionsTests() => tasks = new(new MemoryTaskStore(), () => clock);

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    const string Repo = @"C:\repos\TaskSpaces";
    const string Probe = "f378783d-5e68-4e49-a8b6-cbcdd695e4fc";

    // What `claude --bg --name=idle-probe-a ...` printed on 2026-12-12 (the separator as ClaudeStart measured it).
    const string Printed = "backgrounded · f378783d · idle-probe-a\n";

    static string PostToolUse(string session, string command, string stdout) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session_id"] = session,
            ["cwd"] = Repo,
            ["hook_event_name"] = "PostToolUse",
            ["tool_name"] = "Bash",
            ["tool_use_id"] = "toolu_" + Guid.NewGuid().ToString("N"),
            ["tool_input"] = new { command, description = "Start a probe" },
            ["tool_response"] = new { stdout, stderr = "", interrupted = false, isImage = false },
        });

    static string Prompt(string session) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session_id"] = session,
            ["cwd"] = Repo,
            ["hook_event_name"] = "UserPromptSubmit",
            ["prompt"] = "Reply with the word ready.",
        });

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        Ran(manager, "task", "new", "Idle compaction trial", "--session", "s1", "--from", Repo);
        return manager;
    }

    ControlReply Ran(WorkspaceManager manager, params string[] args) => new RemoteControl(manager, tasks: tasks).Execute(args);

    ControlReply Hooked(WorkspaceManager manager, string json) =>
        Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", json);

    TaskItem Trial => tasks.Board.Tasks.Single(t => t.Title == "Idle compaction trial");

    // The trial's own case: the starter runs `claude --bg`, the probe's first prompt arrives, and the probe is on a helper
    // subtask of the trial, Claude's, naming its starter, under the name it was started with.
    [Fact]
    public void A_session_started_with_claude_bg_becomes_a_helper_subtask_of_the_starters_task()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "cd /c/scratch && claude --bg --name=idle-probe-a \"Reply with the word ready.\"", Printed));

        var reply = Hooked(manager, Prompt(Probe));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var helper = tasks.Board.TaskOf(Probe).Value;
        Assert.Equal("idle-probe-a", helper.Title);
        Assert.True(helper.IsHelper);
        Assert.Equal("s1", helper.StartedBy.Value);
        Assert.Equal(Trial.Id, helper.ParentId.Value);
        Assert.True(helper.IsClaudes);
        Assert.Equal(TaskStatus.InProgress, helper.Status);
    }

    // Deskbar never writes into a helper: its prompt gets no task line (the reply is empty), unlike any other session.
    [Fact]
    public void A_helpers_prompt_is_told_nothing()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));

        var reply = Hooked(manager, Prompt(Probe));

        Assert.Equal("", reply.Output.Trim());
    }

    // A session nobody heard being started is left to the usual rules: no task until the keeper adopts it.
    [Fact]
    public void A_session_nobody_started_gets_no_helper()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "gh pr list", Printed));

        Hooked(manager, Prompt(Probe));

        Assert.True(tasks.Board.TaskOf(Probe).HasNoValue);
    }

    // The keeper's road, for a session whose hooks never spoke: its list row makes the helper, under the list's name.
    [Fact]
    public void The_keeper_makes_the_helper_from_the_list_row()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", "backgrounded · f378783d\n"));

        Assert.True(tasks.WasStarted(Probe));
        var made = tasks.TakeStarted(Probe, Repo, "probe from the list");

        Assert.Equal("probe from the list", made.Value.Title);
        Assert.False(tasks.WasStarted(Probe));
    }

    // A started session that never shows up within StartedKept is forgotten.
    [Fact]
    public void A_started_session_is_forgotten_after_StartedKept()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));

        clock += TaskService.StartedKept + TimeSpan.FromSeconds(1);

        Assert.True(tasks.TakeStarted(Probe, Repo).HasNoValue);
    }

    // The helper closes once its session has been gone for two sweeps in a row, and not before StartedSettle.
    [Fact]
    public void A_helper_closes_on_the_second_sweep_without_its_session()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));
        Hooked(manager, Prompt(Probe));
        var helper = tasks.Board.TaskOf(Probe).Value.Id;
        var running = new ClaudeAgent(Probe, "f378783d", Repo, true, false, "idle-probe-a") { HasProcess = true };
        var stopped = running with { HasProcess = false };

        tasks.Reconcile([running]);
        tasks.Reconcile([stopped]);
        Assert.True(tasks.Board.Tasks.Single(t => t.Id == helper).IsOpen);

        clock += TaskService.StartedSettle + TimeSpan.FromSeconds(1);
        tasks.Reconcile([stopped]);
        Assert.True(tasks.Board.Tasks.Single(t => t.Id == helper).IsOpen);
        tasks.Reconcile([]);

        Assert.False(tasks.Board.Tasks.Single(t => t.Id == helper).IsOpen);
        Assert.True(Trial.IsOpen);
    }

    // One sweep that misses it (a session that joined during the read) does not close it.
    [Fact]
    public void A_helper_seen_running_again_stays_open()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));
        Hooked(manager, Prompt(Probe));
        var helper = tasks.Board.TaskOf(Probe).Value.Id;
        var running = new ClaudeAgent(Probe, "f378783d", Repo, true, false, "idle-probe-a") { HasProcess = true };
        clock += TaskService.StartedSettle + TimeSpan.FromSeconds(1);

        tasks.Reconcile([]);
        tasks.Reconcile([running]);
        tasks.Reconcile([]);

        Assert.True(tasks.Board.Tasks.Single(t => t.Id == helper).IsOpen);
    }

    // Keep-warm leaves a helper out: a round would write into its session.
    [Fact]
    public void Keep_warm_leaves_a_helper_out()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));
        Hooked(manager, Prompt(Probe));

        var candidates = KeepWarm.Candidates(tasks.Board, new Dictionary<string, DateTimeOffset>(), now: clock);

        Assert.DoesNotContain(candidates, c => c.Session.Id == Probe);
    }

    // The keeper's shared rule leaves a helper alone, so it is never resumed, restarted or given up on.
    [Fact]
    public void The_keeper_leaves_a_helper_alone()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));
        Hooked(manager, Prompt(Probe));

        Assert.True(SessionKeeper.LeftAlone(tasks.Board.TaskOf(Probe).Value));
        Assert.False(SessionKeeper.LeftAlone(Trial));
    }

    // The mark survives a save.
    [Fact]
    public void StartedBy_survives_the_store()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));
        Hooked(manager, Prompt(Probe));
        var helper = tasks.Board.TaskOf(Probe).Value;

        var read = JsonTaskStore.TaskOfRow(JsonTaskStore.RowOf(helper));

        Assert.Equal("s1", read.StartedBy.Value);
        Assert.False(JsonTaskStore.TaskOfRow(JsonTaskStore.RowOf(Trial)).IsHelper);
    }

    // Review of the branch: the started session was briefed as one with no task (its SessionStart beat the starter's
    // PostToolUse), so it may run `task new` or `task join`. Either is refused, and it is on its helper.
    [Theory]
    [InlineData("new")]
    [InlineData("join")]
    public void A_started_session_cannot_take_a_task_of_its_own(string form)
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));

        var reply = Ran(manager, "task", form, form == "new" ? "Probe work" : Trial.Id.ToString(), "--session", Probe, "--from", Repo);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.True(tasks.Board.TaskOf(Probe).Value.IsHelper);
        Assert.DoesNotContain(tasks.Board.Tasks, t => t.Title == "Probe work");
    }

    // Review of the branch: the starter's refused done names its helpers with the command that ends each, and a helper
    // closing wakes no parent that did not ask to wait.
    [Fact]
    public void The_starters_done_names_its_helpers_and_their_close_wakes_no_one_unasked()
    {
        var manager = Started();
        Hooked(manager, PostToolUse("s1", "claude --bg \"hi\"", Printed));
        Hooked(manager, Prompt(Probe));
        var helper = tasks.Board.TaskOf(Probe).Value;

        Assert.Contains("`claude stop f378783d`", SubtaskWait.Refusal([helper]));

        var before = tasks.Board;
        var after = before.Close(helper.Id, clock, stoppingClaude: true, anyway: true).Value;
        Assert.Empty(SubtaskWait.NowFinished(before, after));
    }

    [Theory]
    [InlineData("claude --bg \"hi\"")]
    [InlineData("cd /c/x && claude --bg --name=probe \"hi\"")]
    [InlineData("\"$HOME/.local/bin/claude.exe\" --bg \"hi\"")]
    [InlineData("& claude --bg \"hi\"")]
    [InlineData("CLAUDE_CODE_IDLE_COMPACT_MIN_TOKENS=1000; claude --model haiku --bg \"hi\"")]
    [InlineData("CLAUDE_CODE_IDLE_COMPACT_MIN_TOKENS=1000 claude --bg \"hi\"")]
    // Review of the branch: flags inside the quoted prompt are the prompt's, and so are its separators.
    [InlineData("claude --bg \"build it with dotnet build -c Release -warnaserror\"")]
    [InlineData("claude --bg --name=\"idle probe\" \"run ls; then reply -r ready && stop\"")]
    public void Commands_that_start_a_background_session(string command) =>
        Assert.Equal(["f378783d"], StartedSessions.In(command, Printed).Select(s => s.ShortId));

    [Theory]
    [InlineData("claude --bg --resume f378783d")]
    [InlineData("claude -r f378783d --bg")]
    [InlineData("claude -p \"hi\"")]
    [InlineData("echo claude --bg")]
    [InlineData("grep -n 'claude --bg' notes.md")]
    [InlineData("claude \"--bg is the flag\"")]
    [InlineData("claude --bg --continue")]
    public void Commands_that_start_nothing(string command) =>
        Assert.Empty(StartedSessions.In(command, Printed));

    [Fact]
    public void The_name_is_read_whatever_the_separator_decoded_as() =>
        Assert.Equal("idle probe ნაბიჯი", StartedSessions.In("claude --bg x", "backgroundedÂ·f378783dÂ·idle probe ნაბიჯი").Single().Name);
}
