using System.Reactive;
using System.Reactive.Linq;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Control;

// `remote ...` on the control pipe (remote sessions link, plan task 6): the twin of Manage's remote link settings.
public sealed class RemoteControlRemoteTests
{
    // Records what the commands asked of the link; the real one is the app's.
    sealed class FakeLink : IRemoteLink
    {
        public LinkStatus Server { get; init; } = new(LinkState.Off);
        public IReadOnlyList<ServerLink> Servers { get; init; } = [];
        public Maybe<string> PairingsProblem { get; init; } = Maybe<string>.None;
        public IObservable<Unit> Changed => Observable.Never<Unit>();
        public Maybe<PairAttempt> LastPair { get; init; } = Maybe<PairAttempt>.None;
        public List<(string Endpoint, string Code)> Pairs { get; } = [];
        public List<string> Unpairs { get; } = [];
        public int Forgets { get; private set; }

        public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() =>
            ("ABCDE-FGHJK", "100.64.0.1:47821", new DateTimeOffset(2026, 12, 7, 12, 10, 0, TimeSpan.Zero));

        public Result BeginPair(string endpoint, string code)
        {
            Pairs.Add((endpoint, code));
            return Result.Success();
        }

        public Result Unpair(string server)
        {
            Unpairs.Add(server);
            return Result.Success();
        }

        public Result Forget()
        {
            Forgets++;
            return Result.Success();
        }

        // The remote commands do not send app messages (yet); these only satisfy the interface.
        public IObservable<LinkMessage> FromClient => Observable.Never<LinkMessage>();
        public Task<Result> ToClient(LinkMessage message) => Task.FromResult(Result.Failure("not connected"));
        public IObservable<ServerMessage> FromServer => Observable.Never<ServerMessage>();
        public Task<Result> ToServer(Guid server, LinkMessage message) => Task.FromResult(Result.Failure("not connected"));
    }

    static WorkspaceManager Manager() => new(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore());

    static JsonElement Json(ControlReply reply) => JsonDocument.Parse(reply.Output).RootElement;

    [Fact]
    public void Remote_status_reports_both_sides()
    {
        var link = new FakeLink { Server = new(LinkState.Listening, "100.64.0.1:47821") };

        var reply = new RemoteControl(Manager(), remote: link).Execute(["remote", "status"]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var json = Json(reply);
        Assert.Equal("listening", json.GetProperty("server").GetProperty("state").GetString());
        Assert.Equal("Listening on 100.64.0.1:47821. No PC paired yet.", json.GetProperty("server").GetProperty("text").GetString());
        Assert.Equal(0, json.GetProperty("servers").GetArrayLength());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.GetProperty("pairingsProblem").ValueKind);
    }

    // Several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md): one entry per paired server.
    [Fact]
    public void Remote_status_lists_every_paired_server()
    {
        var id = Guid.NewGuid();
        var link = new FakeLink
        {
            Servers =
            [
                new(id, "BIGBOX", new LinkStatus(LinkState.Connected, "100.64.0.1:47821", "BIGBOX", "2.6.300", DateTimeOffset.Now)),
                new(Guid.NewGuid(), "LINUXBOX", new LinkStatus(LinkState.Connecting, "100.64.0.2:47821")),
            ],
        };

        var servers = Json(new RemoteControl(Manager(), remote: link).Execute(["remote", "status"])).GetProperty("servers");

        Assert.Equal(2, servers.GetArrayLength());
        Assert.Equal(id, servers[0].GetProperty("id").GetGuid());
        Assert.Equal("BIGBOX", servers[0].GetProperty("machine").GetString());
        Assert.Equal("connected", servers[0].GetProperty("state").GetString());
        Assert.StartsWith("Connected to BIGBOX, Deskbar 2.6.300.", servers[0].GetProperty("text").GetString());
        Assert.Equal("LINUXBOX", servers[1].GetProperty("machine").GetString());
        Assert.Equal("Connecting to 100.64.0.2:47821…", servers[1].GetProperty("text").GetString());
    }

