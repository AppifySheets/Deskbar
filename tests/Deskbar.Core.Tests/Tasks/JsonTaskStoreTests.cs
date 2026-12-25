using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// tasks.json round trips through JsonTaskStore, and a version 1 file (the timer build's) comes back as notes.
// Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md ("Calls made in the conversation that the builder
// should keep"). Each test works in its own fresh temp directory and removes it afterwards.
public sealed class JsonTaskStoreTests : IDisposable
{
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-tasks-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    static readonly DateTimeOffset T0 = new(2026, 11, 22, 9, 0, 0, TimeSpan.FromHours(4));

    string TasksPath => Path.Combine(dir, "tasks.json");

    static TaskBoard Sample()
    {
        var workspace = Guid.NewGuid();
        var note = new TaskItem(Guid.NewGuid(), "Call the bank", Maybe<Guid>.None, TaskStatus.Backlog, "",
            Maybe<string>.None, T0, T0, T0, [], []);
        var waiting = new TaskItem(Guid.NewGuid(), "Tasks redesign", workspace, TaskStatus.WaitingOnYou, "waiting for CI",
            "OK to merge?", T0, T0.AddMinutes(5), T0.AddMinutes(4),
            [new TaskSession("s1", @"C:\repos\TaskSpaces", T0, T0.AddMinutes(3)),
             new TaskSession("s2", @"C:\repos\TaskSpaces", T0.AddMinutes(3), Maybe<DateTimeOffset>.None)],
            [new TaskComment(Guid.NewGuid(), "s2", T0.AddMinutes(4), "The **detail**"),
             new TaskComment(Guid.NewGuid(), Maybe<string>.None, T0.AddMinutes(5), "Go ahead")]);
        var closed = new TaskItem(Guid.NewGuid(), "Write the spec", workspace, TaskStatus.Closed, "",
            Maybe<string>.None, T0, T0.AddHours(2), T0, [], []);
        return new TaskBoard([note, waiting, closed]);
    }

    static void AssertSame(TaskItem expected, TaskItem actual)
    {
        Assert.Equal(expected.Id, actual.Id);
        Assert.Equal(expected.Title, actual.Title);
        Assert.Equal(expected.WorkspaceId, actual.WorkspaceId);
        Assert.Equal(expected.Status, actual.Status);
        Assert.Equal(expected.StatusLine, actual.StatusLine);
        Assert.Equal(expected.Question, actual.Question);
        Assert.Equal(expected.Created, actual.Created);
        Assert.Equal(expected.UpdatedAt, actual.UpdatedAt);
        Assert.Equal(expected.Raised, actual.Raised);
        Assert.Equal(expected.Important, actual.Important);
        Assert.Equal(expected.Urgent, actual.Urgent);
        Assert.Equal(expected.Rank, actual.Rank);
        Assert.Equal(expected.GoalId, actual.GoalId);
        Assert.Equal(expected.Sessions, actual.Sessions);
        Assert.Equal(expected.Comments, actual.Comments);
    }

    [Fact]
    public void A_version_2_file_round_trips()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.Equal(board.Tasks.Count, loaded.Value.Tasks.Count);
        board.Tasks.Zip(loaded.Value.Tasks).ToList().ForEach(p => AssertSame(p.First, p.Second));

