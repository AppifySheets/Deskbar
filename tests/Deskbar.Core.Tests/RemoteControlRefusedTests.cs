using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// Auto mode's refusal goes to the user (task 686bc5c6): the PermissionDenied hook records the call and answers retry,
// and the same call's PreToolUse (claude-retry) answers "ask" once. Hard properties held here: only the refused call
// asks, only once, only while the permission card could show it; nothing else ever gets an answer from claude-retry.
public sealed class RemoteControlRefusedTests : IDisposable
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly string root = Path.Combine(Path.GetTempPath(), "deskbar-refused-" + Guid.NewGuid().ToString("N"));
    DateTimeOffset clock = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    readonly TaskService tasks;
    readonly PermissionDesk desk;
    readonly CommentInbox inbox;

    const string Session = "abcdef12-3456-7890";
    const string Job = @"C:\Users\x\.claude\jobs\abcdef12";
    const string Repo = @"C:\repos\proj1";
    const string Command = "dotnet script refile.csx 139";

    public RemoteControlRefusedTests()
    {
        tasks = new TaskService(new MemoryTaskStore(), () => clock);
        desk = new PermissionDesk(Path.Combine(root, "permission"), () => clock);
        inbox = new CommentInbox(Path.Combine(root, "inbox"), () => clock);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, true);
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // Everything on, as RemoteControlPermissionTests sets it up: the permission setting, the Inbox look, a task.
    WorkspaceManager Ready(bool permissions = true, bool inboxLook = true, bool task = true)
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
        Assert.True(manager.SetClaudePermissions(permissions).IsSuccess);
        manager.SaveTasksPanel(TasksPanelState.Default with { Inbox = inboxLook });
        if (task) Assert.True(tasks.Create("Re-file message 139", Maybe<Guid>.None, tasks.NewSession(Session, Repo)).IsSuccess);
        return manager;
    }

    RemoteControl Control(WorkspaceManager manager) => new(manager, tasks: tasks, permissions: desk, inbox: inbox);

    static string Hook(string hookEvent, string command = Command, string description = "Re-file it", string tool = "Bash") =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["session_id"] = Session,
            ["transcript_path"] = "t",
            ["cwd"] = Repo,
            ["permission_mode"] = "auto",
            ["hook_event_name"] = hookEvent,
            ["tool_name"] = tool,
            ["tool_input"] = new Dictionary<string, string> { ["command"] = command, ["description"] = description },
        });

    // A background session's calls: its job folder names it, so the hook is not headless.
    static string[] Denied(string json, string entry = "cli", string job = Job) =>
        ["claude-hook", "--entry", entry, "--attended", "0", "--job", job, "--from", Repo, "--json", json];

    static string[] Retried(string json) =>
        ["claude-retry", "--entry", "cli", "--attended", "0", "--job", Job, "--from", Repo, "--json", json];

    string Marker => Path.Combine(root, "inbox", Session + RefusedCalls.MarkerExtension);

    static JsonElement Output(ControlReply reply) => JsonDocument.Parse(reply.Output).RootElement.GetProperty("hookSpecificOutput");

    [Fact]
    public void A_refused_call_is_answered_retry_and_its_retry_asks_once()
    {
        var control = Control(Ready());

        var denied = control.Execute(Denied(Hook("PermissionDenied")));
        Assert.Equal("PermissionDenied", Output(denied).GetProperty("hookEventName").GetString());
        Assert.True(Output(denied).GetProperty("retry").GetBoolean());
        Assert.True(File.Exists(Marker));

        // The retry's description is the model's own words again, and differs: the call is still the same.
        var asked = control.Execute(Retried(Hook("PreToolUse", description: "Retry the re-file")));
        Assert.Equal("ask", Output(asked).GetProperty("permissionDecision").GetString());
        Assert.False(File.Exists(Marker));

        Assert.Equal("", control.Execute(Retried(Hook("PreToolUse"))).Output);
    }

    [Fact]
    public void Another_call_gets_no_answer_and_the_record_waits_for_its_own_retry()
    {
        var control = Control(Ready());
        control.Execute(Denied(Hook("PermissionDenied")));

        Assert.Equal("", control.Execute(Retried(Hook("PreToolUse", command: "git status"))).Output);
        Assert.True(File.Exists(Marker));
        Assert.Equal("ask", Output(control.Execute(Retried(Hook("PreToolUse")))).GetProperty("permissionDecision").GetString());
    }

    // The same call refused twice (its first retry never reached Deskbar) asks once, not twice: a second ask after the
    // user approved would undo a "don't ask again" they just gave.
    [Fact]
    public void The_same_call_refused_twice_asks_once()
    {
        var control = Control(Ready());
        control.Execute(Denied(Hook("PermissionDenied")));
        control.Execute(Denied(Hook("PermissionDenied")));

        Assert.Equal("ask", Output(control.Execute(Retried(Hook("PreToolUse")))).GetProperty("permissionDecision").GetString());
        Assert.Equal("", control.Execute(Retried(Hook("PreToolUse"))).Output);
    }

    // A session that ended makes no retry: its records and marker go with it.
    [Fact]
    public void A_session_end_takes_its_refusals_and_marker()
    {
        var control = Control(Ready());
        control.Execute(Denied(Hook("PermissionDenied")));

        control.Execute(Denied(Hook("SessionEnd")));

        Assert.False(File.Exists(Marker));
        Assert.Equal("", control.Execute(Retried(Hook("PreToolUse"))).Output);
    }

    [Fact]
    public void A_record_lapses_and_takes_its_marker_with_it()
    {
        var control = Control(Ready());
        control.Execute(Denied(Hook("PermissionDenied")));

        clock += RefusedCalls.Lifetime + TimeSpan.FromSeconds(1);

        Assert.Equal("", control.Execute(Retried(Hook("PreToolUse"))).Output);
        Assert.False(File.Exists(Marker));
    }

    // Each case where the question could not reach the user keeps the refusal as it was: no retry, no marker.
    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void Without_the_card_the_refusal_stands(bool permissions, bool inboxLook, bool task)
    {
        var control = Control(Ready(permissions, inboxLook, task));

        Assert.Equal("", control.Execute(Denied(Hook("PermissionDenied"))).Output);
        Assert.False(File.Exists(Marker));
        Assert.Equal("", control.Execute(Retried(Hook("PreToolUse"))).Output);
    }

    // `claude -p` cannot show a dialog: an "ask" there is a refusal again, so nothing is recorded.
    [Fact]
    public void A_headless_refusal_stands()
    {
        var control = Control(Ready());

        Assert.Equal("", control.Execute(Denied(Hook("PermissionDenied"), entry: "sdk-cli", job: "")).Output);
        Assert.False(File.Exists(Marker));
    }

    // Only a PreToolUse is answered by claude-retry; any other event that reaches it is not a call about to run.
    [Fact]
    public void Claude_retry_answers_nothing_but_a_pre_tool_use()
    {
        var control = Control(Ready());
        control.Execute(Denied(Hook("PermissionDenied")));

        Assert.Equal("", control.Execute(Retried(Hook("PostToolUse"))).Output);
        Assert.True(File.Exists(Marker));
    }

    [Fact]
    public void A_tool_other_than_a_shell_is_keyed_by_its_input_without_the_description()
    {
        static Maybe<string> Key(string json) => RefusedCalls.KeyOf(JsonDocument.Parse(json).RootElement);

        var first = Key("""{"tool_name":"Write","tool_input":{"file_path":"a.txt","content":"x","description":"one"}}""");
        var again = Key("""{"tool_name":"Write","tool_input":{"file_path":"a.txt","content":"x","description":"two"}}""");
        var other = Key("""{"tool_name":"Write","tool_input":{"file_path":"b.txt","content":"x"}}""");

        Assert.Equal(first, again);
        Assert.NotEqual(first, other);
        Assert.True(Key("""{"tool_name":"Bash"}""").HasNoValue);
    }
}
