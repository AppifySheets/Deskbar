using Deskbar.Core.Tasks;
using static Deskbar.Core.Tests.HostedQuestionFixtures;

namespace Deskbar.Core.Tests.Tasks;

// The permission desk's part of relayed questions (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md). On the
// server a question carries a RelayId and is held as any other, with its slot. On the client the desk holds only COPIES of
// the server's questions: no slot folder, no code, no heartbeat, and nothing but Mirror, TakeCopy, Expire and ReleaseAll
// touches one.
public sealed class HostedQuestionDeskTests : IDisposable
{
    readonly string box = Path.Combine(Path.GetTempPath(), "deskbar-hosted-desk-" + Guid.NewGuid().ToString("N"));
    DateTimeOffset clock = new(2026, 12, 11, 12, 0, 0, TimeSpan.Zero);
    static readonly Guid Server = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    static readonly Guid Other = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");

    PermissionDesk Desk() => new(box, () => clock);

    public void Dispose()
    {
        if (Directory.Exists(box)) Directory.Delete(box, true);
    }

    string Slot(string name = "req-1-2")
    {
        Directory.CreateDirectory(Path.Combine(box, name));
        return name;
    }

    static PermissionDesk.Copy CopyOf(PermissionRequest request, TimeSpan? held = null) =>
        new(Guid.NewGuid(), request, held ?? TimeSpan.FromMinutes(30));

    // ---- the server's side ----

    [Fact]
    public void A_question_registered_with_a_relay_id_is_relayed_and_found_by_it()
    {
        var desk = Desk();
        var id = Guid.NewGuid();
        desk.Register(Slot(), Bash(), relayId: id);

        Assert.Equal(id, Assert.Single(desk.Relayed).RelayId);
        Assert.Equal("req-1-2", desk.SlotOfRelay(id).Value);
        Assert.True(desk.SlotOfRelay(Guid.NewGuid()).HasNoValue);
    }

    [Fact]
    public void A_local_question_is_not_relayed()
    {
        var desk = Desk();
        desk.Register(Slot(), Bash());

        Assert.Empty(desk.Relayed);
    }

    [Fact]
    public void A_handover_keeps_the_relay_id()
    {
        var old = Desk();
        var id = Guid.NewGuid();
        old.Register(Slot(), Dialog(), relayId: id);

        var next = Desk();
        Assert.Equal(1, next.Resume(PermissionHandover.Read(PermissionHandover.Write(old.HandOver(), clock), clock)));

        Assert.Equal(id, Assert.Single(next.Relayed).RelayId);
    }

    // A handover file written before this change has no relay id on its entries.
    [Fact]
    public void An_entry_without_a_relay_id_resumes_as_not_relayed()
    {
        var old = Desk();
        old.Register(Slot(), Dialog());
        var entries = old.HandOver();
        Assert.Null(Assert.Single(entries).RelayId);

        var next = Desk();
        Assert.Equal(1, next.Resume(entries));

        Assert.Empty(next.Relayed);
        Assert.Single(next.All);
    }

    [Fact]
    public void Releasing_all_but_the_relayed_keeps_a_relayed_question_and_drops_a_local_one()
    {
        var desk = Desk();
        desk.Register(Slot("req-1-1"), Bash("relayed"), relayId: Guid.NewGuid());
        desk.Register(Slot("req-2-2"), Bash("local"));

        Assert.True(desk.ReleaseAllButRelayed());

        Assert.Equal("relayed", Assert.Single(desk.All).Request.SessionId);
        Assert.True(Directory.Exists(Path.Combine(box, "req-1-1")));
        Assert.False(Directory.Exists(Path.Combine(box, "req-2-2")));
    }

    [Fact]
    public void Releasing_the_relayed_keeps_a_local_question_and_drops_a_relayed_one()
    {
        var desk = Desk();
        desk.Register(Slot("req-1-1"), Bash("relayed"), relayId: Guid.NewGuid());
        desk.Register(Slot("req-2-2"), Bash("local"));

        Assert.True(desk.ReleaseRelayed());

        Assert.Equal("local", Assert.Single(desk.All).Request.SessionId);
        Assert.False(Directory.Exists(Path.Combine(box, "req-1-1")));
    }

    // ---- the client's side: copies ----

