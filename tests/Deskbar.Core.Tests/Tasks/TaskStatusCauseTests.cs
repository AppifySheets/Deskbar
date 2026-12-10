using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// WHO MOVED A STATUS, AND WHY (Deskbar task 7cbffc3d; Petre: "why did this task close? did I?"). TaskService stamps every
// status change with the cause in effect (Because, UserActing, Automatically) and a reason read off the change (ReasonOf);
// the file keeps both; the chat line and the chip's tooltip say them (TaskStatusLog.Shown, Line, Tip); and `task show`
// prints the log. The case that started it: a session closing its own task as a duplicate, then its resume reopening it.
public sealed class TaskStatusCauseTests
{
    static readonly DateTimeOffset At = new(2026, 12, 4, 7, 6, 0, TimeSpan.Zero);
    const string Repo = @"C:\repos\TaskSpaces";

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    static TaskService Service(Func<bool>? userActing = null) =>
        new(new MemoryTaskStore(), () => At) { UserActing = userActing ?? (() => false) };

    static StatusChange Last(TaskService s, Guid id) => s.Board.Tasks.Single(t => t.Id == id).StatusLog[^1];

    // --- the cause in effect ---

    [Fact]
    public void A_change_with_no_cause_in_effect_names_no_one()
    {
        var s = Service();
        var note = s.AddNote("Soap", Maybe<Guid>.None).Value;
        s.Close(note.Id);

        var change = Last(s, note.Id);
        Assert.True(change.By.HasNoValue);
        Assert.True(change.Why.HasNoValue);
        Assert.Equal("Closed", TaskStatusLog.Line(change));
    }

    [Fact]
    public void The_users_own_input_names_him()
    {
        var s = Service(userActing: () => true);
        var note = s.AddNote("Soap", Maybe<Guid>.None).Value;
        s.Close(note.Id);

        Assert.Equal(StatusActor.You, Last(s, note.Id).By.Value);
        Assert.Equal("Closed by you", TaskStatusLog.Line(Last(s, note.Id)));
    }

    [Fact]
    public void An_entry_points_cause_wins_over_the_users_input_and_ends_with_its_handle()
    {
        var s = Service(userActing: () => true);
        var note = s.AddNote("Soap", Maybe<Guid>.None).Value;
        using (s.Because(new StatusCause(StatusActor.Claude) { Session = "695096b6-11de-476b-bb37-de2408298ecb" }))
            s.Close(note.Id);
        Assert.Equal(StatusActor.Claude, Last(s, note.Id).By.Value);
        Assert.Equal("695096b6-11de-476b-bb37-de2408298ecb", Last(s, note.Id).Session.Value);
        Assert.Equal("Closed by Claude (session 695096b6)", TaskStatusLog.Line(Last(s, note.Id)));

        s.Reopen(note.Id);
        Assert.Equal(StatusActor.You, Last(s, note.Id).By.Value);
    }

    [Fact]
    public void Deskbars_own_rule_names_Deskbar_only_when_nothing_else_is_in_effect()
    {
        var s = Service();
        var note = s.AddNote("Soap", Maybe<Guid>.None).Value;
        s.Automatically("when the deploy check found it running", () => s.SetStatus(note.Id, TaskStatus.Done));
        Assert.Equal(StatusActor.Deskbar, Last(s, note.Id).By.Value);
        Assert.Equal("Done by Deskbar when the deploy check found it running", TaskStatusLog.Line(Last(s, note.Id)));

        // The same rule run inside a command keeps the command's name.
        using (s.Because(new StatusCause(StatusActor.Command)))
            s.Automatically("when the deploy check found it running", () => s.SetStatus(note.Id, TaskStatus.InProgress));
        Assert.Equal(StatusActor.Command, Last(s, note.Id).By.Value);
        Assert.True(Last(s, note.Id).Why.HasNoValue);
    }

    [Fact]
    public void A_close_as_a_duplicate_says_of_what_with_a_link()
    {
        var s = Service();
        var original = s.AddNote("List lag", Maybe<Guid>.None).Value;
        var copy = s.AddNote("Session ended greeting", Maybe<Guid>.None).Value;
        s.MarkDuplicate(copy.Id, original.Id);

        var why = Last(s, copy.Id).Why.Value;
        Assert.StartsWith("as a duplicate of [List lag](", why);
        Assert.Contains(original.Id.ToString(), why);
        // The tooltip is plain text: the link keeps its words alone.
        Assert.Equal("Closed at 07:06 as a duplicate of List lag", TaskStatusLog.Tip(s.Board.Tasks.Single(t => t.Id == copy.Id), at => at.ToString("HH:mm")).Value);
    }

    // --- which changes get a chat line (option A) ---

    [Theory]
    [InlineData(TaskStatus.InProgress, TaskStatus.Closed, true, "Closed")]
    [InlineData(TaskStatus.InProgress, TaskStatus.Done, true, "Done")]
    [InlineData(TaskStatus.Closed, TaskStatus.InProgress, true, "Reopened")]
    [InlineData(TaskStatus.Done, TaskStatus.WaitingOnYou, true, "Reopened")]
    [InlineData(TaskStatus.Done, TaskStatus.Backlog, true, "Reopened to Backlog")]
    [InlineData(TaskStatus.InProgress, TaskStatus.Backlog, true, "Moved to Backlog")]
    [InlineData(TaskStatus.Backlog, TaskStatus.InProgress, false, "In progress")]
    [InlineData(TaskStatus.InProgress, TaskStatus.WaitingOnYou, false, "Waiting on you")]
    [InlineData(TaskStatus.WaitingOnYou, TaskStatus.InProgress, false, "In progress")]
    public void Only_closing_reopening_Done_and_Backlog_get_a_line(TaskStatus from, TaskStatus to, bool shown, string words)
    {
        var change = new StatusChange(At, from, to);
        Assert.Equal(shown, TaskStatusLog.Shown(change));
        Assert.Equal(words, TaskStatusLog.What(change));
    }

