using System.Text.Json;
using Deskbar.Core.Control;

namespace Deskbar.Core.Tests.Control;

// `folder <workspace> ...` on the control pipe (Deskbar task fa5dee8a): the twin of the workspace row menu's Folder
// submenu. Each test checks the STATE the command left, not only its reply, as RemoteControlMenuTests does, since the
// reply is read back from the state and a test of the reply alone could pass on a command that changed nothing.
[Trait("Category", "WindowsOnly")]
public sealed class RemoteControlFolderTests : IDisposable
{
    // A real folder, because setting one refuses a path that does not exist (RemoteControl.Folder.cs).
    readonly string repo = Directory.CreateTempSubdirectory("deskbar-folder-test-").FullName;

    public void Dispose() => Directory.Delete(repo, recursive: true);

    static WorkspaceManager Manager()
    {
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore());
        manager.AddWorkspace("Work");
        return manager;
    }

    static Domain.Workspace Work(WorkspaceManager manager) => manager.State.Workspaces.Single(w => w.Name == "Work");

    static JsonElement Json(ControlReply reply) => JsonDocument.Parse(reply.Output).RootElement;

    static void Ok(ControlReply reply) => Assert.True(reply.ExitCode == ControlReply.Ok, reply.Output);

    [Fact]
    public void Setting_a_folder_stores_it_and_replies_with_the_submenu()
    {
        var manager = Manager();

        var reply = new RemoteControl(manager).Execute(["folder", "Work", repo]);

        Ok(reply);
        Assert.Equal(repo, Work(manager).Folder);
        Assert.Equal(repo, Json(reply).GetProperty("folder").GetString());
        // Without the app's hand only the workspace's own folder is offered, as the menu lists then.
        Assert.Equal([repo], Json(reply).GetProperty("offered").EnumerateArray().Select(e => e.GetString()));
    }

    [Fact]
    public void Setting_a_folder_goes_through_the_apps_hand_which_trusts_it()
    {
        var manager = Manager();
        var kept = new List<(Guid, string)>();
        var hands = new WorkspaceFolderCommands(
            Offered: _ => [repo, @"E:\elsewhere"],
            Keep: (id, folder) =>
            {
                kept.Add((id, folder));
                return manager.SetWorkspaceFolder(id, folder);
            });

        var reply = new RemoteControl(manager, workspaceFolders: hands).Execute(["folder", "Work", repo]);

        Ok(reply);
        Assert.Equal([(Work(manager).Id, repo)], kept);
        Assert.Equal([repo, @"E:\elsewhere"], Json(reply).GetProperty("offered").EnumerateArray().Select(e => e.GetString()));
    }

    // Review: a session's CLAUDE_PROJECT_DIR and `pwd -W` use forward slashes, and a folder stored that way would be
    // listed twice by the submenu beside the guess with backslashes. Git Bash's /e/... form and a trailing quote (what
    // the cmd shim leaves of "E:\x\") are the other spellings FolderPath.Normalise turns into the menu's one.
    [Theory]
    [InlineData("slashes")]
    [InlineData("git-bash")]
    [InlineData("quote")]
    public void A_folder_in_another_spelling_is_stored_in_the_menus_one(string spelling)
    {
        var manager = Manager();
        var given = spelling switch
        {
            "slashes" => repo.Replace('\\', '/'),
            "git-bash" => $"/{char.ToLowerInvariant(repo[0])}{repo[2..].Replace('\\', '/')}",
            _ => repo + "\\\"",
        };

        Ok(new RemoteControl(manager).Execute(["folder", "Work", given]));

        Assert.Equal(repo, Work(manager).Folder);
    }

    [Fact]
    public void A_hidden_folder_with_slashes_is_stored_with_backslashes()
    {
        var manager = Manager();

        Ok(new RemoteControl(manager).Execute(["folder", "Work", "hide", "E:/old/repo/"]));

        Assert.Equal([@"E:\old\repo"], Work(manager).HiddenFolders);
    }

    [Fact]
    public void The_words_match_in_any_case()
    {
        var manager = Manager();
        var remote = new RemoteControl(manager);
        Ok(remote.Execute(["folder", "Work", repo]));

        Ok(remote.Execute(["folder", "Work", "None"]));
        Assert.Null(Work(manager).Folder);

        Ok(remote.Execute(["folder", "Work", "HIDE", @"E:\old"]));
        Assert.Equal([@"E:\old"], Work(manager).HiddenFolders);

        Ok(remote.Execute(["folder", "Work", "Show-Hidden"]));
        Assert.Empty(Work(manager).HiddenFolders);
    }

    [Fact]
    public void Hide_without_a_path_is_a_usage_error()
    {
        var manager = Manager();

        var reply = new RemoteControl(manager).Execute(["folder", "Work", "hide"]);

        Assert.Equal($"Wrong arguments for folder.\n{ControlUsage.LineFor("folder")}", reply.Output);
        Assert.Null(Work(manager).Folder);
    }

    [Fact]
    public void A_relative_path_is_refused_and_nothing_is_stored()
    {
        var manager = Manager();

        var reply = new RemoteControl(manager).Execute(["folder", "Work", "repos\\Deskbar"]);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("not an absolute path", reply.Output);
        Assert.Null(Work(manager).Folder);
    }

    [Fact]
    public void A_folder_that_does_not_exist_is_refused_and_nothing_is_stored()
    {
        var manager = Manager();
        var missing = Path.Combine(repo, "not-there");

        var reply = new RemoteControl(manager).Execute(["folder", "Work", missing]);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("There is no folder", reply.Output);
        Assert.Null(Work(manager).Folder);
    }

    [Fact]
    public void None_clears_the_folder()
    {
        var manager = Manager();
        var remote = new RemoteControl(manager);
        Ok(remote.Execute(["folder", "Work", repo]));

        var reply = remote.Execute(["folder", "Work", "none"]);

        Ok(reply);
        Assert.Null(Work(manager).Folder);
        Assert.Equal(JsonValueKind.Null, Json(reply).GetProperty("folder").ValueKind);
    }

    [Fact]
    public void Hide_and_show_hidden_change_the_hidden_folders()
    {
        var manager = Manager();
        var remote = new RemoteControl(manager);

        var hid = remote.Execute(["folder", "Work", "hide", @"E:\old\repo\"]);

        Ok(hid);
        // Stored in the manager's one form, with no trailing separator, and listed in the reply.
        Assert.Equal([@"E:\old\repo"], Work(manager).HiddenFolders);
        Assert.Equal([@"E:\old\repo"], Json(hid).GetProperty("hidden").EnumerateArray().Select(e => e.GetString()));

        Ok(remote.Execute(["folder", "Work", "show-hidden"]));
        Assert.Empty(Work(manager).HiddenFolders);
    }

    [Fact]
    public void The_workspaces_own_folder_cannot_be_hidden()
    {
        var manager = Manager();
        var remote = new RemoteControl(manager);
        Ok(remote.Execute(["folder", "Work", repo]));

        var reply = remote.Execute(["folder", "Work", "hide", repo]);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Empty(Work(manager).HiddenFolders);
    }

    [Fact]
    public void The_bare_form_lists_without_changing_anything()
    {
        var manager = Manager();
        var before = manager.State;

        var reply = new RemoteControl(manager).Execute(["folder", "Work"]);

        Ok(reply);
        Assert.Same(before, manager.State);
        Assert.Equal("Work", Json(reply).GetProperty("name").GetString());
        Assert.Empty(Json(reply).GetProperty("offered").EnumerateArray());
    }

    [Fact]
    public void An_unknown_workspace_fails()
    {
        var reply = new RemoteControl(Manager()).Execute(["folder", "Nope", repo]);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("There is no workspace named 'Nope'", reply.Output);
    }

    [Fact]
    public void A_bare_verb_is_a_usage_error_naming_every_form()
    {
        var reply = new RemoteControl(Manager()).Execute(["folder"]);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains(ControlUsage.LineFor("folder"), reply.Output);
    }
}
