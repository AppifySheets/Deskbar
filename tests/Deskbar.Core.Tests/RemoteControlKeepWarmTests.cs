using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests;

// A keep-warm round's hooks (task c7626c04, RemoteControl.KeptWarm, KeepWarmDesk): a round is a real turn, and every
// hook it runs must add no context, deliver nothing, count as no reply and change no task. The same session's hooks
// without the round, or after a real prompt, behave as always.
public sealed class RemoteControlKeepWarmTests : IDisposable
{
    const string Repo = @"C:\repos\TaskSpaces";
    readonly TaskService tasks = new(new MemoryTaskStore(), () => new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));
    readonly KeepWarmDesk desk = new();
    readonly string inboxFolder = Path.Combine(Path.GetTempPath(), "deskbar-keepwarm-" + Guid.NewGuid().ToString("N"));
    readonly WorkspaceManager manager;

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    public RemoteControlKeepWarmTests()
    {
        manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
    }

    public void Dispose()
    {
        if (Directory.Exists(inboxFolder)) Directory.Delete(inboxFolder, true);
    }

    RemoteControl Control(bool withDesk = true) =>
        new(manager, tasks: tasks, inbox: new CommentInbox(inboxFolder, () => DateTimeOffset.UtcNow),
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                KeepWarm = withDesk ? desk : null,
            });

    static string HookOf(string hookEvent, string session, string? source = null, string extra = "") =>
        $$"""{"session_id":"{{session}}","cwd":"C:\\repos\\TaskSpaces","hook_event_name":"{{hookEvent}}"{{(source is null ? "" : $",\"source\":\"{source}\"")}}{{extra}}}""";

    static string PromptField(string prompt) => ",\"prompt\":" + System.Text.Json.JsonSerializer.Serialize(prompt);

    string Hooked(string hookEvent, string session = "s1", string? source = null, string extra = "", bool withDesk = true) =>
        Control(withDesk).Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo,
            "--json", HookOf(hookEvent, session, source, extra)]).Output;

    string Waited(string session) =>
        Control().Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("Stop", session)]).Output;

    // A task in progress on session s1, and the same task waiting on the user with a question.
    TaskItem InProgress()
    {
        var made = Control().Execute(["task", "new", "Tasks board", "--session", "s1", "--from", Repo]);
        Assert.Equal(ControlReply.Ok, made.ExitCode);
        return tasks.Board.Tasks.Single();
    }

    TaskItem Waiting()
    {
        var task = InProgress();
        Assert.Equal(ControlReply.Ok, Control().Execute(["task", "ask", "Merge it?", "--session", "s1", "--from", Repo]).ExitCode);
        return tasks.Board.Tasks.Single(t => t.Id == task.Id);
    }

    void Resumed(TaskItem task, string session = "s1") =>
        desk.Begin(new KeepWarmDesk.Call(task.Id, session, Repo, Resumed: true, tasks.Now));

    [Fact]
    public void The_resumed_sessions_start_gets_no_briefing()
    {
        var task = InProgress();
        Assert.NotEqual("", Hooked("SessionStart", source: "resume"));

        Resumed(task);

        Assert.Equal("", Hooked("SessionStart", source: "resume"));
        Assert.Equal("", Hooked("SessionStart", "fork-id", source: "fork"));
    }

    [Fact]
    public void The_marked_prompt_adds_nothing_starts_no_turn_and_is_no_reply()
    {
        var task = Waiting();
        Resumed(task);

        var output = Hooked("UserPromptSubmit", extra: PromptField(SessionBriefing.KeepWarm(task.Id)));

        Assert.Equal("", output);
        Assert.False(tasks.TurnsStarted.ContainsKey("s1"));
        var after = tasks.Board.Tasks.Single();
        Assert.Equal(TaskStatus.WaitingOnYou, after.Status);
        Assert.Equal("Merge it?", after.Question.Value);
        Assert.True(desk.InTurn("s1"));
    }

    [Fact]
    public void The_rounds_stop_is_quiet_tells_the_reply_and_ends_no_turn()
    {
        var task = InProgress();
        Resumed(task);
        var heard = new List<string>();
        using var _ = desk.Replied.Subscribe(heard.Add);
        Hooked("UserPromptSubmit", extra: PromptField(SessionBriefing.KeepWarm(task.Id)));

        // In progress and Claude's, a Stop is normally blocked with the parked nudge.
        Assert.Equal("", Hooked("Stop"));
        Assert.Equal(["s1"], heard);
        Assert.False(tasks.TurnsEnded.ContainsKey("s1"));
        Assert.Equal("", Hooked("Notification"));
    }

    [Fact]
    public void A_resumed_round_gets_no_waiter_so_its_inbox_is_not_handed_over()
    {
        var task = InProgress();
        Resumed(task);
        Hooked("UserPromptSubmit", extra: PromptField(SessionBriefing.KeepWarm(task.Id)));

        Assert.Equal("", Waited("s1").Trim());
        Assert.StartsWith("s2 ", Waited("s2"));
    }

    // Task 9884f7ec, review of the branch: the waiter also registers on SessionStart now, which comes BEFORE the round's
    // marked prompt, so the round's start must hold it back by itself, and its fork's too, or the start waiter would hand
    // the round the inbox's held work. Another session's start still gets its waiter.
    [Fact]
    public void A_resumed_rounds_start_gets_no_waiter()
    {
        var task = InProgress();
        Resumed(task);
        string StartWaited(string session, string source) =>
            Control().Execute(["claude-wait", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf("SessionStart", session, source)]).Output;

        Assert.Equal("", StartWaited("s1", "resume").Trim());
        Assert.Equal("", StartWaited("fork-id", "fork").Trim());
        Assert.False(File.Exists(Path.Combine(inboxFolder, "s1.gen")));
        Assert.StartsWith("s2 ", StartWaited("s2", "resume"));
    }

    [Fact]
    public void A_copy_under_a_new_id_joins_its_task_quietly_and_is_the_rounds()
    {
        var task = InProgress();
        Resumed(task);

        Assert.Equal("", Hooked("UserPromptSubmit", "copy-1", extra: PromptField(SessionBriefing.KeepWarm(task.Id))));

        Assert.Contains(tasks.Board.Tasks.Single().Sessions, s => s.Id == "copy-1");
        Assert.Equal(TaskStatus.InProgress, tasks.Board.Tasks.Single().Status);
        Assert.True(desk.InFlight.Value.Names("copy-1"));
        Assert.True(desk.HoldsWaiter("copy-1"));
    }

    // The user typing in the session after a round is work again: the Stop rules apply as always.
    [Fact]
    public void A_real_prompt_ends_the_rounds_mark()
    {
        var task = InProgress();
        Resumed(task);
        Hooked("UserPromptSubmit", extra: PromptField(SessionBriefing.KeepWarm(task.Id)));

        Hooked("UserPromptSubmit", extra: PromptField("carry on"));

        Assert.False(desk.InTurn("s1"));
        Assert.True(tasks.TurnsStarted.ContainsKey("s1"));
        Assert.Contains("block", Hooked("Stop"));
    }

    // Without a desk (a copy with no Claude sessions), the marked prompt still never counts as the user replying.
    [Fact]
    public void Without_a_desk_the_marked_prompt_is_still_deskbars()
    {
        var task = Waiting();

        Hooked("UserPromptSubmit", extra: PromptField(SessionBriefing.KeepWarm(task.Id)), withDesk: false);

        Assert.Equal(TaskStatus.WaitingOnYou, tasks.Board.Tasks.Single().Status);
        Assert.False(SessionBriefing.FromTheUser(SessionBriefing.KeepWarm(task.Id)));
    }

    // --- keep-warm on|off|status ----------------------------------------------------------------------------------

    [Fact]
    public void The_setting_is_on_by_default_and_switches()
    {
        Assert.True(manager.State.ClaudeKeepWarm);

        Assert.Equal(ControlReply.Ok, Control().Execute(["keep-warm", "off"]).ExitCode);
        Assert.False(manager.State.ClaudeKeepWarm);
        Assert.Equal(ControlReply.Ok, Control().Execute(["keep-warm", "on"]).ExitCode);
        Assert.True(manager.State.ClaudeKeepWarm);
        Assert.NotEqual(ControlReply.Ok, Control().Execute(["keep-warm", "maybe"]).ExitCode);
    }

    [Fact]
    public void Status_lists_the_kept_sessions()
    {
        var id = Guid.NewGuid();
        desk.Status = new KeepWarmStatus([new KeepWarmStatus.Kept(id, "Tasks board", "s1", 300_000, tasks.Now.AddMinutes(20), 3, 0.18, "asks the user")],
            0.4, tasks.Now.AddHours(-2));

        var output = Control().Execute(["keep-warm", "status"]).Output;

        Assert.Contains(id.ToString()[..8], output);
        Assert.Contains("300000", output);
        Assert.Contains("asks the user", output);
        Assert.Contains("spentThisWindow", output);
    }
}