    [Fact]
    public void The_line_names_each_actor()
    {
        StatusChange By(StatusActor by) => new(At, TaskStatus.InProgress, TaskStatus.Closed) { By = by };
        Assert.Equal("Closed by the manager", TaskStatusLog.Line(By(StatusActor.Manager)));
        Assert.Equal("Closed by a Deskbar command", TaskStatusLog.Line(By(StatusActor.Command)));
        Assert.Equal("Closed by Deskbar when its session ended",
            TaskStatusLog.Line(By(StatusActor.Deskbar) with { Why = "when its session ended" }));
        Assert.Equal("Closed by Claude", TaskStatusLog.Line(By(StatusActor.Claude)));
    }

    [Fact]
    public void A_close_undone_at_once_draws_no_lines_but_stays_in_the_log()
    {
        var closed = new StatusChange(At, TaskStatus.InProgress, TaskStatus.Closed);
        var undone = new StatusChange(At.AddSeconds(4), TaskStatus.Closed, TaskStatus.InProgress);
        var later = new StatusChange(At.AddMinutes(5), TaskStatus.InProgress, TaskStatus.Done);
        Assert.Equal([later], TaskStatusLog.ShownOf([closed, undone, later]));

        // Reopened a while later, it was no slip: both lines show.
        var reopened = undone with { At = At.AddMinutes(10) };
        Assert.Equal([closed, reopened], TaskStatusLog.ShownOf([closed, reopened]));
    }

    // --- the file ---

    [Fact]
    public void Who_and_why_survive_the_file_and_an_old_entry_reads_with_neither()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deskbar-cause-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonTaskStore(folder);
            var attributed = new StatusChange(At, TaskStatus.InProgress, TaskStatus.Closed)
            {
                By = StatusActor.Claude, Session = "s1", Why = "as a duplicate of [x](https://deskbar.app/task#1)",
            };
            var old = new StatusChange(At.AddMinutes(1), TaskStatus.Closed, TaskStatus.InProgress);
            var task = new TaskItem(Guid.NewGuid(), "Logged", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, At, At, At, [], [])
            {
                StatusLog = [attributed, old],
            };
            Assert.True(store.Save(new TaskBoard([task])).IsSuccess);

            var text = File.ReadAllText(Path.Combine(folder, "tasks.json"));
            Assert.Contains("\"claude\"", text);
            // An entry nobody named stays as short as before.
            Assert.Equal(1, (text.Length - text.Replace("\"by\"", "").Length) / "\"by\"".Length);
            Assert.Equal(task.StatusLog, store.Load().Value.Tasks.Single().StatusLog);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void An_unknown_actor_in_the_file_reads_as_no_one()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deskbar-cause-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new JsonTaskStore(folder);
            var task = new TaskItem(Guid.NewGuid(), "Logged", Maybe<Guid>.None, TaskStatus.Closed, "", Maybe<string>.None, At, At, At, [], [])
            {
                StatusLog = [new StatusChange(At, TaskStatus.InProgress, TaskStatus.Closed) { By = StatusActor.You }],
            };
            Assert.True(store.Save(new TaskBoard([task])).IsSuccess);
            var path = Path.Combine(folder, "tasks.json");
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"you\"", "\"robot\""));

            Assert.True(store.Load().Value.Tasks.Single().StatusLog.Single().By.HasNoValue);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }

    // --- the pipe ---

    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly TaskService tasks = Service();

    static readonly TaskSessionCommands Sessions = new(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success());

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    ControlReply Run(WorkspaceManager manager, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, taskSessions: Sessions).Execute(args);

    [Fact]
    public void A_sessions_own_close_as_a_duplicate_names_the_session_and_task_show_prints_it()
    {
        var manager = Started();
        var original = tasks.AddNote("List lag", Maybe<Guid>.None).Value;
        var own = tasks.Create("Session ended greeting", Maybe<Guid>.None, tasks.NewSession("s1", Repo)).Value;

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "duplicate-of", original.Id.ToString()[..8], "--session", "s1", "--from", Repo).ExitCode);

        var change = Last(tasks, own.Id);
        Assert.Equal(StatusActor.Claude, change.By.Value);
        Assert.Equal("s1", change.Session.Value);
        var shown = JsonDocument.Parse(Run(manager, "task", "show", own.Id.ToString()[..8]).Output).RootElement;
        var entry = shown.GetProperty("statusLog").EnumerateArray().Last();
        Assert.Equal("closed", entry.GetProperty("to").GetString());
        Assert.Equal("claude", entry.GetProperty("by").GetString());
        Assert.Equal("s1", entry.GetProperty("session").GetString());
        Assert.StartsWith("as a duplicate of [List lag]", entry.GetProperty("why").GetString());
    }

    [Fact]
    public void A_close_by_id_is_a_command()
    {
        var manager = Started();
        var note = tasks.AddNote("Soap", Maybe<Guid>.None).Value;

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "close", note.Id.ToString()[..8]).ExitCode);

        Assert.Equal(StatusActor.Command, Last(tasks, note.Id).By.Value);
        // The cause ends with the request: the next change, made outside the pipe, names no one.
        tasks.Reopen(note.Id);
        Assert.True(Last(tasks, note.Id).By.HasNoValue);
    }
}
