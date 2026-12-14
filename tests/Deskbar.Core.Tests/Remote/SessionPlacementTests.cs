using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Which machine a task's new session starts on (server-first placement PR 3, SessionPlacement): the wanted place, the
// candidates and their order, the overflow line, his click, and the waiting line's words for every reason.
public sealed class SessionPlacementTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const long Gb = 1L << 30;

    // A paired server as placement sees it. By default connected, offering hosted starts, a current report, room to spare.
    static ServerLink Server(string machine, double cpu = 20, long usedGb = 8, long totalGb = 32, int working = 0, int cap = 10,
        string? busy = null, LinkState state = LinkState.Connected, bool hostedStart = true, bool report = true, TimeSpan? age = null,
        string os = HostOs.Windows, string[]? labels = null) =>
        new(Guid.NewGuid(), machine, new LinkStatus(state, "100.64.0.1:47821", state == LinkState.Connected ? machine : null)
        {
            PeerFeatures = state == LinkState.Connected && hostedStart ? [LinkFeatures.HostedStart] : [],
        })
        {
            Host = new HostInfo(os, machine, "2.6.300", (labels ?? []).ToValueList()),
            Load = report ? new HostLoad(cpu, usedGb * Gb, totalGb * Gb, 5, null, working, 0, cap, busy, Now) { ClaudeWorking = working } : Maybe<HostLoad>.None,
            LoadAt = report ? Now - (age ?? TimeSpan.FromSeconds(5)) : null,
        };

    static readonly ThisPcLoad Calm = new(10.0, 40.0, 0);

    // A line stricter than this PC's ordinary gates, as Petre may set one; the default is the ordinary gates themselves
    // (AppState.Overflow, tested in Remote_overflow_defaults_to_the_ordinary_gates).
    static readonly OverflowSettings Strict = new(true, 50, 70, 3);

    static Placed Place(IReadOnlyList<ServerLink> servers, WantedPlace? wanted = null, ThisPcLoad? here = null, OverflowSettings? overflow = null,
        bool clicked = false, IReadOnlyDictionary<Guid, DateTimeOffset>? skipped = null, string? needsOs = null) =>
        SessionPlacement.Place(new PlacementAsk(wanted ?? WantedPlace.Auto, servers, here ?? Calm, overflow ?? Strict, clicked,
            skipped ?? new Dictionary<Guid, DateTimeOffset>(), needsOs is null ? Maybe<string>.None : needsOs, Now));

    static string WaitLine(Placed placed) => Assert.IsType<Placed.Wait>(placed).Line;

    // ---- the wanted place ----

    [Fact]
    public void With_no_server_paired_auto_is_this_pc() => Assert.IsType<Placed.Here>(Place([]));

    [Fact]
    public void A_repo_set_to_here_stays_here_with_servers_free() =>
        Assert.IsType<Placed.Here>(Place([Server("IT-PC094")], new WantedPlace(WantedKind.Here)));

    [Fact]
    public void The_tasks_pin_beats_the_repos_word()
    {
        var servers = new[] { Server("IT-PC094") };

        Assert.Equal(new WantedPlace(WantedKind.Here, FromTask: true), SessionPlacement.WantedFor(Maybe.From("here"), "server", servers));
        Assert.Equal(new WantedPlace(WantedKind.Named, "IT-PC094", true), SessionPlacement.WantedFor(Maybe.From("IT-PC094"), "here", servers));
        Assert.Equal(new WantedPlace(WantedKind.AnyServer), SessionPlacement.WantedFor(Maybe<string>.None, "server", servers));
        Assert.Equal(WantedPlace.Auto, SessionPlacement.WantedFor(Maybe<string>.None, "auto", servers));
    }

    // Deskbar-reports #101 and #102: this PC's own machine name is this PC, not a server that does not exist, and a label
    // this PC carries lets it take the start too. A server's own name or label it lacks is unchanged.
    [Fact]
    public void This_pcs_name_and_labels_name_this_pc_too()
    {
        var servers = new[] { Server("IT-PC094", labels: ["gpu"]) };
        var me = new ThisPc("DESKTOP-EUMPUNP", ["infisical", "gpu"]);

        Assert.Equal(new WantedPlace(WantedKind.Here, FromTask: true), SessionPlacement.WantedFor(Maybe.From("desktop-eumpunp"), "auto", servers, me));
        Assert.Equal(new WantedPlace(WantedKind.Named, "infisical", true, HereToo: true), SessionPlacement.WantedFor(Maybe.From("infisical"), "auto", servers, me));
        Assert.Equal(new WantedPlace(WantedKind.Named, "GPU", true, HereToo: true), SessionPlacement.WantedFor(Maybe.From("GPU"), "auto", servers, me));
        Assert.Equal(new WantedPlace(WantedKind.Named, "IT-PC094", true), SessionPlacement.WantedFor(Maybe.From("IT-PC094"), "auto", servers, me));
        // A repo's word: this PC's name is here, its label is known even while no server has it.
        Assert.Equal(new WantedPlace(WantedKind.Here), SessionPlacement.WantedFor(Maybe<string>.None, "DESKTOP-EUMPUNP", servers, me));
        Assert.Equal(new WantedPlace(WantedKind.Named, "infisical", HereToo: true), SessionPlacement.WantedFor(Maybe<string>.None, "infisical", servers, me));
        // Without this PC, as every caller before this change: a server named as this PC would be is waited for.
        Assert.Equal(new WantedPlace(WantedKind.Named, "DESKTOP-EUMPUNP", true), SessionPlacement.WantedFor(Maybe.From("DESKTOP-EUMPUNP"), "auto", servers));
    }

    [Fact]
    public void A_label_only_this_pc_carries_runs_here_and_never_on_a_server_without_it()
    {
        var wanted = new WantedPlace(WantedKind.Named, "infisical", true, HereToo: true);

        Assert.IsType<Placed.Here>(Place([Server("IT-PC094")], wanted));
        Assert.IsType<Placed.Here>(Place([], wanted));
    }

    [Fact]
    public void A_label_both_carry_goes_to_the_server_first_and_overflows_here()
    {
        var wanted = new WantedPlace(WantedKind.Named, "gpu", true, HereToo: true);

        var free = Assert.IsType<Placed.Server>(Place([Server("IT-PC094", labels: ["gpu"])], wanted));
        Assert.Equal("IT-PC094", free.Machine);
        Assert.IsType<Placed.Here>(Place([Server("IT-PC094", labels: ["gpu"], busy: "cpu")], wanted));
    }

    [Fact]
    public void A_label_this_pc_carries_waits_while_this_pc_is_over_its_line_and_a_click_runs_it_here()
    {
        var wanted = new WantedPlace(WantedKind.Named, "infisical", true, HereToo: true);
        var loaded = new ThisPcLoad(95.0, 40.0, 0);

        Assert.Equal("Waits for a machine with label infisical: IT-PC094 does not have label infisical, this PC is over its overflow line (CPU 95%).",
            WaitLine(Place([Server("IT-PC094")], wanted, loaded)));
        Assert.IsType<Placed.Here>(Place([Server("IT-PC094")], wanted, loaded, clicked: true));
    }

    [Fact]
    public void Busy_is_read_as_auto() =>
        Assert.Equal(WantedPlace.Auto, SessionPlacement.WantedFor(Maybe<string>.None, "busy", [Server("IT-PC094")]));

    // An unknown repo word keeps today's safety: this PC. A word that names a paired server, by machine or label, is that server.
    [Fact]
    public void A_repo_word_is_a_server_only_while_one_answers_to_it()
    {
        var servers = new[] { Server("IT-PC094", labels: ["gpu"]) };

        Assert.Equal(new WantedPlace(WantedKind.Here), SessionPlacement.WantedFor(Maybe<string>.None, "moon", servers));
        Assert.Equal(new WantedPlace(WantedKind.Named, "it-pc094"), SessionPlacement.WantedFor(Maybe<string>.None, "it-pc094", servers));
        Assert.Equal(new WantedPlace(WantedKind.Named, "GPU"), SessionPlacement.WantedFor(Maybe<string>.None, "GPU", servers));
    }

    // A task's pin to a machine is his: it waits for it even while no such server is paired.
    [Fact]
    public void A_tasks_pin_to_an_unknown_machine_waits_for_it()
    {
        var wanted = SessionPlacement.WantedFor(Maybe.From("VPS-9"), "auto", [Server("IT-PC094")]);

        Assert.Equal(new WantedPlace(WantedKind.Named, "VPS-9", true), wanted);
        Assert.Equal("Waits for VPS-9: IT-PC094 does not have label VPS-9.", WaitLine(Place([Server("IT-PC094")], wanted)));
    }

    // ---- candidates and their order ----

    [Fact]
    public void The_server_with_most_free_memory_wins()
    {
        var tight = Server("AAA", usedGb: 28);
        var roomy = Server("ZZZ", usedGb: 4);

        Assert.Equal(roomy.Id, Assert.IsType<Placed.Server>(Place([tight, roomy])).Id);
    }

    [Fact]
    public void Lower_cpu_breaks_a_memory_tie_then_the_name()
    {
        var hot = Server("AAA", cpu: 60);
        var cool = Server("ZZZ", cpu: 10);
        Assert.Equal(cool.Id, Assert.IsType<Placed.Server>(Place([hot, cool])).Id);

        var b = Server("b-box");
        var a = Server("A-box");
        Assert.Equal(a.Id, Assert.IsType<Placed.Server>(Place([b, a])).Id);
    }

    [Fact]
    public void A_server_goes_before_this_pc_under_auto() =>
        Assert.Equal("IT-PC094", Assert.IsType<Placed.Server>(Place([Server("IT-PC094")])).Machine);

    [Fact]
    public void Names_and_labels_match_in_any_case_and_the_os_is_a_label()
    {
        var windows = Server("IT-PC094", labels: ["gpu"]);
        var linux = Server("VPS-1", os: HostOs.Linux);

        Assert.True(SessionPlacement.Matches(windows, "it-pc094"));
        Assert.True(SessionPlacement.Matches(windows, "GPU"));
        Assert.True(SessionPlacement.Matches(windows, "Windows"));
        Assert.True(SessionPlacement.Matches(linux, "linux"));
        Assert.False(SessionPlacement.Matches(linux, "gpu"));
        Assert.Equal(linux.Id, Assert.IsType<Placed.Server>(Place([windows, linux], new WantedPlace(WantedKind.Named, "LINUX"))).Id);
        Assert.Equal(windows.Id, Assert.IsType<Placed.Server>(Place([linux, windows], new WantedPlace(WantedKind.Named, "gpu"))).Id);
    }

    [Fact]
    public void A_server_whose_welcome_had_no_host_info_reads_as_windows() =>
        Assert.True(SessionPlacement.Matches(Server("OLD") with { Host = Maybe<HostInfo>.None }, "windows"));

    [Fact]
    public void A_repo_that_needs_windows_skips_a_linux_server()
    {
        var linux = Server("VPS-1", os: HostOs.Linux, usedGb: 1);
        var windows = Server("IT-PC094", usedGb: 20);

        Assert.Equal(windows.Id, Assert.IsType<Placed.Server>(Place([linux, windows], needsOs: HostOs.Windows)).Id);
        Assert.Equal(Maybe<string>.None, SessionPlacement.OsNeededBy(@"E:\repos\Deskbar"));
    }

    // ---- why a server is no candidate, in the waiting line ----

    [Fact]
    public void Every_reason_has_its_words()
    {
        var refused = Server("REFUSER");
        var servers = new[]
        {
            Server("IT-PC094", cpu: 92, usedGb: 12, busy: "the machine is busy: the CPU averaged 92% over the last 2 minutes"),
            Server("VPS-1", state: LinkState.Connecting),
            Server("FULL", working: 10, cap: 10),
            Server("QUIET", report: false),
            Server("STALE", age: TimeSpan.FromMinutes(2)),
            Server("OLD", hostedStart: false),
            refused,
        };

        var line = WaitLine(Place(servers, overflow: Strict with { On = false },
            skipped: new Dictionary<Guid, DateTimeOffset> { [refused.Id] = Now + TimeSpan.FromMinutes(1) }));

        Assert.Equal("Waits for a server: IT-PC094 is busy (CPU 92%, memory 38%), VPS-1 is unreachable, FULL has 10 sessions working, its cap, "
            + "QUIET has sent no load report yet, STALE has sent no load report lately, "
            + "OLD does not take starts (its server role is off or its Deskbar is too old), REFUSER could not take this start just now, "
            + "overflow to this PC is off.", line);
    }

    [Fact]
    public void A_skip_that_has_run_out_counts_no_more()
    {
        var server = Server("IT-PC094");

        Assert.IsType<Placed.Server>(Place([server], skipped: new Dictionary<Guid, DateTimeOffset> { [server.Id] = Now - TimeSpan.FromSeconds(1) }));
    }

    [Fact]
    public void One_session_working_is_said_in_the_singular() =>
        Assert.Contains("has 1 session working, its cap", WaitLine(Place([Server("ONE", working: 1, cap: 1)], new WantedPlace(WantedKind.AnyServer))));

    // ---- the overflow line ----

    [Fact]
    public void Under_auto_with_no_server_free_this_pc_takes_the_start_under_its_line() =>
        Assert.IsType<Placed.Here>(Place([Server("IT-PC094", busy: "busy")], here: new ThisPcLoad(49.0, 69.0, 2)));

    [Fact]
    public void Over_the_cpu_or_memory_line_it_waits_and_says_which()
    {
        var busy = Server("IT-PC094", cpu: 92, busy: "busy");

        Assert.Equal("Waits for a server: IT-PC094 is busy (CPU 92%, memory 25%), this PC is over its overflow line (memory 74%).",
            WaitLine(Place([busy], here: new ThisPcLoad(20.0, 74.0, 0))));
        Assert.Contains("this PC is over its overflow line (CPU 50%, memory 70%)", WaitLine(Place([busy], here: new ThisPcLoad(50.0, 70.0, 0))));
    }

    [Fact]
    public void At_the_overflow_cap_it_waits() =>
        Assert.Contains("this PC has 3 sessions working, its overflow cap", WaitLine(Place([Server("IT-PC094", busy: "busy")], here: new ThisPcLoad(5.0, 5.0, 3))));

    [Fact]
    public void Unknown_averages_count_as_under_the_line() =>
        Assert.IsType<Placed.Here>(Place([Server("IT-PC094", busy: "busy")], here: ThisPcLoad.Unknown));

    [Fact]
    public void The_thresholds_are_the_settings() =>
        Assert.IsType<Placed.Here>(Place([Server("IT-PC094", busy: "busy")], here: new ThisPcLoad(60.0, 80.0, 5),
            overflow: new OverflowSettings(true, 70, 90, 6)));

    [Fact]
    public void Under_server_this_pc_is_never_the_overflow()
    {
        var line = WaitLine(Place([Server("IT-PC094", state: LinkState.Connecting)], new WantedPlace(WantedKind.AnyServer)));

        Assert.Equal("Waits for a server: IT-PC094 is unreachable.", line);
    }

    [Fact]
    public void Server_with_no_server_paired_waits_and_says_so() =>
        Assert.Equal("Waits for a server: no server is paired.", WaitLine(Place([], new WantedPlace(WantedKind.AnyServer))));

    // A machine name leaves the other servers out of the line; a label names each one that lacks it.
    [Fact]
    public void A_named_machine_waits_for_that_machine_alone()
    {
        var servers = new[] { Server("IT-PC094", state: LinkState.Connecting), Server("VPS-1") };

        Assert.Equal("Waits for IT-PC094: IT-PC094 is unreachable.", WaitLine(Place(servers, new WantedPlace(WantedKind.Named, "it-pc094"))));
        Assert.Equal("Waits for gpu: IT-PC094 does not have label gpu, VPS-1 does not have label gpu.",
            WaitLine(Place(servers, new WantedPlace(WantedKind.Named, "gpu"))));
        Assert.Equal("Waits for VPS-9: no paired server is called VPS-9 or has that label.", WaitLine(Place([], new WantedPlace(WantedKind.Named, "VPS-9", true))));
    }

    // ---- his click ----

    [Fact]
    public void A_click_takes_the_best_server_when_there_is_one()
    {
        var server = Server("IT-PC094");

        Assert.Equal(server.Id, Assert.IsType<Placed.Server>(Place([server], clicked: true)).Id);
    }

    [Fact]
    public void A_click_with_no_server_free_starts_here_at_once_past_the_overflow_line()
    {
        var busy = Server("IT-PC094", busy: "busy");
        var overloaded = new ThisPcLoad(95.0, 95.0, 10);

        Assert.IsType<Placed.Here>(Place([busy], here: overloaded, clicked: true));
        Assert.IsType<Placed.Here>(Place([busy], new WantedPlace(WantedKind.AnyServer), overloaded, clicked: true));
        Assert.IsType<Placed.Here>(Place([busy], overflow: Strict with { On = false }, clicked: true));
    }

    [Fact]
    public void A_click_still_waits_for_a_named_machine_or_the_tasks_pin()
    {
        var busy = Server("IT-PC094", busy: "busy");

        Assert.IsType<Placed.Wait>(Place([busy], new WantedPlace(WantedKind.Named, "IT-PC094"), clicked: true));
        Assert.IsType<Placed.Wait>(Place([busy], new WantedPlace(WantedKind.AnyServer, FromTask: true), clicked: true));
    }

    // ---- `remote status` ----

    [Fact]
    public void The_verdicts_list_every_server_in_paired_order()
    {
        var free = Server("FREE");
        var down = Server("DOWN", state: LinkState.Connecting);

        var verdicts = SessionPlacement.Verdicts(WantedPlace.Auto, [down, free], new Dictionary<Guid, DateTimeOffset>(), Maybe<string>.None, Now);

        Assert.Equal([down.Id, free.Id], verdicts.Select(v => v.Server.Id));
        Assert.Equal("DOWN is unreachable", verdicts[0].WhyNot.Value);
        Assert.True(verdicts[1].Candidate);
    }

    // Petre, 2026-12-13: with the ordinary gates as the line (busy hold 80% and 90%, the cap), a start no server can take
    // runs here whenever this PC would run it anyway.
    [Fact]
    public void Under_the_ordinary_gates_a_start_no_server_can_take_runs_here()
    {
        var ordinary = new OverflowSettings(true, 80, 90, 10);
        var servers = new[] { Server("IT-PC094", state: LinkState.Connecting), Server("FULL", working: 10, cap: 10), Server("QUIET", report: false) };

        Assert.IsType<Placed.Here>(Place(servers, here: new ThisPcLoad(70.0, 85.0, 9), overflow: ordinary));
        Assert.IsType<Placed.Wait>(Place(servers, here: new ThisPcLoad(70.0, 85.0, 10), overflow: ordinary));
    }

    // Second review, finding 4: a start this PC would only queue (no free slot under the pace, starts waiting, the reserve,
    // a dead login) waits for a server instead, with the reason in its line.
    [Fact]
    public void A_start_this_pc_would_hold_waits_for_a_server()
    {
        var ordinary = new OverflowSettings(true, 80, 90, 10);
        var servers = new[] { Server("FULL", working: 10, cap: 10) };

        var placed = Assert.IsType<Placed.Wait>(Place(servers, here: new ThisPcLoad(10.0, 40.0, 1) { WouldWait = "no free slot, 2 of 2 running" }, overflow: ordinary));
        Assert.Contains("this PC would hold it (no free slot, 2 of 2 running)", placed.Line);
    }

    [Fact]
    public void A_line_without_its_numbers_keeps_the_machine_names()
    {
        Assert.Equal(SessionPlacement.ReasonsOf("Waits for a server: IT-PC094 is busy (CPU 92%, memory 61%), FULL has 10 sessions working, its cap."),
            SessionPlacement.ReasonsOf("Waits for a server: IT-PC094 is busy (CPU 88%, memory 64.5%), FULL has 9 sessions working, its cap."));
        Assert.NotEqual(SessionPlacement.ReasonsOf("Waits for IT-PC094 to start it."), SessionPlacement.ReasonsOf("Waits for IT-PC095 to start it."));
    }

    [Fact]
    public void Why_not_here_is_none_under_the_line() =>
        Assert.Equal(Maybe<string>.None, SessionPlacement.WhyNotHere(Calm, Strict));
}