    // Server-first placement PR 2: each server's host info and last load report, null before either came.
    [Fact]
    public void Remote_status_carries_each_servers_host_and_last_load()
    {
        var at = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var load = new HostLoad(37.5, 8L << 30, 32L << 30, 12, null, 3, 2L << 30, 8, "the machine is busy: CPU 96%", at);
        var link = new FakeLink
        {
            Servers =
            [
                new(Guid.NewGuid(), "IT-PC094", new LinkStatus(LinkState.Connected, "100.64.0.1:47821", "IT-PC094", "2.6.300", at))
                {
                    Host = new HostInfo(HostOs.Windows, "IT-PC094", "2.6.300", []),
                    Load = load,
                },
                new(Guid.NewGuid(), "VPS-1", new LinkStatus(LinkState.Connecting, "100.64.0.2:47821")),
            ],
        };

        var servers = Json(new RemoteControl(Manager(), remote: link).Execute(["remote", "status"])).GetProperty("servers");

        var first = servers[0].GetProperty("load");
        Assert.Equal(37.5, first.GetProperty("cpu").GetDouble());
        Assert.Equal(8L << 30, first.GetProperty("memoryUsed").GetInt64());
        Assert.Equal(32L << 30, first.GetProperty("memoryTotal").GetInt64());
        Assert.Equal(12, first.GetProperty("disk").GetDouble());
        Assert.Equal(3, first.GetProperty("claudeSessions").GetInt32());
        Assert.Equal(2L << 30, first.GetProperty("claudeMemory").GetInt64());
        Assert.Equal(8, first.GetProperty("cap").GetInt32());
        Assert.Equal("the machine is busy: CPU 96%", first.GetProperty("busy").GetString());
        Assert.Equal(at, first.GetProperty("at").GetDateTimeOffset());
        Assert.Equal("windows", servers[0].GetProperty("host").GetProperty("os").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, servers[1].GetProperty("load").ValueKind);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, servers[1].GetProperty("host").ValueKind);
    }

    [Fact]
    public void Remote_status_reports_how_the_last_pairing_ended()
    {
        var at = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);
        var link = new FakeLink { LastPair = new PairAttempt("100.1.2.3:47821", false, "That is not the code PC1 shows.", at) };

        var last = Json(new RemoteControl(Manager(), remote: link).Execute(["remote", "status"])).GetProperty("lastPair");

        Assert.Equal("100.1.2.3:47821", last.GetProperty("endpoint").GetString());
        Assert.False(last.GetProperty("succeeded").GetBoolean());
        Assert.Equal("That is not the code PC1 shows.", last.GetProperty("text").GetString());
        Assert.Equal(at, last.GetProperty("at").GetDateTimeOffset());
    }

    [Fact]
    public void Remote_status_has_no_last_pairing_before_one_finished() =>
        Assert.Equal(System.Text.Json.JsonValueKind.Null,
            Json(new RemoteControl(Manager(), remote: new FakeLink()).Execute(["remote", "status"])).GetProperty("lastPair").ValueKind);

    [Fact]
    public void Remote_with_no_word_is_status() =>
        Assert.Equal(ControlReply.Ok, new RemoteControl(Manager(), remote: new FakeLink()).Execute(["remote"]).ExitCode);

    [Fact]
    public void Remote_code_returns_the_code_and_where_to_dial()
    {
        var reply = new RemoteControl(Manager(), remote: new FakeLink()).Execute(["remote", "code"]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("ABCDE-FGHJK", Json(reply).GetProperty("code").GetString());
        Assert.Equal("100.64.0.1:47821", Json(reply).GetProperty("endpoint").GetString());
    }

    [Fact]
    public void Remote_pair_starts_pairing()
    {
        var link = new FakeLink();

        var reply = new RemoteControl(Manager(), remote: link).Execute(["remote", "pair", "100.1.2.3", "ABCDE-FGHJK"]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal([("100.1.2.3", "ABCDE-FGHJK")], link.Pairs);
        Assert.Contains("Pairing with 100.1.2.3", reply.Output);
    }

    [Fact]
    public void Remote_unpair_and_forget_reach_the_link()
    {
        var link = new FakeLink();
        var control = new RemoteControl(Manager(), remote: link);

        control.Execute(["remote", "unpair"]);
        control.Execute(["remote", "unpair", "LINUXBOX"]);
        control.Execute(["remote", "forget"]);

        // No name means "the only server", which the link decides (ServerLinks.ToUnpair).
        Assert.Equal(["", "LINUXBOX"], link.Unpairs);
        Assert.Equal(1, link.Forgets);
    }

    [Fact]
    public void Remote_server_on_turns_the_role_on()
    {
        var manager = Manager();

        // The role switch is a setting, so it works with no link in the process.
        var reply = new RemoteControl(manager).Execute(["remote", "server", "on"]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.True(manager.State.RemoteServer);
    }

    [WindowsFact]
    public void Remote_root_sets_and_clears_the_work_root()
    {
        var manager = Manager();
        var control = new RemoteControl(manager);

        control.Execute(["remote", "root", @"D:\work"]);
        Assert.Equal(@"D:\work", manager.State.RemoteWorkRoot);

        control.Execute(["remote", "root", "clear"]);
        Assert.Null(manager.State.RemoteWorkRoot);
    }

    [WindowsFact]
    public void Remote_repos_sets_the_repos_folder_and_refuses_a_relative_one()
    {
        var manager = Manager();
        var control = new RemoteControl(manager);

        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "repos", @"D:\repos"]).ExitCode);
        Assert.Equal(@"D:\repos", manager.State.ReposFolder);
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "repos", "repos"]).ExitCode);
    }

    // Remote sessions step 3: where a repo's task sessions run, set by its folder (a worktree's repo), "here" the default.
    [WindowsFact]
    public void Remote_run_on_sets_where_a_repos_sessions_run()
    {
        var manager = Manager();
        var control = new RemoteControl(manager);

        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "server"]).ExitCode);
        Assert.Equal(SessionHost.Server, SessionHosting.Of(manager.State.SessionHosts, @"D:\repos\Deskbar\.claude\worktrees\x"));
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "here"]).ExitCode);
        Assert.Null(manager.State.SessionHosts);
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "moon"]).ExitCode);
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "run-on", "Deskbar", "server"]).ExitCode);
    }

    [Theory]
    [InlineData("status")]
    [InlineData("code")]
    [InlineData("unpair")]
    [InlineData("forget")]
    public void Without_a_link_the_commands_say_so(string word)
    {
        var reply = new RemoteControl(Manager()).Execute(["remote", word]);

        Assert.NotEqual(ControlReply.Ok, reply.ExitCode);
        Assert.Contains("The remote link is not running in this process.", reply.Output);
    }

    [Fact]
    public void Without_a_link_pair_says_so() =>
        Assert.Contains("The remote link is not running in this process.",
            new RemoteControl(Manager()).Execute(["remote", "pair", "100.1.2.3", "ABCDE-FGHJK"]).Output);
}