    [Fact]
    public void Mirroring_adds_a_copy_with_no_slot_and_a_hold_from_the_set()
    {
        var desk = Desk();
        var copy = CopyOf(Bash(), TimeSpan.FromMinutes(5));

        Assert.True(desk.Mirror(Server, [copy]));

        var held = Assert.Single(desk.All);
        Assert.True(held.IsCopy);
        Assert.Equal(Server, held.Host);
        Assert.Equal($"relay-{copy.Id:N}", held.Slot);
        Assert.Equal(PermissionDesk.CopySlot(copy.Id), held.Slot);
        Assert.Equal(clock + TimeSpan.FromMinutes(5), held.Until);
        Assert.False(held.Listed);
        Assert.Null(held.Mark);
    }

    [Fact]
    public void Mirroring_drops_a_copy_missing_from_the_next_set()
    {
        var desk = Desk();
        desk.Mirror(Server, [CopyOf(Bash())]);

        Assert.True(desk.Mirror(Server, []));

        Assert.Empty(desk.All);
    }

    [Fact]
    public void Mirroring_keeps_a_copy_that_is_still_in_the_set_as_it_was()
    {
        var desk = Desk();
        var copy = CopyOf(Bash());
        desk.Mirror(Server, [copy]);
        var arrived = desk.All[0].Arrived;
        clock += TimeSpan.FromMinutes(1);

        Assert.False(desk.Mirror(Server, [copy]));

        Assert.Equal(arrived, Assert.Single(desk.All).Arrived);
    }

    [Fact]
    public void A_set_from_the_paired_server_drops_the_copies_of_a_server_no_longer_paired()
    {
        // Pairing allows one server: copies from an earlier one would wait out their hold and send their clicks to the new one.
        var desk = Desk();
        desk.Mirror(Other, [CopyOf(Bash("b"))]);

        desk.Mirror(Server, [CopyOf(Bash("a"))]);

        Assert.Equal(Server, Assert.Single(desk.All).Host);
    }

    // Several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md): one paired server's set leaves
    // another paired server's copies alone, and still drops those of a server no longer paired.
    [Fact]
    public void A_set_keeps_the_copies_of_another_server_still_paired()
    {
        var gone = Guid.NewGuid();
        var desk = Desk();
        desk.Mirror(Other, [CopyOf(Bash("b"))]);
        desk.Mirror(gone, [CopyOf(Bash("c"))], host => host == Other);

        desk.Mirror(Server, [CopyOf(Bash("a"))], host => host == Other);

        Assert.Equal([Other, Server], desk.All.Select(p => p.Host!.Value).OrderBy(h => h == Server).ToList());
    }

    [Fact]
    public void A_session_has_one_copy_the_last_of_the_set()
    {
        var desk = Desk();
        var first = CopyOf(Bash(command: "first"));
        var second = CopyOf(Bash(command: "second"));

        desk.Mirror(Server, [first, second]);

        Assert.Equal(PermissionDesk.CopySlot(second.Id), Assert.Single(desk.All).Slot);
    }

    [Fact]
    public void Forgetting_the_session_leaves_its_copy()
    {
        var desk = Desk();
        desk.Mirror(Server, [CopyOf(Bash())]);

        Assert.False(desk.Forget("s1"));

        Assert.Single(desk.All);
    }

    [Fact]
    public void A_copy_has_no_heartbeat_so_quiet_leaves_it_however_long_it_waits()
    {
        var desk = Desk();
        desk.Mirror(Server, [CopyOf(Bash(), TimeSpan.FromHours(2))]);
        desk.Quiet();
        clock += PermissionDesk.Silent * 3;

        Assert.False(desk.Quiet());

        Assert.Single(desk.All);
    }

    [Fact]
    public void A_copy_expires_after_its_hold_and_not_before()
    {
        var desk = Desk();
        desk.Mirror(Server, [CopyOf(Bash(), TimeSpan.FromMinutes(2))]);
        clock += TimeSpan.FromMinutes(1);
        Assert.False(desk.Expire());

        clock += TimeSpan.FromMinutes(1);

        Assert.True(desk.Expire());
        Assert.Empty(desk.All);
    }

    [Fact]
    public void Keeping_by_the_session_list_leaves_a_copy()
    {
        var desk = Desk();
        desk.Mirror(Server, [CopyOf(Bash())]);
        clock += TimeSpan.FromMinutes(5);

        Assert.False(desk.Keep(_ => false, clock));

        Assert.Single(desk.All);
    }

