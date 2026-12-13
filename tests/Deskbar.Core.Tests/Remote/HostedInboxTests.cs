using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// HostedInbox.Emptied (Deskbar task 3d59edfa): when a comment that went into a hosted session's inbox on the server has
// been read, judged from the server's rows. Every moment here is the server's clock, as on the link.
public class HostedInboxTests
{
    static readonly DateTimeOffset Delivered = new(2026, 12, 13, 10, 21, 6, TimeSpan.Zero);
    const string Session = "7fcc05a3-84f7-41fa-8752-9d5b05a621d4";

    static HostedRows Rows(bool? waiting, DateTimeOffset? checkedAt, string session = Session) =>
        new HostedRows([new HostedRow(Guid.NewGuid(), HostedState.Running, "7fcc05a3", session, false, null, Delivered)
            { InboxWaiting = waiting }]) { InboxCheckedAt = checkedAt };

    [Fact]
    public void An_inbox_read_empty_after_the_last_delivery_was_read() =>
        Assert.True(HostedInbox.Emptied(Rows(false, Delivered.AddSeconds(3)), Session, Delivered));

    [Fact]
    public void An_inbox_that_still_holds_the_message_was_not_read() =>
        Assert.False(HostedInbox.Emptied(Rows(true, Delivered.AddSeconds(3)), Session, Delivered));

    // Rows made on the server just before a delivery can reach the client after the delivery's answer: their "empty" is
    // about the inbox before the new comment went in.
    [Fact]
    public void Rows_read_before_the_last_delivery_are_not_believed() =>
        Assert.False(HostedInbox.Emptied(Rows(false, Delivered.AddMilliseconds(-5)), Session, Delivered));

    [Fact]
    public void Rows_read_at_the_very_moment_of_the_delivery_are_not_believed() =>
        Assert.False(HostedInbox.Emptied(Rows(false, Delivered), Session, Delivered));

    // After a restart of the client it has heard of no delivery: every one it marked Sent came before these rows.
    [Fact]
    public void With_no_delivery_heard_of_an_empty_inbox_was_read() =>
        Assert.True(HostedInbox.Emptied(Rows(false, Delivered), Session, Maybe<DateTimeOffset>.None));

    // An older server sends neither field: its comments stay Sent, as they did before.
    [Fact]
    public void An_older_servers_rows_never_say_read() =>
        Assert.False(HostedInbox.Emptied(Rows(null, null), Session, Maybe<DateTimeOffset>.None));

    [Fact]
    public void A_row_without_an_answer_is_not_known_to_be_empty() =>
        Assert.False(HostedInbox.Emptied(Rows(null, Delivered.AddSeconds(3)), Session, Delivered));

    [Fact]
    public void A_session_the_rows_do_not_list_is_not_known_to_be_empty() =>
        Assert.False(HostedInbox.Emptied(Rows(false, Delivered.AddSeconds(3), "another"), Session, Delivered));

    // The fields cross the link and come back the same, and an older peer's JSON without them still reads.
    [Fact]
    public void The_inbox_fields_cross_the_link()
    {
        var rows = Rows(false, Delivered);
        var done = new HostedActDone(Guid.NewGuid(), HostedActRoad.Inbox, null) { At = Delivered };

        var rowsBack = Assert.IsType<HostedRows>(LinkJson.Read(LinkJson.Write(rows)).Value);
        var doneBack = Assert.IsType<HostedActDone>(LinkJson.Read(LinkJson.Write(done)).Value);

        Assert.Equal(Delivered, rowsBack.InboxCheckedAt);
        Assert.False(rowsBack.Rows.Single().InboxWaiting);
        Assert.Equal(Delivered, doneBack.At);
    }

    [Fact]
    public void An_older_peers_act_answer_reads_without_a_moment()
    {
        var done = LinkJson.Read($$"""{"type":"hosted-act-done","id":"{{Guid.NewGuid()}}","road":"inbox","error":null}""");

        Assert.Null(Assert.IsType<HostedActDone>(done.Value).At);
    }
}
