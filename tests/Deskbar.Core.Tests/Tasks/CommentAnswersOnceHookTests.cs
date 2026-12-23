using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tests.Tasks;

// THE ANSWER GOES ONCE, IN THE CLOSING REPLY (RemoteControl.CommentAnswersOnce): the PostToolUse hook after `task comment`,
// and the `answers` field of the `task join` / `task new` replies, run through the pipe end to end.
public sealed class CommentAnswersOnceHookTests
{
    DateTimeOffset clock = new(2026, 12, 5, 10, 0, 0, TimeSpan.Zero);

    readonly TaskService tasks;
    readonly WorkspaceManager manager;

    public CommentAnswersOnceHookTests()
    {
        tasks = new(new MemoryTaskStore(), () => clock);
        manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    const string Commented = "\"$D\" task comment - --session $S <<'EOF'\nThe answer.\nEOF";

    ControlReply Ran(params string[] args) => new RemoteControl(manager, tasks: tasks).Execute(args);

    string Hooked(string command, string session = "s1", string? agent = null) =>
        Ran("claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", @"C:\site", "--json",
            System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["session_id"] = session,
                ["cwd"] = @"C:\site",
                ["hook_event_name"] = "PostToolUse",
                ["tool_name"] = "Bash",
                ["tool_input"] = new { command },
                ["tool_response"] = new { stdout = "", stderr = "" },
                ["agent_id"] = agent,
            }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value))).Output;

    TaskComment Comment()
    {
        Ran("task", "new", "Certificate error", "--session", "s1", "--from", @"C:\site");
        Ran("task", "comment", "The answer.", "--session", "s1");
        return tasks.Board.Tasks.Single().Comments.Single();
    }

    [Fact]
    public void A_session_that_commented_hears_how_to_settle_that_comment_and_can()
    {
        var comment = Comment();

        Assert.Contains($"deskbar.cmd task comment-settle {comment.Id} --session s1", Hooked(Commented));

        Assert.Equal(ControlReply.Ok, Ran("task", "comment-settle", comment.Id.ToString(), "--session", "s1").ExitCode);
        Assert.True(tasks.Board.Tasks.Single().Comments.Single().Settled.HasValue);
        Assert.Equal("", Hooked(Commented));
    }

    [Fact]
    public void Other_commands_sessions_and_subagents_and_old_comments_hear_nothing()
    {
        var comment = Comment();

        Assert.Equal("", Hooked($"deskbar.cmd task comment-settle {comment.Id} --session s1"));
        Assert.Equal("", Hooked($"deskbar.cmd task comment-edit {comment.Id} text"));
        Assert.Equal("", Hooked(Commented, session: "s2"));
        Assert.Equal("", Hooked(Commented, agent: "a1"));
        clock += TimeSpan.FromMinutes(3);
        Assert.Equal("", Hooked(Commented));
    }

    [Fact]
    public void A_command_that_asked_and_commented_hears_only_the_asks_words()
    {
        Comment();
        Ran("task", "ask", "Run it as admin?", "--session", "s1");

        using var json = System.Text.Json.JsonDocument.Parse(Hooked(Commented + "\n\"$D\" task ask - --session $S"));

        Assert.Equal(RemoteControl.EndTurnText,
            json.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString());
    }

    // An ask ends the turn with no reply, so a comment after it must not call for one.
    [Fact]
    public void A_comment_while_a_question_waits_hears_nothing()
    {
        Comment();
        Ran("task", "ask", "Run it as admin?", "--session", "s1");
        Ran("task", "comment", "A note.", "--session", "s1");

        Assert.Equal("", Hooked(Commented));
    }

    [Fact]
    public void The_new_and_join_replies_say_first_where_the_answer_goes()
    {
        var created = Ran("task", "new", "Certificate error", "--session", "s1", "--from", @"C:\site");
        var joined = Ran("task", "join", tasks.Board.Tasks.Single().Id.ToString(), "--session", "s1", "--from", @"C:\site");

        Assert.All(new[] { created, joined }, reply =>
        {
            using var json = System.Text.Json.JsonDocument.Parse(reply.Output);
            var first = json.RootElement.EnumerateObject().First();
            Assert.Equal("answers", first.Name);
            Assert.Contains("closing reply", first.Value.GetString());
        });
    }
}