        var text = File.ReadAllText(TasksPath);
        Assert.Contains("\"version\": 2", text);
        Assert.Contains("\"status\": \"WaitingOnYou\"", text);
        Assert.Contains("\"status\": \"Closed\"", text);
        // Sample() uses +04:00 everywhere; none of that may reach the file.
        Assert.DoesNotContain("+04:00", text);
        Assert.Contains("+00:00", text);
    }

    // A literal file as the timer build wrote it: one running task, one open, one done.
    const string Version1 = """
        {
          "tasks": [
            {
              "id": "aaaaaaaa-0000-0000-0000-000000000001",
              "title": "Wait for CI",
              "workspaceId": "11111111-1111-1111-1111-111111111111",
              "created": "2026-11-19T09:00:00+04:00",
              "updatedAt": "2026-11-19T09:05:00+04:00",
              "timer": { "started": "2026-11-19T09:05:00+04:00", "lengthSeconds": 300 },
              "doneAt": null,
              "history": [
                { "started": "2026-11-19T09:00:00+04:00", "lengthSeconds": 60, "ended": "2026-11-19T09:01:00+04:00", "how": "Replaced" }
              ]
            },
            {
              "id": "aaaaaaaa-0000-0000-0000-000000000002",
              "title": "Buy milk",
              "workspaceId": null,
              "created": "2026-11-19T10:00:00+04:00",
              "updatedAt": "2026-11-19T10:00:00+04:00",
              "timer": null,
              "doneAt": null,
              "history": []
            },
            {
              "id": "aaaaaaaa-0000-0000-0000-000000000003",
              "title": "Write the spec",
              "workspaceId": "11111111-1111-1111-1111-111111111111",
              "created": "2026-11-19T08:00:00+04:00",
              "updatedAt": "2026-11-19T11:00:00+04:00",
              "timer": null,
              "doneAt": "2026-11-19T11:00:00+04:00",
              "history": []
            }
          ]
        }
        """;

    [Fact]
    public void A_version_1_file_migrates()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, Version1);

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        var tasks = loaded.Value.Tasks;
        Assert.Equal([TaskStatus.Backlog, TaskStatus.Backlog, TaskStatus.Closed], tasks.Select(t => t.Status));
        Assert.Equal(Guid.Parse("11111111-1111-1111-1111-111111111111"), tasks[0].WorkspaceId.Value);
        Assert.True(tasks[1].WorkspaceId.HasNoValue);
        Assert.Equal(["Wait for CI", "Buy milk", "Write the spec"], tasks.Select(t => t.Title));
        Assert.All(tasks, t => Assert.Empty(t.Sessions));
        Assert.All(tasks, t => Assert.Empty(t.Comments));
        Assert.All(tasks, t => Assert.Equal("", t.StatusLine));
        Assert.All(tasks, t => Assert.Equal(t.Created, t.Raised));
        Assert.All(tasks, t => Assert.Equal(TimeSpan.Zero, t.Created.Offset));
        Assert.Equal(new DateTimeOffset(2026, 11, 19, 5, 0, 0, TimeSpan.Zero), tasks[0].Created);
        Assert.Equal(new DateTimeOffset(2026, 11, 19, 5, 5, 0, TimeSpan.Zero), tasks[0].UpdatedAt);
    }

    [Fact]
    public void The_version_1_file_is_kept_beside_the_new_one()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, Version1);
        var original = File.ReadAllBytes(TasksPath);
        var store = new JsonTaskStore(dir);
        var board = store.Load().Value;

        Assert.False(File.Exists(TasksPath + ".v1"));
        Assert.True(store.Save(board).IsSuccess);
        Assert.Equal(original, File.ReadAllBytes(TasksPath + ".v1"));
        Assert.Contains("\"version\": 2", File.ReadAllText(TasksPath));

        // Made once: a later save, even after another version 1 load, leaves the first copy alone.
        File.WriteAllText(TasksPath, Version1.Replace("Buy milk", "Buy bread"));
        Assert.True(store.Save(store.Load().Value).IsSuccess);
        Assert.Equal(original, File.ReadAllBytes(TasksPath + ".v1"));
    }

    // The copy is a courtesy, never a reason to lose the save: when tasks.json.v1 cannot be written (here a folder of
    // that name stands in the way) the save still goes through, the failure is traced, and the copy is tried again
    // at the next save.
    [Fact]
    public void A_version_1_copy_that_fails_does_not_fail_the_save()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, Version1);
        Directory.CreateDirectory(TasksPath + ".v1");
        var traced = new List<string>();
        var store = new JsonTaskStore(dir, traced.Add);

        var saved = store.Save(store.Load().Value);

        Assert.True(saved.IsSuccess, saved.IsFailure ? saved.Error : "");
        Assert.Contains("\"version\": 2", File.ReadAllText(TasksPath));
        Assert.Contains(traced, line => line.Contains("tasks.json.v1"));
    }

    // A version 1 tasks.json that cannot be read falls back to tasks.json.previous (DurableFile.Read); when that copy is
    // version 1 too, it migrates, and the .v1 copy keeps the previous copy's bytes, the file the board came from.
    [Fact]
    public void A_version_1_file_read_through_previous_keeps_the_previous_bytes()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, "{not json");
        File.WriteAllText(TasksPath + ".previous", Version1);
        var previous = File.ReadAllBytes(TasksPath + ".previous");
        var store = new JsonTaskStore(dir);

        var board = store.Load().Value;
        Assert.Equal(3, board.Tasks.Count);
        Assert.True(store.Save(board).IsSuccess);

        Assert.Equal(previous, File.ReadAllBytes(TasksPath + ".v1"));
    }

    [Fact]
    public void A_version_2_load_makes_no_version_1_copy()
    {
        var store = new JsonTaskStore(dir);
        store.Save(Sample());

        store.Save(store.Load().Value);

        Assert.False(File.Exists(TasksPath + ".v1"));
    }

    // A status this build does not know (written by a newer one) reads as Backlog instead of failing the whole file.
    [Fact]
    public void An_unknown_status_reads_as_backlog()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, Version2(status: "\"Snoozed\""));

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.Equal(TaskStatus.Backlog, loaded.Value.Tasks.Single().Status);
    }

    [Fact]
    public void A_status_reads_in_any_case()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, Version2(status: "\"inprogress\""));

        Assert.Equal(TaskStatus.InProgress, new JsonTaskStore(dir).Load().Value.Tasks.Single().Status);
    }

    // Times are UTC on the way in too, so a hand-edited file in local time means the same instants.
    [Fact]
    public void Times_are_read_as_UTC()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, Version2(status: "\"Done\""));

        var task = new JsonTaskStore(dir).Load().Value.Tasks.Single();

        Assert.Equal(TimeSpan.Zero, task.Created.Offset);
        Assert.Equal(TimeSpan.Zero, task.UpdatedAt.Offset);
        Assert.Equal(TimeSpan.Zero, task.Raised.Offset);
        Assert.Equal(TimeSpan.Zero, task.Sessions.Single().Joined.Offset);
        Assert.Equal(TimeSpan.Zero, task.Comments.Single().At.Offset);
        Assert.Equal(new DateTimeOffset(2026, 11, 22, 5, 0, 0, TimeSpan.Zero), task.Created);
    }

    // A hand-edited file with nulls where text belongs loads as empty text, never a crash; a missing raised time is
    // the created one.
    [Fact]
    public void Nulls_load_as_empty_text()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, """
            { "version": 2, "tasks": [ { "id": "aaaaaaaa-0000-0000-0000-000000000001", "title": null, "statusLine": null,
              "created": "2026-11-22T09:00:00+00:00", "updatedAt": "2026-11-22T09:00:00+00:00" } ] }
            """);

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        var task = loaded.Value.Tasks.Single();
        Assert.Equal("", task.Title);
        Assert.Equal("", task.StatusLine);
        Assert.Equal(TaskStatus.Backlog, task.Status);
        Assert.Equal(task.Created, task.Raised);
        Assert.Empty(task.Sessions);
        Assert.Empty(task.Comments);
    }

    // Task 12: the two flags and the manual order are saved, still version 2 (they are optional fields, so an older
    // version 2 build reads the file and ignores them).
    [Fact]
    public void The_flags_and_the_order_round_trip()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => t with { Important = i == 0, Urgent = i == 1, Rank = 2.5 - i }).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(board.Tasks.Select(t => (t.Important, t.Urgent, t.Rank)), loaded.Tasks.Select(t => (t.Important, t.Urgent, t.Rank)));
        var text = File.ReadAllText(TasksPath);
        Assert.Contains("\"version\": 2", text);
        Assert.Contains("\"important\": true", text);
        Assert.Contains("\"urgent\": true", text);
        Assert.Contains("\"rank\": 2.5", text);
    }

    // The task-issue button's Unclaimed mark (TaskItem.Unclaimed): written only when true, so a file of ordinary tasks does
    // not change, and read back as set.
    [Fact]
    public void Unclaimed_round_trips_and_is_left_out_when_false()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        Assert.True(store.Save(board).IsSuccess);
        Assert.DoesNotContain("unclaimed", File.ReadAllText(TasksPath));

        board = new TaskBoard(board.Tasks.Select((t, i) => t with { Unclaimed = i == 0 }).ToArray());
        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(board.Tasks.Select(t => t.Unclaimed), loaded.Tasks.Select(t => t.Unclaimed));
        Assert.Contains("\"unclaimed\": true", File.ReadAllText(TasksPath));
    }

    // Server-first placement PR 3: where a task's sessions start (TaskItem.StartOn), an optional `startOn` written only when
    // set, read back as typed.
    [Fact]
    public void Start_on_round_trips_and_is_left_out_when_none()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        Assert.True(store.Save(board).IsSuccess);
        Assert.DoesNotContain("startOn", File.ReadAllText(TasksPath));

        board = new TaskBoard(board.Tasks.Select((t, i) => i == 0 ? t with { StartOn = "IT-PC094" } : t).ToArray());
        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(board.Tasks.Select(t => t.StartOn), loaded.Tasks.Select(t => t.StartOn));
        Assert.Contains("\"startOn\": \"IT-PC094\"", File.ReadAllText(TasksPath));
    }

    // Goals plan, Task 2: the goal a task counts toward is an optional `goalId` on the task, still version 2.
    [Fact]
    public void The_goal_round_trips()
    {
        var store = new JsonTaskStore(dir);
        var goal = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 0 ? t : t with { GoalId = goal }).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(board.Tasks.Select(t => t.GoalId), loaded.Tasks.Select(t => t.GoalId));
        var text = File.ReadAllText(TasksPath);
        Assert.Contains("\"version\": 2", text);
        Assert.Contains("\"goalId\": \"cccccccc-0000-0000-0000-000000000001\"", text);
        Assert.Contains("\"goalId\": null", text);
    }

    // Subtasks (docs/superpowers/specs/2026-11-24-subtasks-design.md, "The link"): the parent task is an optional
    // `parentId` on the task, still version 2, as `goalId` is.
    [Fact]
    public void The_parent_round_trips()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        var parent = board.Tasks[0].Id;
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { ParentId = parent } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(board.Tasks.Select(t => t.ParentId), loaded.Tasks.Select(t => t.ParentId));
        var text = File.ReadAllText(TasksPath);
        Assert.Contains($"\"parentId\": \"{parent}\"", text);
        Assert.Contains("\"parentId\": null", text);
    }

    // Task links (2026-11-25-task-links-design.md): duplicateOf and related round-trip, and a task without links writes
    // null for both, so a file without links reads the same.
    [Fact]
    public void Duplicate_and_related_links_round_trip()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        var first = board.Tasks[0].Id;
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { Status = TaskStatus.Closed, DuplicateOf = first, Related = [first] } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(board.Tasks.Select(t => t.DuplicateOf), loaded.Tasks.Select(t => t.DuplicateOf));
        Assert.Equal(board.Tasks.Select(t => string.Join(",", t.Related)), loaded.Tasks.Select(t => string.Join(",", t.Related)));
        var text = File.ReadAllText(TasksPath);
        Assert.Contains($"\"duplicateOf\": \"{first}\"", text);
        Assert.Contains("\"related\": null", text);
    }

    // A file written before subtasks has no parentId: every task reads as having no parent.
    [Fact]
    public void A_file_without_parent_ids_reads_as_no_parent()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\""));

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.True(loaded.Value.Tasks.Single().ParentId.HasNoValue);
    }

    // A hand-edited file whose parentId names no task still loads, the link kept as written: nothing prunes on load
    // (the same reasoning as GoalId), and TaskBoard.Family reads a missing parent as none.
    [Fact]
    public void A_parent_id_naming_no_task_loads_and_is_kept()
    {
        Directory.CreateDirectory(dir);
        var missing = "dddddddd-0000-0000-0000-000000000001";
        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\"").Replace("\"workspaceId\": null,", $"\"workspaceId\": null, \"parentId\": \"{missing}\","));

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.Equal(Maybe.From(Guid.Parse(missing)), loaded.Value.Tasks.Single().ParentId);
    }

    // A file written before goals has no goalId at all: every task reads as belonging to no goal.
    [Fact]
    public void A_file_without_goal_ids_reads_as_no_goal()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\""));

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess, loaded.IsFailure ? loaded.Error : "");
        Assert.True(loaded.Value.Tasks.Single().GoalId.HasNoValue);
    }

    // A task Deskbar made for a session nobody had given a task (TaskBoard.AdoptSession) says so in `adopted`, so the
    // mark survives a restart and an empty adopted task can still be cleared when its session joins its own task. A
    // file written before the mark existed reads every task as not adopted.
    [Fact]
    public void Adopted_round_trips_and_defaults_to_false()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { Adopted = true } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal([false, true, false], loaded.Tasks.Select(t => t.Adopted));
        Assert.Contains("\"adopted\": true", File.ReadAllText(TasksPath));

        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\""));
        Assert.False(new JsonTaskStore(dir).Load().Value.Tasks.Single().Adopted);
    }

    // Deskbar-reports #181: the ids a task went by before, and the one whose seal it carries, survive a restart, or the
    // session's keep-warms would stop matching its briefing after one; a file without them reads as none.
    [Fact]
    public void Former_ids_and_the_seal_id_round_trip_and_default_to_none()
    {
        var store = new JsonTaskStore(dir);
        var was = Guid.NewGuid();
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { FormerIds = [was], SealId = was } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value.Tasks;

        Assert.Equal([was], loaded[1].FormerIds);
        Assert.Equal(was, loaded[1].SealedAs);
        Assert.Empty(loaded[0].FormerIds);
        Assert.Equal(loaded[0].Id, loaded[0].SealedAs);
    }

    // Deskbar-reports #203: the line a session wrote survives a restart while a waiting start's line covers it, and with it
    // whether an earlier run wrote it; a file without it reads as none.
    [Fact]
    public void The_line_a_session_wrote_round_trips_and_defaults_to_none()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { SessionLine = new SessionLine("Last reminder 09:00", Carried: true) } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value.Tasks;

        Assert.Equal(new SessionLine("Last reminder 09:00", Carried: true), loaded[1].SessionLine.Value);
        Assert.True(loaded[0].SessionLine.HasNoValue);
    }

    // Deskbar task c5629563: the pull requests whose deploy a task was told about survive a restart (Deskbar restarts several
    // times a day, and each would tell every waiting session about the next deploy again), and a file without them reads
    // as none told.
    [Fact]
    public void The_told_deploy_pull_requests_round_trip_and_default_to_none()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { DeployNoticed = ["appifysheets/portal#302"] } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(["appifysheets/portal#302"], loaded.Tasks[1].DeployNoticed);
        Assert.Empty(loaded.Tasks[0].DeployNoticed);
        Assert.Single(File.ReadAllText(TasksPath).Split("\"deployNoticed\"").Skip(1));

        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\""));
        Assert.Empty(new JsonTaskStore(dir).Load().Value.Tasks.Single().DeployNoticed);
    }

    // Deskbar task bfa53bb3: the move offer survives a restart, both the task's "offered once" mark and the comment's
    // target workspace, so a restart neither offers again nor loses the buttons. A file without them reads as never offered.
    [Fact]
    public void A_move_offer_round_trips_and_a_file_without_it_reads_as_none()
    {
        var store = new JsonTaskStore(dir);
        var target = Guid.NewGuid();
        var offer = new TaskComment(Guid.NewGuid(), TaskComment.DeskbarAuthor, DateTimeOffset.UtcNow, "Looks like core-api's") { OffersMove = target };
        // Deskbar task 19b09bce: a line saying Deskbar moved the task, naming where it came from.
        var moved = new TaskComment(Guid.NewGuid(), TaskComment.DeskbarAuthor, DateTimeOffset.UtcNow, "Moved here from GPH") { OffersMove = target, MovedHere = true };
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { MoveOffered = true, Comments = [offer, moved] } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal([false, true, false], loaded.Tasks.Select(t => t.MoveOffered));
        Assert.Equal(target, loaded.Tasks[1].Comments[0].OffersMove.Value);
        Assert.Equal([false, true], loaded.Tasks[1].Comments.Select(c => c.MovedHere));

        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\""));
        Assert.False(new JsonTaskStore(dir).Load().Value.Tasks.Single().MoveOffered);
    }

    // TaskItem.AnsweredInReply survives a restart (RepliedTasks.LastWordIsYours reads it where the turn maps are empty). A
    // task without it writes no field, and a file written before it existed, or one with a wrong-typed value, reads as none.
    [Fact]
    public void AnsweredInReply_round_trips_and_a_file_without_it_reads_as_none()
    {
        var store = new JsonTaskStore(dir);
        var answered = T0.AddMinutes(9);
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { AnsweredInReply = answered } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal([Maybe<DateTimeOffset>.None, answered, Maybe<DateTimeOffset>.None], loaded.Tasks.Select(t => t.AnsweredInReply));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(TasksPath), "\"answeredInReply\""));

        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\""));
        Assert.True(new JsonTaskStore(dir).Load().Value.Tasks.Single().AnsweredInReply.HasNoValue);

        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\"").Replace("\"workspaceId\": null,", "\"workspaceId\": null, \"answeredInReply\": \"soon\","));
        Assert.True(new JsonTaskStore(dir).Load().Value.Tasks.Single().AnsweredInReply.HasNoValue);
    }

    // Task e487e2e6: the words the user typed before a session renamed the task survive a restart. A task without them
    // writes no field, and a file written before the field existed (or with a wrong-typed one) reads as none.
    [Fact]
    public void First_words_round_trip_and_an_older_file_reads_as_none()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1 ? t with { FirstWords = "Fix the **bar**, it jumps\nand more" } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(["", "Fix the **bar**, it jumps\nand more", ""], loaded.Tasks.Select(t => t.FirstWords));
        Assert.Equal(1, File.ReadAllText(TasksPath).Split("\"firstWords\"").Length - 1);

        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\""));
        Assert.Equal("", new JsonTaskStore(dir).Load().Value.Tasks.Single().FirstWords);

        File.WriteAllText(TasksPath, Version2(status: "\"Backlog\"").Replace("\"workspaceId\": null,", "\"workspaceId\": null, \"firstWords\": 7,"));
        Assert.Equal("", new JsonTaskStore(dir).Load().Value.Tasks.Single().FirstWords);
    }

    // Deskbar task dc117467: the sessions that stood down for a task's holder survive a restart, so the poll still knows
    // them and does not adopt them; a task without any writes no field.
    [Fact]
    public void Handed_over_sessions_round_trip_and_others_write_nothing()
    {
        var store = new JsonTaskStore(dir);
        var at = T0.AddMinutes(4);
        var board = new TaskBoard(Sample().Tasks.Select((t, i) => i == 1
            ? t with { HandedOver = [new TaskSession("s9", @"C:\repos\X", at, at)] }
            : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        var handed = Assert.Single(loaded.Tasks[1].HandedOver);
        Assert.Equal(("s9", @"C:\repos\X", at), (handed.Id, handed.Folder, handed.Joined));
        Assert.Equal(at, handed.Ended.GetValueOrDefault());
        Assert.True(loaded.Knows("s9"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(TasksPath), "\"handedOver\""));
    }

    // Deskbar task efab8102: a batch stays a batch across a restart, so its subtasks still get no session of their own; a
    // plain task writes no field.
    [Fact]
    public void A_batch_round_trips_and_others_write_nothing()
    {
        var store = new JsonTaskStore(dir);
        var board = new TaskBoard(Sample().Tasks.Select((t, i) => i == 1 ? t with { Batch = true } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.True(loaded.Tasks[1].Batch);
        Assert.False(loaded.Tasks[0].Batch);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(TasksPath), "\"batch\""));
    }

    // TaskItem.Brief (task-issue design spec): the session's brief and its time survive a restart; a task without one
    // writes no field.
    [Fact]
    public void A_brief_reads_back()
    {
        var store = new JsonTaskStore(dir);
        var board = new TaskBoard(Sample().Tasks.Select((t, i) => i == 1 ? t with { Brief = new TaskBrief("Chose **A**", T0.AddHours(1)) } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal("Chose **A**", loaded.Tasks[1].Brief.Value.Text);
        Assert.Equal(T0.AddHours(1), loaded.Tasks[1].Brief.Value.At);
        Assert.False(loaded.Tasks[0].Brief.HasValue);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(TasksPath), "\"brief\""));
    }

    // Sort-out session: a task being sorted out keeps the flag across a restart, so its add-box session is still known as
    // the sorting one afterwards. Stored as an optional `sortingOut`.
    [Fact]
    public void A_sorting_out_flag_reads_back()
    {
        var store = new JsonTaskStore(dir);
        var board = new TaskBoard(Sample().Tasks.Select((t, i) => i == 1 ? t with { SortingOut = true } : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.True(loaded.Tasks[1].SortingOut);
        Assert.False(loaded.Tasks[0].SortingOut);
    }

    // A task that is not being sorted out writes no field at all, so files stay as small as before and an older build
    // reads them unchanged.
    [Fact]
    public void A_task_not_sorting_out_writes_no_flag()
    {
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(Sample()).IsSuccess);

        Assert.DoesNotContain("sortingout", File.ReadAllText(TasksPath), StringComparison.OrdinalIgnoreCase);
    }

    // Ruling 19: a session /clear replaced keeps the mark across a restart, so the keeper still leaves it alone after a
    // reboot. A session without it writes no field, and a file written before it existed reads as not replaced.
    [Fact]
    public void A_replaced_session_round_trips_and_others_write_nothing()
    {
        var store = new JsonTaskStore(dir);
        var board = Sample();
        var cleared = T0.AddMinutes(3);
        board = new TaskBoard(board.Tasks.Select((t, i) => i == 1
            ? t with { Sessions = t.Sessions.Select(s => s.Id == "s1" ? s with { ReplacedAt = cleared } : s).ToArray() }
            : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value.Tasks[1].Sessions;

        Assert.Equal(cleared, loaded.Single(s => s.Id == "s1").ReplacedAt.GetValueOrDefault());
        Assert.False(loaded.Single(s => s.Id == "s2").Replaced);
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(TasksPath), "\"replacedAt\""));

        File.WriteAllText(TasksPath, Version2(status: "\"InProgress\""));
        Assert.All(new JsonTaskStore(dir).Load().Value.Tasks.SelectMany(t => t.Sessions), s => Assert.False(s.Replaced));
    }

    // FIELDS THIS BUILD DOES NOT KNOW, as an earlier build of this branch wrote them: a task's `wanted` and `switching`, a
    // session's `launchedWith` and `replacedBy`. The owner's own file may hold them. It loads with every task, session and
    // comment, and the next save drops the unknown fields. A session such a build marked replaced by a copy keeps its
    // `replacedAt`, so it reads exactly as a session /clear replaced: history, never the task's session. The copy, joined
    // after it, is the task's session, the one Deskbar goes to, and a /clear long after does not hand the task on.
    [Fact]
    public void A_file_with_fields_this_build_does_not_know_loads_whole_and_the_next_save_drops_them()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, """
            {
              "version": 2,
              "tasks": [
                {
                  "id": "aaaaaaaa-0000-0000-0000-000000000001",
                  "title": "Ship the fix",
                  "workspaceId": null,
                  "status": "InProgress",
                  "statusLine": "",
                  "question": null,
                  "created": "2026-11-26T09:00:00+04:00",
                  "updatedAt": "2026-11-26T09:10:00+04:00",
                  "raised": "2026-11-26T09:00:00+04:00",
                  "wanted": { "model": "sonnet", "effort": "low", "mode": "acceptEdits" },
                  "switching": { "from": "s1", "to": { "model": "sonnet", "effort": "low" }, "at": "2026-11-26T09:05:00+04:00",
                    "issued": "2026-11-26T09:05:01+04:00", "copy": "c2", "copyId": "c2-0000" },
                  "sessions": [
                    { "id": "s1", "folder": "C:/repos/TaskSpaces", "joined": "2026-11-26T09:00:00+04:00", "ended": "2026-11-26T09:05:10+04:00",
                      "replacedAt": "2026-11-26T09:05:10+04:00", "replacedBy": "c2-0000", "launchedWith": { "model": "opus" } },
                    { "id": "c2-0000", "folder": "C:/repos/TaskSpaces", "joined": "2026-11-26T09:05:10+04:00", "ended": null,
                      "launchedWith": { "model": "sonnet", "effort": "low", "mode": "acceptEdits" } }
                  ],
                  "comments": [
                    { "id": "bbbbbbbb-0000-0000-0000-000000000001", "sessionId": "s1", "at": "2026-11-26T09:01:00+04:00", "markdown": "Started" },
                    { "id": "bbbbbbbb-0000-0000-0000-000000000002", "sessionId": null, "at": "2026-11-26T09:05:10+04:00", "markdown": "Now on Sonnet" }
                  ]
                },
                {
                  "id": "aaaaaaaa-0000-0000-0000-000000000002",
                  "title": "Write the plan",
                  "workspaceId": null,
                  "status": "Backlog",
                  "statusLine": "",
                  "question": null,
                  "created": "2026-11-26T09:00:00+04:00",
                  "updatedAt": "2026-11-26T09:00:00+04:00",
                  "raised": "2026-11-26T09:00:00+04:00",
                  "wanted": {},
                  "switching": { "from": "s3", "to": {}, "at": "2026-11-26T09:00:00+04:00" },
                  "sessions": [ { "id": "s3", "folder": "C:/repos/Other", "joined": "2026-11-26T09:00:00+04:00", "ended": null, "launchedWith": "opus", "replacedBy": 5 } ],
                  "comments": []
                }
              ]
            }
            """);

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess);
        var board = loaded.Value;
        Assert.Equal(2, board.Tasks.Count);
        var task = board.Tasks[0];
        Assert.Equal(["s1", "c2-0000"], task.Sessions.Select(s => s.Id));
        Assert.Equal(["Started", "Now on Sonnet"], task.Comments.Select(c => c.Markdown));
        Assert.Equal(["s3"], board.Tasks[1].Sessions.Select(s => s.Id));
        Assert.True(board.Tasks[1].Sessions.Single().IsLive);
        Assert.False(board.Tasks[1].Sessions.Single().Replaced);

        // The replaced mark: the old session is history, the copy is the task's session.
        var old = task.Sessions[0];
        Assert.True(old.Replaced);
        Assert.False(old.IsLive);
        Assert.True(task.Sessions[1].IsLive);
        Assert.Equal("c2-0000", TaskViews.SessionToGoTo(task).Value.Id);
        Assert.Equal(task.Id, board.TaskOf("c2-0000").Value.Id);
        Assert.True(board.TaskOf("s1").HasNoValue);
        Assert.True(board.ClearedTaskIn(_ => true, DateTimeOffset.Parse("2026-11-27T09:00:00+04:00", System.Globalization.CultureInfo.InvariantCulture)).HasNoValue);
        // The list showing the old session still running brings it back to life, but as a replaced one: still not the task's.
        var listed = board.Reconcile([new ClaudeAgent("s1", Maybe<string>.None, "C:/repos/TaskSpaces", true, false, ""),
            new ClaudeAgent("c2-0000", Maybe<string>.None, "C:/repos/TaskSpaces", true, false, ""),
            new ClaudeAgent("s3", Maybe<string>.None, "C:/repos/Other", true, false, "")],
            DateTimeOffset.Parse("2026-11-26T09:20:00+04:00", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("c2-0000", TaskViews.SessionToGoTo(listed.Tasks[0]).Value.Id);
        Assert.True(listed.Tasks[0].Sessions[0].Replaced);

        Assert.True(new JsonTaskStore(dir).Save(board).IsSuccess);
        var text = File.ReadAllText(TasksPath);
        foreach (var key in new[] { "wanted", "switching", "launchedWith", "replacedBy" })
            Assert.DoesNotContain($"\"{key}\"", text);
        var again = new JsonTaskStore(dir).Load().Value;
        Assert.Equal(board.Tasks.SelectMany(t => t.Sessions).Select(s => (s.Id, s.Joined, s.Ended, s.ReplacedAt)),
            again.Tasks.SelectMany(t => t.Sessions).Select(s => (s.Id, s.Joined, s.Ended, s.ReplacedAt)));
        Assert.Equal(board.Tasks.SelectMany(t => t.Comments).Select(c => c.Id), again.Tasks.SelectMany(t => t.Comments).Select(c => c.Id));
    }

    // A version 2 file written before the order existed has no rank: the tasks come back in the order the bar showed
    // them then (Waiting on you, then Done, then the rest, each latest raised first), so the first start of this build
    // moves no line. No flags means quadrant IV for every task.
    [Fact]
    public void A_file_without_ranks_keeps_the_order_it_had()
    {
        Directory.CreateDirectory(dir);
        static string Task(int n, string status, int minute) => $$"""
            { "id": "aaaaaaaa-0000-0000-0000-00000000000{{n}}", "title": "t{{n}}", "status": "{{status}}",
              "created": "2026-11-22T09:00:00+00:00", "updatedAt": "2026-11-22T09:00:00+00:00",
              "raised": "2026-11-22T09:{{minute:D2}}:00+00:00" }
            """;
        File.WriteAllText(TasksPath, $$"""
            { "version": 2, "tasks": [ {{Task(1, "Backlog", 1)}}, {{Task(2, "Done", 2)}}, {{Task(3, "InProgress", 3)}},
              {{Task(4, "Done", 4)}}, {{Task(5, "Backlog", 5)}} ] }
            """);

        var board = new JsonTaskStore(dir).Load().Value;

        Assert.Equal(["t4", "t2", "t5", "t3", "t1"], board.Pile().Select(t => t.Title));
        Assert.All(board.Tasks, t => Assert.Equal(Quadrant.IV, t.Quadrant));
        // Once loaded, the order is the stored one: a drop is relative to these ranks, and a save writes them.
        Assert.True(new JsonTaskStore(dir).Save(board).IsSuccess);
        Assert.Equal(["t4", "t2", "t5", "t3", "t1"], new JsonTaskStore(dir).Load().Value.Pile().Select(t => t.Title));
    }

    // Task f41d7857: the Waiting on you block's own order is saved as an optional `pin`, still version 2. A file from
    // before it reads as the latest raised on top, the block's order then, and a new ask still lands above those.
    [Fact]
    public void The_waiting_pin_round_trips_and_a_file_without_pins_keeps_the_latest_ask_on_top()
    {
        Directory.CreateDirectory(dir);
        static string Task(int n, int minute) => $$"""
            { "id": "aaaaaaaa-0000-0000-0000-00000000000{{n}}", "title": "t{{n}}", "status": "WaitingOnYou",
              "question": "q{{n}}", "created": "2026-11-22T09:00:00+00:00", "updatedAt": "2026-11-22T09:00:00+00:00",
              "raised": "2026-11-22T09:{{minute:D2}}:00+00:00" }
            """;
        File.WriteAllText(TasksPath, $$"""
            { "version": 2, "tasks": [ {{Task(1, 1)}}, {{Task(2, 3)}}, {{Task(3, 2)}} ] }
            """);

        var board = new JsonTaskStore(dir).Load().Value;
        Assert.Equal(["t2", "t3", "t1"], board.PinnedPart(TaskStatus.WaitingOnYou).Select(t => t.Title));

        var at = new DateTimeOffset(2026, 11, 22, 10, 0, 0, TimeSpan.Zero);
        board = board.PlacePinned(board.Tasks.Single(t => t.Title == "t1").Id, TaskPlace.Top, at).Value;
        board = board.Ask(board.Tasks.Single(t => t.Title == "t3").Id, "again", at).Value;
        Assert.Equal(["t3", "t1", "t2"], board.PinnedPart(TaskStatus.WaitingOnYou).Select(t => t.Title));

        Assert.True(new JsonTaskStore(dir).Save(board).IsSuccess);
        Assert.Contains("\"pin\":", File.ReadAllText(TasksPath));
        Assert.Equal(["t3", "t1", "t2"], new JsonTaskStore(dir).Load().Value.PinnedPart(TaskStatus.WaitingOnYou).Select(t => t.Title));
    }

    // One version 2 task in local (+04:00) time, with a session and a comment, as a person might edit it.
    static string Version2(string status) => $$"""
        {
          "version": 2,
          "tasks": [
            {
              "id": "aaaaaaaa-0000-0000-0000-000000000001",
              "title": "Tasks redesign",
              "workspaceId": null,
              "status": {{status}},
              "statusLine": "",
              "question": null,
              "created": "2026-11-22T09:00:00+04:00",
              "updatedAt": "2026-11-22T09:00:00+04:00",
              "raised": "2026-11-22T09:00:00+04:00",
              "sessions": [ { "id": "s1", "folder": "C:/repos/TaskSpaces", "joined": "2026-11-22T09:00:00+04:00", "ended": null } ],
              "comments": [ { "id": "bbbbbbbb-0000-0000-0000-000000000001", "sessionId": "s1", "at": "2026-11-22T09:00:00+04:00", "markdown": "Hi" } ]
            }
          ]
        }
        """;

    [Fact]
    public void A_missing_file_is_an_empty_board()
    {
        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess);
        Assert.Empty(loaded.Value.Tasks);
    }

    [Fact]
    public void An_empty_tasks_list_is_an_empty_board()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, """{ "version": 2, "tasks": [] }""");

        var loaded = new JsonTaskStore(dir).Load();

        Assert.True(loaded.IsSuccess);
        Assert.Empty(loaded.Value.Tasks);
    }

    [Fact]
    public void A_corrupt_file_falls_back_to_previous()
    {
        var store = new JsonTaskStore(dir);
        var a = Sample();
        store.Save(a);
        store.Save(new TaskBoard(a.Tasks.Take(1).ToArray()));
        File.WriteAllText(TasksPath, "{not json");

        var loaded = store.Load();

        Assert.True(loaded.IsSuccess);
        Assert.Equal(a.Tasks.Count, loaded.Value.Tasks.Count);
    }

    // The quarantined copies of tasks.json (and of its previous copy) a failed Load moved aside: <prefix>.<stamp>.bak,
    // the stamp starting with the year, which tells tasks.json's own copies from tasks.json.previous's.
    string[] Quarantined(string prefix) =>
        Directory.GetFiles(dir, prefix + ".*.bak").Where(f => Path.GetFileName(f).StartsWith(prefix + ".2", StringComparison.Ordinal)).ToArray();

    // With both copies unreadable, Load fails and the board starts empty, so the next two saves would write over both
    // files. The unreadable files are moved aside on the failed Load, so what was in them survives every later save.
    [Fact]
    public void Both_copies_unreadable_are_kept_aside_before_the_next_save()
    {
        var store = new JsonTaskStore(dir);
        store.Save(Sample());
        store.Save(Sample());
        File.WriteAllText(TasksPath, "{latest, not json");
        File.WriteAllText(TasksPath + ".previous", "{previous, not json");

        var loaded = store.Load();
        Assert.True(loaded.IsFailure);

        Assert.True(store.Save(Sample()).IsSuccess);
        Assert.True(store.Save(Sample()).IsSuccess);

        var latest = Assert.Single(Quarantined("tasks.json"));
        Assert.Equal("{latest, not json", File.ReadAllText(latest));
        var previous = Assert.Single(Quarantined("tasks.json.previous"));
        Assert.Equal("{previous, not json", File.ReadAllText(previous));
        Assert.Contains(Path.GetFileName(latest), loaded.Error);
    }

    // The same with no previous copy at all: an unreadable tasks.json on its own is still kept.
    [Fact]
    public void An_unreadable_file_without_a_previous_copy_is_kept_aside()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(TasksPath, "\0\0\0\0");
        var store = new JsonTaskStore(dir);

        Assert.True(store.Load().IsFailure);
        Assert.True(store.Save(Sample()).IsSuccess);

        Assert.Equal("\0\0\0\0", File.ReadAllText(Assert.Single(Quarantined("tasks.json"))));
    }

    [Fact]
    public void A_save_that_cannot_write_is_a_failure()
    {
        // The store's folder is a FILE, so creating the folder (and writing into it) cannot succeed.
        Directory.CreateDirectory(dir);
        var blocked = Path.Combine(dir, "not-a-folder");
        File.WriteAllText(blocked, "");

        var saved = new JsonTaskStore(blocked).Save(Sample());

        Assert.True(saved.IsFailure);
        Assert.Contains("tasks.json", saved.Error);
    }
    // Deskbar's own thread lines have an author of their own (TaskComment.DeskbarAuthor), kept through a save. A file saved
    // before that has them with no author, Petre's, and the load gives the ones only Deskbar writes back to Deskbar.
    [Fact]
    public void Deskbar_lines_keep_their_author_and_old_ones_are_given_back_to_deskbar()
    {
        var store = new JsonTaskStore(dir);
        var task = new TaskItem(Guid.NewGuid(), "t", Maybe<Guid>.None, TaskStatus.Done, "", Maybe<string>.None, T0, T0, T0, [],
        [
            new TaskComment(Guid.NewGuid(), TaskComment.DeskbarAuthor, T0, "Stopped by Deskbar at 09:20, since the task is finished."),
            new TaskComment(Guid.NewGuid(), Maybe<string>.None, T0, "Resumed by Deskbar at 10:05."),
            new TaskComment(Guid.NewGuid(), Maybe<string>.None, T0, "Deskbar could not resume this session at 10:06:\n\nno"),
            new TaskComment(Guid.NewGuid(), Maybe<string>.None, T0, "Session 1234 was resumed, but Claude Code did not list it within 12 seconds, so no window was opened on it."),
            new TaskComment(Guid.NewGuid(), Maybe<string>.None, T0, "I think Deskbar could do better here"),
            new TaskComment(Guid.NewGuid(), "s1", T0, "Resumed by Deskbar at 10:07."),
        ]);

        Assert.True(store.Save(new TaskBoard([task])).IsSuccess);
        var comments = store.Load().Value.Tasks.Single().Comments;

        Assert.Equal([true, true, true, true, false, false], comments.Select(c => c.ByDeskbar));
        // Petre's own words stay his, and a session's line stays the session's whatever it says.
        Assert.True(comments[4].SessionId.HasNoValue);
        Assert.Equal("s1", comments[5].SessionId.Value);
        Assert.Equal([false, false, false, false, false, true], comments.Select(c => c.BySession));
    }

    // A task holding an unsettled old-wording Deskbar set-aside note, saved straight through the store (TaskBoard's
    // constructor does not fold), so the file carries the note unsettled. Task aa42794f.
    static TaskItem WithOldSetAsideNote(Maybe<string> setAside) =>
        new TaskItem(Guid.NewGuid(), "Tasks panel", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None,
            T0, T0.AddMinutes(30), T0, [], [new TaskComment(Guid.NewGuid(), TaskComment.DeskbarAuthor, T0.AddMinutes(5),
                "Deskbar set the question aside at 10:05: Claude is working on the task again after your reply.")])
        { QuestionSetAside = setAside };

    [Fact]
    public void An_unsettled_set_aside_note_without_a_set_aside_question_loads_folded_at_the_tasks_update_time()
    {
        var store = new JsonTaskStore(dir);
        var task = WithOldSetAsideNote(Maybe<string>.None);
        Assert.True(store.Save(new TaskBoard([task])).IsSuccess);

        var loaded = store.Load().Value.Tasks.Single();

        Assert.Equal(task.UpdatedAt, loaded.Comments.Single().Settled.Value);
    }

    [Fact]
    public void An_unsettled_set_aside_note_with_a_set_aside_question_loads_unsettled()
    {
        var store = new JsonTaskStore(dir);
        Assert.True(store.Save(new TaskBoard([WithOldSetAsideNote("Merge it?")])).IsSuccess);

        var loaded = store.Load().Value.Tasks.Single();

        Assert.True(loaded.QuestionSetAside.HasValue);
        Assert.True(loaded.Comments.Single().Settled.HasNoValue);
    }

    // Deskbar-reports #32: the mark End leaves on a session survives a save and a load, and an unmarked one writes no key.
    [Fact]
    public void A_session_the_user_ended_keeps_its_mark_through_a_save_and_a_load()
    {
        var dir = Path.Combine(Path.GetTempPath(), "deskbar-endedbyuser-" + Guid.NewGuid().ToString("N"));
        try
        {
            var at = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);
            var id = Guid.NewGuid();
            var created = TaskBoard.Empty.Create("Fix the bar", Maybe<Guid>.None,
                new TaskSession("s1", @"C:\repos\Deskbar", at, Maybe<DateTimeOffset>.None), at, id).Value.Board;
            var store = new JsonTaskStore(dir);

            Assert.True(store.Save(created).IsSuccess);
            Assert.DoesNotContain("EndedByUser", string.Concat(Directory.GetFiles(dir, "*.json").Select(File.ReadAllText)),
                StringComparison.OrdinalIgnoreCase);

            Assert.True(store.Save(created.EndedByUser(id, "s1", at.AddMinutes(5)).Value).IsSuccess);
            var session = store.Load().Value.Tasks.Single(t => t.Id == id).Sessions.Single();

            Assert.Equal(at.AddMinutes(5), session.EndedByUserAt.Value);
            Assert.True(session.EndedByUser);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // Deskbar task 7aeaa377: the moved mark survives a restart, and a session without it writes no field.
    [Fact]
    public void A_moved_session_round_trips_and_others_write_nothing()
    {
        var store = new JsonTaskStore(dir);
        var moved = T0.AddMinutes(3);
        var board = new TaskBoard(Sample().Tasks.Select((t, i) => i == 1
            ? t with { Sessions = t.Sessions.Select(s => s.Id == "s1" ? s with { MovedAt = moved } : s).ToArray() }
            : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value.Tasks[1].Sessions;

        Assert.Equal(moved, loaded.Single(s => s.Id == "s1").MovedAt.GetValueOrDefault());
        Assert.False(loaded.Single(s => s.Id == "s2").Moved);
        Assert.Single(Directory.GetFiles(dir, "tasks.json").Select(File.ReadAllText),
            text => text.Split("movedAt").Length == 2);
    }

    // remote sessions step 3
    [Fact]
    public void A_hosted_session_round_trips_its_host_and_others_write_nothing()
    {
        var store = new JsonTaskStore(dir);
        var host = Guid.NewGuid();
        var board = new TaskBoard(Sample().Tasks.Select((t, i) => i == 1
            ? t with { Sessions = t.Sessions.Select(s => s.Id == "s1" ? s with { Host = host } : s).ToArray() }
            : t).ToArray());

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value.Tasks[1].Sessions;

        Assert.Equal(host, loaded.Single(s => s.Id == "s1").Host.Value);
        Assert.False(loaded.Single(s => s.Id == "s2").Hosted);
        Assert.Single(Directory.GetFiles(dir, "tasks.json").Select(File.ReadAllText),
            text => text.Split("\"host\"").Length == 2);
    }
}
