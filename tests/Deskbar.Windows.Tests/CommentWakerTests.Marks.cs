using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// HELD, SENT, READ (Deskbar task 3fa342e8; CommentWaker's header section of that name). His comment posted with No to the
// reserve question waits until usage is out of the reserve, or until he clicks Send now; every comment of his says where
// it went: sent into an inbox, read once the inbox was claimed or a resume carried it.
public sealed partial class CommentWakerTests
{
    // Whether usage is inside the reserve (CommentWaker.InReserve).
    bool inReserve;

    TaskComment Comment(Guid id, string words) => tasks.Board.Tasks.Single(t => t.Id == id).Comments.Single(c => c.Markdown == words);

    [Fact]
    public void A_held_comment_waits_inside_the_reserve_and_goes_once_it_is_over()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([]);
        inReserve = true;
        using var waker = Waker();

        Assert.True(tasks.Comment(id, Maybe<string>.None, "check the trace too", held: true).IsSuccess);

        Assert.Empty(resumed);
        Assert.True(Comment(id, "check the trace too").Held);
        // Another list inside the reserve lets nothing go.
        live.OnNext([]);
        Assert.Empty(resumed);

        inReserve = false;
        live.OnNext([]);

        Assert.Contains("check the trace too", Assert.Single(resumed).Message);
        // The resume's prompt is the comment: read.
        Assert.Equal(CommentMark.Read, Comment(id, "check the trace too").Delivery.Value.Mark);
    }

    [Fact]
    public void Send_now_lets_a_held_comment_go_at_once()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([]);
        inReserve = true;
        using var waker = Waker();
        tasks.Comment(id, Maybe<string>.None, "send it after all", held: true);
        Assert.Empty(resumed);

        Assert.True(tasks.SendNow(Comment(id, "send it after all").Id).IsSuccess);

        Assert.Contains("send it after all", Assert.Single(resumed).Message);
        Assert.Equal(CommentMark.Read, Comment(id, "send it after all").Delivery.Value.Mark);
        // The next list inside the reserve does not send it a second time.
        live.OnNext([]);
        Assert.Single(resumed);
    }

    // A held comment he edited while it waited goes with the edited words (review of the branch).
    [Fact]
    public void A_held_comment_edited_while_it_waits_goes_with_the_new_words()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([]);
        inReserve = true;
        using var waker = Waker();
        tasks.Comment(id, Maybe<string>.None, "first words", held: true);
        Assert.True(tasks.EditComment(Comment(id, "first words").Id, "better words").IsSuccess);

        inReserve = false;
        live.OnNext([]);

        var message = Assert.Single(resumed).Message;
        Assert.Contains("better words", message);
        Assert.DoesNotContain("first words", message);
    }

    // A held comment that a restart queued again is still held (Replay reads the mark).
    [Fact]
    public void A_held_comment_is_still_held_after_a_restart()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([]);
        inReserve = true;
        var first = Waker();
        tasks.Comment(id, Maybe<string>.None, "after the restart", held: true);
        first.Dispose();

        using var second = Waker();
        live.OnNext([]);
        Assert.Empty(resumed);

        inReserve = false;
        live.OnNext([]);
        Assert.Contains("after the restart", Assert.Single(resumed).Message);
    }

    // A held comment saved while no waker ran (Deskbar task 59ccae86: answered No to the reserve question as Deskbar shut
    // down for an update) never reached the queue's file. The next start queues it from its Held mark, so it still waits
    // inside the reserve and goes once usage is out of it, once.
    [Fact]
    public void A_held_comment_never_queued_goes_once_the_limits_are_back_after_a_restart()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([]);
        inReserve = true;
        Assert.True(tasks.Comment(id, Maybe<string>.None, "said no as it shut down", held: true).IsSuccess);

        using var waker = Waker();
        live.OnNext([]);
        Assert.Empty(resumed);
        Assert.True(Comment(id, "said no as it shut down").Held);

        inReserve = false;
        live.OnNext([]);
        Assert.Contains("said no as it shut down", Assert.Single(resumed).Message);
        live.OnNext([]);
        Assert.Single(resumed);
    }

    // Into the inbox of an idle session whose waiter is alive: sent. The waiter claims the inbox by renaming it away; once
    // nothing waits there, the next list marks it read.
    [Fact]
    public void A_comment_in_a_live_waiters_inbox_is_sent_then_read_once_claimed()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([Running("aaaaaaaa-1")]);
        using var waker = Waker();

        tasks.Comment(id, Maybe<string>.None, "do you understand what happened?");

        Assert.Empty(resumed);
        Assert.Contains("do you understand what happened?", InboxText("aaaaaaaa-1"));
        Assert.Equal(CommentMark.Sent, Comment(id, "do you understand what happened?").Delivery.Value.Mark);

        // Still waiting: still sent.
        live.OnNext([Running("aaaaaaaa-1")]);
        Assert.Equal(CommentMark.Sent, Comment(id, "do you understand what happened?").Delivery.Value.Mark);

        File.Delete(Path.Combine(folder, "aaaaaaaa-1.md"));
        live.OnNext([Running("aaaaaaaa-1")]);

        Assert.Equal(CommentMark.Read, Comment(id, "do you understand what happened?").Delivery.Value.Mark);
    }

    // The manager's comment and Deskbar's own lines get no mark: only his own words are marked.
    [Fact]
    public void Only_his_own_comment_is_marked()
    {
        var id = ClaudeTask("aaaaaaaa-1");
        inbox.Register("aaaaaaaa-1");
        live.OnNext([]);
        using var waker = Waker();

        tasks.Comment(id, TaskComment.ManagerAuthor, "the manager's word");

        Assert.Single(resumed);
        Assert.True(Comment(id, "the manager's word").Delivery.HasNoValue);
    }
}
