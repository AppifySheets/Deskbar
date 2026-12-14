using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Open Claude on a hosted session (remote sessions step 7): the SSH command line a terminal on this PC runs to attach to a
// session on the paired server, built from what the link knows about that server.
public class SshAttachTests
{
    static ServerLink Server(string? endpoint, HostInfo? host) =>
        new(Guid.NewGuid(), "SERVER1", new LinkStatus(LinkState.Connected, endpoint)) { Host = host is null ? Maybe<HostInfo>.None : host };

    static HostInfo Windows(string? login, string? claude) =>
        new(HostOs.Windows, "SERVER1", "2.6.230", []) { Login = login, Claude = claude };

    [Fact]
    public void The_target_takes_the_links_host_without_its_port_and_the_servers_login_and_claude()
    {
        var target = SshAttach.Target(Server("10.186.39.20:47821", Windows(@"corp\name", @"C:\Users\name\.local\bin\claude.exe")), "1a2b3c4d").Value;

        Assert.Equal(
            ["-t", "-l", @"corp\name", "10.186.39.20", @"C:\Users\name\.local\bin\claude.exe", "attach", "1a2b3c4d"],
            SshAttach.Arguments(target));
    }

    [Fact]
    public void A_server_that_said_nothing_gets_ssh_defaults_and_a_bare_claude()
    {
        var target = SshAttach.Target(Server("server1:47821", null), "1a2b3c4d").Value;

        Assert.Equal(["-t", "server1", "claude", "attach", "1a2b3c4d"], SshAttach.Arguments(target));
    }

    [Fact]
    public void An_IPv6_endpoint_gives_the_bare_address()
    {
        var target = SshAttach.Target(Server("[fd7a:115c::1]:47821", null), "1a2b3c4d").Value;

        Assert.Equal("fd7a:115c::1", target.Host);
    }

    [Fact]
    public void No_endpoint_is_a_failure_that_names_the_server()
    {
        var result = SshAttach.Target(Server(null, null), "1a2b3c4d");

        Assert.True(result.IsFailure);
        Assert.Contains("SERVER1", result.Error);
    }

    [Fact]
    public void A_path_with_spaces_on_a_Windows_server_goes_through_PowerShells_call_operator()
    {
        var target = SshAttach.Target(Server("h:1", Windows("me", @"C:\Program Files\it's\claude.exe")), "x").Value;

        Assert.Equal(@"& 'C:\Program Files\it''s\claude.exe'", SshAttach.Arguments(target)[^3]);
    }

    [Fact]
    public void A_path_with_spaces_on_a_Linux_server_is_single_quoted()
    {
        var host = new HostInfo(HostOs.Linux, "box", "1", []) { Claude = "/home/me/my bin/claude" };
        var target = SshAttach.Target(Server("h:1", host), "x").Value;

        Assert.Equal("'/home/me/my bin/claude'", SshAttach.Arguments(target)[^3]);
    }

    [Fact]
    public void The_window_is_a_new_Windows_Terminal_window_titled_for_the_task_running_ssh()
    {
        var target = SshAttach.Target(Server("h:1", Windows("me", @"C:\c.exe")), "1a2b3c4d").Value;

        var window = SshAttach.Window(target, "Fix it [abc]", @"C:\Users\me");

        Assert.Equal("wt.exe", window.Program);
        Assert.Equal(["-w", "new", "--title", "Fix it [abc]", "-p", "Deskbar Claude", "ssh", "-t", "-l", "me", "h", @"C:\c.exe", "attach", "1a2b3c4d"], window.Arguments);
        Assert.Equal(@"C:\Users\me", window.WorkingDirectory);
    }

    [Fact]
    public void The_console_runs_ssh_with_the_title()
    {
        var target = SshAttach.Target(Server("h:1", null), "1a2b3c4d").Value;

        var console = SshAttach.Console(target, "Fix it", @"C:\Users\me");

        Assert.Equal(SshAttach.ConsoleProcess, console.Program);
        Assert.Equal("Fix it", console.Title.Value);
    }

    // Run over SSH (Deskbar task 3cd9ec44): the terminal logs in and runs the command line the server gave, one word each.
    [Fact]
    public void A_run_over_ssh_logs_in_and_runs_the_servers_command_word_by_word()
    {
        var target = SshAttach.Target(Server("10.186.39.20:47821", Windows(@"corp\name", null)), "1a2b3c4d").Value;
        var window = SshAttach.RunWindow(target, "powershell.exe -NoLogo -EncodedCommand QQBCAA==", "Run on SERVER1: x", @"C:\Users\me");
        Assert.Equal(["-w", "new", "--title", "Run on SERVER1: x", "ssh", "-t", "-l", @"corp\name", "10.186.39.20",
            "powershell.exe", "-NoLogo", "-EncodedCommand", "QQBCAA=="], window.Arguments);
        Assert.Equal("ssh", SshAttach.RunConsole(target, "a b", "t", @"C:\Users\me").Program);
    }
}
