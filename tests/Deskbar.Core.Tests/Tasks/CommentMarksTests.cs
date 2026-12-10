using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// HELD, SENT, READ (Deskbar task 3fa342e8, Petre: "each message i send should have a clear indication for whether it's
// been sent and read by the session or not", and "no should send it and have session see it when the limits are back").
// The board keeps a mark on each of his comments (TaskComment.Delivery): held while it waits for the limits, sent once it
// is in a session's inbox, read once the session took it. These tests pin the board's rules (only forward, only his) and
// that the mark survives a restart; the app's CommentWaker sets the marks.
public sealed class CommentMarksTests : IDisposable
{
    DateTimeOffset clock = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
    static readonly Guid task = Guid.Parse("aaaaaaaa-0000-0000-0000-00000000000a");
    static readonly Guid mine = Guid.Parse("cccccccc-0000-0000-0000-000000000001");
    static readonly Guid claudes = Guid.Parse("cccccccc-0000-0000-0000-000000000002");
    static readonly Guid fromClaude = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    static readonly Guid held = Guid.Parse("cccccccc-0000-0000-0000-000000000004");

    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-marks-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    DateTimeOffset Later(int minutes) => clock = clock.AddMinutes(minutes);

    // A task a session works on: his comment, the session's own, one a session wrote with --from-claude, and one of his
    // posted held (No to the reserve question).
    TaskBoard Thread()
    {
        var board = TaskBoard.Empty.Create("Queued comments", Maybe<Guid>.None, new TaskSession("s1", "f", clock, Maybe<DateTimeOffset>.None), clock, task).Value.Board;
        board = board.Comment(task, Maybe<string>.None, "do you understand what happened?", Later(1), mine).Value;
        board = board.Comment(task, "s1", "Building Release.", Later(1), claudes).Value;
        board = board.Comment(task, Maybe<string>.None, "a session's note", Later(1), fromClaude, reply: false).Value;
        return board.Comment(task, Maybe<string>.None, "and check the trace too", Later(1), held, held: true).Value;
    }

    static TaskComment C(TaskBoard board, Guid id) => board.Tasks.Single().Comments.Single(c => c.Id == id);

    [Fact]
    public void A_new_comment_has_no_mark_and_one_posted_held_is_born_held()
    {
        var board = Thread();

        Assert.True(C(board, mine).Delivery.HasNoValue);
        Assert.True(C(board, held).Held);
        Assert.Equal(new CommentDelivery(CommentMark.Held, clock), C(board, held).Delivery.Value);
    }

    // Only his own comment can be held: a session's, the manager's or Deskbar's line never is.
    [Fact]
    public void Only_his_own_comment_is_born_held()
    {
        var board = Thread().Comment(task, "s1", "a session's words", Later(1), Guid.NewGuid(), held: true).Value;

        Assert.True(board.Tasks.Single().Comments.Last().Delivery.HasNoValue);
    }

    [Fact]
    public void A_mark_moves_only_forward()
    {
        var sent = Thread().MarkComments([mine], CommentMark.Sent, Later(1));
        var read = sent.MarkComments([mine], CommentMark.Read, Later(1));
        var readAt = clock;
        // A late "sent" after a resume already said "read" keeps the read and its time.
        var late = read.MarkComments([mine], CommentMark.Sent, Later(1));

        Assert.Equal(CommentMark.Sent, C(sent, mine).Delivery.Value.Mark);
        Assert.Equal(new CommentDelivery(CommentMark.Read, readAt), C(late, mine).Delivery.Value);
        Assert.Same(read, late);
    }

    // Held, then sent once the limits are back, then read.
    [Fact]
    public void A_held_comment_moves_on_to_sent_and_read()
    {
        var board = Thread().MarkComments([held], CommentMark.Sent, Later(1));

        Assert.False(C(board, held).Held);
        Assert.Equal(CommentMark.Read, C(board.MarkComments([held], CommentMark.Read, Later(1)), held).Delivery.Value.Mark);
    }

