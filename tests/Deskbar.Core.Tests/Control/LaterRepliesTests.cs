using Deskbar.Core.Control;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Control;

// A reply that completes late (Deskbar-reports #88, `task restart` waiting for its checks) is answered by ticket through
// `proxy-wait`, never by holding the one-instance pipe (LaterReplies).
public sealed class LaterRepliesTests
{
    DateTimeOffset clock = DateTimeOffset.Parse("2026-12-14T06:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

    static string TicketOf(ControlReply pending) => pending.Output.Split(' ')[0];

    [Fact]
    public void A_late_reply_is_pending_until_it_completes_then_its_answer_comes_wrapped()
    {
        var book = new LaterReplies(() => clock);
        var answer = new TaskCompletionSource<ControlReply>();

        var pending = book.Open(answer.Task, TimeSpan.FromSeconds(20));

        Assert.Equal(ControlReply.Pending, pending.ExitCode);
        Assert.Equal("20000", pending.Output.Split(' ')[1]);
        clock += TimeSpan.FromSeconds(5);
        Assert.Equal($"{TicketOf(pending)} 15000", book.Poll(TicketOf(pending)).Value.Output);
        answer.SetResult(ControlReply.Fail("refused: push it first"));
        var final = book.Poll(TicketOf(pending)).Value;
        Assert.Equal(HostedCalls.Answered, final.ExitCode);
        Assert.Equal(ControlReply.Fail("refused: push it first"), ControlWire.DecodeReply(final.Output).Value);
    }

    [Fact]
    public void A_reply_past_its_budget_says_so_and_a_ticket_it_never_gave_is_not_its_own()
    {
        var book = new LaterReplies(() => clock);
        var pending = book.Open(new TaskCompletionSource<ControlReply>().Task, TimeSpan.FromSeconds(20));

        clock += TimeSpan.FromSeconds(21);

        Assert.Equal(ControlReply.Failed, ControlWire.DecodeReply(book.Poll(TicketOf(pending)).Value.Output).Value.ExitCode);
        Assert.True(book.Poll(Guid.NewGuid().ToString("N")).HasNoValue);
        Assert.True(book.Poll("not-a-ticket").HasNoValue);
    }
}
