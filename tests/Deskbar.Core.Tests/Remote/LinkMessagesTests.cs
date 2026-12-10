using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

public class LinkMessagesTests
{
    [Fact]
    public void Every_message_survives_a_round_trip()
    {
        LinkMessage[] all =
        [
            new PairRequest(1, "cHJvb2Y=", "bm9uY2U=", "DESK-A", "2.6.1"),
            new PairGranted(Guid.Parse("11111111-2222-3333-4444-555555555555"), "DESK-B", "2.6.1", "a2V5", "c2VydmVy"),
            new Hello(1, "a2V5", "DESK-A", "2.6.1"),
            new Welcome(Guid.Parse("11111111-2222-3333-4444-555555555555"), "DESK-B", "2.6.1"),
            new Refused("protocol", 1, "DESK-B"),
            new Ping(DateTimeOffset.UnixEpoch)
        ];
        all.ToList().ForEach(m => Assert.Equal(m, LinkJson.Read(LinkJson.Write(m)).Value));
    }

    [Fact]
    public void The_type_comes_first_and_in_camel_case() =>
        Assert.StartsWith("{\"type\":\"ping\",\"at\":", LinkJson.Write(new Ping(DateTimeOffset.UnixEpoch)));

    [Fact]
    public void An_unknown_type_is_a_failure_not_a_throw() =>
        Assert.Equal("unreadable message", LinkJson.Read("{\"type\":\"nope\"}").Error);

    [Fact]
    public void Garbage_is_a_failure_not_a_throw() => Assert.True(LinkJson.Read("not json").IsFailure);

    // A hostile or broken peer must not get a Hello with null fields past the reader.
    [Fact]
    public void A_message_missing_its_fields_is_a_failure() =>
        Assert.Equal("unreadable message", LinkJson.Read("{\"type\":\"hello\"}").Error);

    [Fact]
    public void A_message_with_a_null_field_is_a_failure() =>
        Assert.True(LinkJson.Read("{\"type\":\"hello\",\"protocol\":1,\"clientKey\":null,\"machine\":\"A\",\"appVersion\":\"1\"}").IsFailure);

    [Fact]
    public void A_ping_without_its_time_is_a_failure() => Assert.True(LinkJson.Read("{\"type\":\"ping\"}").IsFailure);

    // The server reads the protocol number before the message itself, so a peer on another
    // protocol, whose messages may no longer parse here, still gets the plain "protocol" refusal.
    [Fact]
    public void The_protocol_number_reads_even_from_a_message_that_does_not_parse() =>
        Assert.Equal(7, LinkJson.PeekProtocol("{\"type\":\"hello\",\"protocol\":7,\"somethingNew\":true}").Value);

    // Features ride on Hello and Welcome as an init property: written when there are some, and a message without the
    // property (an older build's) still reads, as none.
    [Fact]
    public void Features_survive_a_round_trip_and_may_be_missing()
    {
        var hello = new Hello(2, "a2V5", "DESK-A", "2.6.1") { Features = ["hosted-start", "later"] };
        Assert.Equal(hello, LinkJson.Read(LinkJson.Write(hello)).Value);
        var without = (Welcome)LinkJson.Read("{\"type\":\"welcome\",\"serverId\":\"11111111-2222-3333-4444-555555555555\",\"machine\":\"B\",\"appVersion\":\"1\"}").Value;
        Assert.Empty(without.Features);
    }

    // ReadAny is what a conversation uses: a newer peer's message type is skipped (None), but anything else that is
    // wrong still fails and ends the conversation.
    [Fact]
    public void ReadAny_skips_an_unknown_type_and_fails_on_the_rest()
    {
        Assert.True(LinkJson.ReadAny("{\"type\":\"from-the-future\",\"x\":1}").Value.HasNoValue);
        Assert.Equal(new Ping(DateTimeOffset.UnixEpoch), LinkJson.ReadAny(LinkJson.Write(new Ping(DateTimeOffset.UnixEpoch))).Value.Value);
        Assert.True(LinkJson.ReadAny("{\"type\":\"ping\"}").IsFailure);
        Assert.True(LinkJson.ReadAny("not json").IsFailure);
        Assert.True(LinkJson.ReadAny("{\"type\":7}").IsFailure);
        Assert.True(LinkJson.ReadAny("{\"no\":\"type\"}").IsFailure);
        Assert.True(LinkJson.ReadAny("[1,2]").IsFailure);
    }

    [Fact]
    public void A_frame_without_a_protocol_number_peeks_as_none()
    {
        Assert.True(LinkJson.PeekProtocol("{\"type\":\"ping\",\"at\":\"2026-12-07T10:00:00+00:00\"}").HasNoValue);
        Assert.True(LinkJson.PeekProtocol("not json").HasNoValue);
        Assert.True(LinkJson.PeekProtocol("[1,2]").HasNoValue);
    }
}
