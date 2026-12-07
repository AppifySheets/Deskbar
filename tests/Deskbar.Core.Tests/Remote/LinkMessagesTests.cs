using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

public class LinkMessagesTests
{
    [Fact]
    public void Every_message_survives_a_round_trip()
    {
        LinkMessage[] all =
        [
            new PairRequest(1, "cHJvb2Y=", "DESK-A", "2.6.1"),
            new PairGranted(Guid.Parse("11111111-2222-3333-4444-555555555555"), "DESK-B", "2.6.1", "a2V5"),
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
}
