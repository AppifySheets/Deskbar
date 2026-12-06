using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// A task's text is a short title and a brief below it (Deskbar task b329f56a, TaskText). Sessions put whole briefs on the
// title line, 400 to 1650 characters of it, because `task new -`, `later -`, `subtask -` and `add -` kept all of stdin as
// the title. Now the first line is the title and the lines after it the description; a session's title over 80
// characters is refused with a message saying where the rest goes; a one-line text behaves as before; the script form of
// `task add` (no --session) is split too but not limited.
public class RemoteControlTaskTextTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly TaskService tasks = new(new MemoryTaskStore(), () => new DateTimeOffset(2026, 12, 6, 12, 0, 0, TimeSpan.Zero));

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    const string Repo = @"C:\repos\TaskSpaces";

    const string Brief = "Line one of the brief.\n\nA second paragraph, with the steps:\n- first\n- second";

    static readonly string LongTitle = "Check the data of every product against the source and report the rows that differ in a table";

    static readonly TaskSessionCommands Sessions = new(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success());

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        manager.AddWorkspace("Deskbar");
        var window = new WindowInfo(new WindowHandle(0x10), 100, "Code", @"C:\VS Code\Code.exe", "main.cs - TaskSpaces - Visual Studio Code", null);
        desktops.WindowPlacements[window.Handle] = manager.State.Workspaces.Single(w => w.Name == "Deskbar").DesktopId!.Value;
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));
        return manager;
    }

    ControlReply Run(WorkspaceManager manager, params string[] args) =>
        new RemoteControl(manager, tasks: tasks, taskSessions: Sessions).Execute(args);

    ControlReply Said(WorkspaceManager manager, string session, params string[] form) =>
        Run(manager, ["task", .. form, "--session", session, "--from", Repo]);

    TaskItem Titled(string title) => tasks.Board.Tasks.Single(t => t.Title == title);

    // Session p1 working on a task of its own, for the forms that need one (later, subtask).
    TaskItem Working(WorkspaceManager manager) =>
        tasks.Create("Parent work", manager.State.Workspaces.Single(w => w.Name == "Deskbar").Id, tasks.NewSession("p1", Repo)).Value;

    // --- the split itself ---------------------------------------------------------------------------

    [Fact]
    public void One_line_is_a_title_and_nothing_else() =>
        Assert.Equal(new TaskText("Fix the bar", ""), TaskText.Parse("  Fix the bar  "));

    [Fact]
    public void The_first_line_is_the_title_and_the_rest_the_description() =>
        Assert.Equal(new TaskText("Fix the bar", Brief), TaskText.Parse("Fix the bar\n\n" + Brief + "\n\n"));

    [Fact]
    public void Leading_blank_lines_and_windows_line_breaks_are_skipped() =>
        Assert.Equal(new TaskText("Fix the bar", "The brief."), TaskText.Parse("\r\n  \r\nFix the bar\r\n\r\nThe brief.\r\n"));

    [Fact]
    public void A_blank_text_gives_an_empty_title() =>
        Assert.Equal(new TaskText("", ""), TaskText.Parse(" \n \n"));

    [Fact]
    public void A_sessions_title_may_have_80_characters_and_not_81()
    {
        Assert.True(TaskText.ForSession(new string('x', TaskText.SessionTitleLimit)).IsSuccess);
        var refused = TaskText.ForSession(new string('x', TaskText.SessionTitleLimit + 1));
        Assert.True(refused.IsFailure);
        Assert.Contains("at most 80 characters, and this one is 81", refused.Error);
        Assert.Contains("below the title become the task's description", refused.Error);
    }

    [Fact]
    public void Only_the_title_counts_toward_the_limit() =>
        Assert.True(TaskText.ForSession("Fix the bar\n\n" + new string('b', 2000)).IsSuccess);

    // --- the session forms ----------------------------------------------------------------------------

    [Fact]
    public void New_takes_the_first_line_as_the_title_and_the_rest_as_the_description()
    {
        var manager = Started();

        var reply = Said(manager, "s9", "new", "Fix the bar\n\n" + Brief);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(Brief, Titled("Fix the bar").Description);
    }

    [Fact]
    public void New_with_one_line_makes_a_task_with_no_description()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Ok, Said(manager, "s9", "new", "Fix the bar").ExitCode);
        Assert.Equal("", Titled("Fix the bar").Description);
    }

    [Fact]
    public void New_refuses_a_long_title_and_makes_nothing()
    {
        var manager = Started();

        var reply = Said(manager, "s9", "new", LongTitle + "\n\n" + Brief);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("at most 80 characters", reply.Output);
        Assert.Empty(tasks.Board.Tasks);
    }

    [Fact]
    public void Later_splits_its_text_and_refuses_a_long_title()
    {
        var manager = Started();
        Working(manager);

        Assert.Equal(ControlReply.Ok, Said(manager, "p1", "later", "Follow-up\n\n" + Brief).ExitCode);
        Assert.Equal(Brief, Titled("Follow-up").Description);

        Assert.NotEqual(ControlReply.Ok, Said(manager, "p1", "later", LongTitle).ExitCode);
        Assert.Equal(2, tasks.Board.Tasks.Count);
    }

    [Fact]
    public void Subtask_splits_its_text_and_refuses_a_long_title()
    {
        var manager = Started();
        var parent = Working(manager);

        Assert.Equal(ControlReply.Ok, Said(manager, "p1", "subtask", "Split piece\n\n" + Brief).ExitCode);
        Assert.Equal(Brief, Titled("Split piece").Description);
        Assert.Equal(Maybe.From(parent.Id), Titled("Split piece").ParentId);

        Assert.NotEqual(ControlReply.Ok, Said(manager, "p1", "subtask", LongTitle).ExitCode);
        Assert.Equal(2, tasks.Board.Tasks.Count);
    }

    // --- task add -------------------------------------------------------------------------------------

    [Fact]
    public void Add_from_a_session_splits_its_text_and_refuses_a_long_title()
    {
        var manager = Started();
        Working(manager);

        Assert.Equal(ControlReply.Ok, Said(manager, "p1", "add", "Backlog item\n\n" + Brief).ExitCode);
        Assert.Equal(Brief, Titled("Backlog item").Description);

        Assert.NotEqual(ControlReply.Ok, Said(manager, "p1", "add", LongTitle).ExitCode);
        Assert.Equal(2, tasks.Board.Tasks.Count);
    }

    // The script form is a person's script: its text is split the same way, but its title is not limited.
    [Fact]
    public void Add_from_a_script_splits_its_text_but_keeps_a_long_title()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Ok, Run(manager, "task", "add", LongTitle + "\n\n" + Brief, "--from", Repo).ExitCode);
        Assert.Equal(Brief, Titled(LongTitle).Description);
    }
}
