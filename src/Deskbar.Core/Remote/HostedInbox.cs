using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// WHEN A COMMENT TO A SESSION ON THE SERVER HAS BEEN READ (Deskbar task 3d59edfa).
//
// A comment for a hosted session crosses the link (HostedAct), and the server puts it into that session's inbox when the
// session is between turns or mid-turn (HostedActRoad.Inbox). The client then marks it "sent, not read yet"
// (CommentMark.Sent). For a session of this PC, CommentWaker turns Sent into Read once the session's inbox is empty again:
// the waiter or the mail hook took the message and handed it to the session. A hosted session's inbox is on the server,
// so the client could never look, and its comments stayed Sent for good, while the session had long read and answered
// them. The task asked "why didn't my messages make it to the remote?": they had, within seconds; the tick said
// otherwise.
//
// So the server says it: every set of rows carries, per session, whether its inbox still holds anything
// (HostedRow.InboxWaiting), and the moment it read the inboxes (HostedRows.InboxCheckedAt). The answer to a delivery
// carries the moment it went in (HostedActDone.At). Both moments are the server's clock, so they compare safely whatever
// the client's clock says.
//
// The comparison is what keeps this honest. Rows and answers travel on one ordered socket, but the server makes them on
// different threads: rows read just BEFORE a delivery can leave after its answer. Those rows say "empty" about an inbox
// that is not empty any more, and taking them at their word would mark the new comment read before the session saw it.
// So the client keeps, per server, the latest delivery it has heard of, and believes only rows read after it. Per server,
// not per session, because an answer names its act and not its session; it costs at most one more set of rows of delay.
public static class HostedInbox
{
    /// <summary>
    /// Whether the server's rows say the session's inbox is empty, read after <paramref name="lastDelivered"/> (the latest
    /// HostedActDone.At of an inbox delivery to that server that the client has heard of; none when it has heard of none,
    /// for instance after the client restarted, when every delivery it knew of came before these rows). False for an older
    /// server's rows, which carry neither field, and for a session the rows do not list.
    /// </summary>
    public static bool Emptied(HostedRows rows, string sessionId, Maybe<DateTimeOffset> lastDelivered) =>
        rows.InboxCheckedAt is { } checkedAt
        && rows.Rows.FirstOrDefault(r => r.SessionId == sessionId) is { InboxWaiting: false }
        && lastDelivered.Map(at => checkedAt > at).GetValueOrDefault(true);
}
