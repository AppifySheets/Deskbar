using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The pure rules of the project assistants (step 2 of the project assistant design): which project a folder under the
// manager folder speaks for, the board limited to a project, and the do-next text as kept and shown.
public class ProjectAssistantTests
{
    static string Long(string path) => path;
    const string Root = @"C:\state\manager";
    static readonly Guid Project = new("0f8fad5b-d9cb-469f-a165-70867728950e");

    [Fact]
    public void The_assistant_folder_is_the_project_id_under_the_manager_folder() =>
        // Path.Combine, so the separator is the platform's (CI runs Core's tests on Linux too).
        Assert.Equal(Path.Combine("state", "manager", "0f8fad5bd9cb469fa16570867728950e"), ManagerSession.AssistantFolderIn("state", Project));

    [Theory]
    [InlineData(@"C:\state\manager\0f8fad5bd9cb469fa16570867728950e")]
    [InlineData(@"C:\state\manager\0f8fad5bd9cb469fa16570867728950e\.claude")]
    [InlineData(@"c:/STATE/manager/0F8FAD5BD9CB469FA16570867728950E/")]
    public void A_folder_under_the_root_names_its_project(string folder) =>
        Assert.Equal(Maybe.From(Project), ManagerSession.ProjectOf(folder, Root, Long));

    [Theory]
    [InlineData(@"C:\state\manager")]
    [InlineData(@"C:\state\manager\notes")]
    [InlineData(@"C:\state\manager2\0f8fad5bd9cb469fa16570867728950e")]
    [InlineData(@"D:\repos\x")]
    [InlineData(null)]
    public void Any_other_folder_names_none(string? folder) =>
        Assert.Equal(Maybe<Guid>.None, ManagerSession.ProjectOf(folder, Root, Long));

    [Fact]
    public void Scope_keeps_the_tasks_of_the_projects_workspaces()
    {
        var mine = Guid.NewGuid();
        var other = Guid.NewGuid();
        var board = new TaskBoard([Task("a", mine), Task("b", other), Task("c", null)]);

        var scoped = TaskProjects.Scope(board, new TaskProject(Project, "P", [mine]));

        Assert.Equal(["a"], scoped.Tasks.Select(t => t.Title));
    }

    [Fact]
    public void The_do_next_text_joins_lines_and_is_cut_at_the_limit()
    {
        Assert.Equal("one / two", TaskProjects.ProjectNextText("  one \r\n\n two  "));
        var cut = TaskProjects.ProjectNextText(new string('x', 500));
        Assert.Equal(TaskProjects.ProjectNextLimit, cut.Length);
        Assert.EndsWith("\u2026", cut);
    }

    [Fact]
    public void Only_todays_list_is_current()
    {
        var at = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var today = DateOnly.FromDateTime(at.LocalDateTime);
        var next = new ProjectNext("Merge", at);

        Assert.Equal(Maybe.From(next), InboxProjects.CurrentNext(next, today));
        Assert.Equal(Maybe<ProjectNext>.None, InboxProjects.CurrentNext(next, today.AddDays(1)));
        Assert.Equal(Maybe<ProjectNext>.None, InboxProjects.CurrentNext(null, today));
    }

    static TaskItem Task(string title, Guid? workspace) =>
        new(Guid.NewGuid(), title, workspace.HasValue ? Maybe.From(workspace.Value) : Maybe<Guid>.None, TaskStatus.InProgress, "",
            Maybe<string>.None, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, [], []);
}