    [Fact]
    public void Releasing_all_takes_a_copy_off_too()
    {
        var desk = Desk();
        desk.Mirror(Server, [CopyOf(Bash())]);

        Assert.True(desk.ReleaseAll());

        Assert.Empty(desk.All);
    }

    // A copy has no slot to write: every answer refuses and the card stays for the click that goes through the server.
    [Fact]
    public void No_answer_method_answers_a_copy_and_none_removes_it()
    {
        var desk = Desk();
        var copy = CopyOf(Dialog());
        desk.Mirror(Server, [copy]);
        var slot = PermissionDesk.CopySlot(copy.Id);

        Assert.True(desk.Answer(slot, PermissionDecision.Pass).IsFailure);
        Assert.True(desk.AnswerDialog(slot, new Dictionary<string, string> { ["Pick a colour"] = "Blue" }).IsFailure);
        Assert.True(desk.AnswerPlan(slot, PlanDecision.Approve).IsFailure);
        Assert.True(desk.AnswerSuggestion(slot, 0).IsFailure);

        Assert.Single(desk.All);
        Assert.False(Directory.Exists(box));
    }

    // ---- taking a copy for a click ----

    [Fact]
    public void Taking_a_copy_whose_check_passes_removes_it_and_returns_it()
    {
        var desk = Desk();
        var copy = CopyOf(Bash());
        desk.Mirror(Server, [copy]);

        var taken = desk.TakeCopy(PermissionDesk.CopySlot(copy.Id), _ => CSharpFunctionalExtensions.Result.Success(), onCard: false);

        Assert.True(taken.IsSuccess);
        Assert.Equal(copy.Id, taken.Value.RelayId);
        Assert.Empty(desk.All);
    }

    [Fact]
    public void Taking_a_copy_whose_check_fails_keeps_it()
    {
        var desk = Desk();
        var copy = CopyOf(Bash());
        desk.Mirror(Server, [copy]);

        var taken = desk.TakeCopy(PermissionDesk.CopySlot(copy.Id), _ => CSharpFunctionalExtensions.Result.Failure("no"), onCard: false);

        Assert.True(taken.IsFailure);
        Assert.Single(desk.All);
    }

    [Fact]
    public void Taking_a_copy_that_is_not_there_fails()
    {
        Assert.True(Desk().TakeCopy("relay-none", _ => CSharpFunctionalExtensions.Result.Success(), onCard: false).IsFailure);
    }

    [Fact]
    public void Taking_a_copy_on_the_card_notes_the_answer_on_the_card()
    {
        var desk = Desk();
        var copy = CopyOf(Dialog());
        desk.Mirror(Server, [copy]);
        Assert.False(desk.AnsweredOnCardSince("s1", clock));

        desk.TakeCopy(PermissionDesk.CopySlot(copy.Id), _ => CSharpFunctionalExtensions.Result.Success(), onCard: true);

        Assert.True(desk.AnsweredOnCardSince("s1", clock));
    }

    [Fact]
    public void Taking_a_copy_off_the_card_notes_nothing()
    {
        var desk = Desk();
        var copy = CopyOf(Bash());
        desk.Mirror(Server, [copy]);

        desk.TakeCopy(PermissionDesk.CopySlot(copy.Id), _ => CSharpFunctionalExtensions.Result.Success(), onCard: false);

        Assert.False(desk.AnsweredOnCardSince("s1", clock));
    }

    [Fact]
    public void Putting_a_taken_copy_back_restores_it()
    {
        var desk = Desk();
        var copy = CopyOf(Bash());
        desk.Mirror(Server, [copy]);
        var taken = desk.TakeCopy(PermissionDesk.CopySlot(copy.Id), _ => CSharpFunctionalExtensions.Result.Success(), onCard: false).Value;

        desk.PutBack(taken);

        Assert.Equal(taken, Assert.Single(desk.All));
    }

    // Deskbar task b6865c5d: a hosted session's agents can wait at the same time, so the client keeps a copy for each and
    // puts one back beside the others.
    [Fact]
    public void Each_agent_of_a_session_keeps_its_own_copy()
    {
        var desk = Desk();
        var (one, two) = (CopyOf(Bash() with { AgentId = "a1" }), CopyOf(Bash() with { AgentId = "a2" }));
        desk.Mirror(Server, [one, two]);
        Assert.Equal([PermissionDesk.CopySlot(one.Id), PermissionDesk.CopySlot(two.Id)], desk.All.Select(p => p.Slot));

        var taken = desk.TakeCopy(PermissionDesk.CopySlot(one.Id), _ => CSharpFunctionalExtensions.Result.Success(), onCard: false).Value;
        desk.PutBack(taken);

        Assert.Equal(2, desk.All.Count);
    }

