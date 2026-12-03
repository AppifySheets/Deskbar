using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The setup window's script (Deskbar task eb28fb28, ToolSetup): what it installs, where, in which order, and what it runs
// after. Pure: the script is only read here. Whether Windows PowerShell parses it, and what its download and unpack steps
// do, was measured by hand (see the pull request); these tests hold the shape that measurement was made on.
public class ToolSetupTests
{
    [Fact]
    public void Names_join_as_english_does_in_install_order()
    {
        Assert.Equal("", ToolSetup.Names([]));
        Assert.Equal("Git", ToolSetup.Names([SetupTool.Git]));
        Assert.Equal("Git and Claude Code", ToolSetup.Names([SetupTool.ClaudeCode, SetupTool.Git]));
        Assert.Equal("Git, GitHub CLI and Claude Code", ToolSetup.Names([SetupTool.ClaudeCode, SetupTool.GitHubCli, SetupTool.Git]));
    }

    // Only what is missing installs; each from its official source, into a folder of the Windows account.
    [Fact]
    public void The_script_installs_only_the_missing_tools()
    {
        var gitOnly = ToolSetup.Script([SetupTool.Git], "claude");

        Assert.Contains("git-for-windows/git", gitOnly);
        Assert.DoesNotContain("cli/cli", gitOnly);
        Assert.DoesNotContain(ClaudeStart.InstallerUrl, gitOnly);

        var ghOnly = ToolSetup.Script([SetupTool.GitHubCli], "claude");
        Assert.Contains("cli/cli", ghOnly);
        Assert.DoesNotContain("git-for-windows/git", ghOnly);
    }

    // No administrator: nothing asks Windows to elevate, Git gets a folder under %LOCALAPPDATA% (its default is Program
    // Files), gh comes as the zip into %LOCALAPPDATA% (its MSI is per machine), and the PATH written is the user's.
    [Fact]
    public void Everything_installs_for_the_windows_account_without_elevation()
    {
        var script = ToolSetup.Script(ToolSetup.All);

        Assert.DoesNotContain("RunAs", script, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".msi", script, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"$env:LOCALAPPDATA '{ToolSetup.GitFolder}'", script);
        Assert.Contains($"$env:LOCALAPPDATA '{ToolSetup.GitHubCliFolder}'", script);
        Assert.Contains("/DIR=", script);
        Assert.Contains("windows_amd64\\.zip", script);
        Assert.Contains("[Microsoft.Win32.Registry]::CurrentUser", script);
        Assert.DoesNotContain("LocalMachine", script);
    }

    // The user's PATH keeps its unexpanded entries (%USERPROFILE%\...) and its REG_EXPAND_SZ kind, and the change is
    // announced through a variable set and removed, which broadcasts WM_SETTINGCHANGE.
    [Fact]
    public void The_user_path_is_written_unexpanded_and_announced()
    {
        var script = ToolSetup.Script([SetupTool.GitHubCli], "claude");

        Assert.Contains("DoNotExpandEnvironmentNames", script);
        Assert.Contains("RegistryValueKind]::ExpandString", script);
        Assert.Contains("SetEnvironmentVariable('DESKBAR_PATH_CHANGED', '1', 'User')", script);
        Assert.Contains("SetEnvironmentVariable('DESKBAR_PATH_CHANGED', $null, 'User')", script);
    }

    // Git, then gh with its sign-in, then Claude Code: Claude Code's first run needs Git.
    [Fact]
    public void Git_comes_before_gh_and_its_sign_in_before_claude()
    {
        var script = ToolSetup.Script(ToolSetup.All, null, "join");
        int At(string text) => script.IndexOf(text, StringComparison.Ordinal);

        Assert.True(At("git-for-windows/git") < At("cli/cli"));
        Assert.True(At("cli/cli") < At("auth login"));
        Assert.True(At("auth login") < At(ClaudeStart.InstallerUrl));
        Assert.True(At(ClaudeStart.InstallerUrl) < At("& $claude 'join'"));
    }

    // Claude Code present: the found claude.exe is run on the task's join line, and with no task (Manage) not run at all.
    [Fact]
    public void A_found_claude_runs_on_the_join_line_and_not_at_all_without_a_task()
    {
        var withTask = ToolSetup.Script([SetupTool.Git], @"C:\Users\o'brien\.local\bin\claude.exe", "join");
        Assert.Contains(@"$claude = 'C:\Users\o''brien\.local\bin\claude.exe'", withTask);
        Assert.Contains("& $claude 'join'", withTask);

        var fromManage = ToolSetup.Script([SetupTool.Git], @"C:\claude.exe");
        Assert.DoesNotContain("& $claude", fromManage);
        Assert.Contains("Done.", fromManage);
    }

    // The Store copy starts the window through `cmd /c start`, which refuses a command line over 8191 characters; the
    // plain encoding of all three tools measured 11592. A long script goes gzipped in a bootstrap, and the whole command
    // line, with a long folder, still fits.
    [Fact]
    public void Every_setup_command_line_fits_cmd()
    {
        var folder = @"C:\Users\someone with a long name\source\repos\" + new string('x', 120);
        var subsets = Enumerable.Range(1, 7).Select(bits => ToolSetup.All.Where((_, i) => (bits & (1 << i)) != 0).ToList());

        Assert.All(subsets, tools =>
            // The console's command line, plus what the window adds before it: `cmd /d /v:off /c start "" wt.exe -w new -d
            // "<folder>"`, well inside 100 characters beside the folder.
            Assert.True(ClaudeStart.CommandLine(ClaudeStart.SetupConsole(folder, tools, @"C:\Users\someone\.local\bin\claude.exe", "join")).Length
                + folder.Length + 100 < 8191, ToolSetup.Names(tools)));
    }

    // What the bootstrap carries is the script, byte for byte.
    [Fact]
    public void The_gzipped_script_inflates_to_the_script()
    {
        var script = ToolSetup.Script(ToolSetup.All, null, "join");
        using var gzip = new System.IO.Compression.GZipStream(
            new MemoryStream(Convert.FromBase64String(ClaudeStart.Gzipped(script))), System.IO.Compression.CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, System.Text.Encoding.UTF8);

        Assert.Equal(script, reader.ReadToEnd());
        var encoded = ClaudeStart.SetupWindow(@"C:\r", ToolSetup.All, null, "join").Arguments[^1];
        Assert.Contains(ClaudeStart.Gzipped(script), System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(encoded)));
    }

    // Claude Code alone is the install window of task 3641561d.
    [Fact]
    public void Claude_code_alone_is_the_install_script()
    {
        Assert.Equal(ClaudeStart.InstallScriptFor("join"), ToolSetup.Script([SetupTool.ClaudeCode], null, "join"));
        Assert.Equal(ClaudeStart.InstallWindow(@"C:\repos\Deskbar", "join").Arguments,
            ClaudeStart.SetupWindow(@"C:\repos\Deskbar", [SetupTool.ClaudeCode], null, "join").Arguments);
    }
}
