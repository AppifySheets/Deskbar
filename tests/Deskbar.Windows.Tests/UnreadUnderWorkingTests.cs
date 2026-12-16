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

    // A delivery as ClaudeChat records it: its time and the delivered text, holding `words`.
    static CommentTake Took(int seconds, string words = "words") =>
        new(Now.AddSeconds(seconds), CommentTake.Normalized("Deskbar: the user commented on your task 1234 \"title\":\n\n" + words + "\n\nAnswer in your reply."));

    // Deskbar task 9c1884f5: a session on a server. The comment was posted at 10 s, the session's transcript says it took it
    // at 12 s and answered at 18 s, and this PC marked it read only at 40 s (a later poll, past the 15 s grace). The
    // comment goes in at 12 s, above the answer, not at the mark below it. The delivery of other words at 11 s (another
    // comment's, in the same seconds) is not taken for it.
    [Fact]
    public void A_comment_goes_in_when_the_transcript_says_it_was_taken_not_when_this_PC_marked_it()
    {
        var comment = Mine(10, CommentMark.Read, 40);
        var taken = new[] { Took(11, "something else"), Took(12), Took(30) };
        var items = new ChatItem[]
        {
            new ChatMessage("m5", ChatRole.Claude, "the question", 0, false, Now.AddSeconds(5)),
            new ChatMessage("m18", ChatRole.Claude, "the answer", 0, false, Now.AddSeconds(18)),
        };

        Assert.Equal(Now.AddSeconds(12), TasksWindow.StreamAt(comment, taken));
        var order = ClaudeChatStream.Build(items, [new StreamComment("comment:" + comment.Id, TasksWindow.StreamAt(comment, taken))], false)
            .Entries.Select(e => e.Key);
        Assert.Equal(["m5", "comment:" + comment.Id, "m18"], order);
    }

    // The transcript only ever moves a comment earlier: no delivery of its words before the mark, or only one long before
    // it was posted, leaves the mark's place; a comment not marked read stays at its posting time.
    [Fact]
    public void A_delivery_outside_the_posting_and_the_mark_leaves_the_mark()
    {
        var comment = Mine(10, CommentMark.Read, 40);

        Assert.Equal(Now.AddSeconds(40), TasksWindow.StreamAt(comment, [Took(-600), Took(50), Took(20, "something else")]));
        Assert.Equal(Now.AddSeconds(40), TasksWindow.StreamAt(comment, []));
        Assert.Equal(Now.AddSeconds(10), TasksWindow.StreamAt(Mine(10, CommentMark.Sent, 40), [Took(12)]));
    }
}
