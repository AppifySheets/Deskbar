using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// A SESSION JOINING A TASK ANOTHER LIVE SESSION HOLDS HANDS ITS WORDS OVER (Deskbar task dc117467). The user, on
// 2026-12-04, after two sessions started on one task and both set to work: "when new session joins another one, old
// session should consider the new task as additional context". So `task join` onto a task a different live session
// works on does not join: the user's words from the joining session go into the thread as the user's comment (which the
// comment road delivers to the holder), the joining session goes on the task ended and marked, and its reply tells it to
// stand down. The prompts reach Deskbar through the UserPromptSubmit hook, as in the app.
[Trait("Category", "WindowsOnly")]
public class JoinHandOverTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    DateTimeOffset clock = new(2026, 12, 4, 12, 0, 0, TimeSpan.Zero);
    readonly TaskService tasks;

    const string Repo = @"C:\repos\TaskSpaces";

    public JoinHandOverTests()
    {
        tasks = new TaskService(new MemoryTaskStore(), () => clock);
        // As the app sets it: a session's folder is the sort-out folder (final review, I1).
        tasks.InSortOutFolder = folder => SortOutSession.InFolder(SortOutFolder, folder);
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
        return manager;
    }

    ControlReply Ran(WorkspaceManager manager, params string[] args) => new RemoteControl(manager, tasks: tasks).Execute(args);

    ControlReply Said(WorkspaceManager manager, string session, params string[] form) =>
        Ran(manager, ["task", .. form, "--session", session, "--from", Repo]);

    // The UserPromptSubmit hook of an attended VS Code session, with the prompt the user typed.
    void Prompted(WorkspaceManager manager, string session, string prompt)
    {
        var json = $$"""{"session_id":"{{session}}","cwd":"C:\\repos\\TaskSpaces","hook_event_name":"UserPromptSubmit","prompt":{{JsonSerializer.Serialize(prompt)}}}""";
        Assert.Equal(ControlReply.Ok, Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", json).ExitCode);
    }

    // Session s1 made the task and works on it.
    (WorkspaceManager Manager, TaskItem Task) Held()
    {
        var manager = Started();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "new", "Tasks board").ExitCode);
        return (manager, tasks.Board.Tasks.Single());
    }

    TaskItem Task(Guid id) => tasks.Board.Tasks.Single(t => t.Id == id);

    [Fact]
    public void A_join_onto_a_task_another_live_session_holds_hands_the_users_words_to_it_and_does_not_join()
    {
        var (manager, task) = Held();
        var announced = new List<(Guid TaskId, TaskComment Comment, bool StopsTurn)>();
        using var _ = tasks.Commented.Subscribe(announced.Add);
        Prompted(manager, "s2", "also make the bar blue");

        var reply = Said(manager, "s2", "join", task.Id.ToString());

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.StartsWith("Not joined", reply.Output);
        Assert.Contains("held by live Claude session s1", reply.Output);
        Assert.Contains("end your turn", reply.Output);
        var after = Task(task.Id);
        // s1 still holds it alone: s2 is kept apart, among the sessions that stood down, so no reader of Sessions (the
        // keeper's resumes, keep-warm, Hold, the comment road) ever picks it, and the poll does not adopt it.
        Assert.Equal("s1", Assert.Single(after.Sessions).Id);
        Assert.True(after.Sessions.Single().IsLive);
        Assert.Equal("s2", Assert.Single(after.HandedOver).Id);
        Assert.True(tasks.Board.Knows("s2"));
        Assert.Equal(Maybe<TaskItem>.None, tasks.Board.TaskOf("s2"));
        Assert.Equal(Maybe<TaskItem>.None, tasks.Board.LastTaskOf("s2"));
        // The words went in as the user's own comment, and it was announced, so CommentWaker delivers it to s1.
        var comment = Assert.Single(after.Comments);
        Assert.True(comment.SessionId.HasNoValue);
        Assert.Contains("also make the bar blue", comment.Markdown);
        Assert.Contains("session s2", comment.Markdown);
        Assert.Equal(comment.Id, Assert.Single(announced).Comment.Id);
    }

    [Fact]
    public void Deskbars_own_start_prompt_is_not_handed_over_and_the_stand_down_is_a_folded_line()
    {
        var (manager, task) = Held();
        var announced = new List<(Guid TaskId, TaskComment Comment, bool StopsTurn)>();
        using var _ = tasks.Commented.Subscribe(announced.Add);
        // The double start of 2026-12-04: Deskbar started a second session on the task with its own start prompt.
        Prompted(manager, "s2", $"Deskbar task {task.Id}: Tasks board\nJoin this task (deskbar task join {task.Id}) and start on it.");

        var reply = Said(manager, "s2", "join", task.Id.ToString());

        Assert.StartsWith("Not joined", reply.Output);
        Assert.Contains("kept no words", reply.Output);
        var line = Assert.Single(Task(task.Id).Comments);
        Assert.Equal(TaskComment.DeskbarAuthor, line.SessionId.GetValueOrDefault());
        Assert.True(line.Settled.HasValue);
        Assert.Empty(announced);
        Assert.True(tasks.Board.HandedOverOn(task.Id, "s2"));
    }

    // Review finding 1: Deskbar's own start records each session on its task before the session joins
    // (ClaudeSessions.JoinStarted), and every join restamps Joined. The first session's own join must not let the second,
    // recorded in between, count as the holder.
    [Fact]
    public void In_a_double_start_the_session_recorded_first_holds_the_task_even_after_it_joins_again()
    {
        var manager = Started();
        Assert.Equal(ControlReply.Ok, Said(manager, "s0", "new", "Tasks board").ExitCode);
        var task = tasks.Board.Tasks.Single();
        tasks.SessionEnded("s0");
        Assert.True(tasks.Join(task.Id, tasks.NewSession("s1", Repo)).IsSuccess);
        clock = clock.AddSeconds(3);
        Assert.True(tasks.Join(task.Id, tasks.NewSession("s2", Repo)).IsSuccess);
        clock = clock.AddSeconds(3);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "join", task.Id.ToString()).ExitCode);
        clock = clock.AddSeconds(2);

        var reply = Said(manager, "s2", "join", task.Id.ToString());

        Assert.StartsWith("Not joined", reply.Output);
        Assert.Equal(["s0", "s1"], Task(task.Id).Sessions.Select(s => s.Id));
        Assert.Equal("s2", Assert.Single(Task(task.Id).HandedOver).Id);
    }

    // Review finding 7: a session Deskbar adopted as a task of its own while it was taskless leaves that task when it
    // stands down, as it would when it joins.
    [Fact]
    public void A_session_that_was_adopted_leaves_its_adopted_task_when_it_stands_down()
    {
        var (manager, task) = Held();
        tasks.Adopt(new ClaudeAgent("s2", "s2", Repo, false, false, "chat"), Maybe<Guid>.None);
        Assert.Equal(2, tasks.Board.Tasks.Count);
        Prompted(manager, "s2", "also make the bar blue");

        Said(manager, "s2", "join", task.Id.ToString());

        Assert.Equal(task.Id, Assert.Single(tasks.Board.Tasks).Id);
        // Words given while only an adopted task held it are still the user's request, and go to the holder.
        Assert.Contains("also make the bar blue", Assert.Single(Task(task.Id).Comments).Markdown);
    }

    // Second review pass, finding 2: a stood-down session's next prompt hears where its work went, not "join or create a
    // task", and what the user types there is kept, so joining again hands it over too.
    [Fact]
    public void A_stood_down_session_hears_where_its_work_went_and_a_second_join_hands_the_new_words_over()
    {
        var (manager, task) = Held();
        Prompted(manager, "s2", "also make the bar blue");
        Said(manager, "s2", "join", task.Id.ToString());

        var json = $$"""{"session_id":"s2","cwd":"C:\\repos\\TaskSpaces","hook_event_name":"UserPromptSubmit","prompt":"and the caption green"}""";
        var line = Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", Repo, "--json", json).Output;
        Assert.Contains($"stood down on task {task.Id.ToString()[..8]}", line);
        Assert.DoesNotContain("task new", line);

        Said(manager, "s2", "join", task.Id.ToString());
        Assert.Contains("and the caption green", Task(task.Id).Comments.Last().Markdown);
    }

    // Second review pass, finding 3: a background session that stood down has nothing left to do, and the keeper stops it
    // once idle like a finished task's session, without saying the task is finished; one that is busy, or that joined
    // some task since, is left alone.
    [Fact]
    public void The_keeper_stops_a_stood_down_background_session_once_it_is_idle()
    {
        var (manager, task) = Held();
        Said(manager, "s2", "join", task.Id.ToString());
        ClaudeAgent Listed(string id, bool busy) => new(id, id, Repo, Background: true, Busy: busy, Name: "");
        IReadOnlyList<KeeperStep.Stop> Stops(params ClaudeAgent[] live) =>
            SessionKeeper.Stops(tasks.Board, live, _ => clock.AddMinutes(-5), _ => clock.AddMinutes(-5), _ => false, clock);

        var stop = Assert.Single(Stops(Listed("s1", false), Listed("s2", false)));
        Assert.Equal(("s2", task.Id, true), (stop.Agent.SessionId, stop.TaskId, stop.StoodDown));
        Assert.Empty(Stops(Listed("s1", false), Listed("s2", true)));
        Assert.True(tasks.Join(task.Id, tasks.NewSession("s2", Repo)).IsSuccess);
        Assert.Empty(Stops(Listed("s1", false), Listed("s2", false)));
    }

    // Review finding 8: words given to a session that already works on a task are about that task.
    [Fact]
    public void Words_given_while_the_session_has_a_task_are_not_kept()
    {
        var (manager, _) = Held();
        Prompted(manager, "s1", "rename the button");

        Assert.Empty(tasks.Said("s1"));
    }

    [Fact]
    public void The_holder_running_join_again_simply_joins()
    {
        var (manager, task) = Held();
        Prompted(manager, "s1", "carry on");

        var reply = Said(manager, "s1", "join", task.Id.ToString());

        Assert.Equal(task.Id.ToString(), JsonDocument.Parse(reply.Output).RootElement.GetProperty("id").GetString());
        Assert.Empty(Task(task.Id).Comments);
        Assert.Empty(Task(task.Id).HandedOver);
    }

    [Fact]
    public void A_task_whose_sessions_all_ended_is_joined_as_before()
    {
        var (manager, task) = Held();
        tasks.SessionEnded("s1");
        Prompted(manager, "s2", "pick this up");

        var reply = Said(manager, "s2", "join", task.Id.ToString());

        Assert.Equal(task.Id.ToString(), JsonDocument.Parse(reply.Output).RootElement.GetProperty("id").GetString());
        Assert.True(Task(task.Id).Sessions.Single(s => s.Id == "s2").IsLive);
        Assert.Empty(Task(task.Id).Comments);
    }

    // Deskbar-reports #36: the board kept sessions live that `claude agents` listed with no process, and nothing could reach
    // them. A newcomer must not stand down for one of those; it joins, as before this change.
    [Fact]
    public void A_holder_the_list_shows_without_a_process_does_not_hold_the_task()
    {
        var (manager, task) = Held();
        Prompted(manager, "s2", "pick this up");
        var commands = new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
        {
            Running = id => id == "s1" ? false : Maybe<bool>.None,
        };

        var reply = new RemoteControl(manager, tasks: tasks, taskSessions: commands)
            .Execute(["task", "join", task.Id.ToString(), "--session", "s2", "--from", Repo]);

        Assert.Equal(task.Id.ToString(), JsonDocument.Parse(reply.Output).RootElement.GetProperty("id").GetString());
        Assert.True(Task(task.Id).Sessions.Single(s => s.Id == "s2").IsLive);
        Assert.Empty(Task(task.Id).Comments);
    }

    // Deskbar-reports #29: `task start` ran twice on one task ten seconds apart, after the first session had joined, and
    // started a second session on the same work. A task a running session holds is refused, and nothing starts.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void A_start_on_a_task_a_running_session_holds_is_refused(bool holderRuns, bool starts)
    {
        var (manager, task) = Held();
        var started = new List<string>();
        var commands = new TaskSessionCommands(_ => Result.Success(), _ => [Repo], (_, folder, _) => { started.Add(folder); return Result.Success(); }, (_, _) => Result.Success())
        {
            Running = id => id == "s1" ? holderRuns : Maybe<bool>.None,
        };

        var reply = new RemoteControl(manager, tasks: tasks, taskSessions: commands)
            .Execute(["task", "start", task.Id.ToString()[..8], "--folder", Repo]);

        Assert.Equal(starts ? ControlReply.Ok : ControlReply.Failed, reply.ExitCode);
        Assert.Equal(starts ? 1 : 0, started.Count);
        if (!starts) Assert.Contains("already has a running Claude session (s1)", reply.Output);
    }

    // --- the sort-out session hands its task off (sort-out session design, steps 7 and 9) ---------------------------

    const string SortOutFolder = @"C:\Users\me\AppData\Roaming\Deskbar\sort-out";

    // A task added to be sorted out, with its sort-out session "so1" joined from the sort-out folder.
    (WorkspaceManager Manager, TaskItem Task) SortingOut()
    {
        var manager = Started();
        var task = tasks.AddSortOut("Fix the tray icon").Value;
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "join", task.Id.ToString(), "--session", "so1", "--from", SortOutFolder).ExitCode);
        return (manager, Task(task.Id));
    }

    // Commands that record each start, with every folder existing unless told otherwise.
    static TaskSessionCommands Recording(List<(Guid Task, string Folder, Maybe<string> Model)> started, Func<string, bool>? exists = null) =>
        new(_ => Result.Success(), _ => [], (t, folder, model) => { started.Add((t.Id, folder, model)); return Result.Success(); }, (_, _) => Result.Success())
        {
            FolderExists = exists ?? (_ => true),
            SortOutFolder = SortOutFolder,
            // The sort-out session still runs while it hands off: the hand-off must not leave it holding the task.
            Running = _ => true,
        };

    ControlReply HandedOff(WorkspaceManager manager, TaskSessionCommands commands, string session, string workspace, string folder) =>
        new RemoteControl(manager, tasks: tasks, taskSessions: commands)
            .Execute(["task", "hand-off", workspace, "--folder", folder, "--session", session, "--from", SortOutFolder]);

    static Guid WorkspaceIdOf(WorkspaceManager manager, string name) => manager.State.Workspaces.Single(w => w.Name == name).Id;

    [Fact]
    public void Hand_off_moves_the_task_clears_sorting_out_and_detaches_the_session()
    {
        var (manager, task) = SortingOut();
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();

        var reply = HandedOff(manager, Recording(started), "so1", "Deskbar", Repo);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var after = Task(task.Id);
        Assert.Equal(WorkspaceIdOf(manager, "Deskbar"), after.WorkspaceId.Value);
        Assert.False(after.SortingOut);
        var session = after.Sessions.Single(s => s.Id == "so1");
        Assert.False(session.IsLive);
        Assert.True(session.Moved);
        // The repo session starts in the folder given, on the default model (none named).
        var start = Assert.Single(started);
        Assert.Equal((task.Id, Repo), (start.Task, start.Folder));
        Assert.True(start.Model.HasNoValue);
        Assert.Contains(task.Id.ToString(), reply.Output);
    }

    [Fact]
    public void Hand_off_from_a_session_of_an_ordinary_task_is_refused()
    {
        var (manager, task) = Held();
        var before = tasks.Board;
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();

        var reply = HandedOff(manager, Recording(started), "s1", "Deskbar", Repo);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Same(before, tasks.Board);
        Assert.Empty(started);
        Assert.True(Task(task.Id).Sessions.Single(s => s.Id == "s1").IsLive);
    }

    [Fact]
    public void Hand_off_to_an_unknown_workspace_changes_nothing()
    {
        var (manager, _) = SortingOut();
        var before = tasks.Board;
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();

        var reply = HandedOff(manager, Recording(started), "so1", "Nowhere", Repo);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Same(before, tasks.Board);
        Assert.Empty(started);
    }

    [Fact]
    public void Hand_off_to_a_missing_folder_changes_nothing()
    {
        var (manager, _) = SortingOut();
        var before = tasks.Board;
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();

        var reply = HandedOff(manager, Recording(started, exists: _ => false), "so1", "Deskbar", @"C:\repos\Gone");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("does not exist", reply.Output);
        Assert.Same(before, tasks.Board);
        Assert.Empty(started);
    }

    // The sort-out session is still running when it hands off; TaskStart's "a running session holds this task" check
    // (HeldBySessionRefusal) must not see it as the holder, or the repo session would never start.
    [Fact]
    public void After_a_hand_off_a_start_is_not_refused_as_held()
    {
        var (manager, task) = SortingOut();
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();
        var commands = Recording(started);
        Assert.Equal(ControlReply.Ok, HandedOff(manager, commands, "so1", "Deskbar", Repo).ExitCode);

        var reply = new RemoteControl(manager, tasks: tasks, taskSessions: commands)
            .Execute(["task", "start", task.Id.ToString()[..8], "--folder", Repo]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.DoesNotContain("already has a running Claude session", reply.Output);
        Assert.Equal(2, started.Count);
    }

    [Fact]
    public void A_sort_out_session_ending_clears_the_flag()
    {
        var (_, task) = SortingOut();

        tasks.SessionEnded("so1");

        var after = Task(task.Id);
        Assert.False(after.SortingOut);
        Assert.True(after.WorkspaceId.HasNoValue);
        Assert.True(after.IsOpen);
    }

    static ClaudeAgent Listed(string session) => new(session, Maybe<string>.None, SortOutFolder, Background: true, Busy: true, Name: "");

    // A background sort-out session (started with `claude --bg`) never reaches SessionEnded: its SessionEnd hook is skipped
    // and the poll ends it once `claude agents` stops listing it (TaskBoard.Reconcile). Two polls in a row without it
    // clear the flag.
    [Fact]
    public void A_background_sort_out_session_gone_from_two_lists_in_a_row_clears_the_flag()
    {
        var (_, task) = SortingOut();

        tasks.Reconcile(Array.Empty<ClaudeAgent>());
        Assert.True(Task(task.Id).SortingOut);
        tasks.Reconcile(Array.Empty<ClaudeAgent>());

        var after = Task(task.Id);
        Assert.False(after.Sessions.Single(s => s.Id == "so1").IsLive);
        Assert.False(after.SortingOut);
    }

    // Task review, Important finding: a list read that started before the session joined misses it once, and the next
    // poll lists it again. That one miss must not drop the flag, or triage takes the task and the hand-off is refused.
    [Fact]
    public void One_missed_poll_keeps_the_flag_and_the_hand_off_still_works()
    {
        var (manager, task) = SortingOut();
        tasks.Reconcile(Array.Empty<ClaudeAgent>());
        tasks.Reconcile([Listed("so1")]);

        Assert.True(Task(task.Id).SortingOut);
        Assert.True(Task(task.Id).Sessions.Single(s => s.Id == "so1").IsLive);
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();
        Assert.Equal(ControlReply.Ok, HandedOff(manager, Recording(started), "so1", "Deskbar", Repo).ExitCode);
        Assert.False(Task(task.Id).SortingOut);
        Assert.Single(started);
    }

    // A start refused after the hand-off keeps the hand-off, and the reply says how to finish: the workspace by the name
    // Deskbar knows (not as typed) and the task start command.
    [Fact]
    public void A_start_refused_after_the_hand_off_keeps_it_and_says_how_to_start()
    {
        var (manager, task) = SortingOut();
        var commands = new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Failure("claude is not installed"), (_, _) => Result.Success())
        {
            SortOutFolder = SortOutFolder,
        };

        var reply = HandedOff(manager, commands, "so1", "deskbar", Repo);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("Handed off to Deskbar,", reply.Output);
        Assert.Contains("claude is not installed", reply.Output);
        Assert.Contains($"task start {task.Id.ToString()[..8]} --folder \"{Repo}\"", reply.Output);
        var after = Task(task.Id);
        Assert.Equal(WorkspaceIdOf(manager, "Deskbar"), after.WorkspaceId.Value);
        Assert.False(after.SortingOut);
    }

    [Fact]
    public void A_sort_out_session_still_listed_keeps_the_flag()
    {
        var (_, task) = SortingOut();

        tasks.Reconcile([Listed("so1")]);

        Assert.True(Task(task.Id).SortingOut);
    }

    [Fact]
    public void A_sort_out_session_ended_by_the_user_clears_the_flag()
    {
        var (_, task) = SortingOut();

        Assert.True(tasks.EndedByUser(task.Id, "so1").IsSuccess);

        var after = Task(task.Id);
        Assert.False(after.SortingOut);
        Assert.True(after.WorkspaceId.HasNoValue);
        Assert.True(after.IsOpen);
    }

    // "Sort it out again" (ClaudeTaskActions.StartSortOut) on a task whose newest entry is the earlier sort-out session,
    // ended and unlisted. The new session takes a few seconds to join, and every poll meanwhile must keep the flag: left
    // as it was, that old entry would read to TaskBoard.SortOutGoneTwice as the sort-out session gone twice.
    [Fact]
    public void Sort_it_out_again_on_a_task_whose_newest_session_is_ended_keeps_the_flag_across_a_poll_until_the_new_session_joins()
    {
        var (manager, task) = SortingOut();
        tasks.SessionEnded("so1");
        Assert.False(Task(task.Id).SortingOut);

        Assert.True(tasks.SortOut(task.Id).IsSuccess);
        tasks.Reconcile(Array.Empty<ClaudeAgent>());
        tasks.Reconcile(Array.Empty<ClaudeAgent>());

        var waiting = Task(task.Id);
        Assert.True(waiting.SortingOut);
        // The old entry is history now, as a hand-off leaves it, not a session of the task.
        Assert.True(waiting.Sessions.Single(s => s.Id == "so1").Moved);

        // The new session joins later than the old one did, so it is the task's newest entry.
        clock = clock.AddMinutes(1);
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "join", task.Id.ToString(), "--session", "so2", "--from", SortOutFolder).ExitCode);
        tasks.Reconcile([Listed("so2")]);
        Assert.True(Task(task.Id).SortingOut);
        // And the new session's own end still clears it.
        tasks.Reconcile(Array.Empty<ClaudeAgent>());
        tasks.Reconcile(Array.Empty<ClaudeAgent>());
        Assert.False(Task(task.Id).SortingOut);
    }

    [Fact]
    public void Sorting_out_a_closed_task_is_refused()
    {
        var (_, task) = SortingOut();
        tasks.SessionEnded("so1");
        Assert.True(tasks.Close(task.Id, anyway: true).IsSuccess);
        var before = tasks.Board;

        Assert.True(tasks.SortOut(task.Id).IsFailure);
        Assert.Same(before, tasks.Board);
    }

    // A sort-out start that failed (ClaudeTaskActions.StartSortOut) takes the flag back, so triage is not left skipping a
    // task no session will ever sort out; while a session is live on the task the flag stays, since that session may be it.
    [Fact]
    public void A_failed_sort_out_start_takes_the_flag_back_unless_a_session_is_live()
    {
        var (_, task) = SortingOut();

        Assert.True(tasks.SortOutFailed(task.Id).IsSuccess);
        Assert.True(Task(task.Id).SortingOut);

        tasks.SessionEnded("so1");
        Assert.True(tasks.SortOut(task.Id).IsSuccess);
        Assert.True(tasks.SortOutFailed(task.Id).IsSuccess);
        Assert.False(Task(task.Id).SortingOut);
    }

    // --- final review fixes ---------------------------------------------------------------------------------------

    // I1. A reboot: the sort-out session waits on a question, two polls without it clear the flag but leave its entry
    // unmarked, and the user's answer resumes that very session. Once listed again it is revived, the task is flagged
    // again by its folder, and its hand-off goes through.
    [Fact]
    public void A_sort_out_session_revived_after_its_flag_was_cleared_flags_the_task_again_and_can_hand_off()
    {
        var (manager, task) = SortingOut();
        tasks.Reconcile(Array.Empty<ClaudeAgent>());
        tasks.Reconcile(Array.Empty<ClaudeAgent>());
        Assert.False(Task(task.Id).SortingOut);

        tasks.Reconcile([Listed("so1")]);

        Assert.True(Task(task.Id).Sessions.Single(s => s.Id == "so1").IsLive);
        Assert.True(Task(task.Id).SortingOut);
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();
        Assert.Equal(ControlReply.Ok, HandedOff(manager, Recording(started), "so1", "Deskbar", Repo).ExitCode);
        Assert.Single(started);
    }

    // I1. The folder is the identity: a sort-out-folder session on a free task may hand off even with the flag down (the
    // board here has no folder predicate, so nothing flags it again).
    [Fact]
    public void Hand_off_is_allowed_by_the_sessions_folder_whatever_the_flag()
    {
        var at = clock;
        var free = TaskBoard.Empty.AddNote("Fix the tray icon", Maybe<Guid>.None, at, Guid.NewGuid()).Value.Task;
        var board = new TaskBoard([free with { Sessions = [new TaskSession("so1", SortOutFolder, at, Maybe<DateTimeOffset>.None)] }]);

        Assert.True(board.HandingOff("so1", folder => SortOutSession.InFolder(SortOutFolder, folder)).IsSuccess);
        Assert.True(board.HandingOff("so1", _ => false).IsFailure);
    }

    // I1. An ordinary session never hands off, even on a task flagged to be sorted out.
    [Fact]
    public void Hand_off_from_an_ordinary_session_on_a_flagged_task_is_refused()
    {
        var manager = Started();
        var task = tasks.AddSortOut("Fix the tray icon").Value;
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "join", task.Id.ToString()).ExitCode);
        var before = tasks.Board;
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();

        var reply = new RemoteControl(manager, tasks: tasks, taskSessions: Recording(started))
            .Execute(["task", "hand-off", "Deskbar", "--folder", Repo, "--session", "s1", "--from", Repo]);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("sort-out folder", reply.Output);
        Assert.Same(before, tasks.Board);
        Assert.Empty(started);
    }

    // I1. A session from the sort-out folder joining a free task flags it; one joining a filed task does not.
    [Fact]
    public void A_session_from_the_sort_out_folder_joining_a_free_task_flags_it()
    {
        var manager = Started();
        var free = tasks.AddNote("Fix the tray icon", Maybe<Guid>.None).Value;
        var filed = tasks.AddNote("Fix the strip", WorkspaceIdOf(manager, "Deskbar")).Value;

        Ran(manager, "task", "join", free.Id.ToString(), "--session", "so1", "--from", SortOutFolder);
        Ran(manager, "task", "join", filed.Id.ToString(), "--session", "so2", "--from", SortOutFolder);

        Assert.True(Task(free.Id).SortingOut);
        Assert.False(Task(filed.Id).SortingOut);
    }

    // The one-poll window: right after a first miss the session is not live, and the refusal says to retry.
    [Fact]
    public void Hand_off_in_the_one_poll_window_says_to_try_again_in_a_minute()
    {
        var (manager, _) = SortingOut();
        tasks.Reconcile(Array.Empty<ClaudeAgent>());
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();

        var reply = HandedOff(manager, Recording(started), "so1", "Deskbar", Repo);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("try again in a minute", reply.Output);
    }

    // I2. Closed as a duplicate while being sorted out: the flag goes and the sort-out session's entry is history, so a
    // later poll that still lists it brings nothing back.
    [Fact]
    public void A_sort_out_task_closed_as_a_duplicate_loses_the_flag_and_retires_its_session()
    {
        var (manager, task) = SortingOut();
        var original = tasks.AddNote("Tray icon", WorkspaceIdOf(manager, "Deskbar")).Value;

        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "duplicate-of", original.Id.ToString(), "--session", "so1", "--from", SortOutFolder).ExitCode);
        tasks.Reconcile([Listed("so1")]);

        var after = Task(task.Id);
        Assert.False(after.SortingOut);
        var session = after.Sessions.Single(s => s.Id == "so1");
        Assert.True(session.Moved);
        Assert.False(session.IsLive);
    }

    // I2. Made a subtask while being sorted out: the same, and the subtask is not flagged again by a later poll.
    [Fact]
    public void A_sort_out_task_made_a_subtask_loses_the_flag_and_retires_its_session()
    {
        var (manager, task) = SortingOut();
        var parent = tasks.AddNote("Tray work", WorkspaceIdOf(manager, "Deskbar")).Value;

        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "parent", task.Id.ToString(), parent.Id.ToString()).ExitCode);
        tasks.Reconcile([Listed("so1")]);

        var after = Task(task.Id);
        Assert.Equal(parent.Id, after.ParentId.Value);
        Assert.False(after.SortingOut);
        var session = after.Sessions.Single(s => s.Id == "so1");
        Assert.True(session.Moved);
        Assert.False(session.IsLive);
    }

    // M3. A hand-off while the sort-out session's own start is still being found: no repo start is asked for (it would
    // get the sort-out session back), the hand-off stands, and the reply gives the task start that finishes the job.
    [Fact]
    public void A_hand_off_while_the_sort_out_start_is_in_flight_starts_nothing_and_says_how_to_start()
    {
        var (manager, task) = SortingOut();
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();
        var commands = Recording(started) with { Starting = id => id == task.Id };

        var reply = HandedOff(manager, commands, "so1", "Deskbar", Repo);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("Handed off to Deskbar,", reply.Output);
        Assert.Contains($"task start {task.Id.ToString()[..8]} --folder \"{Repo}\"", reply.Output);
        Assert.Empty(started);
        Assert.Equal(WorkspaceIdOf(manager, "Deskbar"), Task(task.Id).WorkspaceId.Value);
    }

    // M4. The folder must be a full path, and never the sort-out folder itself.
    [Theory]
    [InlineData(@"repos\TaskSpaces")]
    [InlineData(@"\repos\TaskSpaces")]
    [InlineData(SortOutFolder)]
    public void Hand_off_to_a_relative_path_or_the_sort_out_folder_changes_nothing(string folder)
    {
        var (manager, _) = SortingOut();
        var before = tasks.Board;
        var started = new List<(Guid Task, string Folder, Maybe<string> Model)>();

        var reply = HandedOff(manager, Recording(started), "so1", "Deskbar", folder);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("Nothing was handed off", reply.Output);
        Assert.Same(before, tasks.Board);
        Assert.Empty(started);
    }

    [Fact]
    public void Words_given_before_the_session_made_its_own_task_stay_with_that_task()
    {
        var (manager, task) = Held();
        Prompted(manager, "s2", "build the export");
        Assert.Equal(ControlReply.Ok, Said(manager, "s2", "new", "Export").ExitCode);

        var reply = Said(manager, "s2", "join", task.Id.ToString());

        Assert.Contains("kept no words", reply.Output);
        Assert.DoesNotContain(Task(task.Id).Comments, c => c.Markdown.Contains("build the export"));
    }

    [Fact]
    public void Only_the_newest_prompts_are_kept_and_a_long_one_is_cut()
    {
        Enumerable.Range(1, TaskService.SaidKept + 2).ToList().ForEach(i => tasks.SaidIn("s9", $"prompt {i}"));
        tasks.SaidIn("s8", new string('x', TaskService.SaidKeptChars + 50));

        Assert.Equal(Enumerable.Range(3, TaskService.SaidKept).Select(i => $"prompt {i}"), tasks.Said("s9"));
        Assert.EndsWith("(cut)", Assert.Single(tasks.Said("s8")));
    }

    [Fact]
    public void A_listed_session_that_handed_over_is_not_brought_back_to_life_by_the_poll()
    {
        var (manager, task) = Held();
        Prompted(manager, "s2", "also make the bar blue");
        Said(manager, "s2", "join", task.Id.ToString());

        tasks.Reconcile([new ClaudeAgent("s1", "s1", Repo, false, false, ""), new ClaudeAgent("s2", "s2", Repo, false, false, "")]);

        Assert.Equal("s1", Assert.Single(Task(task.Id).Sessions).Id);
        Assert.True(tasks.Board.HandedOverOn(task.Id, "s2"));
    }

    [Theory]
    [InlineData("Deskbar task 0d7a1c2e-1111-4222-8333-944455556666: Title\nJoin this task", true)]
    [InlineData("/humanizer Deskbar task 0d7a1c2e-1111-4222-8333-944455556666: Title", true)]
    [InlineData("Deskbar task 0d7a1c2e-1111-4222-8333-944455556666. Join this task with deskbar task join", true)]
    // Review finding 9: a skill's line with its arguments, then a blank line (ClaudeStart.WithSkill).
    [InlineData("/refresh-pr 245\n\nDeskbar task 0d7a1c2e-1111-4222-8333-944455556666: Title", true)]
    [InlineData("can you look at Deskbar task 0d7a1c2e-1111-4222-8333-944455556666: it is stuck", false)]
    [InlineData("also make the bar blue", false)]
    public void Start_prompts_are_told_from_the_users_words(string prompt, bool start) =>
        Assert.Equal(start, ClaudeStart.IsStartPrompt(prompt));
}
