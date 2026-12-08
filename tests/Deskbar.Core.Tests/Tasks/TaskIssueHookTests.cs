using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// How an issue gets onto a task (task 4c1efc97), through the pipe end to end: a session's `gh issue create` puts it on
// the session's task as the side that FILED it, and `task issue` adds one by hand as the side that PICKED it up. The
// rules of the watch itself are TaskIssuesTests', the clock IssueWatchPollTests'.
public sealed class TaskIssueHookTests
{
    static readonly DateTimeOffset clock = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    const string Url3 = "https://github.com/octo-org/briefs/issues/3";

    readonly TaskService tasks = new(new MemoryTaskStore(), () => clock);

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // The shape Claude Code sends for a shell command (measured for `gh pr create`, 2026-11-25).
    static string PostToolUse(string session, string command, string stdout) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            session_id = session,
            cwd = @"C:\briefs",
            hook_event_name = "PostToolUse",
            tool_name = "Bash",
            tool_input = new { command, description = "File the issue" },
            tool_response = new { stdout, stderr = "", interrupted = false, isImage = false },
        });

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        Ran(manager, "task", "new", "Shop task", "--session", "s1", "--from", @"C:\briefs");
        return manager;
    }

    ControlReply Ran(WorkspaceManager manager, params string[] args) => new RemoteControl(manager, tasks: tasks).Execute(args);

    ControlReply Hooked(WorkspaceManager manager, string json) =>
        Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", @"C:\briefs", "--json", json);

    IReadOnlyList<TaskIssue> Issues() => tasks.Board.Tasks.Single().Issues;

    // A session's `gh issue create` puts the issue on its task as filed, seen from comment 0 on.
    [Fact]
    public void A_session_that_files_an_issue_puts_it_on_its_task()
    {
        var manager = Started();

        var reply = Hooked(manager, PostToolUse("s1", "gh issue create --repo octo-org/briefs --title x --body-file b.md", Url3 + "\n"));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var issue = Assert.Single(Issues());
        Assert.Equal("octo-org/briefs#3", issue.Link.Key);
        Assert.Equal(IssueSide.Filed, issue.Side);
        Assert.Equal(0, issue.LastComment);
    }

    // The session hears, as the hook's additionalContext, that Deskbar watches the issue it filed (task 17239085), so it
    // starts no polling loop in the turn that filed it. It used to read nothing until its next prompt line.
    [Fact]
    public void A_session_on_a_task_hears_that_deskbar_watches_the_issue_it_filed()
    {
        var manager = Started();

        var reply = Hooked(manager, PostToolUse("s1", "gh issue create --repo octo-org/briefs --title x --body-file b.md", Url3 + "\n"));

        using var json = System.Text.Json.JsonDocument.Parse(reply.Output);
        var context = json.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
        Assert.Contains("Deskbar watches briefs#3", context);
        Assert.DoesNotContain("now watches", context);
    }

    // Another session's command, or one that only views an issue, adds nothing.
    [Fact]
    public void Nothing_else_adds_an_issue()
    {
        var manager = Started();

        Hooked(manager, PostToolUse("s1", "gh issue view 3", Url3));
        Hooked(manager, PostToolUse("s2", "gh issue create --title x", Url3));

        Assert.Empty(Issues());
    }

    // `task issue <url> --session` and `task issue <id> <url>` add a picked-up issue, once; a non-link is refused; the
    // list shows it.
    [Fact]
    public void The_issue_forms_add_one_by_hand()
    {
        var manager = Started();
        var id = tasks.Board.Tasks.Single().Id.ToString()[..8];

        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "issue", Url3, "--session", "s1").ExitCode);
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "issue", id, Url3).ExitCode);
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "issue", id, "https://github.com/octo-org/briefs/issues/4").ExitCode);
        Assert.NotEqual(ControlReply.Ok, Ran(manager, "task", "issue", "#5", "--session", "s1").ExitCode);
        Assert.NotEqual(ControlReply.Ok, Ran(manager, "task", "issue", Url3).ExitCode);

        Assert.Equal(["octo-org/briefs#3", "octo-org/briefs#4"], Issues().Select(i => i.Link.Key));
        Assert.All(Issues(), i => Assert.Equal(IssueSide.Picked, i.Side));
        Assert.Contains(Url3, Ran(manager, "task", "list").Output);
    }

    // `--filed` (task cee0092e) adds an issue the task's own side filed that the hook never recorded (filed before its
    // Deskbar knew to): as the filing side, from comment 0, so the other side's comments already on it are delivered.
    // Without --session the session's form is refused rather than read as a task id.
    [Fact]
    public void The_filed_flag_adds_an_issue_as_the_filing_side()
    {
        var manager = Started();
        var id = tasks.Board.Tasks.Single().Id.ToString()[..8];

        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "issue", Url3, "--filed", "--session", "s1").ExitCode);
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "issue", id, "https://github.com/octo-org/briefs/issues/4", "--filed").ExitCode);
        var refused = Ran(manager, "task", "issue", "https://github.com/octo-org/briefs/issues/5", "--filed");

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("needs --session", refused.Output);
        Assert.Equal(["octo-org/briefs#3", "octo-org/briefs#4"], Issues().Select(i => i.Link.Key));
        Assert.All(Issues(), i =>
        {
            Assert.Equal(IssueSide.Filed, i.Side);
            Assert.Equal(0, i.LastComment);
        });
    }
}
