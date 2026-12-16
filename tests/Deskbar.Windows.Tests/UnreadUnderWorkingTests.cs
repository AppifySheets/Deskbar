using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// UNREAD COMMENTS WAIT UNDER THE WORKING LINE (Deskbar task a34f181d, TasksWindow.Transcript.cs): which of the user's
// comments leave the stream for the docked area under the working line, and where a read one goes back in. All text is
// made up.
public class UnreadUnderWorkingTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 11, 15, 0, 0, TimeSpan.Zero);

    static TaskCommentView Mine(int seconds, CommentMark? mark = null, int markedAt = 0) =>
        new(Guid.NewGuid(), "you", false, "", "words")
        {
            Who = CommentAuthor.You, Day = "Today", At = Now.AddSeconds(seconds),
            Mark = mark is { } m ? new CommentDelivery(m, Now.AddSeconds(markedAt)) : null,
        };

    static TaskCommentView Claudes(int seconds) =>
        new(Guid.NewGuid(), "Claude", true, "", "words") { Who = CommentAuthor.Claude, Day = "Today", At = Now.AddSeconds(seconds) };

    // A turn under way since `since` seconds past Now.
    static ChatProgress Turn(int since) => new(true, Now.AddSeconds(since), 0, []);

    static readonly ChatProgress Idle = new(false, Maybe<DateTimeOffset>.None, 0, []);

    [Fact]
    public void Held_and_sent_comments_wait_and_a_read_one_does_not()
    {
        var held = Mine(0, CommentMark.Held);
        var sent = Mine(10, CommentMark.Sent);
        var read = Mine(20, CommentMark.Read, 25);

        var unread = TasksWindow.UnreadUnderWorking([held, sent, read], Idle, live: true, open: true);

        Assert.Equal([held.Id, sent.Id], unread.Select(c => c.Id));
    }

    // The screenshot's case: posted while Claude was thinking, before the waker marked it. Claude cannot have it.
    [Fact]
    public void An_unmarked_comment_posted_after_the_turn_began_waits()
    {
        var before = Mine(0);
        var during = Mine(60);

        var unread = TasksWindow.UnreadUnderWorking([before, during], Turn(since: 30), live: true, open: true);

        Assert.Equal([during.Id], unread.Select(c => c.Id));
    }

    // With no turn under way, or a session that is not running, an unmarked comment stays in the stream: an old comment from
    // before marks existed, or one on a task nothing delivers to, would otherwise wait under the line for good.
    [Fact]
    public void An_unmarked_comment_stays_in_the_stream_without_a_live_turn()
    {
        var comment = Mine(60);

        Assert.Empty(TasksWindow.UnreadUnderWorking([comment], Idle, live: true, open: true));
        Assert.Empty(TasksWindow.UnreadUnderWorking([comment], Turn(since: 30), live: false, open: true));
        Assert.Empty(TasksWindow.UnreadUnderWorking([comment], null, live: true, open: true));
    }

    [Fact]
    public void Only_his_own_comments_wait()
    {
        var claudes = Claudes(60);

        Assert.Empty(TasksWindow.UnreadUnderWorking([claudes], Turn(since: 30), live: true, open: true));
    }

    // The waker stops looking at a closed task's Sent comments, so a mark left at Sent would never move.
    [Fact]
    public void A_closed_task_docks_nothing() =>
        Assert.Empty(TasksWindow.UnreadUnderWorking([Mine(0, CommentMark.Sent)], Turn(since: 0), live: true, open: false));

    // Read later than posted: it goes back into the stream at the moment Claude took it.
    [Fact]
    public void A_read_comment_stands_in_the_stream_at_the_time_it_was_read()
    {
        Assert.Equal(Now.AddSeconds(90), TasksWindow.StreamAt(Mine(10, CommentMark.Read, 90)));
        Assert.Equal(Now.AddSeconds(10), TasksWindow.StreamAt(Mine(10, CommentMark.Sent, 90)));
        Assert.Equal(Now.AddSeconds(10), TasksWindow.StreamAt(Mine(10)));
    }

    // In the stream's order, the read comment comes after what Claude said before it took it, not at its posting time.
    [Fact]
    public void A_comment_read_mid_turn_is_placed_after_what_Claude_said_before_reading_it()
    {
        var comment = Mine(10, CommentMark.Read, 90);
        var items = new ChatItem[]
        {
            new ChatMessage("m0", ChatRole.Claude, "before", 0, false, Now),
            new ChatMessage("m60", ChatRole.Claude, "still before", 0, false, Now.AddSeconds(60)),
            new ChatMessage("m120", ChatRole.Claude, "the answer", 0, false, Now.AddSeconds(120)),
        };

        var order = ClaudeChatStream.Build(items, [new StreamComment("comment:" + comment.Id, TasksWindow.StreamAt(comment))], false)
            .Entries.Select(e => e.Key);

        Assert.Equal(["m0", "m60", "comment:" + comment.Id, "m120"], order);
    }
    // A comment to a session on a paired server (Deskbar task d62800e6): this PC marks it read only on a poll some 15 s
    // after the send, by when Claude may have answered. The session's own wake line says when it really took it, and the
    // comment goes there, above the answer. Times as measured on 2026-12-16: posted, taken 1.3 s later, answered 8 s later,
    // marked read 20 s later.
    [Fact]
    public void A_comment_read_late_on_a_server_goes_where_the_session_took_it_above_the_answer()
    {
        var comment = Mine(0, CommentMark.Read, 20);
        var taken = Now.AddSeconds(1.3);
        var items = new ChatItem[]
        {
            new ChatMessage("before", ChatRole.Claude, "the question", 0, false, Now.AddSeconds(-100)),
            new ChatMessage("answer", ChatRole.Claude, "the answer", 0, false, Now.AddSeconds(8)),
        };

        Assert.Equal(taken, TasksWindow.StreamAt(comment, [Now.AddSeconds(-50), taken, Now.AddSeconds(15)]));
        var order = ClaudeChatStream.Build(items, [new StreamComment("comment:" + comment.Id, TasksWindow.StreamAt(comment, [taken]))], false)
            .Entries.Select(e => e.Key);
        Assert.Equal(["before", "comment:" + comment.Id, "answer"], order);
    }

    // No wake between the post and the Read mark (a resume's prompt, a mid-turn hand-over): the Read mark stands, as before.
    [Fact]
    public void Without_a_wake_after_the_post_the_read_mark_stands() =>
        Assert.Equal(Now.AddSeconds(90), TasksWindow.StreamAt(Mine(10, CommentMark.Read, 90), [Now.AddSeconds(5), Now.AddSeconds(95)]));
    // A comment that woke a session on a paired server (Deskbar task 4851f294, "my message woke it"): this PC still marks it
    // sent until a poll some 15 s later, but the session's wake line 1 s after the post took it. It counts as read at the
    // wake, so it leaves the dock under the working line and stands above the turn it started.
    [Fact]
    public void A_sent_comment_a_later_wake_took_is_read_at_the_wake_and_goes_above_its_answer()
    {
        var comment = Mine(0, CommentMark.Sent);
        var taken = Now.AddSeconds(1);
        var intakes = new[] { Now.AddSeconds(-50), taken, Now.AddSeconds(30) };

        var shown = TasksWindow.Taken([comment], intakes);

        Assert.Equal(new CommentDelivery(CommentMark.Read, taken), shown[0].Mark);
        Assert.Empty(TasksWindow.UnreadUnderWorking(shown, Turn(since: 1), live: true, open: true));
        var items = new ChatItem[] { new ChatMessage("answer", ChatRole.Claude, "the answer", 0, false, Now.AddSeconds(8)) };
        var order = ClaudeChatStream.Build(items, [new StreamComment("comment:" + comment.Id, TasksWindow.StreamAt(shown[0], intakes))], false)
            .Entries.Select(e => e.Key);
        Assert.Equal(["comment:" + comment.Id, "answer"], order);
    }

    // No wake after the post (the session is mid-turn, or the server's clock behind), or a held comment: nothing changes.
    [Fact]
    public void A_sent_comment_without_a_later_wake_and_a_held_one_stay_unread()
    {
        var sent = Mine(10, CommentMark.Sent);
        var held = Mine(0, CommentMark.Held);

        var shown = TasksWindow.Taken([sent, held], [Now.AddSeconds(5)]);

        Assert.Equal([sent.Mark, held.Mark], shown.Select(c => c.Mark));
        Assert.Equal([sent.Id, held.Id], TasksWindow.UnreadUnderWorking(shown, Idle, live: true, open: true).Select(c => c.Id));
    }

    // A comment held, then sent after a wake for something else: that wake did not take it (review of the branch).
    [Fact]
    public void A_wake_before_the_comment_was_sent_did_not_take_it() =>
        Assert.Equal(CommentMark.Sent, TasksWindow.Taken([Mine(0, CommentMark.Sent, 40)], [Now.AddSeconds(30)])[0].Mark?.Mark);

    // The server says its session works while this PC's copy of the transcript shows no turn yet ("Working · on IT-PC094"):
    // his sent comment took part in that turn and stands above the line; a held one still waits; once the copy shows the
    // turn, the usual rule holds.
    [Fact]
    public void A_sent_comment_stands_above_a_hosted_turn_the_transcript_has_not_shown_yet()
    {
        var sent = Mine(0, CommentMark.Sent);
        var held = Mine(0, CommentMark.Held);

        Assert.Equal([held.Id], TasksWindow.UnreadUnderWorking([sent, held], Idle, live: true, open: true, hostedTaking: true).Select(c => c.Id));
        Assert.Equal([sent.Id, held.Id],
            TasksWindow.UnreadUnderWorking([sent, held], Turn(since: -10), live: true, open: true, hostedTaking: true).Select(c => c.Id));
    }
}
