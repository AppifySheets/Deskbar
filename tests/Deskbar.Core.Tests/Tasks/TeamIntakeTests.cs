using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The team intake setting (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md,
// "team intake"; plan Task 4): the repositories whose labelled, unassigned issues this PC's Claude inbox takes. Manage's
// text box and `intake list|add|remove` both go through TeamIntake's normalising, so both keep one tidy list.
public class TeamIntakeTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    static ControlReply Run(WorkspaceManager manager, params string[] args) => new RemoteControl(manager).Execute(args);

    [Fact]
    public void Normalising_trims_drops_blanks_and_duplicates_whatever_their_case()
    {
        var list = TeamIntake.Normalised(["  gepha-geo/ecom-briefs ", "", "   ", "Gepha-Geo/Ecom-Briefs", "AppifySheets/Deskbar"]);

        Assert.True(list.IsSuccess);
        Assert.Equal(["gepha-geo/ecom-briefs", "AppifySheets/Deskbar"], list.Value);
    }

    [Theory]
    [InlineData("ecom-briefs")]
    [InlineData("gepha-geo/ecom-briefs/issues")]
    [InlineData("gepha geo/ecom-briefs")]
    [InlineData("/ecom-briefs")]
    [InlineData("gepha-geo/")]
    [InlineData("gepha-geo/..")]
    public void A_line_that_is_not_owner_slash_repo_is_refused_by_name(string line)
    {
        var list = TeamIntake.Normalised(["AppifySheets/Deskbar", line]);

        Assert.True(list.IsFailure);
        Assert.Contains(line.Trim(), list.Error);
    }

    [Fact]
    public void Repo_names_with_dots_underscores_and_digits_are_kept()
    {
        Assert.Equal("a-b/c.d_e9", TeamIntake.Repo(" a-b/c.d_e9 ").Value);
    }

    [Fact]
    public void The_setting_is_empty_until_set_and_a_state_json_keeps_it()
    {
        var manager = Started();
        Assert.Empty(manager.State.TeamIntakeRepos);

        Assert.True(manager.SetTeamIntakeRepos(["gepha-geo/ecom-briefs", "GEPHA-GEO/ecom-briefs", ""]).IsSuccess);
        Assert.Equal(["gepha-geo/ecom-briefs"], manager.State.TeamIntakeRepos);
        Assert.Equal(["gepha-geo/ecom-briefs"], System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>(
            System.Text.Json.JsonSerializer.Serialize(manager.State))!.TeamIntakeRepos);

        Assert.True(manager.SetTeamIntakeRepos(["not a repo"]).IsFailure);
        Assert.Equal(["gepha-geo/ecom-briefs"], manager.State.TeamIntakeRepos);
    }

    [Fact]
    public void Intake_add_list_and_remove_go_through_the_pipe()
    {
        var manager = Started();
        Assert.Contains("\"teamIntake\": []", Run(manager, "intake", "list").Output);
        Assert.Contains("\"teamIntake\": []", Run(manager, "intake").Output);

        Assert.Equal(ControlReply.Ok, Run(manager, "intake", "add", "gepha-geo/ecom-briefs").ExitCode);
        Assert.Equal(ControlReply.Ok, Run(manager, "intake", "add", "AppifySheets/Deskbar").ExitCode);
        // The same repository in another case is already there: nothing changes, and that is no failure.
        Assert.Equal(ControlReply.Ok, Run(manager, "intake", "add", "Gepha-Geo/Ecom-Briefs").ExitCode);
        Assert.Equal(["gepha-geo/ecom-briefs", "AppifySheets/Deskbar"], manager.State.TeamIntakeRepos);
        Assert.Contains("gepha-geo/ecom-briefs", Run(manager, "intake", "list").Output);

        Assert.Equal(ControlReply.Failed, Run(manager, "intake", "add", "ecom-briefs").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "intake", "add").ExitCode);

        Assert.Equal(ControlReply.Ok, Run(manager, "intake", "remove", "GEPHA-GEO/ECOM-BRIEFS").ExitCode);
        Assert.Equal(["AppifySheets/Deskbar"], manager.State.TeamIntakeRepos);
        Assert.Equal(ControlReply.Failed, Run(manager, "intake", "remove", "gepha-geo/ecom-briefs").ExitCode);
        Assert.Equal(ControlReply.Failed, Run(manager, "intake", "clear").ExitCode);

        Assert.Contains(ControlUsage.All, c => c.Verb == "intake");
    }

    [Fact]
    public void A_thread_left_alone_is_kept_once_and_survives_a_state_json()
    {
        var manager = Started();
        Assert.Empty(manager.State.InboxLeftAlone);

        manager.LeaveInboxThreadAlone("gepha-geo/ecom-briefs#12");
        manager.LeaveInboxThreadAlone("gepha-geo/ecom-briefs#12");

        Assert.Equal(["gepha-geo/ecom-briefs#12"], manager.State.InboxLeftAlone);
        Assert.Equal(["gepha-geo/ecom-briefs#12"], System.Text.Json.JsonSerializer.Deserialize<Deskbar.Core.Persistence.AppState>(
            System.Text.Json.JsonSerializer.Serialize(manager.State))!.InboxLeftAlone);
    }
}
