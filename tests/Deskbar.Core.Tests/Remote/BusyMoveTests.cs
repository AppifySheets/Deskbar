using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// A paused session moves to a machine with room (Deskbar task 06a12c6c, BusyMove): which lines count as waiting, the
// cooldown, the busy server skipped, and the target taken from placement's answer.
public sealed class BusyMoveTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    static ServerLink Server(string machine, bool moves = true) =>
        new(Guid.NewGuid(), machine, new LinkStatus(LinkState.Connected, "100.64.0.1:47821", machine)
        {
            PeerFeatures = moves ? [LinkFeatures.HostedStart, LinkFeatures.SessionMove] : [LinkFeatures.HostedStart],
        });

    [Fact]
    public void Waiting_is_the_soft_pause_or_the_memory_stop_never_the_carry_on()
    {
        Assert.True(BusyMove.Waiting(BusyPause.Line));
        Assert.True(BusyMove.Waiting(BusyPause.ReapLine));
        Assert.False(BusyMove.Waiting(BusyPause.CarryOnLine));
        Assert.False(BusyMove.Waiting("PR 12 green, waiting for merge"));
        Assert.False(BusyMove.Waiting(""));
    }

    [Fact]
    public void A_task_is_tried_again_only_after_the_cooldown()
    {
        Assert.True(BusyMove.Due(Maybe<DateTimeOffset>.None, Now));
        Assert.False(BusyMove.Due(Now - BusyMove.Cooldown + TimeSpan.FromSeconds(1), Now));
        Assert.True(BusyMove.Due(Now - BusyMove.Cooldown, Now));
    }

    [Fact]
    public void The_busy_server_a_session_runs_on_is_skipped_for_good()
    {
        var host = Guid.NewGuid();
        Assert.Equal(DateTimeOffset.MaxValue, BusyMove.Skipping(host)[host]);
        Assert.Empty(BusyMove.Skipping(Maybe<Guid>.None));
    }

    // Deskbar-reports #173: a server that cannot build the repository is skipped too, so another with room is picked.
    [Fact]
    public void A_server_that_cannot_build_the_repository_is_skipped_beside_the_busy_one()
    {
        var (host, lacking) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.Equal(new[] { host, lacking }.Order(), BusyMove.Skipping(host, [lacking, host]).Keys.Order());
        Assert.Equal([lacking], BusyMove.Skipping(Maybe<Guid>.None, [lacking]).Keys);
    }

    [Fact]
    public void A_session_here_goes_to_the_server_placement_picks()
    {
        var server = Server("IT-PC094");
        var target = BusyMove.TargetOf(new Placed.Server(server.Id, "IT-PC094"), Maybe<Guid>.None, [server]);
        Assert.Equal(server.Id, target.Value.Server.Value);
        Assert.Equal("IT-PC094", target.Value.Label);
    }

    [Fact]
    public void A_session_on_a_server_comes_here_when_placement_answers_here()
    {
        var server = Server("IT-PC094");
        Assert.True(BusyMove.TargetOf(new Placed.Here(), server.Id, [server]).Value.Here);
    }

    [Fact]
    public void Nothing_moves_when_placement_waits_or_names_where_the_session_is()
    {
        var server = Server("IT-PC094");
        Assert.True(BusyMove.TargetOf(new Placed.Wait("no room"), Maybe<Guid>.None, [server]).HasNoValue);
        // A session here and placement's "here": it is already here.
        Assert.True(BusyMove.TargetOf(new Placed.Here(), Maybe<Guid>.None, [server]).HasNoValue);
        // The server it runs on (Skipping keeps placement from naming it; this is the second guard).
        Assert.True(BusyMove.TargetOf(new Placed.Server(server.Id, "IT-PC094"), server.Id, [server]).HasNoValue);
    }

    [Fact]
    public void A_server_that_takes_no_moved_session_is_no_target()
    {
        var older = Server("OLD-PC", moves: false);
        Assert.True(BusyMove.TargetOf(new Placed.Server(older.Id, "OLD-PC"), Maybe<Guid>.None, [older]).HasNoValue);
    }

    [Fact]
    public void The_resume_message_says_the_move_was_deskbars_and_the_wait_is_over()
    {
        var message = SessionMove.ResumeMessage(Guid.NewGuid(), "this PC", "IT-PC094", how: BusyMove.How("this PC", "IT-PC094"));
        Assert.Contains("from this PC to IT-PC094 by itself", message);
        Assert.Contains("do not need to wait any more", message);
        Assert.DoesNotContain("Restart on", message);
        Assert.Contains("git fetch", message);
    }

    // Deskbar-reports #173: a session moved to a machine that cannot do its work is told how to go back to where it was.
    [Fact]
    public void A_moved_session_is_told_how_to_go_back()
    {
        var task = Guid.NewGuid();

        Assert.Contains($"deskbar task restart {task} --on here --after-turn", BusyMove.GoBackLine(task, "IT-PC094", Maybe<string>.None));
        Assert.Contains($"deskbar task restart {task} --on \"VPS-1\" --after-turn", BusyMove.GoBackLine(task, "IT-PC094", "VPS-1"));
    }

    // The prompt hook reads the task line every resume message ends with, so it stays last.
    [Fact]
    public void The_line_about_going_back_comes_before_the_closing_task_line()
    {
        var task = Guid.NewGuid();
        var plain = SessionMove.ResumeMessage(task, "this PC", "IT-PC094");
        var told = SessionMove.ResumeWithLine(plain, task, "Go back.");

        Assert.Equal(plain, SessionMove.ResumeWithLine(plain, task, Maybe<string>.None));
        Assert.EndsWith($"\n\nGo back.\n{SessionKeeper.TaskLine(task)}", told);
        Assert.Equal(told.IndexOf(SessionKeeper.TaskLine(task), StringComparison.Ordinal), told.LastIndexOf(SessionKeeper.TaskLine(task), StringComparison.Ordinal));
    }

    [Fact]
    public void The_moving_line_is_not_read_as_waiting_so_the_busy_hold_leaves_it_alone()
    {
        Assert.False(BusyMove.Waiting(BusyMove.MovingLine("IT-PC094")));
        Assert.False(BusyMove.Waiting(BusyMove.MovedLine("IT-PC094")));
        Assert.False(BusyPause.Marked(BusyMove.MovingLine("IT-PC094")));
    }

    // Deskbar task b34d2279: a wake waiting for a free slot moves by the same rules, and only the words say why.
    [Fact]
    public void A_slot_move_says_the_slots_were_taken_and_a_busy_move_keeps_its_words()
    {
        Assert.Contains("free session slot on this PC", BusyMove.How("this PC", "IT-PC094", BusyMove.Why.Slot));
        Assert.Contains("calm down", BusyMove.How("this PC", "IT-PC094"));
        Assert.StartsWith("Every session slot on this PC was taken and IT-PC094 has room", BusyMove.MovedNote("3b31a148", "this PC", "IT-PC094", BusyMove.Why.Slot));
        Assert.StartsWith("this PC was busy", BusyMove.MovedNote("3b31a148", "this PC", "IT-PC094"));
        Assert.EndsWith("its later sessions start wherever there is room.", BusyMove.MovedNote("3b31a148", "this PC", "IT-PC094", BusyMove.Why.Slot));
    }
}
