using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// What Manage's Servers tab and the task menu's "Start on" show (server-first placement PR 4):
// the placement list (PlacementChoices), a server's grid row in each state (ServerRowViews) and the overflow card's words
// (OverflowTexts).
public sealed class ManageServersViewTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const long Gb = 1L << 30;

    static ServerLink Server(string machine, LinkState state = LinkState.Connected, string[]? labels = null, string os = HostOs.Windows,
        int working = 3, int cap = 6, string? busy = null, bool report = true, TimeSpan? age = null, string? problem = null,
        DateTimeOffset? lastSeen = null) =>
        new(Guid.NewGuid(), machine, new LinkStatus(state, "10.20.0.15:47821", state == LinkState.Connected ? machine : null,
            LastSeen: state == LinkState.Connected ? Now : null, Problem: problem))
        {
            Host = new HostInfo(os, machine, "2.6.300", (labels ?? []).ToValueList()),
            Load = report ? new HostLoad(34, 16 * Gb, 32 * Gb, 48, null, working, 0, cap, busy, Now) { ClaudeWorking = working } : Maybe<HostLoad>.None,
            LoadAt = report ? Now - (age ?? TimeSpan.FromSeconds(5)) : null,
            LastSeen = lastSeen,
        };

    // ---- the placement list ----

    [Fact]
    public void The_run_on_list_is_the_keywords_then_each_machine_then_each_label()
    {
        var choices = PlacementChoices.For(
            [Server("IT-PC094"), Server("VPS-1", LinkState.Connecting, ["gpu", "big"], HostOs.Linux, report: false)],
            anyServer: true, Maybe<string>.None);

        Assert.Equal(["Auto (servers first)", "This PC", "Any server", "IT-PC094", "VPS-1", "Label: big", "Label: gpu"],
            choices.Select(c => c.Label));
        Assert.Equal(["auto", "here", "server", "IT-PC094", "VPS-1", "big", "gpu"], choices.Select(c => c.Word));
        Assert.Equal("3 of 6", choices.Single(c => c.Word == "IT-PC094").Note);
        Assert.Equal("connecting", choices.Single(c => c.Word == "VPS-1").Note);
    }

    [Fact]
    public void The_task_menu_leaves_any_server_out_and_greys_what_cannot_start_now()
    {
        var choices = PlacementChoices.For(
            [Server("IT-PC094"), Server("VPS-1", LinkState.Connecting, ["gpu"], report: false)], anyServer: false, Maybe<string>.None);

        Assert.DoesNotContain(choices, c => c.Word == SessionHosting.ServerWord);
        Assert.True(choices.Single(c => c.Word == "IT-PC094").Available);
        Assert.False(choices.Single(c => c.Word == "VPS-1").Available);
        // Its one server is not connected, so the label cannot start anything now either.
        Assert.False(choices.Single(c => c.Word == "gpu").Available);
    }

    [Fact]
    public void A_label_two_servers_carry_is_listed_once()
    {
        var choices = PlacementChoices.For([Server("A-1", labels: ["gpu"]), Server("B-2", labels: ["GPU"])], anyServer: true, Maybe<string>.None);

        Assert.Single(choices, c => c.Group == PlacementChoiceGroup.Label);
    }

    // Deskbar-reports #101 and #102: a pin with this PC's machine name ticks This PC, and a label only this PC carries is
    // listed and available, as placement reads them (SessionPlacement.ThisPc), not as an unpaired machine.
    [Fact]
    public void This_pcs_name_ticks_this_pc_and_its_own_labels_are_listed()
    {
        var me = new ThisPc("DESKTOP-EUMPUNP", ["infisical"]);
        var servers = new[] { Server("A-1", state: LinkState.Connecting, labels: ["gpu"]) };

        var named = PlacementChoices.For(servers, anyServer: false, Maybe.From("desktop-eumpunp"), me);
        var labelled = PlacementChoices.For(servers, anyServer: false, Maybe.From("infisical"), me);

        Assert.Equal(PlacementChoices.HereLabel, PlacementChoices.TextOf(named, Maybe.From("desktop-eumpunp")));
        Assert.DoesNotContain(named, c => c.Note == "not paired");
        var infisical = Assert.Single(labelled, c => c.Word == "infisical");
        Assert.True(infisical.Available);
        Assert.False(labelled.Single(c => c.Word == "gpu").Available);
    }

    [Fact]
    public void A_stored_word_no_server_answers_to_stays_in_the_list()
    {
        var choices = PlacementChoices.For([Server("IT-PC094")], anyServer: true, Maybe.From("OLD-BOX"));

        var stored = Assert.Single(choices, c => c.Word == "OLD-BOX");
        Assert.Equal("not paired", stored.Note);
        Assert.Equal("OLD-BOX", PlacementChoices.TextOf(choices, Maybe.From("OLD-BOX")));
    }

    [Fact]
    public void The_current_word_is_ticked_case_ignored_and_none_is_auto()
    {
        var choices = PlacementChoices.For([Server("IT-PC094", labels: ["gpu"])], anyServer: false, Maybe<string>.None);

        Assert.Equal("auto", Assert.Single(choices, c => PlacementChoices.IsCurrent(c, Maybe<string>.None)).Word);
        Assert.Equal("IT-PC094", Assert.Single(choices, c => PlacementChoices.IsCurrent(c, Maybe.From("it-pc094"))).Word);
        Assert.Equal("Label: gpu", PlacementChoices.TextOf(choices, Maybe.From("gpu")));
    }

    [Fact]
    public void A_task_pinned_to_any_server_shows_it_in_the_task_menu_too()
    {
        var choices = PlacementChoices.For([Server("IT-PC094")], anyServer: false, Maybe.From("server"));

        Assert.Contains(choices, c => c.Word == SessionHosting.ServerWord && c.Group == PlacementChoiceGroup.Place);
        Assert.DoesNotContain(choices, c => c.Note == "not paired");
    }

    // A machine's word is SessionMove.PinFor's (review of PR 4): its name while that can only mean it, else its id.
    [Fact]
    public void A_machine_whose_name_could_mean_something_else_stores_its_id()
    {
        var keyword = Server("server");
        var asLabel = Server("gpu");
        var labelled = Server("VPS-1", labels: ["gpu"]);
        var choices = PlacementChoices.For([keyword, asLabel, labelled], anyServer: true, Maybe<string>.None);

        Assert.Equal(keyword.Id.ToString(), choices.Single(c => c.Group == PlacementChoiceGroup.Machine && c.Label == "server").Word);
        Assert.Equal(asLabel.Id.ToString(), choices.Single(c => c.Group == PlacementChoiceGroup.Machine && c.Label == "gpu").Word);
        Assert.Equal("VPS-1", choices.Single(c => c.Label == "VPS-1").Word);
    }

    // The pin "Restart on" writes may be the server's id: the list ticks that machine, not an unpaired entry.
    [Fact]
    public void A_pin_by_id_or_name_ticks_the_machine()
    {
        var server = Server("IT-PC094");
        var byId = PlacementChoices.For([server], anyServer: false, Maybe.From(server.Id.ToString()));

        Assert.DoesNotContain(byId, c => c.Note == "not paired");
        Assert.Equal("IT-PC094", PlacementChoices.TextOf(byId, Maybe.From(server.Id.ToString())));
        Assert.Equal("Auto (servers first)", PlacementChoices.TextOf(byId, Maybe.From("busy")));
    }

    [Fact]
    public void A_stored_os_word_is_a_label_not_an_unpaired_machine()
    {
        var choices = PlacementChoices.For([Server("VPS-1", os: HostOs.Linux)], anyServer: true, Maybe.From("linux"));

        var linux = Assert.Single(choices, c => c.Word == "linux");
        Assert.Equal(PlacementChoiceGroup.Label, linux.Group);
        Assert.True(linux.Available);
    }

    // ---- a server's row ----

    [Fact]
    public void A_connected_server_shows_its_readings_and_sessions()
    {
        var row = ServerRowViews.Of(Server("IT-PC094"), Now);

        Assert.Equal(ServerDot.Ok, row.Dot);
        Assert.Equal("Connected, last heard just now", row.State);
        Assert.Equal(new LoadLevels(34, 50, 48), row.Readings.Value);
        Assert.Equal("cpu 34 | mem 50 | disk 48", ServerRowViews.Text(row.Readings.Value));
        Assert.Equal("3 / 6 working", row.Sessions);
        Assert.False(row.Busy);
        Assert.False(row.PairAgain);
    }

    [Fact]
    public void A_server_at_its_cap_is_full_and_ringed_busy()
    {
        var row = ServerRowViews.Of(Server("IT-PC094", working: 6, cap: 6), Now);

        Assert.Equal("6 / 6, full", row.Sessions);
        Assert.True(row.Busy);
        Assert.Equal("Busy: starts go to the next server, or wait", row.State);
        Assert.Equal(ServerDot.Ok, row.Dot);
    }

    [Fact]
    public void A_busy_verdict_rings_it_too() =>
        Assert.True(ServerRowViews.Of(Server("IT-PC094", busy: "CPU 96%"), Now).Busy);

    [Fact]
    public void A_connecting_server_has_no_reading_and_says_its_last_try()
    {
        var row = ServerRowViews.Of(Server("VPS-1", LinkState.Connecting, ["gpu", "big"], HostOs.Linux, report: false, problem: "Timed out."), Now);

        Assert.Equal(ServerDot.Wait, row.Dot);
        Assert.Equal("Connecting, last try timed out", row.State);
        Assert.True(row.Readings.HasNoValue);
        Assert.Equal("no reading yet", row.NoReading);
        Assert.Equal("not yet", row.Sessions);
        Assert.Equal("linux", row.Os);
        Assert.Equal(["gpu", "big"], row.Labels);
    }

    [Fact]
    public void A_stale_report_is_not_shown_as_now() =>
        Assert.True(ServerRowViews.Of(Server("IT-PC094", age: TimeSpan.FromMinutes(2)), Now).Readings.HasNoValue);

    [Fact]
    public void A_refused_server_offers_pair_again_with_its_address()
    {
        var row = ServerRowViews.Of(Server("VPS-1", LinkState.Refused, problem: "the server forgot this PC. Pair again with a new code.",
            lastSeen: Now - TimeSpan.FromHours(2)), Now);

        Assert.Equal(ServerDot.Bad, row.Dot);
        Assert.True(row.PairAgain);
        Assert.Equal("10.20.0.15:47821", row.Endpoint);
        Assert.Equal("last seen 2 h ago", row.NoReading);
        Assert.StartsWith("Refused: the server forgot this PC", row.State);
    }

    // ---- the overflow card ----

    [Fact]
    public void Unset_lines_name_the_gate_they_copy()
    {
        Assert.Equal("Same as the busy hold (90%)", OverflowTexts.SameAsBusyHold(90));
        Assert.Equal("Same as the cap (10)", OverflowTexts.SameAsCap(10));
    }

    [Fact]
    public void This_pc_now_says_whether_a_start_could_overflow_here()
    {
        var overflow = new OverflowSettings(true, 90, 85, 10);

        Assert.Equal("2 running, under the line", OverflowTexts.ThisPcNow(new ThisPcLoad(23.0, 64.0, 2), overflow));
        Assert.Equal("2 running; this PC is over its overflow line (memory 88%)", OverflowTexts.ThisPcNow(new ThisPcLoad(23.0, 88.0, 2), overflow));
        Assert.Equal("0 running; overflow to this PC is off", OverflowTexts.ThisPcNow(ThisPcLoad.Unknown, overflow with { On = false }));
    }
}
