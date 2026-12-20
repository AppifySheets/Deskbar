using Deskbar.Core.Control;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// THE PROJECT ASSISTANTS IN THE PIPE (step 2 of the project assistant design; RemoteControl.Assistants.cs). An assistant
// runs in a folder under the manager folder named by its project's id, so it is "the manager" for every refusal, reads
// and writes its own project's record, reads its own project's overview, and writes its project's do-next list.
public partial class RemoteControlTaskTests
{
    // Two projects, one per workspace the rig has, and their assistants' folders. A project IS a bar group now, so its id
    // is the id CreateGroup hands out: WithProjects fills these in (xunit makes a new instance per test).
    Guid DeskbarProject, IamProject;
    static string AssistantDir(Guid project) => $@"{ManagerDir}\{project:N}";

    WorkspaceManager WithProjects()
    {
        var manager = Started();
        DeskbarProject = manager.CreateGroup("Deskbar", WorkspaceId(manager, "Deskbar")).Value.Id;
        IamProject = manager.CreateGroup("iam.ge", WorkspaceId(manager, "iam.ge")).Value.Id;
        return manager;
    }

    ControlReply RunAsAssistant(WorkspaceManager manager, Guid project, params string[] args) =>
        RunFrom(manager, ManagerDir, AssistantDir(project), args);

    [Fact]
    public void An_assistants_overview_lists_only_its_projects_tasks()
    {
        var manager = WithProjects();
        Run(manager, "task", "add", "Deskbar work", "--workspace", "Deskbar");
        Run(manager, "task", "add", "Clinic work", "--workspace", "iam.ge");

        var output = RunAsAssistant(manager, IamProject, "task", "overview").Output;

        Assert.Contains("Clinic work", output);
        Assert.DoesNotContain("Deskbar work", output);
        Assert.Contains("Project iam.ge", output);
    }

    [Fact]
    public void The_overview_with_a_project_lists_that_project_for_anyone()
    {
        var manager = WithProjects();
        Run(manager, "task", "add", "Deskbar work", "--workspace", "Deskbar");
        Run(manager, "task", "add", "Clinic work", "--workspace", "iam.ge");

        var output = Run(manager, "task", "overview", "--project", "deskbar").Output;

        Assert.Contains("Deskbar work", output);
        Assert.DoesNotContain("Clinic work", output);
    }

    [Fact]
    public void An_assistant_may_not_read_another_projects_overview() =>
        Assert.Equal(ControlReply.Failed, RunAsAssistant(WithProjects(), IamProject, "task", "overview", "--project", "Deskbar").ExitCode);

    [Fact]
    public void The_manager_in_the_root_still_reads_the_whole_board()
    {
        var manager = WithProjects();
        Run(manager, "task", "add", "Deskbar work", "--workspace", "Deskbar");
        Run(manager, "task", "add", "Clinic work", "--workspace", "iam.ge");

        var output = RunAsManager(manager, "task", "overview").Output;

        Assert.Contains("Deskbar work", output);
        Assert.Contains("Clinic work", output);
    }

    [Fact]
    public void An_assistants_ask_goes_on_its_projects_record_not_the_managers()
    {
        var manager = WithManagerRecord(WithProjects());
        manager.SetAssistant(IamProject, new ManagerRecord("iam", new DateOnly(2026, 11, 22)));

        Assert.Equal(ControlReply.Ok, RunAsAssistant(manager, IamProject, "task", "ask", "Which clinic first?").ExitCode);

        Assert.Equal("Which clinic first?", manager.State.Assistants![IamProject].Question);
        Assert.Null(manager.State.Manager!.Question);
        Assert.False(manager.State.Assistants.ContainsKey(DeskbarProject));
    }

    [Fact]
    public void An_assistant_is_refused_what_the_manager_is_refused()
    {
        var manager = WithProjects();
        var id = Prefix(Json(Run(manager, "task", "add", "Clinic work", "--workspace", "iam.ge")));

        Assert.Equal(ControlReply.Failed, RunAsAssistant(manager, IamProject, "task", "delete", id).ExitCode);
        Assert.Single(tasks.Board.Tasks);
    }

    [Fact]
    public void An_assistant_writes_its_own_projects_do_next_list()
    {
        var manager = WithProjects();

        var reply = RunAsAssistant(manager, IamProject, "task", "project-next", "Merge stock#792\nthen answer WEB-583");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var next = manager.State.ProjectNext![IamProject];
        Assert.Equal("Merge stock#792 / then answer WEB-583", next.Text);
        Assert.Equal(clock, next.At);
    }

    [Fact]
    public void An_assistant_may_not_write_another_projects_list()
    {
        var manager = WithProjects();

        Assert.Equal(ControlReply.Failed, RunAsAssistant(manager, IamProject, "task", "project-next", "x", "--project", "Deskbar").ExitCode);
        Assert.Null(manager.State.ProjectNext);
    }

    [Fact]
    public void Anyone_else_names_the_project_and_an_empty_text_clears_it()
    {
        var manager = WithProjects();

        Assert.Equal(ControlReply.Failed, Run(manager, "task", "project-next", "x").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "project-next", "--project", "Deskbar", "Deploy 2.7").ExitCode);
        Assert.Equal("Deploy 2.7", manager.State.ProjectNext![DeskbarProject].Text);
        Assert.Equal(ControlReply.Ok, Run(manager, "task", "project-next", "", "--project", "Deskbar").ExitCode);
        Assert.False(manager.State.ProjectNext!.ContainsKey(DeskbarProject));
    }

    [Fact]
    public void Dissolving_a_projects_group_ends_the_project_but_keeps_its_assistant_record_and_list()
    {
        var manager = WithProjects();
        manager.SetAssistant(IamProject, new ManagerRecord("iam", new DateOnly(2026, 11, 22)));
        Run(manager, "task", "project-next", "--project", "iam.ge", "Answer");

        Assert.True(manager.Ungroup(IamProject).IsSuccess);

        // The project is gone (no members), but nothing prunes its records any more: they wait under the group id.
        Assert.DoesNotContain(manager.State.Projects, p => p.Id == IamProject);
        Assert.True(manager.State.Assistants!.ContainsKey(IamProject));
        Assert.True(manager.State.ProjectNext!.ContainsKey(IamProject));
    }

    [Fact]
    public void A_removed_projects_assistant_is_refused_and_touches_no_record()
    {
        var manager = WithManagerRecord(WithProjects());
        Assert.True(manager.Ungroup(IamProject).IsSuccess);

        Assert.Equal(ControlReply.Failed, RunAsAssistant(manager, IamProject, "task", "ask", "Still here?").ExitCode);
        Assert.Equal(ControlReply.Failed, RunAsAssistant(manager, IamProject, "task", "overview").ExitCode);
        Assert.Null(manager.State.Manager!.Question);
    }
}
