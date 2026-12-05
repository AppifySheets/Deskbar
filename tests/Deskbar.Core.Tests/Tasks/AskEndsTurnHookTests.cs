using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// THE ASK ENDS THE TURN, SAID BY THE HOOK (task 283c3505; RemoteControl.EndTurnText and AskEndsTurn have the story). Half
// the sessions send `task ask`'s reply to /dev/null and never read its `endTurn` field, so the PostToolUse hook says the
// same words right after the command that asked. These run the hook through the pipe end to end, as Claude Code calls it.
// The field itself is pinned by RemoteControlClaudeHookTests; it was once lost in a merge conflict together with its
// tests, so if one of these fails after a rebase, the conflict dropped the guard: put it back, do not delete the test.
public sealed class AskEndsTurnHookTests
{
    DateTimeOffset clock = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    readonly TaskService tasks;

    public AskEndsTurnHookTests() => tasks = new(new MemoryTaskStore(), () => clock);

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // The question as the 83101afc session asked it on 2026-12-05: the shim in a variable, the text in a heredoc and the
    // reply sent to /dev/null, so only the hook could reach it.
    const string DroppedReplyAsk =
        "D=\"$APPDATA/Deskbar/deskbar.cmd\"; S=s1\n\"$D\" task ask - --session $S <<'EOF' >/dev/null\nTurn updates back on?\n--options\nYes\nNo\nEOF\n"
        + "printf 'Waiting\\n' | \"$D\" task status-line - --session $S >/dev/null; echo ok";

    // The shape Claude Code sends for a shell command (measured for `gh pr create`, 2026-11-25); agent_id only for a subagent.
    static string PostToolUse(string session, string command, string stdout, string? agent = null) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session_id"] = session,
            ["cwd"] = @"C:\site",
            ["hook_event_name"] = "PostToolUse",
            ["tool_name"] = "Bash",
            ["tool_input"] = new { command, description = "Ask on the task" },
            ["tool_response"] = new { stdout, stderr = "", interrupted = false, isImage = false },
            ["agent_id"] = agent,
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value));

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        Ran(manager, "task", "new", "Certificate error", "--session", "s1", "--from", @"C:\site");
        return manager;
    }

    ControlReply Ran(WorkspaceManager manager, params string[] args) => new RemoteControl(manager, tasks: tasks).Execute(args);

    ControlReply Hooked(WorkspaceManager manager, string json) =>
        Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", @"C:\site", "--json", json);

    static string ContextOf(ControlReply reply)
    {
        using var json = System.Text.Json.JsonDocument.Parse(reply.Output);
        return json.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
    }

    // The case that was reported: a session that dropped the ask's reply still hears, right after the command, that the
    // turn needs no report.
    [Fact]
    public void A_session_that_dropped_the_asks_reply_hears_to_end_the_turn_from_the_hook()
    {
        var manager = Started();
        Ran(manager, "task", "ask", "Turn updates back on?", "--session", "s1");

        var reply = Hooked(manager, PostToolUse("s1", DroppedReplyAsk, "ok\n"));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(RemoteControl.EndTurnText, ContextOf(reply));
    }

    // Nothing to say when the command did not ask, or asked and was refused: the task is not waiting on the user then.
    [Fact]
    public void A_command_that_asked_nothing_or_was_refused_hears_nothing()
    {
        var manager = Started();

        Assert.Equal("", Hooked(manager, PostToolUse("s1", DroppedReplyAsk, "ok\n")).Output);
        Ran(manager, "task", "ask", "Turn updates back on?", "--session", "s1");
        Assert.Equal("", Hooked(manager, PostToolUse("s1", "deskbar.cmd task status-line - --session s1", "")).Output);
    }

    // Only right after a REAL ask (review of the branch): with a question asked earlier still open, a refused second ask
    // (five options) or a grep that merely mentions `task ask` must not tell the working session to stop.
    [Fact]
    public void An_older_open_question_does_not_end_a_later_turn()
    {
        var manager = Started();
        Ran(manager, "task", "ask", "Turn updates back on?", "--session", "s1");
        clock += TimeSpan.FromMinutes(20);

        var refused = Ran(manager, "task", "ask", "Which?\n--options\na\nb\nc\nd\ne", "--session", "s1");

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Equal("", Hooked(manager, PostToolUse("s1", "\"$D\" task ask - --session $S <<'EOF' >/dev/null\nWhich?\nEOF", "")).Output);
        Assert.Equal("", Hooked(manager, PostToolUse("s1", "grep -rn \"task ask\" src", "src/a.cs: task ask")).Output);
    }

    // A second question asked while the first still stands is a fresh ask, and a compound command that goes on for a
    // while after asking is still within the two minutes.
    [Fact]
    public void A_new_question_over_an_open_one_is_fresh_again()
    {
        var manager = Started();
        Ran(manager, "task", "ask", "Turn updates back on?", "--session", "s1");
        clock += TimeSpan.FromMinutes(20);
        Ran(manager, "task", "ask", "Run the script as admin?", "--session", "s1");
        clock += TimeSpan.FromSeconds(90);

        Assert.Equal(RemoteControl.EndTurnText, ContextOf(Hooked(manager, PostToolUse("s1", DroppedReplyAsk, "ok\n"))));
    }

    // A subagent's tool call carries its parent's session id, but "end your turn" there would stop the helper.
    [Fact]
    public void A_subagents_ask_hears_nothing()
    {
        var manager = Started();
        Ran(manager, "task", "ask", "Turn updates back on?", "--session", "s1");

        Assert.Equal("", Hooked(manager, PostToolUse("s1", DroppedReplyAsk, "ok\n", agent: "a1")).Output);
    }

    // A session with no task (or someone else's session) asks nothing of anyone's board, so it hears nothing.
    [Fact]
    public void A_session_without_a_task_hears_nothing()
    {
        var manager = Started();
        Ran(manager, "task", "ask", "Turn updates back on?", "--session", "s1");

        Assert.Equal("", Hooked(manager, PostToolUse("s2", DroppedReplyAsk, "ok\n")).Output);
    }

    // The command check: the two words `task ask` in any of the ways sessions call the shim, never a lookalike.
    [Theory]
    [InlineData("deskbar.cmd task ask - --session s1", true)]
    [InlineData("& \"$env:APPDATA\\Deskbar\\deskbar.cmd\" task ask - --session s1 | Out-Null", true)]
    [InlineData("\"$D\" task ask --again --session $S >/dev/null", true)]
    [InlineData("deskbar task  ask - --deploy --session s1", true)]
    [InlineData("deskbar.cmd task answered --session s1", false)]
    [InlineData("echo the task asks nothing", false)]
    [InlineData("gh pr create --fill", false)]
    public void The_command_check_reads_task_ask_however_the_shim_is_called(string command, bool asks) =>
        Assert.Equal(asks, TaskAsks.In(Maybe.From(command)));
}
