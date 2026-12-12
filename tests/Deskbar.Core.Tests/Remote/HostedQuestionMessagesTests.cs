using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The three messages a hosted session's permission questions cross the link in, and the HostedRows flag that says the server
// relays them (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md).
public sealed class HostedQuestionMessagesTests
{
    static readonly Guid Id = Guid.Parse("11111111-2222-3333-4444-555555555555");
    static readonly Guid TaskId = Guid.Parse("66666666-7777-8888-9999-000000000000");

    static HostedRow Row() => new(TaskId, HostedState.Running, "abcd1234", null, false, null, new DateTimeOffset(2026, 12, 11, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void A_set_of_questions_survives_a_round_trip()
    {
        LinkMessage message = new HostedQuestions(7, [new HostedQuestion(Id, TaskId, "s1", HostedQuestionFixtures.BashHook(), 90_000)]);

        Assert.Equal(message, LinkJson.Read(LinkJson.Write(message)).Value);
    }

    [Fact]
    public void An_empty_set_survives_a_round_trip()
    {
        LinkMessage message = new HostedQuestions(8, []);

        Assert.Equal(message, LinkJson.Read(LinkJson.Write(message)).Value);
    }

    [Fact]
    public void An_answer_with_picks_survives_a_round_trip()
    {
        LinkMessage message = new HostedAnswer(Id, HostedAnswerKind.Dialog, "", 0, [new HostedPick("Pick a colour", "Blue")], "");

        Assert.Equal(message, LinkJson.Read(LinkJson.Write(message)).Value);
    }

    [Fact]
    public void A_plan_answer_keeps_its_decision_and_note()
    {
        LinkMessage message = new HostedAnswer(Id, HostedAnswerKind.Plan, "Approve", 0, [], "go ahead");

        Assert.Equal(message, LinkJson.Read(LinkJson.Write(message)).Value);
    }

    [Fact]
    public void A_refusal_survives_a_round_trip()
    {
        LinkMessage message = new HostedAnswered(Id, "This question has ended. Answer it in the terminal.");

        Assert.Equal(message, LinkJson.Read(LinkJson.Write(message)).Value);
    }

    [Fact]
    public void The_new_messages_carry_their_own_type_names()
    {
        Assert.Contains("\"type\":\"hosted-questions\"", LinkJson.Write(new HostedQuestions(1, [])));
        Assert.Contains("\"type\":\"hosted-answer\"", LinkJson.Write(new HostedAnswer(Id, HostedAnswerKind.Decision, "Allow", 0, [], "")));
        Assert.Contains("\"type\":\"hosted-answered\"", LinkJson.Write(new HostedAnswered(Id, "x")));
    }

    // An older server's rows have no relaysCards field and must read as "relays nothing".
    [Fact]
    public void Rows_from_an_older_build_read_as_relaying_no_cards()
    {
        // The property and one comma beside it: its trailing one when more follow (the load, step 5 part B), else its leading one.
        var older = System.Text.RegularExpressions.Regex.Replace(LinkJson.Write(new HostedRows([Row()])), "\"relaysCards\":false,|,\"relaysCards\":false(?=})", "");
        Assert.DoesNotContain("relaysCards", older);

        var read = Assert.IsType<HostedRows>(LinkJson.Read(older).Value);

        Assert.False(read.RelaysCards);
        Assert.Single(read.Rows);
    }

    [Fact]
    public void Rows_that_relay_cards_round_trip_with_the_flag()
    {
        LinkMessage message = new HostedRows([Row()]) { RelaysCards = true };

        var read = Assert.IsType<HostedRows>(LinkJson.Read(LinkJson.Write(message)).Value);

        Assert.True(read.RelaysCards);
        Assert.Equal(message, read);
    }

    [Fact]
    public void The_feature_has_its_own_name() => Assert.Equal("hosted-permission", LinkFeatures.HostedPermission);
}
