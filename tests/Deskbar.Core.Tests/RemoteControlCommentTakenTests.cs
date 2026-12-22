using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests;

// A PROMPT THAT HANDS THE SESSION HIS COMMENT IS HIS WORD (Deskbar task 85207bf6). Seen on 2026-12-15: a session put a
// set-aside question back with `task ask --again` before it had read his second comment, then worked on that comment
// while the line wore the question's "?". The delivery's prompt is recorded (TaskService.CommentTaken) and the Inbox's
// "whose word is last" reads it through TaskService.ReplyTimes, so the line shows Claude at work on his words until the
// session's next word. A delivery is still no typed reply: PromptTimes, which sets questions aside, does not hold it.
public sealed class RemoteControlCommentTakenTests : IDisposable
{
    const string Repo = @"C:\repos\TaskSpaces";
    DateTimeOffset clock = new(2026, 12, 15, 17, 34, 0, TimeSpan.Zero);
    readonly TaskService tasks;
    readonly string inboxFolder = Path.Combine(Path.GetTempPath(), "deskbar-commenttaken-" + Guid.NewGuid().ToString("N"));
    readonly WorkspaceManager manager;

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    public RemoteControlCommentTakenTests()
    {
        tasks = new TaskService(new MemoryTaskStore(), () => clock);
        manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
    }

    public void Dispose()
    {
        if (Directory.Exists(inboxFolder)) Directory.Delete(inboxFolder, true);
    }

    RemoteControl Control() =>
        new(manager, tasks: tasks, inbox: new CommentInbox(inboxFolder, () => DateTimeOffset.UtcNow),
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success()));

    static string HookOf(string hookEvent, string extra = "") =>
        $$"""{"session_id":"s1","cwd":"C:\\repos\\TaskSpaces","hook_event_name":"{{hookEvent}}"{{extra}}}""";

    static string PromptField(string prompt) => ",\"prompt\":" + System.Text.Json.JsonSerializer.Serialize(prompt);

    void Hooked(string hookEvent, string extra = "") =>
        Control().Execute(["claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", HookOf(hookEvent, extra)]);

    void Tick(int seconds) => clock = clock.AddSeconds(seconds);

    // A task waiting on its question, asked by session s1.
    TaskItem Waiting()
    {
        Assert.Equal(ControlReply.Ok, Control().Execute(["task", "new", "Note wording", "--session", "s1", "--from", Repo]).ExitCode);
        Tick(1);
        Assert.Equal(ControlReply.Ok, Control().Execute(["task", "ask", "Pick a wording", "--session", "s1", "--from", Repo]).ExitCode);
        Tick(1);
        return tasks.Board.Tasks.Single();
    }

    // His comment as a waiter hands it over: Deskbar's comment line inside Claude Code's own notice.
    static string WaiterDelivery(TaskItem task) =>
        "<task-notification>\n<summary>Deskbar woke this session</summary>\n</task-notification>\n"
        + SessionBriefing.Commented(task, "do we still have to say anything about it?");

    // Deskbar task 91dbb922: a recurring task's run starts by itself. Its first message counted as the user's reply set the
    // last run's open question aside, and the run's done then dropped it.
    [Fact]
    public void A_scheduled_runs_first_message_is_no_reply_to_an_open_question()
    {
        var task = Waiting();
        Assert.True(tasks.SetRepeat(task.Id, new TaskRepeat(TaskRepeats.Parse("every 1h").Value, TaskRepeat.DefaultModel, Repo)).IsSuccess);

        Hooked("UserPromptSubmit", PromptField(ClaudeStart.FirstMessage(tasks.Board.Tasks.Single())));
        Assert.False(tasks.PromptTimes.ContainsKey("s1"));

        Hooked("UserPromptSubmit", PromptField("the second one"));
        Assert.True(tasks.PromptTimes.ContainsKey("s1"));
    }

    bool LastWordIsYours(TaskItem task, System.Collections.Immutable.ImmutableDictionary<string, DateTimeOffset> prompted) =>
        RepliedTasks.LastWordIsYours(tasks.Board.Tasks.Single(t => t.Id == task.Id), prompted, tasks.TurnsStarted, tasks.TurnsEnded);

    [Fact]
    public void A_delivered_comment_is_his_last_word_until_the_turn_that_took_it_ends()
    {
        var task = Waiting();
        Assert.False(LastWordIsYours(task, tasks.ReplyTimes));

        Hooked("UserPromptSubmit", PromptField(WaiterDelivery(task)));

        // Claude is at work on his words: his word is last through ReplyTimes, but a delivery is no typed reply.
        Assert.True(tasks.ReplyTimes.ContainsKey("s1"));
        Assert.False(tasks.PromptTimes.ContainsKey("s1"));
        Assert.True(LastWordIsYours(task, tasks.ReplyTimes));
        Assert.False(LastWordIsYours(task, tasks.PromptTimes));
        Assert.Equal(TaskStatus.WaitingOnYou, tasks.Board.Tasks.Single().Status);

        // The turn that took the comment ends: that is the session's answer, and the question is the line's again.
        Tick(5);
        Hooked("Stop");
        Assert.False(LastWordIsYours(task, tasks.ReplyTimes));
    }

    [Fact]
    public void A_prompt_carrying_no_comment_of_his_is_not_his_word()
    {
        var task = Waiting();

        Hooked("UserPromptSubmit", PromptField("<task-notification>\n<summary>Background command finished</summary>\n</task-notification>"));

        Assert.False(tasks.ReplyTimes.ContainsKey("s1"));
        Assert.False(LastWordIsYours(task, tasks.ReplyTimes));
    }

    [Fact]
    public void A_typed_prompt_later_than_the_delivery_wins_in_reply_times()
    {
        var task = Waiting();
        Hooked("UserPromptSubmit", PromptField(WaiterDelivery(task)));
        var delivered = tasks.ReplyTimes["s1"];
        Tick(3);

        Hooked("UserPromptSubmit", PromptField("go with D"));

        Assert.Equal(tasks.PromptTimes["s1"], tasks.ReplyTimes["s1"]);
        Assert.True(tasks.ReplyTimes["s1"] > delivered);
    }
}
