using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// Task 6edcc65a, Petre: "New workspace: option to set its folder path; default to a single repos folder and offer a
// subfolder in it". The rules (WorkspaceFolders) and what creating or changing a workspace stores (WorkspaceManager).
[Trait("Category", "WindowsOnly")]
public class WorkspaceFolderTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeStore store = new();

    WorkspaceManager Started()
    {
        store.Stored = AppState.Empty;
        var manager = new WorkspaceManager(desktops, new FakeMonitor(), new FakeTitles(), store);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("  ", null)]
    [InlineData(@"\", null)]
    [InlineData(" / ", null)]
    [InlineData(@" E:\repos\x\ ", @"E:\repos\x")]
    [InlineData(@"E:\repos\x//", @"E:\repos\x")]
    [InlineData(@"E:\", @"E:\")]
    [InlineData(@"E:", @"E:\")]
    public void A_folder_is_stored_trimmed_and_without_a_trailing_separator(string? given, string? stored) =>
        Assert.Equal(stored, WorkspaceFolders.Normal(given));

    [Theory]
    [InlineData("Contabo stacks", "Contabo-stacks")]
    [InlineData("  a   b  ", "a-b")]
    [InlineData("What? Now: yes.", "What-Now-yes")]
    [InlineData("...", "")]
    public void A_workspace_name_becomes_a_folder_name(string name, string folder) =>
        Assert.Equal(folder, WorkspaceFolders.SubfolderName(name));

    [Fact]
    public void The_repos_folder_is_guessed_from_where_most_sessions_ran()
    {
        var sessions = new[]
        {
            @"C:\work\one",
            @"E:\repos\TaskSpaces\.claude\worktrees\topic",
            @"E:\repos\stacks-contabo",
            @"e:\repos\personalized-health",
        };

        Assert.Equal(@"E:\repos", WorkspaceFolders.GuessReposFolder(sessions, @"C:\fallback"), ignoreCase: true);
        Assert.Equal(@"C:\fallback", WorkspaceFolders.GuessReposFolder([], @"C:\fallback"));
    }

    [Fact]
    public void A_new_workspace_is_offered_its_existing_folder_or_a_new_one_named_after_it()
    {
        var existing = new[] { @"E:\repos\personalized-health", @"E:\repos\TaskSpaces" };

        Assert.Equal(@"E:\repos\personalized-health",
            WorkspaceFolders.Suggested(@"E:\repos\", "Personalized health", existing).Value);
        Assert.Equal(@"E:\repos\Contabo-stacks", WorkspaceFolders.Suggested(@"E:\repos", "Contabo stacks", existing).Value);
        Assert.True(WorkspaceFolders.Suggested(@"E:\repos", "???", existing).HasNoValue);
    }

    [Fact]
    public void Creating_a_workspace_with_a_folder_keeps_it_and_remembers_its_parent_as_the_repos_folder()
    {
        var manager = Started();

        var made = manager.InsertWorkspace("Fresh", 0, folder: @"E:\repos\Fresh\");

        Assert.Equal(@"E:\repos\Fresh", made.Value.Folder);
        Assert.Equal(@"E:\repos\Fresh", manager.State.Workspaces.Single().Folder);
        Assert.Equal(@"E:\repos", manager.State.ReposFolder);
    }

    [Fact]
    public void Creating_a_workspace_with_no_folder_leaves_the_repos_folder_alone()
    {
        var manager = Started();
        manager.InsertWorkspace("First", 0, folder: @"E:\repos\First");

        manager.InsertWorkspace("Second", 1);

        Assert.Null(manager.State.Workspaces[1].Folder);
        Assert.Equal(@"E:\repos", manager.State.ReposFolder);
    }

    [Fact]
    public void A_workspaces_folder_can_be_set_and_cleared()
    {
        var manager = Started();
        var id = manager.InsertWorkspace("Fresh", 0).Value.Id;

        Assert.True(manager.SetWorkspaceFolder(id, @"D:\elsewhere\x").IsSuccess);
        Assert.Equal(@"D:\elsewhere\x", manager.State.Workspaces.Single().Folder);
        // Setting a folder on an existing workspace does not move where new ones are offered.
        Assert.Null(manager.State.ReposFolder);

        Assert.True(manager.SetWorkspaceFolder(id, "").IsSuccess);
        Assert.Null(manager.State.Workspaces.Single().Folder);
        Assert.True(manager.SetWorkspaceFolder(Guid.NewGuid(), @"D:\x").IsFailure);
    }

    // Task fe32c1a1: "Don't offer this" stores the folder normalised, once, whatever its case or trailing separator.
    [Fact]
    public void A_hidden_folder_is_stored_normalised_and_only_once()
    {
        var manager = Started();
        var id = manager.InsertWorkspace("Fresh", 0).Value.Id;

        Assert.True(manager.HideWorkspaceFolder(id, @"E:\repos\Old\").IsSuccess);
        Assert.True(manager.HideWorkspaceFolder(id, @"e:\repos\old").IsSuccess);

        Assert.Equal([@"E:\repos\Old"], manager.State.Workspaces.Single().HiddenFolders);
        Assert.True(manager.HideWorkspaceFolder(Guid.NewGuid(), @"E:\x").IsFailure);
    }

    // Hiding the workspace's own folder is refused, in any case and with a trailing separator, and hides nothing.
    [Fact]
    public void A_workspaces_own_folder_cannot_be_hidden()
    {
        var manager = Started();
        var id = manager.InsertWorkspace("Fresh", 0).Value.Id;
        manager.SetWorkspaceFolder(id, @"E:\repos\Own");

        Assert.True(manager.HideWorkspaceFolder(id, @"E:\repos\Own").IsFailure);
        Assert.True(manager.HideWorkspaceFolder(id, @"e:\REPOS\own").IsFailure);
        Assert.True(manager.HideWorkspaceFolder(id, @"E:\repos\Own\").IsFailure);

        Assert.Empty(manager.State.Workspaces.Single().HiddenFolders);
    }

    [Fact]
    public void Showing_hidden_folders_empties_the_list()
    {
        var manager = Started();
        var id = manager.InsertWorkspace("Fresh", 0).Value.Id;
        manager.HideWorkspaceFolder(id, @"E:\repos\Old");
        manager.HideWorkspaceFolder(id, @"E:\repos\Other");

        Assert.True(manager.ShowHiddenWorkspaceFolders(id).IsSuccess);

        Assert.Empty(manager.State.Workspaces.Single().HiddenFolders);
        Assert.True(manager.ShowHiddenWorkspaceFolders(Guid.NewGuid()).IsFailure);
    }

    // A tick put back in the folder pick window (task 00a32cb6): that one folder is offered again, matched in any case and
    // with a trailing separator, and the others stay hidden. A folder not hidden changes nothing.
    [Fact]
    public void Showing_one_hidden_folder_leaves_the_others_hidden()
    {
        var manager = Started();
        var id = manager.InsertWorkspace("Fresh", 0).Value.Id;
        manager.HideWorkspaceFolder(id, @"E:\repos\Old");
        manager.HideWorkspaceFolder(id, @"E:\repos\Other");

        Assert.True(manager.ShowWorkspaceFolder(id, @"e:\REPOS\old\").IsSuccess);
        Assert.Equal([@"E:\repos\Other"], manager.State.Workspaces.Single().HiddenFolders);

        Assert.True(manager.ShowWorkspaceFolder(id, @"E:\repos\Never").IsSuccess);
        Assert.Equal([@"E:\repos\Other"], manager.State.Workspaces.Single().HiddenFolders);
        Assert.True(manager.ShowWorkspaceFolder(Guid.NewGuid(), @"E:\repos\Other").IsFailure);
    }
}
