using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests;

// A BATCH'S SUBTASKS GET NO SESSIONS OF THEIR OWN (Deskbar task efab8102). Petre, 2026-11-28, on a batch of visual changes
// one session gathered as subtasks and built together: "children shouldn't get their sessions", "so one session is attached
// to multiple changes". Each subtask had kept the session it already had, and one paused on a usage limit came back on its
// own after the reset. A batch (TaskItem.Batch, `task batch`) is a parent whose own session builds every subtask: a task
// put under one hands its sessions over (TaskItem.HandedOver, which no resume or wake reads), no join or start takes one,
// and the batch's Done finishes them. The pipe and the hooks run as in the app.
public class BatchSubtasksTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    DateTimeOffset clock = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    readonly TaskService tasks;

    const string Repo = @"C:\repos\TaskSpaces";

    public BatchSubtasksTests() => tasks = new TaskService(new MemoryTaskStore(), () => clock);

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

    TaskItem Titled(string title) => tasks.Board.Tasks.Single(t => t.Title == title);

    // Session s1 works on "Visual batch", session s2 on "Card colour": the shape of 2026-11-28 before the gathering.
    WorkspaceManager TwoTasks()
    {
        var manager = Started();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "new", "Visual batch").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s2", "new", "Card colour").ExitCode);
        return manager;
    }

    [Fact]
    public void A_task_gathered_under_a_batch_hands_its_session_over_and_the_session_hears_where_its_work_went()
    {
        var manager = TwoTasks();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch").ExitCode);
        Assert.True(Titled("Visual batch").Batch);

        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "parent", Titled("Card colour").Id.ToString(), Titled("Visual batch").Id.ToString()).ExitCode);

        var child = Titled("Card colour");
        // No reader of Sessions (the keeper's resumes and limit restarts, keep-warm, the comment road) finds s2 any more,
        // and the poll does not adopt it as a task of its own: it is known, among the sessions that stood down.
        Assert.Empty(child.Sessions);
        var handed = Assert.Single(child.HandedOver);
        Assert.Equal("s2", handed.Id);
        Assert.True(handed.Ended.HasValue);
        Assert.True(tasks.Board.Knows("s2"));
        Assert.Equal(Maybe<TaskItem>.None, tasks.Board.TaskOf("s2"));
        Assert.Equal(child.Id, tasks.Board.StoodDownOn("s2").Value.Id);
        Assert.Equal("Visual batch", tasks.Board.BatchOf(child.Id).Value.Title);
        // The batch's own session is untouched.
        Assert.Equal("s1", Assert.Single(Titled("Visual batch").Sessions).Id);
    }

    [Fact]
    public void Making_a_parent_a_batch_hands_over_the_sessions_its_subtasks_already_have()
    {
        var manager = TwoTasks();
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "parent", Titled("Card colour").Id.ToString(), Titled("Visual batch").Id.ToString()).ExitCode);
        // A plain parent: its subtask keeps its own session, as it always has.
        Assert.Equal("s2", Assert.Single(Titled("Card colour").Sessions).Id);

        var reply = Ran(manager, "task", "batch", Titled("Visual batch").Id.ToString());

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(JsonNode.Parse(reply.Output)!["batch"]!.GetValue<bool>());
        Assert.Empty(Titled("Card colour").Sessions);
        Assert.Equal("s2", Assert.Single(Titled("Card colour").HandedOver).Id);
    }

    [Fact]
    public void A_join_onto_a_batch_subtask_hands_the_users_words_to_the_batch_and_does_not_join()
    {
        var manager = TwoTasks();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch").ExitCode);
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "parent", Titled("Card colour").Id.ToString(), Titled("Visual batch").Id.ToString()).ExitCode);
        var announced = new List<(Guid TaskId, TaskComment Comment, bool StopsTurn)>();
        using var _ = tasks.Commented.Subscribe(announced.Add);
        Prompted(manager, "s3", "the card should be darker");

        var reply = Said(manager, "s3", "join", Titled("Card colour").Id.ToString());

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.StartsWith("Not joined", reply.Output);
        Assert.Contains("s1", reply.Output);
        var child = Titled("Card colour");
        Assert.Empty(child.Sessions);
        Assert.Contains(child.HandedOver, s => s.Id == "s3");
        // The words are the user's comment on the subtask: CommentWaker hands such a comment to the batch's session.
        var comment = Assert.Single(child.Comments);
        Assert.Contains("the card should be darker", comment.Markdown);
        Assert.Equal(child.Id, Assert.Single(announced).TaskId);
    }

    [Fact]
    public void A_batch_with_no_session_refuses_a_join_on_its_subtask()
    {
        var manager = Started();
        var batch = tasks.AddNote("Visual batch", Maybe<Guid>.None).Value;
        Assert.True(tasks.SetBatch(batch.Id, on: true).IsSuccess);
        var child = tasks.AddNote("Card colour", Maybe<Guid>.None, parent: batch.Id).Value;

        var reply = Said(manager, "s3", "join", child.Id.ToString());

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("subtask of batch", reply.Output);
        Assert.Empty(tasks.Board.Tasks.Single(t => t.Id == child.Id).Sessions);
        // Nor does a resumed session come back to it.
        Assert.True(tasks.Board.Rejoin(child.Id, new TaskSession("s4", Repo, clock, Maybe<DateTimeOffset>.None), clock).IsFailure);
    }

    [Fact]
    public void Task_subtask_under_a_batch_starts_no_session()
    {
        var manager = Started();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "new", "Visual batch").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch").ExitCode);

        var reply = Said(manager, "s1", "subtask", "Card colour");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var json = JsonNode.Parse(reply.Output)!;
        Assert.False(json["started"]!.GetValue<bool>());
        Assert.Equal(RemoteControl.BatchBuildsIt, json["notStarted"]!.GetValue<string>());
        Assert.Empty(Titled("Card colour").Sessions);
    }

    [Fact]
    public void The_batchs_done_finishes_its_subtasks_where_a_plain_parent_waits_for_them()
    {
        var manager = Started();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "new", "Visual batch").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "subtask", "Card colour", "--no-start").ExitCode);
        // A plain parent: its Done waits for the subtask (SubtaskWait).
        Assert.NotEqual(ControlReply.Ok, Said(manager, "s1", "done").ExitCode);
        Assert.NotEqual(TaskStatus.Done, Titled("Visual batch").Status);

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch").ExitCode);
        var done = Said(manager, "s1", "done");

        Assert.Equal(ControlReply.Ok, done.ExitCode);
        Assert.Equal(TaskStatus.Done, Titled("Visual batch").Status);
        Assert.Equal(TaskStatus.Done, Titled("Card colour").Status);
    }

    [Fact]
    public void A_subtask_cannot_be_a_batch_and_a_session_form_needs_its_session()
    {
        var manager = TwoTasks();
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "parent", Titled("Card colour").Id.ToString(), Titled("Visual batch").Id.ToString()).ExitCode);

        var refused = Ran(manager, "task", "batch", Titled("Card colour").Id.ToString());

        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("subtask itself", refused.Output);
        Assert.False(Titled("Card colour").Batch);
        Assert.Contains("--session", Ran(manager, "task", "batch").Output);
    }

    [Fact]
    public void Batch_off_makes_it_a_plain_parent_again_and_new_subtasks_keep_their_sessions()
    {
        var manager = TwoTasks();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch", "--off").ExitCode);
        Assert.False(Titled("Visual batch").Batch);

        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "parent", Titled("Card colour").Id.ToString(), Titled("Visual batch").Id.ToString()).ExitCode);

        Assert.Equal("s2", Assert.Single(Titled("Card colour").Sessions).Id);
        Assert.Equal(Maybe<TaskItem>.None, tasks.Board.BatchOf(Titled("Card colour").Id));
    }

    // Review of the branch, finding 1: the batch's own session running `task join` on one of its subtasks must not hand
    // itself over and leave the batch with no session.
    [Fact]
    public void The_batchs_own_session_joining_a_subtask_is_refused_and_stays_on_the_batch()
    {
        var manager = TwoTasks();
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch").ExitCode);
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "parent", Titled("Card colour").Id.ToString(), Titled("Visual batch").Id.ToString()).ExitCode);

        var reply = Said(manager, "s1", "join", Titled("Card colour").Id.ToString());

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("Visual batch", tasks.Board.TaskOf("s1").Value.Title);
        Assert.True(Assert.Single(Titled("Visual batch").Sessions).IsLive);
        Assert.DoesNotContain(Titled("Card colour").HandedOver, s => s.Id == "s1");
    }

    // Review of the branch, finding 2: a closed subtask's sessions stand down too, so a reopen does not bring them back.
    [Fact]
    public void A_closed_subtask_hands_its_sessions_over_too_and_a_reopen_brings_none_back()
    {
        var manager = TwoTasks();
        var child = Titled("Card colour").Id;
        Assert.Equal(ControlReply.Ok, Ran(manager, "task", "parent", child.ToString(), Titled("Visual batch").Id.ToString()).ExitCode);
        Assert.True(tasks.Close(child, stoppingClaude: true, anyway: true).IsSuccess);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch").ExitCode);

        Assert.True(tasks.Reopen(child).IsSuccess);

        Assert.Empty(Titled("Card colour").Sessions);
        Assert.Equal("s2", Assert.Single(Titled("Card colour").HandedOver).Id);
    }

    [Fact]
    public void A_batch_cannot_become_a_subtask_and_the_users_done_finishes_its_subtasks()
    {
        var manager = TwoTasks();
        Assert.Equal(ControlReply.Ok, Said(manager, "s2", "batch").ExitCode);
        Assert.NotEqual(ControlReply.Ok, Ran(manager, "task", "parent", Titled("Card colour").Id.ToString(), Titled("Visual batch").Id.ToString()).ExitCode);
        Assert.Equal(Maybe<Guid>.None, Titled("Card colour").ParentId);

        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "batch").ExitCode);
        Assert.Equal(ControlReply.Ok, Said(manager, "s1", "subtask", "Spacing", "--no-start").ExitCode);
        Assert.True(tasks.SetStatus(Titled("Visual batch").Id, TaskStatus.Done).IsSuccess);

        Assert.Equal(TaskStatus.Done, Titled("Spacing").Status);
    }
}