    [Fact]
    public void A_copy_is_not_put_back_when_the_session_has_another_question()
    {
        var desk = Desk();
        var copy = CopyOf(Bash());
        desk.Mirror(Server, [copy]);
        var taken = desk.TakeCopy(PermissionDesk.CopySlot(copy.Id), _ => CSharpFunctionalExtensions.Result.Success(), onCard: false).Value;
        desk.Mirror(Server, [CopyOf(Bash(command: "newer"))]);

        desk.PutBack(taken);

        Assert.NotEqual(taken.Slot, Assert.Single(desk.All).Slot);
    }

    [Fact]
    public void A_copy_is_not_put_back_after_its_hold_ran_out()
    {
        var desk = Desk();
        var copy = CopyOf(Bash(), TimeSpan.FromMinutes(1));
        desk.Mirror(Server, [copy]);
        var taken = desk.TakeCopy(PermissionDesk.CopySlot(copy.Id), _ => CSharpFunctionalExtensions.Result.Success(), onCard: false).Value;
        clock += TimeSpan.FromMinutes(2);

        desk.PutBack(taken);

        Assert.Empty(desk.All);
    }

    [Fact]
    public void Only_a_copy_can_be_put_back()
    {
        var desk = Desk();
        desk.Register(Slot(), Bash("local"));
        var local = desk.All[0];
        desk.ReleaseAll();

        desk.PutBack(local);

        Assert.Empty(desk.All);
    }

    // ---- the handover and the folder ----

    [Fact]
    public void A_handover_does_not_hand_a_copy_over_and_writes_nothing_for_it()
    {
        var desk = Desk();
        desk.Mirror(Server, [CopyOf(Bash())]);

        Assert.Empty(desk.HandOver());

        Assert.Empty(desk.All);
        Assert.False(Directory.Exists(box));
    }

    [Fact]
    public void A_handover_entry_is_none_for_a_copy()
    {
        var desk = Desk();
        desk.Mirror(Server, [CopyOf(Bash())]);

        Assert.True(PermissionHandover.Entry.Of(desk.All[0], "0123456789abcdef0123456789abcdef").HasNoValue);
    }

    [Fact]
    public void Mirroring_and_dropping_a_copy_never_touches_the_slot_folder()
    {
        var desk = Desk();
        var copy = CopyOf(Bash());
        desk.Mirror(Server, [copy]);
        Assert.False(Directory.Exists(box));

        desk.Mirror(Server, []);
        desk.Expire();
        desk.Sweep();

        Assert.False(Directory.Exists(box));
    }

    // ---- the checks the board runs before it takes a copy (the same rules the local answers run) ----

    [Fact]
    public void A_decision_fits_a_command_but_a_dialog_takes_only_pass()
    {
        Assert.True(PermissionDesk.DecisionFits(Bash(), PermissionDecision.Allow).IsSuccess);
        Assert.True(PermissionDesk.DecisionFits(Dialog(), PermissionDecision.Allow).IsFailure);
        Assert.True(PermissionDesk.DecisionFits(Dialog(), PermissionDecision.Pass).IsSuccess);
    }

    [Fact]
    public void A_dialog_line_needs_an_answer_for_every_question()
    {
        Assert.True(PermissionDesk.DialogLine(Dialog(), new Dictionary<string, string> { ["Pick a colour"] = "Blue" }).IsSuccess);
        Assert.True(PermissionDesk.DialogLine(Dialog(), new Dictionary<string, string>()).IsFailure);
        Assert.True(PermissionDesk.DialogLine(Bash(), new Dictionary<string, string> { ["x"] = "y" }).IsFailure);
    }

    [Fact]
    public void A_plan_line_needs_a_plan_request()
    {
        Assert.True(PermissionDesk.PlanLine(Bash(), PlanDecision.Approve, "").IsFailure);
    }

    [Fact]
    public void A_suggestion_line_refuses_a_dialog_and_an_index_that_is_not_offered()
    {
        Assert.True(PermissionDesk.SuggestionLine(Dialog(), 0).IsFailure);
        Assert.True(PermissionDesk.SuggestionLine(Bash(), 0).IsFailure);
        Assert.True(PermissionDesk.SuggestionLine(Bash(), -1).IsFailure);
    }
}