    [Fact]
    public void Only_his_own_comments_are_marked()
    {
        var board = Thread();
        var marked = board.MarkComments([claudes, fromClaude], CommentMark.Read, Later(1));

        Assert.Same(board, marked);
        Assert.True(C(marked, claudes).Delivery.HasNoValue);
        Assert.True(C(marked, fromClaude).Delivery.HasNoValue);
    }

    // A mark is the waker's bookkeeping, not a change anyone made to the task.
    [Fact]
    public void A_mark_leaves_the_tasks_UpdatedAt_alone()
    {
        var board = Thread();
        var before = board.Tasks.Single().UpdatedAt;

        Assert.Equal(before, board.MarkComments([mine], CommentMark.Sent, Later(5)).Tasks.Single().UpdatedAt);
    }

    [Fact]
    public void Unhold_takes_the_held_mark_off_and_refuses_a_comment_that_is_not_held()
    {
        var board = Thread();
        var sent = board.Unhold(held);

        Assert.True(sent.IsSuccess);
        Assert.True(C(sent.Value, held).Delivery.HasNoValue);
        Assert.True(sent.Value.Unhold(held).IsFailure);
        Assert.True(board.Unhold(mine).IsFailure);
        Assert.True(board.Unhold(Guid.NewGuid()).IsFailure);
    }

    // The marks survive a restart; a file written before them, or a word that is none of the three, reads as no mark.
    [Fact]
    public void A_mark_round_trips_and_an_unknown_one_reads_as_none()
    {
        var store = new JsonTaskStore(dir);
        var board = Thread().MarkComments([mine], CommentMark.Read, Later(1));
        var readAt = clock;

        Assert.True(store.Save(board).IsSuccess);
        var loaded = store.Load().Value;

        Assert.Equal(new CommentDelivery(CommentMark.Read, readAt), C(loaded, mine).Delivery.Value);
        Assert.True(C(loaded, held).Held);
        Assert.True(C(loaded, claudes).Delivery.HasNoValue);

        var path = Path.Combine(dir, "tasks.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"mark\": \"read\"", "\"mark\": \"seen\"").Replace("\"mark\":\"read\"", "\"mark\":\"seen\""));
        Assert.True(C(new JsonTaskStore(dir).Load().Value, mine).Delivery.HasNoValue);
    }

    // TaskService: his comment posted held is announced like any other (the waker holds it), and Send now takes the mark
    // off and says so on SentNow.
    [Fact]
    public void The_service_posts_a_held_comment_and_sends_it_now()
    {
        var tasks = new TaskService(new MemoryTaskStore(), () => clock);
        var id = tasks.Create("Queued comments", Maybe<Guid>.None, new TaskSession("s1", "f", clock, Maybe<DateTimeOffset>.None)).Value.Id;
        var announced = new List<TaskComment>();
        var sentNow = new List<Guid>();
        using var a = tasks.Commented.Subscribe(c => announced.Add(c.Comment));
        using var b = tasks.SentNow.Subscribe(sentNow.Add);

        Assert.True(tasks.Comment(id, Maybe<string>.None, "hold this", held: true).IsSuccess);
        var comment = tasks.Board.Tasks.Single().Comments.Single();

        Assert.True(Assert.Single(announced).Held);
        Assert.True(tasks.SendNow(comment.Id).IsSuccess);
        Assert.Equal([comment.Id], sentNow);
        Assert.False(tasks.Board.Tasks.Single().Comments.Single().Held);
        Assert.True(tasks.SendNow(comment.Id).IsFailure);
        Assert.Single(sentNow);

        tasks.MarkComments([comment.Id], CommentMark.Sent);
        Assert.Equal(CommentMark.Sent, tasks.Board.Tasks.Single().Comments.Single().Delivery.Value.Mark);
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }
}
