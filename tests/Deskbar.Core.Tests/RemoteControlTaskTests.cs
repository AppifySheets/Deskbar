using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Goals;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests;

// `deskbar.cmd task ...`, the forms a script or Petre uses. Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md
// ("Left to the builder": the pipe commands). Add makes a note on the caller's workspace (found from --from like
// `attention`), or on a named one, or on none. Every failure is one line and leaves the board as it was.
public partial class RemoteControlTaskTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    DateTimeOffset clock = new(2026, 11, 22, 12, 0, 0, TimeSpan.Zero);
    readonly TaskService tasks;

    readonly GoalService goals;

    public RemoteControlTaskTests()
    {
        tasks = new TaskService(new MemoryTaskStore(), () => clock, filesRoot: @"C:\S");
        goals = new GoalService(new FakeGoalStore(), tasks, () => clock, () => DateOnly.FromDateTime(clock.UtcDateTime));
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
        manager.AddWorkspace("iam.ge");
        return manager;
    }

    ControlReply Run(WorkspaceManager manager, params string[] args) => new RemoteControl(manager, tasks: tasks, goals: goals).Execute(args);

    Guid WorkspaceId(WorkspaceManager manager, string name) => manager.State.Workspaces.Single(w => w.Name == name).Id;

    void Editor(WorkspaceManager manager, nint hwnd, string folder, string workspace)
    {
        var window = new WindowInfo(new WindowHandle(hwnd), 100, "Code", @"C:\VS Code\Code.exe", $"main.cs - {folder} - Visual Studio Code", null);
        desktops.WindowPlacements[window.Handle] = manager.State.Workspaces.Single(w => w.Name == workspace).DesktopId!.Value;
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
    }

    static JsonElement Json(ControlReply reply) => JsonDocument.Parse(reply.Output).RootElement;

    static string Prefix(JsonElement task) => task.GetProperty("id").GetString()![..6];

    // A note added on Deskbar, answered as its JSON.
    JsonElement Added(WorkspaceManager manager, string title = "Dishwasher tablets") =>
        Json(Run(manager, "task", "add", title, "--workspace", "Deskbar"));

    TaskItem Only => Assert.Single(tasks.Board.Tasks);

    void AssertRefusedAndUnchanged(ControlReply reply, TaskBoard before)
    {
        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.DoesNotContain('\n', reply.Output.Trim());
        Assert.Same(before, tasks.Board);
    }

    [Fact]
    public void Add_makes_a_note_on_the_callers_workspace()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");

        var reply = Run(manager, "task", "add", "Dishwasher tablets", "--from", @"C:\repos\TaskSpaces\.claude\worktrees\x");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(WorkspaceId(manager, "Deskbar"), Only.WorkspaceId.Value);
        Assert.Equal(TaskStatus.Backlog, Only.Status);
        Assert.False(Only.IsClaudes);
        Assert.Equal("Deskbar", Json(reply).GetProperty("workspace").GetString());
        Assert.Equal("backlog", Json(reply).GetProperty("status").GetString());
        Assert.False(Json(reply).GetProperty("claudes").GetBoolean());
    }

    // Commands whose sort-out start records the task it was asked for, and answers `answer` (success by default).
    static TaskSessionCommands SortOutRecording(List<Guid> sortedOut, Result? answer = null) =>
        new(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
        {
            StartSortOut = id => { sortedOut.Add(id); return answer ?? Result.Success(); },
        };

    ControlReply RunWith(WorkspaceManager manager, TaskSessionCommands commands, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: commands).Execute(args);

    // `task add --sort-out <title>`: the "Sort it out" target's pipe twin. A free task flagged for the sort-out session,
    // answered as `task add` answers, whatever workspace the caller is in, and its sort-out session started (final review, I3).
    [Fact]
    public void Task_add_with_sort_out_adds_a_free_sorting_out_task_and_starts_its_session()
    {
        var manager = Started();
        Editor(manager, 0x10, "TaskSpaces", "Deskbar");
        var sortedOut = new List<Guid>();

        var reply = RunWith(manager, SortOutRecording(sortedOut), "task", "add", "--sort-out", "Reply to the landlord", "--from", @"C:\repos\TaskSpaces\.claude\worktrees\x");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(Only.SortingOut);
        Assert.True(Only.WorkspaceId.HasNoValue);
        Assert.Equal("Reply to the landlord", Only.Title);
        Assert.Equal(JsonValueKind.Null, Json(reply).GetProperty("workspace").ValueKind);
        Assert.Equal(Only.Id, Assert.Single(sortedOut));
    }

    [Fact]
    public void Task_add_with_sort_out_refuses_a_workspace()
    {
        var manager = Started();
        var before = tasks.Board;

        AssertRefusedAndUnchanged(RunWith(manager, SortOutRecording([]), "task", "add", "--sort-out", "X", "--workspace", "Deskbar"), before);
    }

    // A session's `task add` would link the note to its own task, which a sort-out task cannot carry: refused.
    [Fact]
    public void Task_add_with_sort_out_refuses_a_session()
    {
        var manager = Started();
        var before = tasks.Board;
        var sortedOut = new List<Guid>();

        AssertRefusedAndUnchanged(RunWith(manager, SortOutRecording(sortedOut), "task", "add", "--sort-out", "X", "--session", "s1"), before);
        Assert.Empty(sortedOut);
    }

    // With no way to start the session, nothing is added: a flagged task nothing will sort out would sit there for good.
    [Fact]
    public void Task_add_with_sort_out_needs_claude_sessions()
    {
        var manager = Started();
        var before = tasks.Board;

        AssertRefusedAndUnchanged(Run(manager, "task", "add", "--sort-out", "X"), before);
    }

    // A start refused at once: the task stays added, and the reply says so and how to try again.
    [Fact]
    public void Task_add_with_sort_out_whose_start_is_refused_says_how_to_try_again()
    {
        var manager = Started();

        var reply = RunWith(manager, SortOutRecording([], Result.Failure("Claude sessions are off")), "task", "add", "--sort-out", "X");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("Claude sessions are off", reply.Output);
        Assert.Contains($"task sort-out {Only.Id.ToString()[..8]}", reply.Output);
    }

    // `task sort-out <id>`, the twin of the line menu's "Sort it out (again)": on a free note it starts the session.
    [Fact]
    public void Task_sort_out_starts_the_sort_out_session_on_a_free_task()
    {
        var manager = Started();
        var note = tasks.AddNote("Reply to the landlord", Maybe<Guid>.None).Value;
        var sortedOut = new List<Guid>();

        var reply = RunWith(manager, SortOutRecording(sortedOut), "task", "sort-out", note.Id.ToString()[..8]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(note.Id, Assert.Single(sortedOut));
    }

    // Refused where the menu would not offer it (SortOutSession.CanSortOutAgain): a filed task, an ordinary live session.
    [Fact]
    public void Task_sort_out_is_refused_unless_the_menu_would_offer_it()
    {
        var manager = Started();
        var filed = tasks.AddNote("Fix the strip", WorkspaceId(manager, "Deskbar")).Value;
        var working = tasks.Create("Card work", Maybe<Guid>.None, tasks.NewSession("s1", @"C:\repos\TaskSpaces")).Value;
        var before = tasks.Board;
        var sortedOut = new List<Guid>();

        AssertRefusedAndUnchanged(RunWith(manager, SortOutRecording(sortedOut), "task", "sort-out", filed.Id.ToString()), before);
        AssertRefusedAndUnchanged(RunWith(manager, SortOutRecording(sortedOut), "task", "sort-out", working.Id.ToString()), before);
        Assert.Empty(sortedOut);
    }

    [Fact]
    public void Add_with_none_makes_a_free_note()
    {
        var manager = Started();

        var reply = Run(manager, "task", "add", "Buy milk", "--workspace", "none");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(Only.WorkspaceId.HasNoValue);
        Assert.Equal(JsonValueKind.Null, Json(reply).GetProperty("workspace").ValueKind);
    }

    // Ruling 37's pipe twin: `task add <title> [--important] [--urgent]`, in any order after the title; the note tops
    // the quadrant its flags give.
    [Theory]
    [InlineData(new string[0], false, false)]
    [InlineData(new[] { "--important" }, true, false)]
    [InlineData(new[] { "--urgent" }, false, true)]
    [InlineData(new[] { "--urgent", "--important" }, true, true)]
    public void Add_takes_the_flags(string[] flags, bool important, bool urgent)
    {
        var manager = Started();

        var reply = Run(manager, ["task", "add", "Pay rent", .. flags, "--workspace", "none"]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(important, Only.Important);
        Assert.Equal(urgent, Only.Urgent);
        Assert.Equal(Only.Id, tasks.Board.Group(QuadrantOf.Flags(important, urgent))[0].Id);
    }

    [Fact]
    public void A_flag_given_twice_is_refused()
    {
        var manager = Started();
        var before = tasks.Board;

        AssertRefusedAndUnchanged(Run(manager, "task", "add", "Pay rent", "--urgent", "--urgent", "--workspace", "none"), before);
    }

    [Fact]
    public void Add_by_workspace_name_ignores_case()
    {
        var manager = Started();

        Run(manager, "task", "add", "Review", "--workspace", "IAM.GE");

        Assert.Equal(WorkspaceId(manager, "iam.ge"), Only.WorkspaceId.Value);
    }

    [Fact]
    public void Add_without_a_workspace_and_without_a_caller_is_refused()
    {
        var manager = Started();
        var before = tasks.Board;

        var reply = Run(manager, "task", "add", "Dishwasher tablets", "--from", @"C:\nowhere");

        AssertRefusedAndUnchanged(reply, before);
        Assert.Contains("--workspace", reply.Output);
    }

    // Task f905b1a7: with no VS Code window on the caller's folder, a note goes where the latest task worked on in the
    // caller's repo went, rather than being refused. Petre runs sessions in terminal windows, so often there is no
    // VS Code window at all, and a session's `task add` used to end up on `--workspace none`.
    [Fact]
    public void Add_without_a_vs_code_window_goes_where_the_repos_latest_task_went()
    {
        var manager = Started();
        tasks.Create("Tasks board", WorkspaceId(manager, "Deskbar"), tasks.NewSession("s1", @"C:\repos\TaskSpaces"));

        var reply = Run(manager, "task", "add", "Flaky test", "--from", @"C:\repos\TaskSpaces\.claude\worktrees\flaky");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(WorkspaceId(manager, "Deskbar"), tasks.Board.Tasks.Single(t => t.Title == "Flaky test").WorkspaceId.Value);
    }

    // Ruling 57: `task assign <id> me|claude` and `assignee` in the JSON.
    [Fact]
    public void Assign_hands_a_task_to_claude_or_back_and_list_says_who_has_it()
    {
        var manager = Started();
        var added = Added(manager);
        Assert.Equal("me", added.GetProperty("assignee").GetString());

        var reply = Run(manager, "task", "assign", Prefix(added), "claude");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(Assignee.Claude, Only.Assignee);
        Assert.Equal("claude", Json(reply).GetProperty("assignee").GetString());
        Assert.Equal("claude", Json(Run(manager, "task", "list"))[0].GetProperty("assignee").GetString());

        Run(manager, "task", "assign", Prefix(added), "ME");
        Assert.Equal(Assignee.Me, Only.Assignee);
    }

    [Fact]
    public void Assign_refuses_a_name_that_is_not_me_or_claude_and_changes_nothing()
    {
        var manager = Started();
        var added = Added(manager);
        var before = tasks.Board;

        AssertRefusedAndUnchanged(Run(manager, "task", "assign", Prefix(added), "anna"), before);
    }

    // Ruling 58's pipe twins: `task describe <id> <markdown>` (or `-` for stdin) and `task comment-edit <comment-id> <markdown>`,
    // which refuses a comment that is not his. `task list` carries the description and the thread's comment ids.
    [Fact]
    public void Describe_sets_the_description_and_list_shows_it()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var reply = Run(manager, "task", "describe", id, "The **landlord** wants it");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("The **landlord** wants it", Only.Description);
        Assert.Equal("The **landlord** wants it", Json(reply).GetProperty("description").GetString());
        Assert.Equal("The **landlord** wants it", Json(Run(manager, "task", "list"))[0].GetProperty("description").GetString());
    }

    // Images in tasks (docs/superpowers/specs/2026-11-24-task-images-design.md): `task list` carries each comment's text, so
    // a session can read Petre's comments, with every image line's path made absolute for its Read tool; the description
    // the same way.
    [WindowsFact]
    public void Task_list_thread_carries_each_comments_markdown_with_absolute_image_paths()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Run(manager, "task", "comment", id, "Look\n\n![image](task-images/t/1.png)");
        Run(manager, "task", "describe", id, "Brief\n![image](task-images/t/2.png)");

        var task = Json(Run(manager, "task", "list"))[0];

        Assert.Equal("Look\n\n![image](<C:\\S\\task-images\\t\\1.png>)", task.GetProperty("thread")[0].GetProperty("markdown").GetString());
        Assert.Equal("Brief\n![image](<C:\\S\\task-images\\t\\2.png>)", task.GetProperty("description").GetString());
    }

    // Final review, Important 3: a session runs `task status-line` every turn, and every verb answers with the task; the
    // thread's text is for `task list` only, or each status line would print the whole thread back to the session.
    [Fact]
    public void A_verbs_reply_carries_the_thread_without_its_text()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Run(manager, "task", "comment", id, "a long comment");

        var reply = Json(Run(manager, "task", "flag", id, "urgent", "on"));

        var entry = reply.GetProperty("thread")[0];
        Assert.False(entry.TryGetProperty("markdown", out _));
        Assert.Equal("you", entry.GetProperty("by").GetString());
    }

    // Deskbar task b4e8c1ca: `task join` is what a session reads when it takes a task up, so its thread carries the text
    // of the unsettled comments, the ones that still want an answer. A comment the user left before the first session
    // started used to reach that session as an id alone. A settled comment stays an id, so a re-join on a long-lived task
    // does not print its whole history back (`task show` has it).
    [Fact]
    public void The_join_reply_carries_the_text_of_unsettled_comments_only()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Run(manager, "task", "comment", id, "an old remark");
        Run(manager, "task", "comment", id, "held tasks should say why they are held");
        var old = tasks.Board.Find(id).Value.Comments[0].Id;
        Assert.True(tasks.SettleComment(old, true).IsSuccess);

        var thread = Json(Run(manager, "task", "join", id, "--session", "s1")).GetProperty("thread");

        Assert.False(thread[0].TryGetProperty("markdown", out _));
        Assert.Equal("held tasks should say why they are held", thread[1].GetProperty("markdown").GetString());
        Assert.Equal("you", thread[1].GetProperty("by").GetString());
    }

    // The reserved author ids are no session's (task 942ed8f3, TaskComment.IsReservedAuthor): a join or a comment under
    // `--session manager` or `--session deskbar` would put lines in the thread that show as the manager's or Deskbar's own.
    // Refused before anything is stored, in any case, so the task keeps no session and no comment.
    [Theory]
    [InlineData("join", "manager")]
    [InlineData("join", "deskbar")]
    [InlineData("join", "Manager")]
    [InlineData("comment", "manager")]
    [InlineData("comment", " deskbar ")]
    public void A_reserved_author_id_is_refused_as_a_session(string form, string session)
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        string[] args = form is "join" ? ["task", "join", id, "--session", session] : ["task", "comment", "x", "--session", session];

        var reply = Run(manager, args);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("not a session's id", reply.Output);
        var task = tasks.Board.Find(id).Value;
        Assert.Empty(task.Sessions);
        Assert.Empty(task.Comments);
    }

    // A comment wakes its session (docs/superpowers/plans/2026-11-24-comment-wakes-session.md, Task 2): Petre's own
    // `task comment <id>` is announced for waking; the same command run inside a Claude session (the client sees CLAUDECODE
    // and adds --from-claude) is stored the same but announced to no one, so one session cannot wake another.
    [Fact]
    public void His_task_comment_is_announced_and_a_sessions_by_id_is_not()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var heard = new List<string>();
        using var _ = tasks.Commented.Subscribe(c => heard.Add(c.Comment.Markdown));

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "comment", id, "from Petre").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "comment", id, "from a session", "--from-claude").ExitCode);

        Assert.Equal(["from Petre"], heard);
        Assert.Equal(["from Petre", "from a session"], Only.Comments.Select(c => c.Markdown));
        // A session's comment carries no session id, so the mark is the only thing telling it from his (MemoryStops.Approved).
        Assert.Equal([false, true], Only.Comments.Select(c => c.FromClaude));
    }

    // Deskbar task 3615a3f9: a session's `task comment` by id (another task's session, a skill's round) is stored with no
    // session id, and `task show` listed it as "you", so the task's own session read it as Petre's words and the page drew
    // it as his. The mark decides the author now; his own comment is still "you".
    [Fact]
    public void A_sessions_by_id_comment_is_listed_as_claudes_and_his_as_his()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Run(manager, "task", "comment", id, "from Petre");
        Run(manager, "task", "comment", id, "from a session", "--from-claude");

        var thread = Json(Run(manager, "task", "show", id)).GetProperty("thread");

        Assert.Equal(["you", "claude"], thread.EnumerateArray().Select(c => c.GetProperty("by").GetString()));
        Assert.Equal([false, true], Only.Comments.Select(c => c.ByClaude));
        // The task's own session is still told apart: questions, settling and waking key on BySession, which this is not.
        Assert.False(Only.Comments[1].BySession);
    }

    // The manager session (docs/superpowers/specs/2026-11-25-manager-session-design.md) is told by --from its own folder.
    const string ManagerDir = @"C:\State\manager";

    // A control that knows the manager's folder, called from `from` (the manager's own by default).
    ControlReply RunFrom(WorkspaceManager manager, string managerFolder, string from, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
        {
            ManagerFolder = managerFolder,
        }).Execute([.. args, "--from", from]);

    ControlReply RunAsManager(WorkspaceManager manager, params string[] args) => RunFrom(manager, ManagerDir, ManagerDir, args);

    // `task health` (Deskbar-reports #37), from the manager's folder: the polled facts at once, the fresh ones as the late
    // answer, a wrong id refused, and nothing written.
    [Fact]
    public async System.Threading.Tasks.Task Manager_reads_why_a_session_cannot_be_reached()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Assert.Equal(0, Run(manager, "task", "join", id, "--session", "06904f81-e558-47b0-82f3-b6deb7063a40").ExitCode);
        HealthFacts Facts(bool looked) => new(Result.Success<IReadOnlyCollection<ClaudeAgent>>([]), DateTimeOffset.UnixEpoch,
            looked ? Maybe.From<IReadOnlyList<SessionProcess>>([new(77, "06904f81-e558-47b0-82f3-b6deb7063a40")]) : Maybe<IReadOnlyList<SessionProcess>>.None);
        ControlReply Health(params string[] args) =>
            new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                ManagerFolder = ManagerDir,
                Health = (() => Facts(false), () => System.Threading.Tasks.Task.FromResult(Facts(true))),
            }).Execute(["task", "health", .. args, "--from", ManagerDir]);
        var board = tasks.Board;

        var reply = Health(id);
        var now = Json(reply).GetProperty("tasks")[0].GetProperty("sessions")[0];
        var late = Json(await reply.Later!).GetProperty("tasks")[0].GetProperty("sessions")[0];

        Assert.Equal("lost", now.GetProperty("state").GetString());
        Assert.Equal("running-not-listed", late.GetProperty("state").GetString());
        Assert.Equal(77, late.GetProperty("pids")[0].GetInt32());
        // The whole board: this one task needs a look.
        Assert.Equal(1, Json(await Health().Later!).GetProperty("tasks").GetArrayLength());
        Assert.Equal(1, Health("ffffffff").ExitCode);
        Assert.Null(Health("ffffffff").Later);
        Assert.Equal(1, Health("--all").ExitCode);
        Assert.Same(board, tasks.Board);
    }

    [Fact]
    public void Manager_comment_without_the_claude_marker_is_still_the_managers()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        Assert.Equal(ControlReply.Ok, RunAsManager(manager, "task", "comment", id, "hello").ExitCode);

        Assert.True(Only.Comments.Single().ByManager);
    }

    // --- the manager's own question (task 61e4d143, ManagerQuestion) ---

    // A manager on record, as ManagerActions stores one when it starts the day's session.
    static WorkspaceManager WithManagerRecord(WorkspaceManager manager)
    {
        manager.SetManagerSession(new ManagerRecord("mgr", new DateOnly(2026, 11, 22)));
        return manager;
    }

    [Fact]
    public void Manager_ask_stores_the_question_on_its_record()
    {
        var manager = WithManagerRecord(Started());

        var reply = RunAsManager(manager, "task", "ask", "Which comes first?");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        // The options hint belongs to a session's ask only (RemoteControl.AskedReply), never the manager's.
        Assert.DoesNotContain("hint", reply.Output);
        Assert.DoesNotContain("endTurn", reply.Output);
        Assert.Equal("Which comes first?", manager.State.Manager!.Question);
        Assert.Equal(clock, manager.State.Manager.AskedAt);
        Assert.Equal("mgr", manager.State.Manager.SessionId);
    }

    [Fact]
    public void A_second_manager_ask_replaces_the_first()
    {
        var manager = WithManagerRecord(Started());
        RunAsManager(manager, "task", "ask", "first");

        Assert.Equal(ControlReply.Ok, RunAsManager(manager, "task", "ask", "second").ExitCode);

        Assert.Equal("second", manager.State.Manager!.Question);
    }

    [Fact]
    public void Manager_answered_clears_the_question()
    {
        var manager = WithManagerRecord(Started());
        RunAsManager(manager, "task", "ask", "open");

        Assert.Equal(ControlReply.Ok, RunAsManager(manager, "task", "answered").ExitCode);

        Assert.Null(manager.State.Manager!.Question);
        Assert.Null(manager.State.Manager.AskedAt);
    }

    // Task 189617bf: `--task <id>` ties the manager's question to the task it sends the user to, in either order.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Manager_ask_with_a_task_ties_the_question_to_it(bool taskFirst)
    {
        var manager = WithManagerRecord(Started());
        var id = Added(manager);

        var reply = taskFirst
            ? RunAsManager(manager, "task", "ask", "--task", Prefix(id), "Answer on that task")
            : RunAsManager(manager, "task", "ask", "Answer on that task", "--task", Prefix(id));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("Answer on that task", manager.State.Manager!.Question);
        Assert.Equal(Only.Id, manager.State.Manager.QuestionTask);
    }

    [Fact]
    public void Manager_ask_naming_an_unknown_task_fails_and_keeps_the_old_question()
    {
        var manager = WithManagerRecord(Started());
        RunAsManager(manager, "task", "ask", "old");

        var reply = RunAsManager(manager, "task", "ask", "new", "--task", "deadbeef");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Equal("old", manager.State.Manager!.Question);
        Assert.Null(manager.State.Manager.QuestionTask);
    }

    [Fact]
    public void Manager_ask_naming_a_closed_task_fails()
    {
        var manager = WithManagerRecord(Started());
        var id = Added(manager);
        Assert.True(tasks.Close(Only.Id, anyway: true).IsSuccess);

        var reply = RunAsManager(manager, "task", "ask", "new", "--task", Prefix(id));

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("is closed", reply.Output);
        Assert.Null(manager.State.Manager!.Question);
    }

    [Fact]
    public void Manager_ask_with_no_record_stored_fails_and_changes_nothing()
    {
        var manager = Started();
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "ask", "anyone there?");

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerQuestion.NoManager, reply.Output.Trim());
        Assert.Null(manager.State.Manager);
    }

    // The sort-out session's hand-off hands off the session's own task, so without --session there is nothing it can mean.
    [Fact]
    public void A_hand_off_without_its_session_is_refused()
    {
        var reply = Run(Started(), "task", "hand-off", "Deskbar", "--folder", @"C:\repos\TaskSpaces");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("task hand-off is a session's form and needs --session <id>", reply.Output);
    }

    [Fact]
    public void A_non_manager_ask_without_its_session_is_still_refused()
    {
        var manager = WithManagerRecord(Started());

        var reply = Run(manager, "task", "ask", "x");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("task ask is a session's form and needs --session <id>", reply.Output);
        Assert.Null(manager.State.Manager!.Question);
    }

    [Fact]
    public void Manager_may_not_finish_a_task_through_a_session_form()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "done", "--session", "s1");

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.Refusal, reply.Output.Trim());
    }

    [Theory]
    [InlineData("join")]
    [InlineData("ask")]
    [InlineData("answered")]
    [InlineData("comment")]
    [InlineData("repeat")]
    public void Manager_may_use_no_other_session_form(string form)
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;
        string[] args = form is "join" ? ["task", "join", id, "--session", "s1"] : form is "comment" ? ["task", "comment", "x", "--session", "s1"] : ["task", form, "--session", "s1"];

        var reply = RunAsManager(manager, args);

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.JoinRefusal, reply.Output.Trim());
    }

    [Fact]
    public void Manager_comment_is_stored_as_the_managers_and_wakes()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var heard = new List<TaskComment>();
        using var _ = tasks.Commented.Subscribe(c => heard.Add(c.Comment));

        Assert.Equal(ControlReply.Ok, RunAsManager(manager, "task", "comment", id, "please rebase", "--from-claude").ExitCode);

        Assert.Equal(["please rebase"], heard.Select(c => c.Markdown));
        Assert.True(Only.Comments.Single().ByManager);
        Assert.False(Only.Comments.Single().BySession);
        Assert.Equal("manager", Json(Run(manager, "task", "show", id)).GetProperty("thread")[0].GetProperty("by").GetString());
    }

    [Fact]
    public void A_sessions_comment_from_elsewhere_still_wakes_no_one()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var heard = new List<string>();
        using var _ = tasks.Commented.Subscribe(c => heard.Add(c.Comment.Markdown));

        Assert.Equal(ControlReply.Ok, RunFrom(manager, ManagerDir, @"C:\repos\other", "task", "comment", id, "from a session", "--from-claude").ExitCode);

        Assert.Empty(heard);
        // Listed as Claude's, not his (Deskbar task 3615a3f9): it was "you" until a problem-report round's comment on
        // another task's thread read as words Petre had never written.
        Assert.Equal("claude", Json(Run(manager, "task", "show", id)).GetProperty("thread")[0].GetProperty("by").GetString());
    }

    [Fact]
    public void Manager_may_not_delete()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        AssertRefusedAndUnchanged(RunAsManager(manager, "task", "delete", id), before);
        Assert.Equal(ManagerSession.Refusal, RunAsManager(manager, "task", "delete", id).Output.Trim());
    }

    // Task a2e7022d: the user told the manager "close all tasks that are done", was refused, and answered "allow it". A
    // plain close of a task that is already Done is the one close the manager may make.
    [Fact]
    public void Manager_may_close_a_Done_task()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Assert.True(tasks.SetStatus(Only.Id, TaskStatus.Done).IsSuccess);

        var reply = RunAsManager(manager, "task", "close", id);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(TaskStatus.Closed, Only.Status);
        // One line, not the task's JSON (task 348947a6): 89 closes of 3 to 7 KB each made the manager's autocompact thrash.
        Assert.Equal($"Closed {Only.Id.ToString()[..8]}: {Only.Title}", reply.Output.Trim());
    }

    // Anything short of Done is still work, and closing it stays the user's call; the refusal says why, not the general one.
    [Theory]
    [InlineData(TaskStatus.Backlog)]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.WaitingOnYou)]
    public void Manager_may_not_close_a_task_that_is_not_Done(TaskStatus status)
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        if (status != TaskStatus.Backlog) Assert.True(tasks.SetStatus(Only.Id, status).IsSuccess);
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "close", id);

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.CloseNotDoneRefusal, reply.Output.Trim());
    }

    // A recurring task sits Done between runs; closing it would stop its runs, the end `repeat off` makes, which the
    // manager may not make either.
    [Fact]
    public void Manager_may_not_close_a_recurring_task_between_runs()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Repeated(manager, "task", "repeat", id, "daily", "09:00", "--folder", RepoDir);
        Assert.True(tasks.SetStatus(Only.Id, TaskStatus.Done).IsSuccess);
        Assert.True(Only.IsBetweenRuns);
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "close", id);

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.CloseRecurringRefusal, reply.Output.Trim());
    }

    // A pinned task is the user's to close (Deskbar task 5fb35a17): Done or not, the manager leaves it on the board.
    [Fact]
    public void Manager_may_not_close_a_pinned_task_even_when_Done()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Assert.True(tasks.PinOnTop(Only.Id, on: true).IsSuccess);
        Assert.True(tasks.SetStatus(Only.Id, TaskStatus.Done).IsSuccess);
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "close", id);

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(TaskBoard.PinnedCloseRefusal, reply.Output.Trim());
    }

    // Past the guards stays refused even for a Done task: --anyway is for unfinished work, so it is never the manager's.
    [Fact]
    public void Manager_may_not_close_anyway_even_a_Done_task()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Assert.True(tasks.SetStatus(Only.Id, TaskStatus.Done).IsSuccess);
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "close", id, "--anyway");

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.Refusal, reply.Output.Trim());
    }

    [Fact]
    public void Manager_may_not_close_and_stop_claude()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        AssertRefusedAndUnchanged(RunAsManager(manager, "task", "close", id, "--stop-claude"), before);
    }

    [Theory]
    [InlineData("done")]
    [InlineData("closed")]
    public void Manager_may_not_finish_a_task(string status)
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "status", id, status);

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.Refusal, reply.Output.Trim());
    }

    // Final review, item 1: EditComment refuses only a session's comment, so the manager could rewrite the user's own
    // words, and the edit would count as the user's. It is refused before anything is looked up, and the board is the
    // very same object afterwards.
    [Fact]
    public void Manager_may_not_edit_the_users_comment()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "comment", id, "the user's words").ExitCode);
        var comment = Only.Comments.Single().Id.ToString();
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "comment-edit", comment, "rewritten");

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.CommentRefusal, reply.Output.Trim());
        Assert.Equal("the user's words", Only.Comments.Single().Markdown);
    }

    // Settling a comment folds it away, which is the user's call: refused from the manager folder with the same answer,
    // with its --session (the one form the pipe has) and without.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Manager_may_not_settle_a_comment(bool withSession)
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "comment", id, "the user's words").ExitCode);
        var comment = Only.Comments.Single().Id.ToString();
        var before = tasks.Board;
        string[] args = withSession ? ["task", "comment-settle", comment, "--session", "s1"] : ["task", "comment-settle", comment];

        var reply = RunAsManager(manager, args);

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.CommentRefusal, reply.Output.Trim());
        Assert.False(Only.Comments.Single().Settled.HasValue);
    }

    // Final review, item 4: the caller is the LAST --from, the one the client appends; one the caller typed before it is
    // dropped. The manager typing `--from C:/x` is still the manager, and is refused.
    [Fact]
    public void A_typed_from_does_not_hide_the_manager()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "close", id, "--from", @"C:\repos\other");

        // The task is not Done, so the manager's close is refused where anyone else's would close it (task a2e7022d).
        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.CloseNotDoneRefusal, reply.Output.Trim());
    }

    // The other way round: the user typing the manager's folder does not become the manager, and the typed pair is gone
    // from the words, so the command reads as usual.
    [Fact]
    public void A_typed_from_is_dropped_and_the_last_one_is_the_caller()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        Assert.Equal(ControlReply.Ok, RunFrom(manager, ManagerDir, @"C:\repos\other", "task", "comment", id, "hello", "--from", ManagerDir).ExitCode);

        var comment = Only.Comments.Single();
        Assert.Equal("hello", comment.Markdown);
        Assert.False(comment.ByManager);
    }

    [Fact]
    public void The_user_may_still_close_from_elsewhere()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        Assert.Equal(ControlReply.Ok, RunFrom(manager, ManagerDir, @"C:\repos\other", "task", "close", id).ExitCode);
        Assert.Equal(TaskStatus.Closed, Only.Status);
    }

    // A session can `cd` into a subfolder of its own working folder, so the caller folder arrives as that subfolder.
    [Fact]
    public void A_close_from_a_subfolder_of_the_manager_folder_is_refused()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        var reply = RunFrom(manager, ManagerDir, Path.Combine(ManagerDir, ".claude"), "task", "close", id);

        // Refused as the manager's close of a task that is not Done (task a2e7022d); from anywhere else it would close.
        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.CloseNotDoneRefusal, reply.Output.Trim());
    }

    [Fact]
    public void With_no_manager_folder_nobody_is_the_manager()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        Assert.Equal(ControlReply.Ok, RunFrom(manager, "", ManagerDir, "task", "close", id).ExitCode);
    }

    [Fact]
    public void WithCaller_marks_a_comment_run_inside_a_claude_session()
    {
        Assert.Equal(["task", "comment", "3f2a", "-", "--from-claude"], ControlArguments.WithCaller(["task", "comment", "3f2a", "-"], "1"));
        Assert.Equal(["task", "comment", "3f2a", "-"], ControlArguments.WithCaller(["task", "comment", "3f2a", "-"], null));
        Assert.Equal(["task", "rename", "3f2a", "x"], ControlArguments.WithCaller(["task", "rename", "3f2a", "x"], "1"));
        // A session's own form says who it is already.
        Assert.Equal(["task", "comment", "-", "--session", "s1"], ControlArguments.WithCaller(["task", "comment", "-", "--session", "s1"], "1"));
    }

    [Fact]
    public void Comment_edit_changes_his_comment_and_refuses_claudes()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Run(manager, "task", "comment", id, "first draft");
        tasks.Comment(Only.Id, "s1", "Claude's finding");
        var thread = Json(Run(manager, "task", "list"))[0].GetProperty("thread");
        Assert.Equal(["you", "claude"], thread.EnumerateArray().Select(c => c.GetProperty("by").GetString()));
        var (hers, his) = (thread[1].GetProperty("id").GetString()!, thread[0].GetProperty("id").GetString()!);

        var edited = Run(manager, "task", "comment-edit", his, "second draft");
        Assert.Equal(ControlReply.Ok, edited.ExitCode);
        Assert.Equal("second draft", Only.Comments[0].Markdown);

        var before = tasks.Board;
        AssertRefusedAndUnchanged(Run(manager, "task", "comment-edit", hers, "rewritten"), before);
        Assert.Equal("Only your own comments can be edited", Run(manager, "task", "comment-edit", hers, "x").Output.Trim());
    }

    [Fact]
    public void Describe_and_comment_edit_read_their_text_from_stdin()
    {
        Assert.Equal(["task", "describe", "3f2a", "a & b\nline two"],
            ControlArguments.WithInput(["task", "describe", "3f2a", "-"], () => "a & b\nline two\n"));
        Assert.Equal(["task", "comment-edit", "3f2a", "it's \"quoted\""],
            ControlArguments.WithInput(["task", "comment-edit", "3f2a", "-"], () => "it's \"quoted\"\r\n"));
        Assert.Equal("task describe 3f2a (5 characters)", ControlArguments.ForTrace(["task", "describe", "3f2a", "hello"]));
        Assert.Equal("task comment-edit 3f2a (5 characters)", ControlArguments.ForTrace(["task", "comment-edit", "3f2a", "hello"]));
    }

    // `task rename <id> -` once set the title to a literal "-": rename was missing from the verbs that read stdin. The
    // goals' two title forms had the same hole, so they are covered here too.
    [Fact]
    public void Rename_and_goal_titles_read_their_text_from_stdin()
    {
        Assert.Equal(["task", "rename", "3f2a", "a & \"b\""],
            ControlArguments.WithInput(["task", "rename", "3f2a", "-"], () => "a & \"b\"\n"));
        Assert.Equal(["goal", "rename", "9c1d", "ship <it>"],
            ControlArguments.WithInput(["goal", "rename", "9c1d", "-"], () => "ship <it>\r\n"));
        Assert.Equal(["goal", "add", "plan | trip", "--week", "2026-12-07"],
            ControlArguments.WithInput(["goal", "add", "-", "--week", "2026-12-07"], () => "plan | trip\n"));
        // The id stays readable in the trace; the title is written as its length.
        Assert.Equal("task rename 3f2a (5 characters)", ControlArguments.ForTrace(["task", "rename", "3f2a", "hello"]));
        Assert.Equal("goal rename 9c1d (5 characters)", ControlArguments.ForTrace(["goal", "rename", "9c1d", "hello"]));
        Assert.Equal("goal add (5 characters) --week 2026-12-07", ControlArguments.ForTrace(["goal", "add", "hello", "--week", "2026-12-07"]));
        // A verb that takes no text never reads stdin, so a terminal never sits waiting on the keyboard.
        Assert.Equal(["goal", "done", "-"], ControlArguments.WithInput(["goal", "done", "-"], () => throw new InvalidOperationException("read")));
    }

    [Fact]
    public void Renaming_a_task_from_stdin_keeps_the_text_as_given()
    {
        var manager = Started();
        Run(manager, "task", "add", "first", "--workspace", "none");
        var id = Only.Id.ToString();

        var renamed = Run(manager, [.. ControlArguments.WithInput(["task", "rename", id, "-"], () => "it's \"quoted\" & done\n")]);

        Assert.Equal(ControlReply.Ok, renamed.ExitCode);
        Assert.Equal("it's \"quoted\" & done", Only.Title);
    }

    [Fact]
    public void Add_to_an_unknown_workspace_is_refused()
    {
        var manager = Started();

        AssertRefusedAndUnchanged(Run(manager, "task", "add", "x", "--workspace", "nope"), tasks.Board);
    }

    [Fact]
    public void Close_and_reopen()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var closed = Run(manager, "task", "close", id);
        Assert.Equal(ControlReply.Ok, closed.ExitCode);
        Assert.Equal("closed", Json(closed).GetProperty("status").GetString());
        Assert.Equal(TaskStatus.Closed, Only.Status);

        var before = tasks.Board;
        var again = Run(manager, "task", "close", id);
        AssertRefusedAndUnchanged(again, before);
        Assert.Equal("The task is closed.", again.Output.Trim());

        var reopened = Run(manager, "task", "reopen", id);
        Assert.Equal(ControlReply.Ok, reopened.ExitCode);
        Assert.Equal("backlog", Json(reopened).GetProperty("status").GetString());
        Assert.Equal(TaskStatus.Backlog, Only.Status);
    }

    [Fact]
    public void Status_takes_the_four_names_and_refuses_closed()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        new[] { ("in-progress", TaskStatus.InProgress), ("waiting", TaskStatus.WaitingOnYou), ("done", TaskStatus.Done), ("backlog", TaskStatus.Backlog) }
            .ToList().ForEach(pair =>
            {
                var reply = Run(manager, "task", "status", id, pair.Item1);
                Assert.Equal(ControlReply.Ok, reply.ExitCode);
                Assert.Equal(pair.Item1, Json(reply).GetProperty("status").GetString());
                Assert.Equal(pair.Item2, Only.Status);
            });

        var before = tasks.Board;
        var closed = Run(manager, "task", "status", id, "closed");
        AssertRefusedAndUnchanged(closed, before);
        Assert.Equal("Use close to close a task", closed.Output.Trim());

        var unknown = Run(manager, "task", "status", id, "snoozed");
        AssertRefusedAndUnchanged(unknown, before);
        Assert.Contains("backlog, in-progress, waiting or done", unknown.Output);
    }

    [Fact]
    public void List_is_the_pile_in_order_as_json()
    {
        var manager = Started();
        var closed = Prefix(Added(manager, "Closed one"));
        Run(manager, "task", "close", closed);
        clock = clock.AddMinutes(1);
        var done = Prefix(Added(manager, "Done one"));
        Run(manager, "task", "status", done, "done");
        clock = clock.AddMinutes(1);
        Added(manager, "Backlog one");
        clock = clock.AddMinutes(1);
        var waiting = Prefix(Added(manager, "Waiting one"));
        Run(manager, "task", "status", waiting, "waiting");
        clock = clock.AddMinutes(1);
        tasks.Create("Claude's one", WorkspaceId(manager, "Deskbar"), new TaskSession("s1", @"C:\repos\TaskSpaces", clock, Maybe<DateTimeOffset>.None));
        var claudes = tasks.Board.Tasks.Single(t => t.Title == "Claude's one");
        tasks.SetStatusLine(claudes.Id, "waiting for CI");
        tasks.Ask(claudes.Id, "OK to merge?");
        tasks.Comment(claudes.Id, "s1", "The detail");
        Run(manager, "task", "comment", claudes.Id.ToString()[..6], "Go ahead");

        var entries = Json(Run(manager, "task", "list")).EnumerateArray().ToList();

        // Task eefb986a: Done is pinned under the questions, above the quadrants, and has no order of its own there.
        // Task e7c8fe57: his "Go ahead" is his reply, so the question it answers drops below the one he has not answered.
        Assert.Equal(["Waiting one", "Claude's one", "Done one", "Backlog one"], entries.Select(e => e.GetProperty("title").GetString()));
        Assert.Equal(["waiting", "waiting", "done", "backlog"], entries.Select(e => e.GetProperty("status").GetString()));
        Assert.Equal(JsonValueKind.Null, entries[2].GetProperty("order").ValueKind);
        Assert.Equal(1, entries[3].GetProperty("order").GetInt32());
        var first = entries[1];
        Assert.Equal(claudes.Id.ToString(), first.GetProperty("id").GetString());
        Assert.Equal("Deskbar", first.GetProperty("workspace").GetString());
        Assert.Equal("waiting for CI", first.GetProperty("statusLine").GetString());
        Assert.Equal("OK to merge?", first.GetProperty("question").GetString());
        Assert.True(first.GetProperty("claudes").GetBoolean());
        var session = Assert.Single(first.GetProperty("sessions").EnumerateArray());
        Assert.Equal("s1", session.GetProperty("id").GetString());
        Assert.True(session.GetProperty("live").GetBoolean());
        Assert.Equal(2, first.GetProperty("comments").GetInt32());
        Assert.Equal(clock, first.GetProperty("updatedAt").GetDateTimeOffset());
        Assert.Equal(JsonValueKind.Null, entries[0].GetProperty("question").ValueKind);
        Assert.False(entries[0].GetProperty("claudes").GetBoolean());
        Assert.Empty(entries[0].GetProperty("sessions").EnumerateArray());
    }

    // Deskbar-reports #189: an hourly task's 103 ended sessions and 206 status changes filled every reply. Each run here is a
    // session that joins (in progress), finishes (done) and ends, so the board keeps 12 sessions and more than 20 changes.
    [Fact]
    public void A_recurring_tasks_replies_print_its_latest_history_and_show_all_prints_everything()
    {
        var manager = Started();
        TaskSession Session(int n) => new($"s{n}", @"C:\repos\TaskSpaces", clock, Maybe<DateTimeOffset>.None);
        var id = tasks.Create("Hourly round", WorkspaceId(manager, "Deskbar"), Session(1)).Value.Id;
        Enumerable.Range(1, 12).ToList().ForEach(n =>
        {
            if (n > 1) Assert.Equal(ControlReply.Ok, Run(manager, "task", "join", id.ToString(), "--session", $"s{n}").ExitCode);
            clock = clock.AddMinutes(1);
            if (n == 12) return;
            Assert.True(tasks.MarkDone(id).IsSuccess);
            tasks.SessionEnded($"s{n}");
            clock = clock.AddMinutes(1);
        });
        var task = tasks.Board.Tasks.Single(t => t.Id == id);
        Assert.Equal(12, task.Sessions.Count);
        Assert.True(task.StatusLog.Count > 20);
        string[] Sessions(JsonElement shown) => shown.GetProperty("sessions").EnumerateArray().Select(s => s.GetProperty("id").GetString()!).ToArray();

        // The live one and the last five that ended, in the task's order; the count names the command that prints the rest.
        var show = Json(Run(manager, "task", "show", id.ToString()));
        Assert.Equal(["s7", "s8", "s9", "s10", "s11", "s12"], Sessions(show));
        Assert.Equal($"6 earlier ended sessions; task show {id.ToString()[..8]} --all prints everything", show.GetProperty("sessionsLeftOut").GetString());
        Assert.Equal(20, show.GetProperty("statusLog").GetArrayLength());
        Assert.Equal(task.StatusLog[^1].At, show.GetProperty("statusLog")[19].GetProperty("at").GetDateTimeOffset());
        Assert.StartsWith($"{task.StatusLog.Count - 20} earlier status change", show.GetProperty("statusLogLeftOut").GetString());

        // Either order of the id and the flag.
        new[] { Run(manager, "task", "show", id.ToString(), "--all"), Run(manager, "task", "show", "--all", id.ToString()) }.Select(Json).ToList().ForEach(all =>
        {
            Assert.Equal(12, Sessions(all).Length);
            Assert.Equal(JsonValueKind.Null, all.GetProperty("sessionsLeftOut").ValueKind);
            Assert.Equal(task.StatusLog.Count, all.GetProperty("statusLog").GetArrayLength());
            Assert.Equal(JsonValueKind.Null, all.GetProperty("statusLogLeftOut").ValueKind);
        });

        // A join is cut the same way, and status-line and done answer with only what they can change.
        Assert.Equal(6, Sessions(Json(Run(manager, "task", "join", id.ToString(), "--session", "s12"))).Length);
        string[] progress = ["id", "title", "status", "statusLine", "updatedAt"];
        var line = Json(Run(manager, "task", "status-line", "Nothing to read", "--session", "s12"));
        Assert.Equal(progress, line.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Nothing to read", line.GetProperty("statusLine").GetString());
        var done = Json(Run(manager, "task", "done", "--session", "s12"));
        Assert.Equal(progress, done.EnumerateObject().Select(p => p.Name));
        Assert.Equal("done", done.GetProperty("status").GetString());
    }

    [Fact]
    public void Rename_move_comment_delete_by_prefix()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var renamed = Run(manager, "task", "rename", id, "Soap");
        Assert.Equal("Soap", Json(renamed).GetProperty("title").GetString());
        Assert.Equal("Soap", Only.Title);

        var moved = Run(manager, "task", "move", id, "iam.ge");
        Assert.Equal("iam.ge", Json(moved).GetProperty("workspace").GetString());
        Assert.Equal(WorkspaceId(manager, "iam.ge"), Only.WorkspaceId.Value);

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "move", id, "none").ExitCode);
        Assert.True(Only.WorkspaceId.HasNoValue);

        var commented = Run(manager, "task", "comment", id, "Get the **big** box");
        Assert.Equal(1, Json(commented).GetProperty("comments").GetInt32());
        var comment = Only.Comments.Single();
        Assert.Equal("Get the **big** box", comment.Markdown);
        Assert.True(comment.SessionId.HasNoValue);

        var deleted = Run(manager, "task", "delete", id);
        Assert.Equal(ControlReply.Ok, deleted.ExitCode);
        Assert.Equal("Soap", Json(deleted).GetProperty("title").GetString());
        Assert.Empty(tasks.Board.Tasks);
    }

    // An id of a deleted task shows the task that took its place for its session, but never deletes it (TaskItem.FormerIds).
    [Fact]
    public void A_deleted_tasks_id_shows_its_successor_and_deletes_nothing()
    {
        var manager = Started();
        var gone = tasks.Create("Code mismatch", Maybe<Guid>.None, tasks.NewSession("s9", "C:\\repos")).Value.Id.ToString();
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "delete", gone).ExitCode);
        var heir = tasks.Create("Code mismatch", Maybe<Guid>.None, tasks.NewSession("s9", "C:\\repos")).Value.Id;

        Assert.Equal(heir, Json(Run(manager, "task", "show", gone)).GetProperty("id").GetGuid());
        var again = Run(manager, "task", "delete", gone);

        Assert.Equal(ControlReply.Failed, again.ExitCode);
        Assert.Contains(heir.ToString()[..8], again.Output);
        Assert.Equal(heir, Only.Id);
    }

    [Fact]
    public void Unknown_id_fails()
    {
        var manager = Started();
        Added(manager);
        var before = tasks.Board;

        AssertRefusedAndUnchanged(Run(manager, "task", "close", "ffffff"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "reopen", "ffffff"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "status", "ffffff", "done"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "rename", "ffffff", "x"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "move", "ffffff", "none"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "comment", "ffffff", "x"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "delete", "ffffff"), before);
    }

    [Fact]
    public void Ambiguous_prefix_fails()
    {
        var ids = new Queue<Guid>([Guid.Parse("abcd0000-0000-0000-0000-000000000001"), Guid.Parse("abcd0000-0000-0000-0000-000000000002")]);
        var service = new TaskService(new MemoryTaskStore(), () => clock, ids.Dequeue);
        var manager = Started();
        var control = new RemoteControl(manager, tasks: service);
        control.Execute(["task", "add", "One", "--workspace", "none"]);
        control.Execute(["task", "add", "Two", "--workspace", "none"]);
        var before = service.Board;

        var reply = control.Execute(["task", "close", "abcd"]);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("several", reply.Output);
        Assert.Same(before, service.Board);
    }

    [Fact]
    public void Empty_text_fails()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        AssertRefusedAndUnchanged(Run(manager, "task", "add", "  ", "--workspace", "none"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "rename", id, "  "), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "comment", id, "  "), before);
    }

    // The timer build's forms are gone: `timer` is not a form any more, and `--in` is not an option of `add`.
    [Fact]
    public void Timer_and_in_are_gone()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        var timer = Run(manager, "task", "timer", id, "--in", "5m");
        Assert.Equal(ControlReply.Failed, timer.ExitCode);
        Assert.Contains("usage: deskbar.cmd task list", timer.Output);
        Assert.Same(before, tasks.Board);

        var add = Run(manager, "task", "add", "x", "--workspace", "none", "--in", "5m");
        AssertRefusedAndUnchanged(add, before);
        Assert.Equal("Unexpected --in", add.Output.Trim());

        Assert.DoesNotContain(ControlUsage.All, c => c.Verb == "task" && (c.Arguments.Contains("--in") || c.Arguments.StartsWith("timer")));
    }

    [Fact]
    public void Wrong_arguments_print_every_task_form()
    {
        var manager = Started();

        var reply = Run(manager, "task", "close");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("usage: deskbar.cmd task list", reply.Output);
        Assert.Contains("usage: deskbar.cmd task status <id> <backlog|in-progress|waiting|done|others>", reply.Output);
        Assert.Contains("usage: deskbar.cmd task delete <id>", reply.Output);
    }

    [Fact]
    public void Without_a_task_service_every_subcommand_is_refused()
    {
        var reply = new RemoteControl(Started()).Execute(["task", "list"]);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Equal("Tasks are not available", reply.Output);
    }

    // --- task goal (goals plan, Task 5) ------------------------------------------------------------
    // The pipe twin of the More menu's "Goal": through GoalService.LinkTask, so the goal must be open; none unlinks.

    [Fact]
    public void Task_goal_links_and_none_unlinks()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var goal = goals.Add("Ship the goals planner", goals.ThisWeek).Value;

        var linked = Run(manager, "task", "goal", id, goal.Id.ToString()[..6]);

        Assert.Equal(ControlReply.Ok, linked.ExitCode);
        Assert.Equal(goal.Id, Only.GoalId.Value);
        Assert.Equal(goal.Id.ToString(), Json(linked).GetProperty("goal").GetProperty("id").GetString());
        Assert.Equal("Ship the goals planner", Json(linked).GetProperty("goal").GetProperty("title").GetString());

        var unlinked = Run(manager, "task", "goal", id, "none");
        Assert.Equal(ControlReply.Ok, unlinked.ExitCode);
        Assert.True(Only.GoalId.HasNoValue);
        Assert.Equal(JsonValueKind.Null, Json(unlinked).GetProperty("goal").ValueKind);
    }

    [Fact]
    public void Task_goal_refuses_a_done_goal()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var goal = goals.Add("Ship it", goals.ThisWeek).Value;
        goals.MarkDone(goal.Id);
        var before = tasks.Board;

        var reply = Run(manager, "task", "goal", id, goal.Id.ToString());

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal("The goal is done", reply.Output.Trim());
        AssertRefusedAndUnchanged(Run(manager, "task", "goal", id, "ffff"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "goal", "ffff", goal.Id.ToString()), before);
    }

    // Every task's JSON names its goal, or null; a link to a goal that no longer exists reads as null too.
    [Fact]
    public void Task_list_names_the_goal()
    {
        var manager = Started();
        Added(manager, "free");
        var linked = Prefix(Added(manager, "linked"));
        var goal = goals.Add("Ship it", goals.ThisWeek).Value;
        Run(manager, "task", "goal", linked, goal.Id.ToString());
        var dangling = Prefix(Added(manager, "dangling"));
        tasks.SetGoal(tasks.Board.Find(dangling).Value.Id, Guid.NewGuid());

        var list = Json(Run(manager, "task", "list")).EnumerateArray()
            .ToDictionary(t => t.GetProperty("title").GetString()!, t => t.GetProperty("goal"));

        Assert.Equal(JsonValueKind.Null, list["free"].ValueKind);
        Assert.Equal(JsonValueKind.Null, list["dangling"].ValueKind);
        Assert.Equal("Ship it", list["linked"].GetProperty("title").GetString());
    }

    [Fact]
    public void The_client_adds_its_folder_to_task() =>
        Assert.Equal(["task", "add", "x", "--from", @"C:\work"], ControlArguments.WithCallerFolder(["task", "add", "x"], @"C:\work"));

    // Final review, item 4: a `task` call ALWAYS gets the client's folder last, even when the caller typed a --from, so
    // the server's caller (the last pair) is the folder the shim really ran in. Other verbs keep a --from they were given.
    [Fact]
    public void The_client_adds_its_folder_to_task_even_after_a_typed_from()
    {
        Assert.Equal(["task", "close", "3f2a", "--from", @"C:\x", "--from", @"C:\state\manager"],
            ControlArguments.WithCallerFolder(["task", "close", "3f2a", "--from", @"C:\x"], @"C:\state\manager"));
        Assert.Equal(["claude-hook", "--from", @"C:\given"], ControlArguments.WithCallerFolder(["claude-hook", "--from", @"C:\given"], @"C:\work"));
    }

    // A closed task leaves `task list`, so a note ticked by mistake would otherwise be out of reach from a script:
    // `task list --closed` prints the closed ones, the latest closed first, in the same shape, and `reopen` brings one
    // back. Closing stamps UpdatedAt, which is what orders them.
    [Fact]
    public void Task_list_closed_prints_the_closed_tasks_latest_closed_first()
    {
        var manager = Started();
        var first = Prefix(Added(manager, "Closed first"));
        clock = clock.AddMinutes(1);
        var second = Prefix(Added(manager, "Closed second"));
        clock = clock.AddMinutes(1);
        Added(manager, "Still open");
        clock = clock.AddMinutes(1);
        Run(manager, "task", "close", first);
        clock = clock.AddMinutes(1);
        Run(manager, "task", "close", second);

        var closed = Json(Run(manager, "task", "list", "--closed")).EnumerateArray().ToList();

        Assert.Equal(["Closed second", "Closed first"], closed.Select(e => e.GetProperty("title").GetString()));
        Assert.All(closed, e => Assert.Equal("closed", e.GetProperty("status").GetString()));
        Assert.Equal("Deskbar", closed[0].GetProperty("workspace").GetString());
        Assert.Equal(["Still open"], Json(Run(manager, "task", "list")).EnumerateArray().Select(e => e.GetProperty("title").GetString()));
    }

    // Task 09d9e800: the brief forms print one plain line per task (id, status, workspace, title, then the status line or
    // the description's start), no threads, so a session on another PC can receive them and a duplicate check stays cheap.
    [Fact]
    public void Task_list_brief_prints_one_line_per_task_and_closed_brief_the_closed_ones()
    {
        var manager = Started();
        var open = Prefix(Added(manager, "Still open"));
        Run(manager, "task", "comment", open, new string('x', 5000));
        clock = clock.AddMinutes(1);
        var closed = Prefix(Added(manager, "Closed one"));
        Run(manager, "task", "close", closed);

        var brief = Run(manager, "task", "list", "--brief");
        var closedBrief = Run(manager, "task", "list", "--closed", "--brief");

        Ok(brief);
        Assert.Single(brief.Output.Split('\n'));
        Assert.StartsWith(open, brief.Output);
        Assert.Contains("  Deskbar: Still open", brief.Output);
        Assert.DoesNotContain("xxxxx", brief.Output);
        Ok(closedBrief);
        Assert.StartsWith(closed, closedBrief.Output);
        Assert.Contains("closed  Deskbar: Closed one", closedBrief.Output);
        Assert.Equal(closedBrief.Output, Run(manager, "task", "list", "--brief", "--closed").Output);
    }

    // Task 0a64f87a: `task list` says why a start is queued (waitsToStart, from the "Waits to start: " status line) and
    // `--waiting` lists only those; a closed task's leftover line is not listed.
    [Fact]
    public void Task_list_says_why_a_start_is_queued_and_waiting_lists_only_those()
    {
        var manager = Started();
        var queued = Prefix(Added(manager, "Queued start"));
        var plain = Prefix(Added(manager, "Plain"));
        var closed = Prefix(Added(manager, "Closed with a line"));
        var queuedId = tasks.Board.Tasks.Single(t => t.Title == "Queued start").Id;
        var closedId = tasks.Board.Tasks.Single(t => t.Title == "Closed with a line").Id;
        Assert.True(tasks.SetStatusLine(queuedId, "Waits to start: 6 task sessions are running, the most Deskbar starts at once").IsSuccess);
        Assert.True(tasks.SetStatusLine(closedId, "Waits to start: machine busy").IsSuccess);
        Run(manager, "task", "close", closed);

        var all = Json(Run(manager, "task", "list")).EnumerateArray().ToList();
        var waiting = Json(Run(manager, "task", "list", "--waiting")).EnumerateArray().ToList();

        Assert.Equal("6 task sessions are running, the most Deskbar starts at once",
            all.Single(e => e.GetProperty("title").GetString() == "Queued start").GetProperty("waitsToStart").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null,
            all.Single(e => e.GetProperty("title").GetString() == "Plain").GetProperty("waitsToStart").ValueKind);
        Assert.Equal(["Queued start"], waiting.Select(e => e.GetProperty("title").GetString()));
        Assert.NotEqual(queued, plain);
    }

    // Deskbar task a70d8864: a Claude task whose wake CommentWaker holds for the usage, not a slot, says so in waitsToStart
    // with the pace's words; one held only for a slot keeps the slot's words.
    [Fact]
    public void Task_list_says_a_wake_waits_for_the_usage_with_the_paces_words()
    {
        var manager = Started();
        Run(manager, "task", "assign", Prefix(Added(manager, "Held by the week")), "claude");
        Run(manager, "task", "assign", Prefix(Added(manager, "Held for a slot")), "claude");
        var week = tasks.Board.Tasks.Single(t => t.Title == "Held by the week").Id;
        var slot = tasks.Board.Tasks.Single(t => t.Title == "Held for a slot").Id;

        tasks.WaitingForSlot([week, slot], new Dictionary<Guid, string> { [week] = "week reserve until Fri 10:00" });

        var all = Json(Run(manager, "task", "list")).EnumerateArray().ToList();
        Assert.Equal("its wake waits for the usage: week reserve until Fri 10:00",
            all.Single(e => e.GetProperty("title").GetString() == "Held by the week").GetProperty("waitsToStart").GetString());
        Assert.Equal("its wake waits for a free slot",
            all.Single(e => e.GetProperty("title").GetString() == "Held for a slot").GetProperty("waitsToStart").GetString());
    }

    // Task 6da8d7eb: the snooze button's twin. `task snooze` hides a task until then and `list` says when it comes back;
    // `task wake` brings it back; a length the pipe cannot read changes nothing.
    [Fact]
    public void Snooze_and_wake_hide_a_task_and_bring_it_back()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var snoozed = Run(manager, "task", "snooze", id, "2h");
        Assert.Equal(ControlReply.Ok, snoozed.ExitCode);
        Assert.Equal(clock.AddHours(2), Only.SnoozedUntil.Value);
        Assert.Equal(clock.AddHours(2), Json(snoozed).GetProperty("snoozedUntil").GetDateTimeOffset());

        var before = tasks.Board;
        AssertRefusedAndUnchanged(Run(manager, "task", "snooze", id, "a while"), before);

        var woken = Run(manager, "task", "wake", id);
        Assert.Equal(ControlReply.Ok, woken.ExitCode);
        Assert.False(Only.IsSnoozed);
        Assert.Equal(JsonValueKind.Null, Json(woken).GetProperty("snoozedUntil").ValueKind);
    }

    // Task be98c892: the twins of the line menu's "Pin to top" and "Unpin". `list` says whether a task is pinned; pinning a
    // closed task is refused with the board unchanged.
    [Fact]
    public void Pin_and_unpin_put_a_task_on_top_of_the_inbox_and_take_it_off()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var pinned = Run(manager, "task", "pin", id);
        Assert.Equal(ControlReply.Ok, pinned.ExitCode);
        Assert.True(Only.PinnedOnTop);
        Assert.True(Json(pinned).GetProperty("pinnedOnTop").GetBoolean());

        var unpinned = Run(manager, "task", "unpin", id);
        Assert.Equal(ControlReply.Ok, unpinned.ExitCode);
        Assert.False(Only.PinnedOnTop);
        Assert.False(Json(unpinned).GetProperty("pinnedOnTop").GetBoolean());

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "close", id).ExitCode);
        var before = tasks.Board;
        AssertRefusedAndUnchanged(Run(manager, "task", "pin", id), before);
    }

    // Task 3dd07539: the Reevaluate button's twin. `task reevaluate` on a task a session worked on announces it for the
    // session (Reevaluations, which the app's CommentWaker delivers) and writes Deskbar's line in the thread; a note no
    // session ever had has no one to ask and is refused with the board unchanged, and so is a closed task.
    [Fact]
    public void Reevaluate_asks_the_tasks_session_and_refuses_without_one()
    {
        var manager = Started();
        var note = Prefix(Added(manager, "Just a note"));
        var claudes = tasks.Create("Claude's one", WorkspaceId(manager, "Deskbar"),
            new TaskSession("s1", @"C:\repos\TaskSpaces", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var heard = new List<Guid>();
        using var _ = tasks.Reevaluations.Subscribe(heard.Add);

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "reevaluate", claudes.ToString()[..6]).ExitCode);
        Assert.Equal([claudes], heard);
        var thread = tasks.Board.Tasks.Single(t => t.Id == claudes).Comments;
        Assert.Equal(TaskService.ReevaluateNote, Assert.Single(thread).Markdown);
        Assert.True(thread[0].ByDeskbar);

        var before = tasks.Board;
        AssertRefusedAndUnchanged(Run(manager, "task", "reevaluate", note), before);
        // Done first: closing a task Claude is still working on is refused (TaskBoard.ClaudeStillWorking).
        Assert.True(tasks.SetStatus(claudes, TaskStatus.Done).IsSuccess);
        Assert.True(tasks.Close(claudes).IsSuccess);
        before = tasks.Board;
        AssertRefusedAndUnchanged(Run(manager, "task", "reevaluate", claudes.ToString()[..6]), before);
        Assert.Equal([claudes], heard);
    }

    // Report #119 (Deskbar task 8514ef26): presses made while a recheck is still on its way, or while its turn runs, are
    // folded into it, so the session no longer reads "reevaluate your task" once per Stop. A press after that turn ended
    // goes as before.
    [Fact]
    public void Reevaluate_while_a_recheck_is_pending_is_folded_into_it()
    {
        var manager = Started();
        var claudes = tasks.Create("Claude's one", WorkspaceId(manager, "Deskbar"),
            new TaskSession("s1", @"C:\repos\TaskSpaces", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var heard = new List<Guid>();
        using var _ = tasks.Reevaluations.Subscribe(heard.Add);
        var prefix = claudes.ToString()[..6];
        int Notes() => tasks.Board.Tasks.Single(t => t.Id == claudes).Comments.Count(c => c.Markdown == TaskService.ReevaluateNote);

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "reevaluate", prefix).ExitCode);
        // Still on its way: no turn has begun since the press.
        clock = clock.AddSeconds(10);
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "reevaluate", prefix).ExitCode);
        // Its turn runs.
        clock = clock.AddSeconds(10);
        tasks.TurnStarted("s1");
        clock = clock.AddSeconds(10);
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "reevaluate", prefix).ExitCode);
        Assert.Equal([claudes], heard);
        Assert.Equal(1, Notes());

        // The turn ended: the next press asks again.
        clock = clock.AddSeconds(10);
        tasks.TurnEnded("s1");
        clock = clock.AddSeconds(10);
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "reevaluate", prefix).ExitCode);
        Assert.Equal([claudes, claudes], heard);
        Assert.Equal(2, Notes());
    }

    // Report #120 (Deskbar task 8514ef26): `task snooze <id> <length>` with a --session added, as sessions add it to every
    // command, snoozes the task instead of printing the usage lines.
    [Fact]
    public void Snooze_with_a_session_flag_snoozes_by_id()
    {
        var manager = Started();
        var claudes = tasks.Create("Claude's one", WorkspaceId(manager, "Deskbar"),
            new TaskSession("s1", @"C:\repos\TaskSpaces", clock, Maybe<DateTimeOffset>.None)).Value.Id;

        var reply = Run(manager, "task", "snooze", claudes.ToString()[..6], "3h", "--session", "s1");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(tasks.Board.Tasks.Single(t => t.Id == claudes).IsSnoozed);
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "wake", claudes.ToString()[..6], "--session", "s1").ExitCode);
        Assert.False(tasks.Board.Tasks.Single(t => t.Id == claudes).IsSnoozed);
    }

    // Deskbar-reports #191: the memory investigator is told to pass --session to every task command, and `task show <id>`
    // with it was refused. A command that only reads answers the same with a --session as without, on a task the session
    // does not work on too (s2 here works on none).
    [Theory]
    [InlineData("show", "<id>")]
    [InlineData("show", "<id>", "--all")]
    [InlineData("show", "--all", "<id>")]
    [InlineData("link", "<id>")]
    [InlineData("family", "<id>")]
    [InlineData("list")]
    [InlineData("list", "--brief")]
    [InlineData("list", "--closed", "--brief")]
    [InlineData("overview")]
    [InlineData("stats")]
    [InlineData("costs")]
    [InlineData("merge-commands")]
    public void A_read_with_a_session_flag_answers_as_without_it(params string[] words)
    {
        var manager = Started();
        var id = Prefix(Added(manager, "Read me"));
        var command = words.Select(w => w == "<id>" ? id : w).Prepend("task").ToArray();

        var plain = Run(manager, command);
        var reply = Run(manager, [.. command, "--session", "s2"]);

        Assert.Equal(ControlReply.Ok, plain.ExitCode);
        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(plain.Output, reply.Output);
    }

    // The manager session's cheap look (TaskOverview): the reply is text, not JSON, one line per open task.
    [Fact]
    public void Overview_prints_the_text()
    {
        var manager = Started();
        var id = Prefix(Added(manager, "Overview me"));

        var reply = Run(manager, "task", "overview");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        // The machine's two lines first (task 42c36ad7), then the tasks.
        var lines = reply.Output.Split('\n');
        Assert.StartsWith("machine: not busy | no load readings yet | busy at CPU 80%", lines[0]);
        Assert.Equal("held for the machine: none", lines[1]);
        Assert.StartsWith(id, lines[2]);
        Assert.Contains("Deskbar: Overview me", reply.Output);
    }

    // Task 42c36ad7: the manager reads the load and the tasks the machine-busy hold keeps back from the overview, and
    // `machine-busy status` lists the same tasks as `holding`. A task asked to pause is known only to the app, which
    // hands it over in MachineLoadNow; a paused one is known by its status line.
    [Fact]
    public void Overview_and_machine_busy_status_name_the_load_and_the_tasks_held_for_it()
    {
        var manager = Started();
        var paused = Guid.Parse(Added(manager, "Paused one").GetProperty("id").GetString()!);
        var asked = Guid.Parse(Added(manager, "Asked one").GetProperty("id").GetString()!);
        Assert.True(tasks.SetStatusLine(paused, BusyPause.Line).IsSuccess);
        var control = new RemoteControl(manager, tasks: tasks, goals: goals,
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                MachineLoadNow = () => new MachineLoadNow(91, 60, DateTimeOffset.UtcNow, "the CPU averaged 91% over the last 2 minutes", [asked]),
            });

        var overview = control.Execute(["task", "overview"]).Output.Split('\n');
        var status = Json(control.Execute(["machine-busy", "status"]));

        Assert.StartsWith("machine: busy since ", overview[0]);
        Assert.Contains("| CPU 91%, memory 60% over the last 2 min |", overview[0]);
        // Both in the board's order, which is not what this test is about, so compared as sets.
        Assert.StartsWith("held for the machine: ", overview[1]);
        var held = overview[1]["held for the machine: ".Length..].Split("; ").Order().ToList();
        Assert.Equal(new[] { $"{asked.ToString()[..8]} asked to finish its step", $"{paused.ToString()[..8]} paused, waits for the calm" }.Order(), held);
        var holding = status.GetProperty("holding").EnumerateArray()
            .Select(h => $"{h.GetProperty("task").GetString()} {h.GetProperty("how").GetString()}").Order();
        Assert.Equal(held, holding);
    }

    // Deskbar task f3a15645 (WorktreeCleanup, RemoteControl.Cleanup.cs): `worktree-cleanup off` persists, `cleanup --dry-run`
    // starts the app's sweep and replies at once, `cleanup report` relays the last result, and `task overview` carries the kept-worktrees line only when there is one.
    [Fact]
    public void Worktree_cleanup_off_persists_and_replies_off()
    {
        var manager = Started();
        Assert.True(manager.State.WorktreeCleanup);

        var reply = Run(manager, "worktree-cleanup", "off");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("off", Json(reply).GetProperty("worktreeCleanup").GetString());
        Assert.True(manager.State.NoWorktreeCleanup);
        Assert.Equal("on", Json(Run(manager, "worktree-cleanup", "on")).GetProperty("worktreeCleanup").GetString());
        Assert.Equal(ControlReply.Failed, Run(manager, "worktree-cleanup", "maybe").ExitCode);
    }

    [Fact]
    public void Cleanup_starts_a_sweep_and_report_reads_it()
    {
        var manager = Started();
        var asked = new List<bool>();
        var control = new RemoteControl(manager, tasks: tasks, goals: goals,
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                WorktreeCleanupStart = dryRun => { asked.Add(dryRun); return Result.Success("started a cleanup"); },
                WorktreeCleanupReport = () => "kept x: not on main",
            });

        // Plain synchronous verbs: neither waits for a sweep, so neither can hold the control pipe (review finding 1).
        var dry = control.Execute(["cleanup", "--dry-run"]);
        var real = control.Execute(["cleanup"]);
        var report = control.Execute(["cleanup", "report"]);
        var wrong = control.Execute(["cleanup", "--now"]);

        Assert.Equal(ControlReply.Ok, dry.ExitCode);
        Assert.Equal("started a cleanup", dry.Output);
        Assert.Equal(ControlReply.Ok, real.ExitCode);
        Assert.Equal([true, false], asked);
        Assert.Equal("kept x: not on main", report.Output);
        Assert.Equal(ControlReply.Failed, wrong.ExitCode);
    }

    [Fact]
    public void Cleanup_start_that_is_refused_fails()
    {
        var control = new RemoteControl(Started(), tasks: tasks, goals: goals,
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                WorktreeCleanupStart = _ => Result.Failure<string>("a cleanup is already running"),
            });

        var reply = control.Execute(["cleanup"]);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("already running", reply.Output);
    }

    [Fact]
    public void Overview_names_kept_worktrees_only_when_there_are_some()
    {
        var manager = Started();
        Added(manager, "A task");
        TaskSessionCommands With(Func<Maybe<string>> kept) =>
            new(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success()) { WorktreeKeptLine = kept };
        var line = "2 worktrees kept for you to judge (deskbar.cmd cleanup --dry-run, then cleanup report, lists them)";

        var without = new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: With(() => Maybe<string>.None)).Execute(["task", "overview"]).Output;
        var with = new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: With(() => line)).Execute(["task", "overview"]).Output;

        Assert.DoesNotContain("kept for you", without);
        Assert.Contains(line + "\n", with);
        Assert.Equal(without, with.Replace(line + "\n", ""));
    }

    // `show` answers what `list` prints for the one task, thread text included.
    [Fact]
    public void Show_prints_one_task_as_list_describes_it()
    {
        var manager = Started();
        var id = Prefix(Added(manager, "Show me"));
        Run(manager, "task", "comment", id, "a word in the thread");

        var listed = Json(Run(manager, "task", "list")).EnumerateArray().Single();
        var shown = Json(Run(manager, "task", "show", id));

        Assert.Equal(listed.GetProperty("id").GetString(), shown.GetProperty("id").GetString());
        Assert.Equal(listed.GetProperty("title").GetString(), shown.GetProperty("title").GetString());
        Assert.Equal("a word in the thread", shown.GetProperty("thread")[0].GetProperty("markdown").GetString());
    }

    [Fact]
    public void Show_unknown_id_fails()
    {
        var manager = Started();
        var before = tasks.Board;

        AssertRefusedAndUnchanged(Run(manager, "task", "show", "ffffffff"), before);
    }

    // Task 12: the toggles' twin. `on` and `off` set a flag; the task moves to the top of the quadrant it lands in.
    [Fact]
    public void Flag_sets_and_clears_important_and_urgent()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var important = Run(manager, "task", "flag", id, "important", "on");
        Assert.Equal(ControlReply.Ok, important.ExitCode);
        Assert.True(Json(important).GetProperty("important").GetBoolean());
        Assert.Equal("II", Json(important).GetProperty("quadrant").GetString());

        Ok(Run(manager, "task", "flag", id, "URGENT", "on"));
        Assert.True(Only.Important && Only.Urgent);

        Ok(Run(manager, "task", "flag", id, "important", "off"));
        Assert.Equal(Quadrant.III, Only.Quadrant);
    }

    [Fact]
    public void Flag_refuses_what_it_does_not_know()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        AssertRefusedAndUnchanged(Run(manager, "task", "flag", id, "huge", "on"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "flag", id, "urgent", "maybe"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "flag", "ffffff", "urgent", "on"), before);
        Assert.Equal(ControlReply.Failed, Run(manager, "task", "flag", id, "urgent").ExitCode);
    }

    // The drag's twin: top, end, or a 1-based position within the task's own quadrant.
    [Fact]
    public void Order_moves_a_task_within_its_quadrant()
    {
        var manager = Started();
        var a = Prefix(Added(manager, "a"));
        clock = clock.AddMinutes(1);
        Added(manager, "b");
        clock = clock.AddMinutes(1);
        var c = Prefix(Added(manager, "c"));
        string[] Titles() => Json(Run(manager, "task", "list")).EnumerateArray().Select(e => e.GetProperty("title").GetString()!).ToArray();
        Assert.Equal(["c", "b", "a"], Titles());

        Ok(Run(manager, "task", "order", a, "top"));
        Assert.Equal(["a", "c", "b"], Titles());

        Ok(Run(manager, "task", "order", a, "end"));
        Assert.Equal(["c", "b", "a"], Titles());

        var second = Run(manager, "task", "order", c, "2");
        Assert.Equal(ControlReply.Ok, second.ExitCode);
        Assert.Equal(2, Json(second).GetProperty("order").GetInt32());
        Assert.Equal(["b", "c", "a"], Titles());
    }

    [Fact]
    public void Order_refuses_a_bad_place()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        AssertRefusedAndUnchanged(Run(manager, "task", "order", id, "sideways"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "order", id, "0"), before);
        AssertRefusedAndUnchanged(Run(manager, "task", "order", "ffffff", "top"), before);
    }

    // Task f41d7857: a task waiting on Petre is ordered within the Waiting on you block, which stays on top.
    [Fact]
    public void Order_moves_a_waiting_task_within_the_waiting_block()
    {
        var manager = Started();
        var first = Prefix(Added(manager, "first"));
        var second = Prefix(Added(manager, "second"));
        Run(manager, "task", "status", first, "waiting");
        Run(manager, "task", "status", second, "waiting");
        Assert.Equal(["second", "first"], tasks.Board.PinnedPart(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou).Select(t => t.Title));

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "order", second, "end").ExitCode);

        Assert.Equal(["first", "second"], tasks.Board.PinnedPart(Deskbar.Core.Tasks.TaskStatus.WaitingOnYou).Select(t => t.Title));
    }

    // `list` says each task's flags, its quadrant and its place in that quadrant (none while it waits on Petre: it is
    // pinned on top until answered, and only then takes its place).
    [Fact]
    public void List_carries_the_flags_the_quadrant_and_the_order()
    {
        var manager = Started();
        var a = Prefix(Added(manager, "a"));
        clock = clock.AddMinutes(1);
        Added(manager, "b");
        clock = clock.AddMinutes(1);
        var w = Prefix(Added(manager, "w"));
        Run(manager, "task", "flag", a, "urgent", "on");
        Run(manager, "task", "flag", a, "important", "on");
        Run(manager, "task", "status", w, "waiting");

        var entries = Json(Run(manager, "task", "list")).EnumerateArray().ToList();

        Assert.Equal(["w", "a", "b"], entries.Select(e => e.GetProperty("title").GetString()));
        Assert.Equal(["IV", "I", "IV"], entries.Select(e => e.GetProperty("quadrant").GetString()));
        Assert.True(entries[1].GetProperty("important").GetBoolean());
        Assert.True(entries[1].GetProperty("urgent").GetBoolean());
        Assert.False(entries[2].GetProperty("important").GetBoolean());
        Assert.Equal(JsonValueKind.Null, entries[0].GetProperty("order").ValueKind);
        Assert.Equal(1, entries[1].GetProperty("order").GetInt32());
        Assert.Equal(1, entries[2].GetProperty("order").GetInt32());
    }

    static void Ok(ControlReply reply) => Assert.True(reply.ExitCode == ControlReply.Ok, reply.Output);

    // Deskbar-reports #172: nothing on stdout and exit 0 mean "merge it"; a name that is no pull request is refused, so the
    // loop says it got no answer instead of reading an error as a reason.
    [Fact]
    public void Red_main_holds_prints_nothing_when_main_is_not_red_and_refuses_what_is_no_pull_request()
    {
        var manager = Started();

        var reply = Run(manager, "task", "red-main", "holds", "appifysheets/deskbar#12");
        Assert.Equal((ControlReply.Ok, ""), (reply.ExitCode, reply.Output));
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "red-main", "holds", "appifysheets/deskbar#12", "--base", "main").ExitCode);
        Assert.NotEqual(ControlReply.Ok, Run(manager, "task", "red-main", "holds", "deskbar 12").ExitCode);
    }

    [Fact]
    public void Task_is_in_the_help() =>
        Assert.Equal(
            ["list [--closed|--waiting] [--brief]",
             // Task 521d2b07: the Stats view's numbers.
             "stats [--days <n>]",
             // Task b0fd7957: tokens and dollars per task.
             "cost <id>", "costs [--csv]",
             // Task 57d6d241: what each session spent in the limit window, or since a time.
             "costs --window | --since <time>",
             "overview", "overview --project <name>", "project-next <text>|- [--project <name>]", "show <id> [--all]",
             // Deskbar-reports #37: why a session cannot be reached.
             "health [<id>]",
             // Deskbar task 093f597f: the merge-commands skill's read, once a button on a project's line.
             "merge-commands [--repo <owner/name>]",
             // Deskbar-reports #172: what the merge loop asks before each merge.
             "red-main holds <owner/name>#<number> [--base <branch>]",
             "add <title>|- [--workspace <name>|none] [--important] [--urgent] [--parent <id>] [--sort-out] [--on <where>] [--session <session>]", "close <id> [--stop-claude|--anyway]",
             // Task e58a63c4: the Stop button's twin.
             "stop-claude <id>",
             // Task 423db406: the mode menu's twin.
             "mode <id> manual|acceptEdits|plan|auto|bypass",
             // Task 86347515: the model menu's twin.
             "model <id> opus|fable|sonnet|haiku",
             // Deskbar-reports #32: End and End all sessions' twin.
             "end-sessions <id> [<session>]",
             // Server-first placement PR 3b: the menus' "Restart on" twin.
             "restart <id> --on <machine|here> [--after-turn]", "reopen <id>",
             "status <id> <backlog|in-progress|waiting|done|others>", "rename <id> <title>|-", "move <id> <workspace>|none",
             "comment <id> <markdown>|-", "delete <id>", "flag <id> important|urgent on|off", "order <id> top|end|<n>",
             // Task 9: going to a task, starting Claude on it and opening one of its sessions.
             // Task dca4ebeb: `open` is the menus' "Open in window", between go and start.
             "go <id>", "open <id>", "open <id> --new-workspace", "own-workspace <id>",
             // Deskbar task 05f05836: the "Start a Deskbar task" button.
             "new-from <github issue or pull request url>",
             // Task 5016d533: "Copy link"'s twin.
             "link <id>", "start <id> [--folder <path>] [--model <model>] [--on <where>]",
             // The sort-out session design, final review I3: the line menu's "Sort it out (again)".
             "sort-out <id>",
             "start <id> --anyway [--folder <path>]", "hold <id>", "hold <id> --until-limits", "open-session <id> <session>",
             // Task 3cd6deba: the session line's Compact and Clear, and the manager page's.
             "compact-session <id> <session>", "clear-session <id> <session>",
             // Deskbar task c1c2d155: the session line's Phone in the task window.
             "remote-control <id> [session]",
             // The manager session: the bar's Manager button's twin.
             "manager", "manager compact", "manager clear", "manager inspect", "manager undock [project]", "manager dock [project]",
             // A Claude session's own forms (plan Task 8, RemoteControl.ClaudeHook.cs); `-` reads the text from stdin.
             "join <id> --session <session>", "new <title>|- --session <session>", "status-line <text>|- --session <session>",
             // The task's brief for its GitHub issue (task-issue design spec), written by the session.
             "brief <markdown>|- --session <session>",
             "ask <question>|- --session <session>", "ask <text>|- --deploy --session <session>", "ask --again --session <session>", "answered --session <session>",
             "ask <question>|- [--task <id>]   (the manager session, from its folder)", "answered   (the manager session, from its folder)",
             "done --session <session>",
             // Deskbar-reports #137: a session waits on the other side of a thread.
             "waiting <text>|- --session <session>",
             // The sort-out session design: a sort-out session files its task and starts the repo session.
             "hand-off <workspace> --folder <path> --session <session>",
             "comment <markdown>|- --session <session>",
             "later <title>|- [--on <where>] --session <session>",
             // Subtasks: a session splits its work and reads its family.
             "subtask <title>|- [--no-start] [--model <model>] [--on <where>] --session <session>", "batch [--off] --session <session>",
             // Task e7aa49b1: a pull request the session opened another way than gh pr create.
             "pr <url> --session <session>",
             // Task 1565789d: a deploy pull request the session did not open.
             "pr <url> --deploy --session <session>",
             "pr <url> --remove --session <session>",
             // Task 4c1efc97: an issue the session picked up, watched for the other side's comments.
             "issue <url> [--filed] --session <session>",
             // Task 8470d176, phase 2: a session reports the deploy it checked.
             "deployed <note>|- --session <session>",
             "deployed <reason>|- --unknown --session <session>",
             // Task 30a1e404: a session hands its deploy check to Deskbar.
             "deploy-check -|<url>... [--repo owner/name] [--commit <sha>] --session <session>",
             "family --session <session>",
             // Task links: a session links its own task, or closes it as a duplicate.
             "duplicate-of <id> --session <session>", "relate <id> --session <session>", "unrelate <id> --session <session>",
             // Deskbar task 29187cc1: a session says its work fixes another task, or that another task's work fixed its own.
             "fixes <id> --session <session>", "fixed-by <id> --session <session>", "red-main take [--repo owner/name] --session <session>",
             "red-main share [--repo owner/name] [--pr <number>[,<number>]] --session <session>",
             "comment-settle <comment-id> --session <session>",
             "assign <id> me|claude", "describe <id> <markdown>|-", "comment-edit <comment-id> <markdown>|-",
             // Subtasks: put a task under another, and read a task's family.
             "parent <id> <parent-id>|none", "batch <id> [--off]", "family <id>",
             // Task links: the panel's "Duplicate of..." and "Related to..." twins.
             "duplicate <id> <of-id>", "relate <id> <other-id>", "unrelate <id> <other-id>",
             // Deskbar task 29187cc1: the panel's "Fixed by..." twin and its removal.
             "fixed-by <id> <by-id>", "unfix <id>",
             "goal <id> <goal-id>|none",
             // Task 6da8d7eb: the snooze button's twins.
             "snooze <id> 1h|3h|tomorrow|monday|<n>m|<n>h|<n>d", "wake <id>",
             // Task be98c892: pinned to the top of the Inbox.
             "pin <id>", "unpin <id>",
             // Deskbar task 861bbb5a: the page's "Priority" checkbox.
             "priority <id> on|off",
             "evergreen <id> on|off",
             "repeat <id> <schedule>|off [--model <model>] [--folder <path>]",
             // Task 3dd07539: the Reevaluate button's twin.
             "reevaluate <id>",
             // Task e7aa49b1: a pull request on a task by hand.
             "pr <id> <url>",
             // Task 1565789d: a deploy pull request on a task by hand.
             "pr <id> <url> --deploy",
             "pr <id> <url> --remove",
             "issue <id> <url> [--filed]",
             // Task 8470d176, phase 2: "Mark deployed"'s twin.
             "deployed <id> <note>|-",
             "deployed <id> <reason>|- --unknown",
             // Task 30a1e404: the same by the task's id, for the manager.
             "deploy-check <id> -|<url>... [--repo owner/name] [--commit <sha>]"],
            ControlUsage.All.Where(c => c.Verb == "task").Select(c => c.Arguments));

    // --- Task 9: go, start, open-session ---------------------------------------------------------------------------

    // What the three verbs asked the App to do, in order, as "verb:title[:argument]".
    sealed class FakeSessionCommands
    {
        public List<string> Calls { get; } = [];

        public IReadOnlyList<string> Folders { get; set; } = [];

        // `task close --stop-claude` (task 37cd7081): the app closes past the refusal and stops the sessions; the fake
        // closes the same way and records the stop.
        public TaskService? Tasks { get; init; }

        public TaskSessionCommands Commands => new(
            Go: t => Done($"go:{t.Title}"),
            Folders: _ => Folders,
            Start: (t, folder, model) => Done($"start:{t.Title}:{folder}{model.Match(m => ":" + m, () => "")}"),
            OpenSession: (t, session) => Done($"open:{t.Title}:{session}"))
        {
            StopAndClose = t => (Tasks?.Close(t.Id, stoppingClaude: true) ?? Result.Success()).Bind(() => Done($"stop-and-close:{t.Title}")),
            // `task stop-claude` (task e58a63c4): the fake records the stop, or refuses as the app does with no turn running.
            StopTurn = t => StopRefusal is { } refusal ? Result.Failure(refusal) : Done($"stop-turn:{t.Title}"),
            // `task mode` (task 423db406): the fake records the mode asked for.
            SwitchMode = (t, mode) => Done($"mode:{t.Title}:{mode}"),
            // `task model` (task 86347515): the fake records the model asked for.
            SwitchModel = (t, model) => Done($"model:{t.Title}:{model.Alias}"),
            // The session line's and the manager page's Compact and Clear (task 3cd6deba): each records its call.
            CompactSession = (t, session) => Done($"compact:{t.Title}:{session}"),
            ClearSession = (t, session) => Done($"clear:{t.Title}:{session}"),
            CompactManager = () => Done("manager-compact"),
            ClearManager = () => Done("manager-clear"),
            UndockManager = project => Done($"undock:{project.Map(id => id.ToString()).GetValueOrDefault("shown")}"),
            DockManager = project => Done($"dock:{project.Map(id => id.ToString()).GetValueOrDefault("shown")}"),
            // `task remote-control` (task c1c2d155): records the session named, or "latest" for none.
            RemoteControlOn = (t, session) => Done($"remote-control:{t.Title}:{session.GetValueOrDefault("latest")}"),
            // `task start <id> --anyway` and `task hold <id>` (task baf83d68): each records its call.
            // The App's answer is the sentence saying what went, which the reply carries as `outcome`.
            StartAnyway = (t, folder) => Done($"start-anyway:{t.Title}{folder.Match(f => ":" + f, () => "")}").Map(() => "Asked to carry on, 3 ahead."),
            Hold = (t, untilLimits) => Done(untilLimits ? $"hold-until-limits:{t.Title}" : $"hold:{t.Title}"),
            // The fake's sessions are listed with no process (Deskbar task dc117467): these tests give a task a live
            // session only so the session verbs have one to name, and a running holder would refuse a plain start.
            Running = _ => false,
        };

        // What the fake's StopTurn refuses with, as ClaudeTaskActions.StopTurn does when nothing is working; null, it stops.
        public string? StopRefusal { get; init; }

        Result Done(string call)
        {
            Calls.Add(call);
            return Result.Success();
        }
    }

    ControlReply RunWith(WorkspaceManager manager, FakeSessionCommands commands, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: commands.Commands).Execute(args);

    // Task 3cd6deba: `task compact-session` and `task clear-session` name the session by its full id or a prefix, as
    // open-session does, and reach the App's commands with the task; a session that is not the task's is refused and
    // calls nothing. `task manager compact|clear` reach the manager page's functions. All four are in ControlUsage.
    [Fact]
    public void Task_compact_and_clear_session_and_manager_compact_and_clear_dispatch()
    {
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments == "compact-session <id> <session>");
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments == "clear-session <id> <session>");
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments == "manager compact");
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments == "manager clear");

        var manager = Started();
        var commands = new FakeSessionCommands();
        const string session = "884c127f-9633-40eb-bed7-593800bca40f";
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None, new TaskSession(session, @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var prefix = id.ToString()[..6];

        Ok(RunWith(manager, commands, "task", "compact-session", prefix, "884c127f"));
        Ok(RunWith(manager, commands, "task", "clear-session", prefix, session));
        Ok(RunWith(manager, commands, "task", "manager", "compact"));
        Ok(RunWith(manager, commands, "task", "manager", "clear"));

        Assert.Equal([$"compact:Fix the bar:{session}", $"clear:Fix the bar:{session}", "manager-compact", "manager-clear"], commands.Calls);

        // A session that is not the task's: refused, nothing reaches the App.
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "compact-session", prefix, "deadbeef").ExitCode);
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "clear-session", prefix, "deadbeef").ExitCode);
        Assert.Equal(4, commands.Calls.Count);

        // A copy without the commands refuses them.
        Assert.Equal(ControlReply.Failed, Run(manager, "task", "compact-session", prefix, "884c127f").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "task", "manager", "clear").ExitCode);
    }

    // Deskbar task 1aae707f: `task manager undock|dock` reach the App, with the project's id when one is named; a name no
    // project has is refused and calls nothing.
    [Fact]
    public void Task_manager_undock_and_dock_name_the_project_or_none()
    {
        var manager = Started();
        var commands = new FakeSessionCommands();
        var workspace = manager.State.Workspaces[0].Id;
        Assert.True(manager.CreateGroup("iam.ge", workspace).IsSuccess);
        var project = manager.State.Projects.Single();

        Ok(RunWith(manager, commands, "task", "manager", "undock"));
        Ok(RunWith(manager, commands, "task", "manager", "undock", project.Name));
        Ok(RunWith(manager, commands, "task", "manager", "dock", project.Name.ToUpperInvariant()));
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "manager", "dock", "nobody's").ExitCode);

        Assert.Equal(["undock:shown", $"undock:{project.Id}", $"dock:{project.Id}"], commands.Calls);
    }

    // Deskbar task 52d178d2: `task remote-control` is the user's command. From outside a session (no --caller-session)
    // it reaches the App; from a task session, about its own session or another, it is refused with the sentence that
    // points to the Phone button and nothing reaches the App; the manager, which acts on the user's word, may still.
    [Fact]
    public void Task_remote_control_is_refused_to_a_task_session_but_not_to_the_user_or_the_manager()
    {
        var manager = Started();
        var commands = new FakeSessionCommands();
        const string session = "caaef559-d04d-4cee-9c30-66a0a2fc6fec";
        var id = tasks.Create("Remind me through Duet", Maybe<Guid>.None, new TaskSession(session, @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var prefix = id.ToString()[..6];

        // The user at a terminal: both forms go through.
        Ok(RunWith(manager, commands, "task", "remote-control", prefix));
        Ok(RunWith(manager, commands, "task", "remote-control", prefix, session));

        // The task's own session turning it on for itself, as caaef559 did, and a session naming none: refused.
        var own = RunWith(manager, commands, "task", "remote-control", prefix, session, ControlArguments.CallerSessionOption, session);
        Assert.Equal(ControlReply.Failed, own.ExitCode);
        Assert.Contains(RemoteControl.SessionRemoteControlRefusal, own.Output);
        Assert.Equal(ControlReply.Failed,
            RunWith(manager, commands, "task", "remote-control", prefix, ControlArguments.CallerSessionOption, "0b1c2d3e-0000-4000-8000-000000000000").ExitCode);

        // The manager, told by --from its folder, with its own --caller-session as its client sends it.
        Ok(new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: commands.Commands with { ManagerFolder = ManagerDir })
            .Execute(["task", "remote-control", prefix, session, "--from", ManagerDir, ControlArguments.CallerSessionOption, "1f2e3d4c-0000-4000-8000-000000000000"]));

        Assert.Equal([$"remote-control:Remind me through Duet:latest", $"remote-control:Remind me through Duet:{session}",
            $"remote-control:Remind me through Duet:{session}"], commands.Calls);
    }

    // Task 37cd7081: a plain `task close` on a task Claude is still working on is refused, leaves it open and names the
    // flag; `--stop-claude` closes it through the app, which stops its sessions.
    [Fact]
    public void Task_close_refuses_while_claude_works_and_stop_claude_closes()
    {
        var manager = Started();
        var commands = new FakeSessionCommands { Tasks = tasks };
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None,
            new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var prefix = id.ToString()[..6];

        var before = tasks.Board;
        var refused = RunWith(manager, commands, "task", "close", prefix);
        AssertRefusedAndUnchanged(refused, before);
        Assert.Equal($"{TaskViews.ClaudeStillWorkingRefusal} (task close {prefix} --stop-claude)", refused.Output.Trim());

        var closed = RunWith(manager, commands, "task", "close", prefix, "--stop-claude");
        Ok(closed);
        Assert.Equal("closed", Json(closed).GetProperty("status").GetString());
        Assert.Equal(["stop-and-close:Fix the bar"], commands.Calls);
    }

    // Task e58a63c4: `task stop-claude` stops the turn through the app and leaves the task open; the app's refusal (nothing
    // working) comes back as the command's failure.
    [Fact]
    public void Task_stop_claude_stops_the_turn_and_keeps_the_task_open()
    {
        var manager = Started();
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None,
            new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var prefix = id.ToString()[..6];

        var commands = new FakeSessionCommands { Tasks = tasks };
        var stopped = RunWith(manager, commands, "task", "stop-claude", prefix);
        Ok(stopped);
        Assert.NotEqual("closed", Json(stopped).GetProperty("status").GetString());
        Assert.Equal(["stop-turn:Fix the bar"], commands.Calls);

        var idle = new FakeSessionCommands { Tasks = tasks, StopRefusal = "Claude is not working on this task right now." };
        var refused = RunWith(manager, idle, "task", "stop-claude", prefix);
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("not working", refused.Output);
        Assert.Empty(idle.Calls);
    }

    // Task 423db406: `task mode <id> <mode>`, the mode menu's twin, reaches the app with the mode by any of its names; an
    // unknown mode is refused and calls nothing.
    [Fact]
    public void Task_model_switches_the_sessions_model_through_the_app()
    {
        var manager = Started();
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None,
            new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var commands = new FakeSessionCommands { Tasks = tasks };

        Ok(RunWith(manager, commands, "task", "model", id.ToString()[..6], "sonnet"));
        var unknown = RunWith(manager, commands, "task", "model", id.ToString()[..6], "gpt");
        Assert.Equal(ControlReply.Failed, unknown.ExitCode);
        Assert.Contains("opus, fable, sonnet, haiku", unknown.Output);
        Assert.Equal(["model:Fix the bar:sonnet"], commands.Calls);
    }

    [Fact]
    public void Task_mode_switches_the_sessions_mode_through_the_app()
    {
        var manager = Started();
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None,
            new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var prefix = id.ToString()[..6];
        var commands = new FakeSessionCommands { Tasks = tasks };

        Ok(RunWith(manager, commands, "task", "mode", prefix, "plan"));
        Ok(RunWith(manager, commands, "task", "mode", prefix, "bypass"));
        Ok(RunWith(manager, commands, "task", "mode", prefix, "acceptEdits"));
        Assert.Equal(["mode:Fix the bar:Plan", "mode:Fix the bar:Bypass", "mode:Fix the bar:AcceptEdits"], commands.Calls);

        var refused = RunWith(manager, commands, "task", "mode", prefix, "turbo");
        Assert.NotEqual(0, refused.ExitCode);
        Assert.Contains("Unknown mode turbo", refused.Output);
        Assert.Equal(3, commands.Calls.Count);
    }

    // Task baf83d68 (items 4 and 5): `task start <id> --anyway` and `task hold <id>` reach the App's commands with the
    // task, never the capped start; a closed task refuses both and calls nothing; a copy without the commands refuses them.
    [Fact]
    public void Task_start_anyway_and_hold_dispatch()
    {
        var manager = Started();
        var commands = new FakeSessionCommands { Folders = [@"C:\repos\Deskbar"] };
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None,
            new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var prefix = id.ToString()[..6];

        // The reply is the task plus `outcome`, the App's sentence about what went (2026-11-30: the manager's 24 starts
        // answered with the bare task, and it could not tell queued sessions from ones that never started).
        var started = RunWith(manager, commands, "task", "start", prefix, "--anyway");
        Ok(started);
        var reply = System.Text.Json.JsonDocument.Parse(started.Output).RootElement;
        Assert.Equal("Asked to carry on, 3 ahead.", reply.GetProperty("outcome").GetString());
        Assert.Equal("Fix the bar", reply.GetProperty("title").GetString());
        Ok(RunWith(manager, commands, "task", "hold", prefix));
        // The hold until the usage limits are back (Petre's pick "a" on 2026-12-01) reaches the same command, saying so.
        Ok(RunWith(manager, commands, "task", "hold", prefix, "--until-limits"));
        Assert.Equal(["start-anyway:Fix the bar", "hold:Fix the bar", "hold-until-limits:Fix the bar"], commands.Calls);

        // Past the still-working refusal, as `close --stop-claude` closes: its session has not ended.
        Assert.True(tasks.Close(id, stoppingClaude: true).IsSuccess);
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "start", prefix, "--anyway").ExitCode);
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "hold", prefix).ExitCode);
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "hold", prefix, "--until-limits").ExitCode);
        Assert.Equal(3, commands.Calls.Count);

        Assert.Equal(ControlReply.Failed, Run(manager, "task", "hold", prefix).ExitCode);
    }

    // Task 80d999cf: a plain `task start` on a task Petre held is refused at once, out loud, with a failing exit code and
    // the way past it, and nothing starts. Before, the quiet start answered 0 and its refusal reached only the thread, so
    // the manager's start on two held tasks looked like it went. A line held before the new words still counts.
    [Theory]
    [InlineData(ReserveStop.HeldLine)]
    [InlineData(ReserveStop.LegacyHeldLine)]
    // Since 2026-12-01 (task baf83d68, pick "a"): a plain hold names its moment, and a hold until the limits are back is
    // his "not now" as well (ReserveStop.HeldByHand).
    [InlineData("Held by you since Mon 19:20: Start anyway or a comment carries on")]
    [InlineData(ReserveStop.LimitsHeldLine + " (since 19:20)")]
    public void Task_start_on_a_held_task_refuses_and_names_anyway(string line)
    {
        var manager = Started();
        var commands = new FakeSessionCommands { Folders = [@"C:\repos\Deskbar"] };
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None,
            new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        Assert.True(tasks.SetStatusLine(id, line).IsSuccess);
        var prefix = id.ToString()[..6];

        var refused = RunWith(manager, commands, "task", "start", prefix);
        Assert.Equal(ControlReply.Failed, refused.ExitCode);
        Assert.Contains($"task start {id.ToString()[..8]} --anyway", refused.Output);
        // With --model too: every plain start form goes through the same refusal.
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "start", prefix, "--model", "sonnet").ExitCode);
        Assert.Empty(commands.Calls);

        // --anyway still goes, with --folder on either side of it too (a held task with several folders), and once the
        // hold is gone a plain start goes as before.
        Ok(RunWith(manager, commands, "task", "start", prefix, "--anyway"));
        Ok(RunWith(manager, commands, "task", "start", prefix, "--anyway", "--folder", @"C:\repos\Other"));
        Ok(RunWith(manager, commands, "task", "start", prefix, "--folder", @"C:\repos\Other", "--anyway"));
        Assert.Equal(["start-anyway:Fix the bar", @"start-anyway:Fix the bar:C:\repos\Other", @"start-anyway:Fix the bar:C:\repos\Other"], commands.Calls);
        Assert.True(tasks.SetStatusLine(id, "").IsSuccess);
        Ok(RunWith(manager, commands, "task", "start", prefix));
        Assert.Equal(4, commands.Calls.Count);
    }

    // Task 579f2e4c: a task waiting on Petre with a question and nothing merged refuses a plain `task close`, names
    // `--anyway`, and closes with it. Once GitHub says its pull request merged (TaskService.Merged), a plain close works.
    [Fact]
    public void Task_close_refuses_an_unfinished_task_until_anyway_or_merged()
    {
        var manager = Started();
        var session = new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None);
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None, session).Value.Id;
        Assert.True(tasks.Ask(id, "Merge the PR").IsSuccess);
        var prefix = id.ToString()[..6];

        var before = tasks.Board;
        var refused = Run(manager, "task", "close", prefix);
        AssertRefusedAndUnchanged(refused, before);
        Assert.Equal($"{TaskViews.UnfinishedRefusal} (task close {prefix} --anyway)", refused.Output.Trim());

        // A recorded pull request GitHub has not answered for is not merged; an open one is not; a merged one is.
        var link = new PullRequestLink("AppifySheets", "Deskbar", 700);
        Assert.True(tasks.AddPullRequest(id, link).IsSuccess);
        var task = tasks.Board.Tasks.First(t => t.Id == id);
        Assert.False(tasks.Merged(task));
        var build = new RunningBuild("AppifySheets", "Deskbar", "2.6.70", "0123456789abcdef0123456789abcdef01234567");
        tasks.Arrived(build, new Dictionary<string, PullRequestArrival> { [link.Key] = new(PullRequestState.Open, false) });
        Assert.True(tasks.Unfinished(task));
        tasks.Arrived(build, new Dictionary<string, PullRequestArrival> { [link.Key] = new(PullRequestState.Merged, false) });
        Assert.True(tasks.Merged(task));
        Assert.False(tasks.Unfinished(task));
        Ok(Run(manager, "task", "close", prefix));

        // --anyway closes one that is not merged.
        var other = tasks.Create("Second", Maybe<Guid>.None,
            new TaskSession("994c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        Assert.True(tasks.Ask(other, "Which way?").IsSuccess);
        var closed = Run(manager, "task", "close", other.ToString()[..6], "--anyway");
        Ok(closed);
        Assert.Equal("closed", Json(closed).GetProperty("status").GetString());
    }

    // The manager session design ("The button"): `task manager` is the bar button's twin, so both go through the App's
    // one Manager command. It answers at once, the window coming later; a refusal (the feature off, say) is the reply;
    // a copy without the command refuses.
    [Fact]
    public void Manager_verb_calls_the_manager_command()
    {
        var manager = Started();
        var calls = 0;
        var answer = Result.Success();
        var commands = new FakeSessionCommands().Commands with
        {
            Manager = () =>
            {
                calls++;
                return answer;
            },
        };
        ControlReply RunManager() => new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: commands).Execute(["task", "manager"]);

        var opened = RunManager();
        Ok(opened);
        Assert.Equal(1, calls);
        Assert.Equal(true, Json(opened).GetProperty("opening").GetBoolean());

        answer = Result.Failure("Claude sessions are off.");
        var refused = RunManager();
        Assert.Equal(ControlReply.Failed, refused.ExitCode);
        Assert.Equal("Claude sessions are off.", refused.Output.Trim());
        Assert.Equal(2, calls);

        // A copy whose App never handed a Manager command in, and a copy with no session commands at all.
        Assert.Equal(ControlReply.Failed, RunWith(manager, new FakeSessionCommands(), "task", "manager").ExitCode);
        Assert.Contains("The manager is not available", RunWith(manager, new FakeSessionCommands(), "task", "manager").Output);
        Assert.Equal(ControlReply.Failed, Run(manager, "task", "manager").ExitCode);
    }

    // The three pipe twins of the double-click, "Start Claude on this" and the thread's Open (spec, "Where the clicks
    // are"): each is in ControlUsage, each reaches the App's command with the task found by its id prefix, and each
    // answers with the task's JSON. `start` with exactly one folder starts there; with several, it refuses and names
    // them, since a script cannot answer a pick list; --folder chooses. `open-session` takes the session's full id or
    // its short id, and a session that is not the task's is refused.
    // Server-first placement PR 3: `task start <id> --on <where>` pins where the task's sessions start (TaskItem.StartOn),
    // then starts as the same command without --on would, in any position and with --anyway too. auto clears the pin; a
    // word no machine could have, or --on with nothing after it, is refused and nothing starts.
    [Fact]
    public void Task_start_on_pins_the_place_and_starts()
    {
        var manager = Started();
        var commands = new FakeSessionCommands { Folders = [@"C:\repos\Deskbar"] };
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None,
            new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var prefix = id.ToString()[..6];

        Ok(RunWith(manager, commands, "task", "start", prefix, "--on", "IT-PC094"));
        Assert.Equal("IT-PC094", tasks.Board.Tasks.Single(t => t.Id == id).StartOn.Value);
        Ok(RunWith(manager, commands, "task", "start", prefix, "--on", "HERE", "--model", "sonnet"));
        Assert.Equal("here", tasks.Board.Tasks.Single(t => t.Id == id).StartOn.Value);
        Ok(RunWith(manager, commands, "task", "start", prefix, "--anyway", "--on", "gpu"));
        Assert.Equal("gpu", tasks.Board.Tasks.Single(t => t.Id == id).StartOn.Value);
        Ok(RunWith(manager, commands, "task", "start", prefix, "--on", "auto"));
        Assert.Equal(Maybe<string>.None, tasks.Board.Tasks.Single(t => t.Id == id).StartOn);
        Assert.Equal([@"start:Fix the bar:C:\repos\Deskbar", @"start:Fix the bar:C:\repos\Deskbar:sonnet", "start-anyway:Fix the bar",
            @"start:Fix the bar:C:\repos\Deskbar"], commands.Calls);

        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "start", prefix, "--on").ExitCode);
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "start", prefix, "--on", "two words").ExitCode);
        Assert.Equal(4, commands.Calls.Count);
    }

    [Fact]
    public void Task_go_start_and_open_session_are_in_ControlUsage_and_dispatch()
    {
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments == "go <id>");
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments == "start <id> [--folder <path>] [--model <model>] [--on <where>]");
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments == "open-session <id> <session>");

        var manager = Started();
        var commands = new FakeSessionCommands { Folders = [@"C:\repos\Deskbar"] };
        var id = tasks.Create("Fix the bar", Maybe<Guid>.None,
            new TaskSession("884c127f-9633-40eb-bed7-593800bca40f", @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var prefix = id.ToString()[..6];

        var went = RunWith(manager, commands, "task", "go", prefix);
        Ok(went);
        Assert.Equal(id.ToString(), Json(went).GetProperty("id").GetString());

        Ok(RunWith(manager, commands, "task", "start", prefix));
        Ok(RunWith(manager, commands, "task", "start", prefix, "--folder", @"D:\other"));
        Ok(RunWith(manager, commands, "task", "open-session", prefix, "884c127f"));
        Ok(RunWith(manager, commands, "task", "open-session", prefix, "884c127f-9633-40eb-bed7-593800bca40f"));

        Assert.Equal(
            ["go:Fix the bar", @"start:Fix the bar:C:\repos\Deskbar", @"start:Fix the bar:D:\other",
             "open:Fix the bar:884c127f-9633-40eb-bed7-593800bca40f", "open:Fix the bar:884c127f-9633-40eb-bed7-593800bca40f"],
            commands.Calls);

        // Task e52e33cb: --model names the model of that one session, with or without a folder, in either order;
        // a name that is not one is refused and starts nothing.
        commands.Calls.Clear();
        Ok(RunWith(manager, commands, "task", "start", prefix, "--model", "sonnet"));
        Ok(RunWith(manager, commands, "task", "start", prefix, "--folder", @"D:\other", "--model", "fable"));
        Ok(RunWith(manager, commands, "task", "start", prefix, "--model", "fable", "--folder", @"D:\other"));
        Assert.Equal(ControlReply.Failed, RunWith(manager, commands, "task", "start", prefix, "--model", "--resume").ExitCode);
        Assert.Equal(
            [@"start:Fix the bar:C:\repos\Deskbar:sonnet", @"start:Fix the bar:D:\other:fable", @"start:Fix the bar:D:\other:fable"],
            commands.Calls);

        // Several folders: refused, naming them, nothing started.
        commands.Folders = [@"C:\repos\Deskbar", @"E:\work\iam.ge"];
        var several = RunWith(manager, commands, "task", "start", prefix);
        Assert.Equal(ControlReply.Failed, several.ExitCode);
        Assert.Contains(@"C:\repos\Deskbar", several.Output);
        Assert.Contains(@"E:\work\iam.ge", several.Output);
        Assert.Contains("--folder", several.Output);

        // None known: refused, asking for --folder.
        commands.Folders = [];
        Assert.Contains("--folder", RunWith(manager, commands, "task", "start", prefix).Output);

        // A session that is not the task's.
        var stranger = RunWith(manager, commands, "task", "open-session", prefix, "deadbeef");
        Assert.Equal(ControlReply.Failed, stranger.ExitCode);
        // The three starts with a model, since the list was cleared before them; none of the refusals added a call.
        Assert.Equal(3, commands.Calls.Count);

        // A copy without the commands refuses every one of the three.
        Assert.Equal(ControlReply.Failed, Run(manager, "task", "go", prefix).ExitCode);
    }

    // Final review, item 12: `task start` on a closed task is refused up front, with or without --folder, and nothing
    // reaches the App.
    [Fact]
    public void Task_start_refuses_a_closed_task()
    {
        var manager = Started();
        var commands = new FakeSessionCommands { Folders = [@"C:\repos\Deskbar"] };
        var id = tasks.AddNote("Old errand", Maybe<Guid>.None).Value.Id;
        Assert.True(tasks.Close(id).IsSuccess);
        var prefix = id.ToString()[..6];

        var refused = RunWith(manager, commands, "task", "start", prefix);
        var refusedWithFolder = RunWith(manager, commands, "task", "start", prefix, "--folder", @"D:\other");

        Assert.Equal(ControlReply.Failed, refused.ExitCode);
        Assert.Contains(RemoteControl.ClosedTaskRefusal, refused.Output);
        Assert.Equal(ControlReply.Failed, refusedWithFolder.ExitCode);
        Assert.Empty(commands.Calls);
    }

    // Task 43833985: `task start` is run by other sessions and the manager, never by a click in Deskbar, so it goes
    // through the quiet start (no window on Petre's screen, no message box) whenever the app hands one in, with or
    // without --folder and --model; the clicked Start is not called at all.
    [Fact]
    public void Task_start_goes_through_the_quiet_start()
    {
        var manager = Started();
        var calls = new List<string>();
        Result Record(string call)
        {
            calls.Add(call);
            return Result.Success();
        }
        var commands = new TaskSessionCommands(
            Go: _ => Result.Success(),
            Folders: _ => [@"C:\repos\Deskbar"],
            Start: (t, folder, _) => Record($"start:{t.Title}:{folder}"),
            OpenSession: (_, _) => Result.Success())
        {
            StartQuietly = (t, folder, model) => Record($"quiet:{t.Title}:{folder}{model.Match(m => ":" + m, () => "")}"),
        };
        var prefix = tasks.AddNote("Parse the failed documents", Maybe<Guid>.None).Value.Id.ToString()[..6];
        ControlReply Send(params string[] args) =>
            new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: commands).Execute(args);

        Ok(Send("task", "start", prefix));
        Ok(Send("task", "start", prefix, "--folder", @"D:\other", "--model", "sonnet"));

        Assert.Equal([@"quiet:Parse the failed documents:C:\repos\Deskbar", @"quiet:Parse the failed documents:D:\other:sonnet"], calls);
    }

    // Task dca4ebeb: `task open <id>` hands the task the id names (any unique start of it) to the app's task window, and
    // answers with the task; an unknown id refuses before anything opens, and a copy with no task windows refuses.
    [Fact]
    public void Task_open_hands_the_task_to_the_window_and_refuses_without_one()
    {
        var manager = Started();
        var id = tasks.AddNote("A long brief", Maybe<Guid>.None).Value.Id;
        var opened = new List<Guid>();
        var control = new RemoteControl(manager, tasks: tasks, openTaskWindow: task =>
        {
            opened.Add(task.Id);
            return Result.Success();
        });

        var reply = control.Execute(["task", "open", id.ToString()[..6]]);
        Ok(reply);
        Assert.Equal(id.ToString(), Json(reply).GetProperty("id").GetString());
        Assert.Equal([id], opened);

        Assert.Equal(ControlReply.Failed, control.Execute(["task", "open", "ffffffff"]).ExitCode);
        Assert.Single(opened);

        var without = Run(manager, "task", "open", id.ToString());
        Assert.Equal(ControlReply.Failed, without.ExitCode);
        Assert.Contains(RemoteControl.TaskWindowUnavailable, without.Output);
    }

    // Task fdbc8832: `task open <id> --new-workspace` hands the task to the app's "Open in a new workspace", not to the
    // plain open, and refuses in a copy with no task windows.
    [Fact]
    public void Task_open_new_workspace_hands_the_task_to_the_new_workspace_open()
    {
        var manager = Started();
        var id = tasks.AddNote("A long brief", Maybe<Guid>.None).Value.Id;
        var plain = new List<Guid>();
        var inNew = new List<Guid>();
        var control = new RemoteControl(manager, tasks: tasks,
            openTaskWindow: task => Result.Success().Tap(() => plain.Add(task.Id)),
            openTaskInNewWorkspace: task => Result.Success().Tap(() => inNew.Add(task.Id)));

        Ok(control.Execute(["task", "open", id.ToString()[..6], "--new-workspace"]));
        Assert.Equal([id], inNew);
        Assert.Empty(plain);

        var without = Run(manager, "task", "open", id.ToString(), "--new-workspace");
        Assert.Equal(ControlReply.Failed, without.ExitCode);
        Assert.Contains(RemoteControl.TaskWindowUnavailable, without.Output);
    }

    // Task 5016d533: `task link <id>` answers with the markdown link a session puts in a pull request, any unique start
    // of the id finding the task; an unknown id refuses.
    [Fact]
    public void Task_link_answers_with_the_markdown_link_to_the_task()
    {
        var manager = Started();
        var id = tasks.AddNote("Linked from a pull request", Maybe<Guid>.None).Value.Id;
        var control = new RemoteControl(manager, tasks: tasks);

        var reply = control.Execute(["task", "link", id.ToString()[..8]]);
        Ok(reply);
        Assert.Equal($"[Deskbar task {id.ToString()[..8]}](https://deskbar.app/task#{id})", reply.Output);

        Assert.Equal(ControlReply.Failed, control.Execute(["task", "link", "ffffffff"]).ExitCode);
    }

    // `task stats` (task 521d2b07): the Stats view's numbers as JSON, each day's tasks with their ids so a caller can
    // follow them; --days narrows the days, and a wrong count is refused.
    [Fact]
    public void Task_stats_prints_the_burn_up_with_each_task()
    {
        var manager = Started();
        var id = Guid.Parse(Json(Run(manager, "task", "add", "Soap", "--workspace", "Deskbar")).GetProperty("id").GetString()!);
        clock = clock.AddHours(2);
        Ok(Run(manager, "task", "close", id.ToString()));

        var reply = Run(manager, "task", "stats", "--days", "3");
        Ok(reply);
        var json = Json(reply);
        Assert.Equal(3, json.GetProperty("days").GetArrayLength());
        Assert.Equal(1, json.GetProperty("finishedLast7Days").GetInt32());
        Assert.Equal(0, json.GetProperty("openNow").GetInt32());
        Assert.Equal(2.0, json.GetProperty("medianHoursToFinish").GetDouble());
        Assert.False(json.GetProperty("estimated").GetBoolean());
        var finished = json.GetProperty("days").EnumerateArray().SelectMany(d => d.GetProperty("finished").EnumerateArray()).Single();
        Assert.Equal(id.ToString(), finished.GetProperty("id").GetString());
        Assert.Equal("closed", finished.GetProperty("status").GetString());

        Assert.Equal(14, Json(Run(manager, "task", "stats")).GetProperty("days").GetArrayLength());
        Assert.Equal(ControlReply.Failed, Run(manager, "task", "stats", "--days", "0").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "task", "stats", "--days", "many").ExitCode);
    }

    // `task cost` and `task costs` (task b0fd7957): one task's cost with its split, every costed task for analysis (JSON or
    // CSV, costliest first), and a task nothing was counted for is refused by name rather than printed as zero.
    [Fact]
    public void Task_cost_prints_one_task_and_costs_prints_every_costed_task()
    {
        var manager = Started();
        string Add(string title) => Json(Run(manager, "task", "add", title, "--workspace", "Deskbar")).GetProperty("id").GetString()!;
        var cheap = Guid.Parse(Add("Cheap, but \"quoted\""));
        var dear = Guid.Parse(Add("Dear"));
        var none = Add("Never costed");
        TaskCost Cost(decimal dollars) =>
            new([new SessionCost("s1", 1, 2, 3, 4, dollars, 5, 6, clock, [new ModelCost("claude-opus-5-5", 10, dollars)], [new DayCost(new DateOnly(2026, 11, 22), 10, dollars)])]);
        tasks.RecordCosts([(cheap, Cost(1.5m)), (dear, Cost(9.25m))]);

        var one = Json(Run(manager, "task", "cost", dear.ToString()));
        Assert.Equal(9.25m, one.GetProperty("dollars").GetDecimal());
        Assert.Equal(10, one.GetProperty("tokens").GetInt64());
        Assert.Equal("claude-opus-5-5", one.GetProperty("models")[0].GetProperty("model").GetString());
        Assert.Equal("2026-11-22", one.GetProperty("days")[0].GetProperty("day").GetString());
        Assert.Equal(ControlReply.Failed, Run(manager, "task", "cost", none).ExitCode);

        var all = Json(Run(manager, "task", "costs"));
        Assert.Equal([dear.ToString(), cheap.ToString()], all.EnumerateArray().Select(t => t.GetProperty("id").GetString()));

        var csv = Run(manager, "task", "costs", "--csv").Output.Split("\r\n");
        Assert.StartsWith("id,title,status,workspace,", csv[0]);
        Assert.Equal(3, csv.Length);
        Assert.Contains("\"Cheap, but \"\"quoted\"\"\"", csv[2]);
        Assert.Contains(",1.5000,", csv[2]);
    }

    // `task costs --window` and `--since <time>` (task 57d6d241): the app's answer (TaskSessionCommands.Spent) as JSON, one
    // row per session and task with the task named, a session on no task with a null task; --since hands the parsed time
    // over, and a time it cannot read is refused before the app is asked.
    [Fact]
    public void Task_costs_window_prints_each_sessions_spend_and_since_hands_over_the_time()
    {
        var manager = Started();
        var id = Guid.Parse(Json(Run(manager, "task", "add", "Window", "--workspace", "Deskbar")).GetProperty("id").GetString()!);
        var asked = new List<Maybe<DateTimeOffset>>();
        var spent = new SpentSince(clock.AddHours(-3), clock, true, false, new UsageWindow(0.64, clock.AddHours(2), "allowed", clock),
        [
            new SpentPart("s1", "E--repos-x", id, 2, 1000, 10_000, 100, 4.25m, 3, clock.AddHours(-2), clock.AddMinutes(-5)),
            new SpentPart("manager", "manager-folder", Maybe<Guid>.None, 1, 10, 100, 10, 0.5m, 1, clock.AddHours(-1), clock.AddHours(-1)),
        ]);
        ControlReply Costs(params string[] args) =>
            new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                Spent = since =>
                {
                    asked.Add(since);
                    return spent;
                },
            }).Execute(["task", "costs", .. args]);

        var window = Json(Costs("--window"));
        Assert.True(window.GetProperty("window").GetBoolean());
        Assert.Equal(64, window.GetProperty("fiveHour").GetProperty("percent").GetInt32());
        Assert.Equal(4.75m, window.GetProperty("dollars").GetDecimal());
        Assert.Equal(4, window.GetProperty("calls").GetInt32());
        var rows = window.GetProperty("bySession");
        Assert.Equal("s1", rows[0].GetProperty("session").GetString());
        Assert.Equal("Window", rows[0].GetProperty("task").GetProperty("title").GetString());
        Assert.Equal(11_102, rows[0].GetProperty("tokens").GetInt64());
        Assert.Equal(JsonValueKind.Null, rows[1].GetProperty("task").ValueKind);
        Assert.Equal("manager-folder", rows[1].GetProperty("project").GetString());

        Assert.Equal(ControlReply.Ok, Costs("--since", "2h").ExitCode);
        Assert.Equal([Maybe<DateTimeOffset>.None, Maybe.From(clock.AddHours(-2))], asked);
        Assert.Equal(ControlReply.Failed, Costs("--since", "lunch").ExitCode);
        Assert.Equal(2, asked.Count);
    }

    // --- task repeat (recurring tasks, docs/superpowers/specs/2026-11-26-recurring-tasks-design.md, task 0b78269e) ---
    //
    // `task repeat <id> <schedule>|off [--model <m>] [--folder <p>]`. The folder must exist (FolderExists), the model is a
    // name `claude` cannot misread, and a refusal changes nothing, so the board is compared by reference.

    const string RepoDir = @"C:\repos\TaskSpaces";

    // A control with the app's folder lookups stood in: the candidates the task offers and the folders that exist.
    ControlReply RepeatRun(WorkspaceManager manager, string[] candidates, Func<string, bool> exists, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, goals: goals, taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => candidates, (_, _, _) => Result.Success(), (_, _) => Result.Success())
        {
            ManagerFolder = ManagerDir,
            FolderExists = exists,
        }).Execute([.. args, "--from", RepoDir]);

    ControlReply Repeated(WorkspaceManager manager, params string[] args) => RepeatRun(manager, [], _ => true, args);

    [Fact]
    public void Repeat_sets_the_schedule_the_default_model_and_the_folder()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var reply = Repeated(manager, "task", "repeat", id, "every", "1h", "09:00-19:00", "--folder", RepoDir);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var repeat = Json(reply).GetProperty("repeat");
        Assert.Equal("every 1h 09:00-19:00", repeat.GetProperty("schedule").GetString());
        Assert.Equal("sonnet", repeat.GetProperty("model").GetString());
        Assert.Equal(RepoDir, repeat.GetProperty("folder").GetString());
        Assert.NotEqual(JsonValueKind.Null, Json(reply).GetProperty("nextRun").ValueKind);
        Assert.True(Only.Repeat.HasValue);
    }

    [Fact]
    public void Repeat_takes_a_model_and_stores_a_worktree_as_its_repo()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var reply = Repeated(manager, "task", "repeat", id, "daily", "09:00", "--model", "haiku", "--folder", RepoDir + @"\.claude\worktrees\x");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("haiku", Json(reply).GetProperty("repeat").GetProperty("model").GetString());
        Assert.Equal(RepoDir, Json(reply).GetProperty("repeat").GetProperty("folder").GetString());
    }

    [Fact]
    public void Repeat_without_a_folder_uses_the_only_candidate_and_refuses_several()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var several = RepeatRun(manager, [RepoDir, @"C:\repos\Other"], _ => true, "task", "repeat", id, "daily", "09:00");
        Assert.Equal(ControlReply.Failed, several.ExitCode);
        Assert.Contains("Several folders", several.Output);
        Assert.True(Only.Repeat.HasNoValue);

        var one = RepeatRun(manager, [RepoDir], _ => true, "task", "repeat", id, "daily", "09:00");
        Assert.Equal(ControlReply.Ok, one.ExitCode);
        Assert.Equal(RepoDir, Json(one).GetProperty("repeat").GetProperty("folder").GetString());
    }

    [Theory]
    [InlineData("every", "5m", "--folder", RepoDir)]
    [InlineData("every", "1h", "--model", "--bad", "--folder", RepoDir)]
    [InlineData("every", "1h", "--folder", @"C:\gone")]
    [InlineData("never")]
    public void Repeat_refuses_a_bad_schedule_a_bad_model_and_a_missing_folder_and_changes_nothing(params string[] words)
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        var before = tasks.Board;

        var reply = RepeatRun(manager, [], folder => folder == RepoDir, ["task", "repeat", id, .. words]);

        AssertRefusedAndUnchanged(reply, before);
    }

    // Changing only the schedule of a task that already repeats keeps its model and its folder (final review, item 4):
    // before, every change went back to TaskRepeat.DefaultModel and the task's candidate folder, so `task repeat <id>
    // daily 10:00` silently undid a --model haiku or a --folder given earlier. The candidates here would say otherwise.
    [Fact]
    public void Repeat_again_keeps_the_current_model_and_folder()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        const string other = @"C:\repos\Other";
        RepeatRun(manager, [], _ => true, "task", "repeat", id, "daily", "09:00", "--model", "haiku", "--folder", other);

        var reply = RepeatRun(manager, [RepoDir], _ => true, "task", "repeat", id, "daily", "10:00");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var repeat = Json(reply).GetProperty("repeat");
        Assert.Equal("daily 10:00", repeat.GetProperty("schedule").GetString());
        Assert.Equal("haiku", repeat.GetProperty("model").GetString());
        Assert.Equal(other, repeat.GetProperty("folder").GetString());
    }

    // The current folder is kept only while it exists: once it is gone the candidates answer, as for a first repeat (a
    // gone folder is what FolderGoneQuestion asks about, and setting the repeat again is its answer). The model, which
    // nothing can make vanish, is still kept. A --model or --folder given wins over both.
    [Fact]
    public void Repeat_again_replaces_a_gone_folder_and_takes_what_is_given()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        const string gone = @"C:\repos\Gone";
        RepeatRun(manager, [], _ => true, "task", "repeat", id, "daily", "09:00", "--model", "haiku", "--folder", gone);

        var fallback = RepeatRun(manager, [RepoDir], folder => folder != gone, "task", "repeat", id, "daily", "10:00");
        Assert.Equal(ControlReply.Ok, fallback.ExitCode);
        Assert.Equal(RepoDir, Json(fallback).GetProperty("repeat").GetProperty("folder").GetString());
        Assert.Equal("haiku", Json(fallback).GetProperty("repeat").GetProperty("model").GetString());

        var given = RepeatRun(manager, [], _ => true, "task", "repeat", id, "daily", "11:00", "--model", "opus", "--folder", @"C:\repos\Third");
        Assert.Equal("opus", Json(given).GetProperty("repeat").GetProperty("model").GetString());
        Assert.Equal(@"C:\repos\Third", Json(given).GetProperty("repeat").GetProperty("folder").GetString());
    }

    [Fact]
    public void Repeat_off_ends_it()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Repeated(manager, "task", "repeat", id, "daily", "09:00", "--folder", RepoDir);
        Assert.True(Only.Repeat.HasValue);

        var reply = Repeated(manager, "task", "repeat", id, "off");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(JsonValueKind.Null, Json(reply).GetProperty("repeat").ValueKind);
        Assert.True(Only.Repeat.HasNoValue);
    }

    [Fact]
    public void List_shows_repeat_and_next_run_and_null_without_them()
    {
        var manager = Started();
        Added(manager, "Plain");
        var recurring = Prefix(Added(manager, "Recurring"));
        Repeated(manager, "task", "repeat", recurring, "daily", "09:00", "--folder", RepoDir);

        var list = Json(Run(manager, "task", "list")).EnumerateArray().ToArray();

        var withRepeat = list.Single(t => t.GetProperty("title").GetString() == "Recurring");
        Assert.Equal("daily 09:00", withRepeat.GetProperty("repeat").GetProperty("schedule").GetString());
        Assert.Equal("every day at 09:00", withRepeat.GetProperty("repeat").GetProperty("label").GetString());
        Assert.NotEqual(JsonValueKind.Null, withRepeat.GetProperty("nextRun").ValueKind);
        var without = list.Single(t => t.GetProperty("title").GetString() == "Plain");
        Assert.Equal(JsonValueKind.Null, without.GetProperty("repeat").ValueKind);
        Assert.Equal(JsonValueKind.Null, without.GetProperty("nextRun").ValueKind);
    }

    [Fact]
    public void Manager_may_set_a_repeat_by_id()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var reply = RunAsManager(manager, "task", "repeat", id, "daily", "09:00", "--folder", RepoDir);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(Only.Repeat.HasValue);
    }

    // Ending a repeat between runs makes the task Done, so the manager, who may not finish anything, may not do it.
    [Fact]
    public void Manager_may_not_end_a_repeat_by_id()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Repeated(manager, "task", "repeat", id, "daily", "09:00", "--folder", RepoDir);
        var before = tasks.Board;

        var reply = RunAsManager(manager, "task", "repeat", id, "off");

        AssertRefusedAndUnchanged(reply, before);
        Assert.Equal(ManagerSession.Refusal, reply.Output.Trim());
    }

    [Fact]
    public void Overview_names_the_repeat()
    {
        var manager = Started();
        var id = Prefix(Added(manager));
        Repeated(manager, "task", "repeat", id, "daily", "09:00", "--folder", RepoDir);
        // Between runs the task is snoozed and the overview counts it; a run in progress is a line, naming the repeat.
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "status", id, "in-progress").ExitCode);
        Assert.True(Only.Repeat.HasValue);

        Assert.Contains("repeats every day at 09:00", Run(manager, "task", "overview").Output);
    }

    [Fact]
    public void Usage_lists_task_repeat() =>
        Assert.Contains(ControlUsage.All, c => c.Verb == "task" && c.Arguments.StartsWith("repeat <id>"));

    // Deskbar task 861bbb5a: the twin of the page's "Priority" checkbox. `on` sets it, `off` clears it, anything else is
    // refused with the board unchanged, and `list` says whether a task is a priority task.
    [Fact]
    public void Priority_on_and_off_set_and_clear_the_mark_and_anything_else_is_refused()
    {
        var manager = Started();
        var id = Prefix(Added(manager));

        var on = Run(manager, "task", "priority", id, "on");
        Assert.Equal(ControlReply.Ok, on.ExitCode);
        Assert.True(Only.Priority);
        Assert.True(Json(on).GetProperty("priority").GetBoolean());
        Assert.True(Json(Run(manager, "task", "list"))[0].GetProperty("priority").GetBoolean());

        var before = tasks.Board;
        AssertRefusedAndUnchanged(Run(manager, "task", "priority", id, "maybe"), before);

        var off = Run(manager, "task", "priority", id, "off");
        Assert.Equal(ControlReply.Ok, off.ExitCode);
        Assert.False(Only.Priority);
        Assert.False(Json(Run(manager, "task", "list"))[0].GetProperty("priority").GetBoolean());
    }
}
