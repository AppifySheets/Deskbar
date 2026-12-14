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

    // Remote sessions step 3, with server-first placement PR 3's words: where a repo's task sessions run, set by its folder
    // (a worktree's repo). auto is the default and is not stored; here, server and a machine name are.
    [WindowsFact]
    public void Remote_run_on_sets_where_a_repos_sessions_run()
    {
        var manager = Manager();
        var control = new RemoteControl(manager);

        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "server"]).ExitCode);
        Assert.Equal("server", SessionHosting.Of(manager.State.SessionHosts, @"D:\repos\Deskbar\.claude\worktrees\x"));
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "here"]).ExitCode);
        Assert.Equal("here", SessionHosting.Of(manager.State.SessionHosts, @"D:\repos\Deskbar"));
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "auto"]).ExitCode);
        Assert.Null(manager.State.SessionHosts);
        // busy, the older word, is stored as what it now means: auto, the default, so nothing.
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "busy"]).ExitCode);
        Assert.Null(manager.State.SessionHosts);
        // Without a link a machine name cannot be checked, so it is stored as given.
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "IT-PC094"]).ExitCode);
        Assert.Equal("IT-PC094", SessionHosting.Of(manager.State.SessionHosts, @"D:\repos\Deskbar"));
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "two words"]).ExitCode);
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "run-on", "Deskbar", "server"]).ExitCode);
    }

    // With the link running, a machine name or label must be one a paired server answers to; the refusal names them.
    [WindowsFact]
    public void Remote_run_on_checks_a_machine_against_the_paired_servers()
    {
        var manager = Manager();
        var link = new FakeLink
        {
            Servers =
            [
                new(Guid.NewGuid(), "IT-PC094", new LinkStatus(LinkState.Connecting))
                {
                    Host = new HostInfo(HostOs.Windows, "IT-PC094", "2.6.300", ["gpu"]),
                },
            ],
        };
        var control = new RemoteControl(manager, remote: link);

        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "it-pc094"]).ExitCode);
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "run-on", @"D:\repos\Freight", "GPU"]).ExitCode);
        var refused = control.Execute(["remote", "run-on", @"D:\repos\Deskbar", "VPS-1"]);
        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("No paired server is called VPS-1 or has the label VPS-1; paired: IT-PC094.", refused.Output);
    }

    // Server-first placement PR 3: the overflow switch and its three lines, each refused outside its range, and the status
    // with this PC's load against them.
    // `remote hints` (Deskbar task baf4e710): what each machine is for, in his words, for the placement check; shown, set
    // from the words or stdin's text, and cleared.
    [Fact]
    public void Remote_hints_are_set_shown_and_cleared()
    {
        Assert.Contains(ControlUsage.All, c => c.Verb == "remote" && c.Arguments == "hints [<text>|-|clear]");
        var manager = Manager();
        var control = new RemoteControl(manager);

        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "hints", "Stock migrations run on IT-PC094."]).ExitCode);
        Assert.Equal("Stock migrations run on IT-PC094.", manager.State.PlacementHints);
        Assert.Equal("Stock migrations run on IT-PC094.", Json(control.Execute(["remote", "hints"])).GetProperty("hints").GetString());
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "hints", "clear"]).ExitCode);
        Assert.Null(manager.State.PlacementHints);
        Assert.Equal(["remote", "hints", "from stdin"], ControlArguments.WithTextInput(["remote", "hints", "-"], () => "from stdin\n"));
    }

    [Fact]
    public void Remote_overflow_sets_and_reports_the_line()
    {
        Assert.Contains(ControlUsage.All, c => c.Verb == "remote" && c.Arguments == "overflow [on|off|status]");
        Assert.Contains(ControlUsage.All, c => c.Verb == "remote" && c.Arguments == "overflow cpu|memory|sessions <n>|default");
        Assert.Contains(ControlUsage.All, c => c.Verb == "remote" && c.Arguments == "labels [<a,b,...>|clear]");
        Assert.Contains(ControlUsage.All, c => c.Verb == "remote" && c.Arguments == "run-on <folder> auto|here|server|<machine>");
        var manager = Manager();
        var load = new ThisPcLoad(62.4, 40.0, 1);
        var control = new RemoteControl(manager, taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [],
            (_, _, _) => Result.Success(), (_, _) => Result.Success()) { PlacementLoad = () => load });

        // Petre, 2026-12-13: unset, the lines are this PC's ordinary gates, the busy hold's thresholds and the cap.
        var status = Json(control.Execute(["remote", "overflow"]));
        Assert.Equal("on", status.GetProperty("overflow").GetString());
        Assert.Equal(manager.State.BusySettings.Cpu, status.GetProperty("cpu").GetInt32());
        Assert.Equal(manager.State.BusySettings.Memory, status.GetProperty("memory").GetInt32());
        Assert.Equal(manager.State.ClaudeMaxSessionsInEffect, status.GetProperty("sessions").GetInt32());
        Assert.Equal("same as the busy hold", status.GetProperty("cpuFrom").GetString());
        Assert.Equal("same as the cap", status.GetProperty("sessionsFrom").GetString());
        Assert.Equal(62, status.GetProperty("now").GetProperty("cpu").GetDouble());
        Assert.Equal(1, status.GetProperty("now").GetProperty("sessionsInTurn").GetInt32());
        Assert.True(status.GetProperty("takesOverflow").GetBoolean());
        // The busy hold's own threshold moves the line with it while the line is unset.
        Assert.True(manager.SetMachineBusyCpu(60).IsSuccess);
        Assert.Equal("this PC is over its overflow line (CPU 62%)", Json(control.Execute(["remote", "overflow"])).GetProperty("why").GetString());

        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "overflow", "cpu", "70%"]).ExitCode);
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "overflow", "memory", "80"]).ExitCode);
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "overflow", "sessions", "5"]).ExitCode);
        Assert.Equal(new OverflowSettings(true, 70, 80, 5), manager.State.Overflow);
        Assert.Equal("set", Json(control.Execute(["remote", "overflow", "status"])).GetProperty("cpuFrom").GetString());
        Assert.True(Json(control.Execute(["remote", "overflow", "status"])).GetProperty("takesOverflow").GetBoolean());

        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "overflow", "off"]).ExitCode);
        Assert.False(manager.State.Overflow.On);
        Assert.Equal("overflow to this PC is off", Json(control.Execute(["remote", "overflow"])).GetProperty("why").GetString());
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "overflow", "on"]).ExitCode);
        Assert.True(manager.State.Overflow.On);

        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "overflow", "cpu", "5"]).ExitCode);
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "overflow", "memory", "100"]).ExitCode);
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "overflow", "sessions", "0"]).ExitCode);
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "overflow", "disk", "10"]).ExitCode);
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "overflow", "maybe"]).ExitCode);
        Assert.Equal(new OverflowSettings(true, 70, 80, 5), manager.State.Overflow);

        // default puts a line back to the ordinary gate.
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "overflow", "cpu", "default"]).ExitCode);
        Assert.Null(manager.State.OverflowCpu);
        Assert.Equal(60, manager.State.Overflow.Cpu);
    }

    // Server-first placement PR 3: this server's labels, lower case and once each, cleared with clear. The reply says when a
    // client sees them.
    [Fact]
    public void Remote_labels_set_show_and_clear()
    {
        var manager = Manager();
        var control = new RemoteControl(manager);

        var set = control.Execute(["remote", "labels", "GPU,big", "gpu"]);
        Assert.Equal(ControlReply.Ok, set.ExitCode);
        Assert.Equal(["gpu", "big"], manager.State.RemoteLabels);
        Assert.Contains("Labels: gpu, big.", set.Output);
        Assert.Contains("remote server on", set.Output);
        Assert.Equal(2, Json(control.Execute(["remote", "labels"])).GetProperty("labels").GetArrayLength());
        Assert.NotEqual(ControlReply.Ok, control.Execute(["remote", "labels", "no good"]).ExitCode);
        Assert.Equal(ControlReply.Ok, control.Execute(["remote", "labels", "clear"]).ExitCode);
        Assert.Null(manager.State.RemoteLabels);
    }

    // Server-first placement PR 3: `remote status` says per server whether a start under auto could go there now and why
    // not, in the waiting line's words, and carries the overflow block.
    [Fact]
    public void Remote_status_says_which_servers_are_candidates()
    {
        var now = DateTimeOffset.Now;
        var connected = new LinkStatus(LinkState.Connected, "100.64.0.1:47821", "IT-PC094", "2.6.300", now)
        {
            PeerFeatures = [LinkFeatures.HostedStart],
        };
        var link = new FakeLink
        {
            Servers =
            [
                new(Guid.NewGuid(), "IT-PC094", connected)
                {
                    Load = new HostLoad(10, 4L << 30, 32L << 30, 1, null, 0, 0, 10, null, now),
                    LoadAt = now,
                },
                new(Guid.NewGuid(), "VPS-1", new LinkStatus(LinkState.Connecting, "100.64.0.2:47821")),
            ],
        };

        var json = Json(new RemoteControl(Manager(), remote: link).Execute(["remote", "status"]));
        var servers = json.GetProperty("servers");

        Assert.True(servers[0].GetProperty("placement").GetProperty("candidate").GetBoolean());
        Assert.False(servers[1].GetProperty("placement").GetProperty("candidate").GetBoolean());
        Assert.Equal("VPS-1 is unreachable", servers[1].GetProperty("placement").GetProperty("why").GetString());
        Assert.Equal("on", json.GetProperty("overflow").GetProperty("overflow").GetString());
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
