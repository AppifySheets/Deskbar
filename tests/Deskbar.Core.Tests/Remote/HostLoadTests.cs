using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Server-first placement PR 2 (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Host info and the load
// report"): the messages on the wire, the report's arithmetic, the Claude process count, and what the bar's server button shows.
public sealed class HostLoadTests
{
    static readonly DateTimeOffset At = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid ServerId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    static HostLoad Load(double cpu = 37, double disk = 12, string? busy = null, int sessions = 3, int cap = 8) =>
        new(cpu, 8L << 30, 32L << 30, disk, null, sessions, 2L << 30, cap, busy, At);

    // ---- the messages ----

    [Fact]
    public void A_load_report_survives_a_round_trip()
    {
        var load = Load(busy: "the machine is busy: CPU 96%") with { Steal = 4.5 };
        Assert.Equal(load, LinkJson.Read(LinkJson.Write(load)).Value);
        Assert.StartsWith("{\"type\":\"host-load\"", LinkJson.Write(load));
    }

    [Fact]
    public void A_load_report_without_steal_or_busy_reads_them_as_null()
    {
        var load = (HostLoad)LinkJson.Read(LinkJson.Write(Load())).Value;
        Assert.Null(load.Steal);
        Assert.Null(load.Busy);
    }

    // The reader is strict: a report missing a field is a broken frame, not a report of zeros.
    [Fact]
    public void A_load_report_missing_a_field_is_a_failure() =>
        Assert.True(LinkJson.Read("{\"type\":\"host-load\",\"cpu\":10}").IsFailure);

    // A conversation reads a load report as a known message (this build knows the type).
    [Fact]
    public void ReadAny_knows_the_load_report() =>
        Assert.Equal(Load(), LinkJson.ReadAny(LinkJson.Write(Load())).Value.Value);

    // An OLD client never sees a host-load (the server sends it only to a client that listed the feature), but if it did, its
    // ReadAny would skip the unknown type rather than end the conversation. This is that reader's view of the frame.
    [Fact]
    public void An_unknown_type_like_host_load_to_an_older_build_is_skipped() =>
        Assert.True(LinkJson.ReadAny("{\"type\":\"host-load-v9\",\"cpu\":1}").Value.HasNoValue);

    [Fact]
    public void A_welcome_carries_host_info_both_ways()
    {
        var welcome = new Welcome(ServerId, "IT-PC094", "2.6.300")
        {
            Features = [LinkFeatures.HostInfo, LinkFeatures.HostLoad],
            Host = new HostInfo(HostOs.Linux, "vps-1", "2.6.300", ["big"]),
        };
        Assert.Equal(welcome, LinkJson.Read(LinkJson.Write(welcome)).Value);
    }

    // A server that predates host-info sends no Host: it still reads, as null (the client takes it for Windows).
    [Fact]
    public void A_welcome_without_host_info_reads() =>
        Assert.Null(((Welcome)LinkJson.Read(
            "{\"type\":\"welcome\",\"serverId\":\"11111111-2222-3333-4444-555555555555\",\"machine\":\"B\",\"appVersion\":\"1\"}").Value).Host);

    // What an older client's reader does with a newer Welcome: a property it does not know is ignored, so the Welcome
    // still reads. Shown with a property this build does not know either.
    [Fact]
    public void A_welcome_with_a_field_the_reader_does_not_know_still_reads() =>
        Assert.True(LinkJson.Read(
            "{\"type\":\"welcome\",\"serverId\":\"11111111-2222-3333-4444-555555555555\",\"machine\":\"B\",\"appVersion\":\"1\",\"fromTheFuture\":{\"x\":1}}").IsSuccess);

    // ---- the report's arithmetic ----

    [Fact]
    public void The_report_averages_cpu_disk_and_steal_and_takes_the_newest_memory()
    {
        var readings = new[]
        {
            new LoadReading(10, 1000, 4000, 0, 2),
            new LoadReading(30, 2000, 4000, 20, null),
            new LoadReading(50, 3000, 4000, 40, 4),
        };

        var load = HostLoadReport.Of(readings, new ClaudeTally(2, 500), 8, Maybe<string>.None, At).Value;

        Assert.Equal(30, load.Cpu);
        Assert.Equal(20, load.Disk);
        Assert.Equal(3, load.Steal);
        Assert.Equal(3000, load.MemoryUsed);
        Assert.Equal(4000, load.MemoryTotal);
        Assert.Equal(2, load.ClaudeSessions);
        Assert.Equal(500, load.ClaudeMemory);
        Assert.Equal(8, load.Cap);
        Assert.Null(load.Busy);
        Assert.Equal(At, load.At);
    }

    [Fact]
    public void The_report_carries_the_busy_reason_and_no_steal_where_none_was_read()
    {
        var load = HostLoadReport.Of([new LoadReading(99, 1, 2, 3, null)], ClaudeTally.None, 4, "the machine is busy", At).Value;
        Assert.Equal("the machine is busy", load.Busy);
        Assert.Null(load.Steal);
    }

    [Fact]
    public void No_reading_makes_no_report() =>
        Assert.True(HostLoadReport.Of([], ClaudeTally.None, 4, Maybe<string>.None, At).HasNoValue);

    // ---- Claude's processes ----

    // The command lines measured on Petre's PC (ClaudeProcesses' comment): the daemon and the per-session terminal hosts are
    // not sessions, the sessions are, and all of them count towards the memory.
    [Fact]
    public void Only_sessions_count_as_sessions_but_every_process_counts_for_memory()
    {
        const string exe = @"C:\Users\someone\.local\bin\claude.exe";
        var tally = ClaudeProcesses.Tally(
        [
            new ClaudeProcess($"{exe} daemon run --json-path C:\\x", 100),
            new ClaudeProcess($"{exe} --bg-pty-host \\\\.\\pipe\\cc-daemon-1", 110),
            new ClaudeProcess($"{exe} --session-id faa3256b --model opus", 300),
            new ClaudeProcess($"\"{exe}\" --resume C:\\Users\\someone\\.claude\\x.jsonl", 400),
            new ClaudeProcess($"{exe} agents --json", 50),
            new ClaudeProcess(null, 200),
        ]);
        Assert.Equal(3, tally.Sessions);
        Assert.Equal(1160, tally.Memory);
    }

    [Fact]
    public void A_bare_claude_is_an_interactive_session() => Assert.True(ClaudeProcesses.IsSession("claude"));

    [Fact]
    public void A_linux_command_line_is_read_the_same_way()
    {
        Assert.False(ClaudeProcesses.IsSession("/home/me/.local/bin/claude --bg-pty-host /tmp/cc-daemon-1"));
        Assert.True(ClaudeProcesses.IsSession("/home/me/.local/bin/claude --session-id abc"));
    }

    // ---- the bar's server button ----

    [Theory]
    [InlineData("IT-PC094", "94")]
    [InlineData("VPS-1", "V1")]
    [InlineData("DESKTOP-EUMPUNP", "EU")]
    [InlineData("build.example.com", "BU")]
    [InlineData("vps-1.tail1234.ts.net", "V1")]
    [InlineData("x", "X")]
    [InlineData("42", "42")]
    [InlineData("7", "7")]
    [InlineData("", "?")]
    public void The_tag_comes_from_the_machine_name(string machine, string tag) =>
        Assert.Equal(tag, ServerLoadViews.TagOf(machine));

    static ServerLink Connected(Maybe<HostLoad> load) =>
        new(ServerId, "IT-PC094", new LinkStatus(LinkState.Connected, "100.64.0.1:47821", "IT-PC094", "2.6.300", At)) { Load = load, LastSeen = At };

    [Fact]
    public void A_connected_server_with_a_report_shows_its_levels_and_readings()
    {
        var view = ServerLoadViews.Of(Connected(Load()), false, At);

        Assert.Equal(ServerLoadLook.Normal, view.Look);
        Assert.Equal("94", view.Tag);
        Assert.Equal(37, view.Cpu);
        Assert.Equal(25, view.Memory);
        Assert.Equal(12, view.Disk);
        Assert.False(view.Filtered);
        Assert.Equal(
            new[]
            {
                "IT-PC094", "CPU 37%", "Memory 25%, 8.0 of 32.0 GB in use", "Disk 12% active", "3 Claude sessions, 2.0 GB of memory",
                ServerLoadViews.ClickLine,
            }.ToValueList(),
            view.Tip);
    }

    [Fact]
    public void A_busy_verdict_makes_the_busy_look_and_says_why()
    {
        var view = ServerLoadViews.Of(Connected(Load(cpu: 96, busy: "the machine is busy: CPU 96%")), true, At);

        Assert.Equal(ServerLoadLook.Busy, view.Look);
        Assert.True(view.Filtered);
        Assert.Contains("Busy: the machine is busy: CPU 96%", view.Tip);
    }

    [Fact]
    public void A_server_at_its_cap_says_so()
    {
        var view = ServerLoadViews.Of(Connected(Load(sessions: 8, cap: 8)), false, At);
        Assert.Contains("At its cap of 8: it takes no more sessions now", view.Tip);
        Assert.Contains("8 Claude sessions, 2.0 GB of memory", view.Tip);
    }

    [Fact]
    public void A_server_that_dropped_is_unreachable_since_it_was_last_seen_with_its_last_readings()
    {
        var server = new ServerLink(ServerId, "VPS-1", new LinkStatus(LinkState.Connecting, "100.64.0.2:47821"))
            { Load = Load(), LastSeen = At };

        var view = ServerLoadViews.Of(server, false, At.AddMinutes(5));

        Assert.Equal(ServerLoadLook.Unreachable, view.Look);
        Assert.Equal("V1", view.Tag);
        Assert.Equal((0d, 0d, 0d), (view.Cpu, view.Memory, view.Disk));
        Assert.Equal(
            new[]
            {
                "VPS-1", $"Unreachable since {At.ToLocalTime():HH:mm}", "Last seen: CPU 37%, memory 25%, disk 12%", ServerLoadViews.ClickLine,
            }.ToValueList(),
            view.Tip);
    }

    // One with no report yet shows the unreachable look until its first report (the task's brief).
    [Fact]
    public void A_connected_server_with_no_report_yet_looks_unreachable()
    {
        var view = ServerLoadViews.Of(Connected(Maybe<HostLoad>.None), false, At);
        Assert.Equal(ServerLoadLook.Unreachable, view.Look);
        Assert.Equal("No load report yet", view.Tip[1]);
    }

    [Fact]
    public void A_server_never_connected_says_so() =>
        Assert.Equal("Not connected yet",
            ServerLoadViews.Of(new ServerLink(ServerId, "VPS-1", new LinkStatus(LinkState.Connecting, "x")), false, At).Tip[1]);
}
