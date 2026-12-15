using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Remote;

// WHERE A TASK SHOULD RUN (Deskbar task baf4e710): the placement check's prompt, its call and how its answer is read, the
// line a session on a server reads about moving itself back, and `task restart --after-turn`, the command it runs.
public sealed class PlacementCheckTests
{
    static readonly DateTimeOffset Clock = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);

    static TaskItem TaskOf(string title, string description = "") =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, TaskStatus.Backlog, "", Maybe<string>.None, Clock, Clock, Clock, [], []) { Description = description };

    // Claude Code's result document around the model's text, as `--output-format json` prints it.
    static string Output(string text, bool error = false) =>
        JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = error, result = text });

    // --- how the answer is read -----------------------------------------------------------------------------------

    [Fact]
    public void This_pc_reads_as_needing_this_pc_with_its_reason()
    {
        var need = PlacementCheck.Parse(Output("{\"where\":\"this_pc\",\"reason\":\"It reads production logs.\"}"), [Server]);

        Assert.True(need.IsSuccess);
        Assert.True(need.Value.ThisPc);
        Assert.Equal("here", need.Value.Where);
        Assert.Equal("It reads production logs.", need.Value.Reason);
    }

    [Fact]
    public void Anywhere_reads_as_not_needing_this_pc_even_in_a_code_fence()
    {
        var need = PlacementCheck.Parse(Output("```json\n{\"where\":\"anywhere\",\"reason\":\"A code change.\"}\n```"), [Server]);

        Assert.True(need.IsSuccess);
        Assert.False(need.Value.Pins);
    }

    // A server the person's notes send this kind of work to (Petre: "it may actually need the remote pc, when it's about
    // migrations in stock repo"): its name, or one of its labels, comes back as the pin.
    [Theory]
    [InlineData("IT-PC094")]
    [InlineData("it-pc094")]
    [InlineData("infisical")]
    public void A_paired_servers_name_or_label_is_the_pin(string word)
    {
        var need = PlacementCheck.Parse(Output($"{{\"where\":\"{word}\",\"reason\":\"Stock migrations run there.\"}}"), [Server]);

        Assert.True(need.IsSuccess);
        Assert.True(need.Value.Pins);
        Assert.False(need.Value.ThisPc);
        Assert.Equal(word, need.Value.Where);
    }

    [Theory]
    [InlineData("{\"where\":\"VPS-9\",\"reason\":\"a machine never shown\"}")]
    [InlineData("{\"where\":\"server\",\"reason\":\"x\"}")]
    [InlineData("no JSON at all")]
    [InlineData("{\"reason\":\"no where\"}")]
    public void An_answer_that_is_neither_decides_nothing(string text) =>
        Assert.True(PlacementCheck.Parse(Output(text), [Server]).IsFailure);

    [Fact]
    public void A_run_that_reported_an_error_decides_nothing() =>
        Assert.True(PlacementCheck.Parse(Output("{\"where\":\"this_pc\",\"reason\":\"x\"}", error: true), [Server]).IsFailure);

    // --- what it is shown and how it is called ----------------------------------------------------------------------

    static readonly ServerLink Server = new(Guid.NewGuid(), "IT-PC094", new LinkStatus(LinkState.Connected, "100.64.0.2:47821"))
    {
        Host = new HostInfo(HostOs.Windows, "IT-PC094", "2.6.236", new ValueList<string>(["infisical"])),
    };

    [Fact]
    public void The_prompt_carries_the_task_the_workspace_and_every_server_with_its_labels()
    {
        var prompt = PlacementCheck.Prompt(TaskOf("Answer thread 212", "Read the today page in production."), "iam.ge", "DESKTOP-1", [Server]);

        Assert.Contains("Title: Answer thread 212", prompt);
        Assert.Contains("Description: Read the today page in production.", prompt);
        Assert.Contains("Workspace: iam.ge", prompt);
        Assert.Contains("THIS PC (DESKTOP-1)", prompt);
        Assert.Contains("- IT-PC094 (labels: infisical, windows)", prompt);
        Assert.Contains("{\"where\":\"this_pc|anywhere|<server name>\"", prompt);
        Assert.DoesNotContain("What the person says", prompt);
    }

    [Fact]
    public void The_prompt_carries_the_persons_hints_and_this_pcs_labels()
    {
        var prompt = PlacementCheck.Prompt(TaskOf("Add a column"), "Stock", "DESKTOP-1", [Server],
            "Migrations in the stock repo run on IT-PC094.", ["office"]);

        Assert.Contains("What the person says each machine is for (this outranks the defaults above): Migrations in the stock repo run on IT-PC094.", prompt);
        Assert.Contains("Its labels: office.", prompt);
    }

    [Fact]
    public void The_call_is_the_triages_lean_one_shot_on_haiku()
    {
        var arguments = PlacementCheck.Arguments("the prompt", "1b4e28ba-2fa1-11d2-883f-0016d3cca427");

        Assert.Equal(TaskTriage.Arguments("the prompt", "1b4e28ba-2fa1-11d2-883f-0016d3cca427").Count, arguments.Count);
        Assert.Contains("haiku", arguments);
        Assert.DoesNotContain("sonnet", arguments);
        Assert.Equal("the prompt", arguments[^1]);
    }

    // --- the session on a server ----------------------------------------------------------------------------------

    [Fact]
    public void A_start_on_a_server_ends_its_first_message_with_how_to_move_back()
    {
        var task = TaskOf("Check errors");
        var arguments = ClaudeStart.Arguments(task, "opus");

        var onServer = ClaudeStart.OnServer(arguments, task.Id, "DESKTOP-1");

        Assert.Equal(arguments.Count, onServer.Count);
        Assert.Equal(arguments.Take(arguments.Count - 1), onServer.Take(onServer.Count - 1));
        Assert.StartsWith(arguments[^1] + "\n", onServer[^1]);
        Assert.Contains($"deskbar task restart {task.Id} --on here --after-turn", onServer[^1]);
    }

    // `task restart <id> --on here --after-turn`, with or without the --session a session's command carries: the app's
    // after-turn form; without --after-turn the plain restart, as before; anything else the usage line.
    [Fact]
    public void Task_restart_after_turn_goes_to_the_apps_after_turn_move()
    {
        var tasks = new TaskService(new MemoryTaskStore(), () => Clock);
        var item = tasks.AddNote("needs production", Maybe<Guid>.None).Value;
        var asked = new List<string>();
        var commands = new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
        {
            RestartOn = (_, where) =>
            {
                asked.Add($"now {where}");
                return "Restarting.";
            },
            RestartAfterTurn = (_, where) =>
            {
                asked.Add($"after {where}");
                return "Queued.";
            },
        };
        var control = new RemoteControl(new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore()),
            tasks: tasks, taskSessions: commands);
        var id = item.Id.ToString();

        var queued = control.Execute(["task", "restart", id, "--on", "here", "--after-turn"]);
        Assert.Equal(ControlReply.Ok, queued.ExitCode);
        Assert.Equal("Queued.", JsonDocument.Parse(queued.Output).RootElement.GetProperty("outcome").GetString());
        control.Execute(["task", "restart", id, "--on", "here", "--after-turn", "--session", "abc"]);
        control.Execute(["task", "restart", id, "--on", "here", "--session", "abc", "--after-turn"]);
        control.Execute(["task", "restart", id, "--on", "here", "--session", "abc"]);
        Assert.Contains("--on <machine|here>", control.Execute(["task", "restart", id, "--on", "here", "--later"]).Output);

        Assert.Equal(["after here", "after here", "after here", "now here"], asked);
    }

    // Deskbar-reports #108: the session a restart would move, running the plain `task restart <id> --on <where>` on itself,
    // gets the after-turn form, since it is always in a turn while it runs the command. Told by its --session or by the
    // `--caller-session` the client adds (a hosted session's comes from HostedCallRunner). Any other caller: the plain move.
    [Fact]
    public void Task_restart_from_the_tasks_own_session_waits_for_its_turn_to_end()
    {
        var tasks = new TaskService(new MemoryTaskStore(), () => Clock);
        var item = tasks.AddNote("needs production", Maybe<Guid>.None).Value;
        Assert.True(tasks.Join(item.Id, new TaskSession("own-session", "C:\\repo", Clock, Maybe<DateTimeOffset>.None)).IsSuccess);
        var asked = new List<string>();
        var commands = new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
        {
            RestartOn = (_, where) =>
            {
                asked.Add($"now {where}");
                return "Restarting.";
            },
            RestartAfterTurn = (_, where) =>
            {
                asked.Add($"after {where}");
                return "Queued.";
            },
        };
        var control = new RemoteControl(new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore()),
            tasks: tasks, taskSessions: commands);
        var id = item.Id.ToString();

        var own = control.Execute(["task", "restart", id, "--on", "here", ControlArguments.CallerSessionOption, "own-session"]);
        Assert.Equal(ControlReply.Ok, own.ExitCode);
        Assert.Equal("Queued.", JsonDocument.Parse(own.Output).RootElement.GetProperty("outcome").GetString());
        control.Execute(["task", "restart", id, "--on", "here", "--session", "own-session"]);
        control.Execute(["task", "restart", id, "--on", "here", ControlArguments.CallerSessionOption, "another"]);
        control.Execute(["task", "restart", id, "--on", "here", "--session", "another"]);
        control.Execute(["task", "restart", id, "--on", "here"]);

        Assert.Equal(["after here", "after here", "now here", "now here", "now here"], asked);
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }
}
