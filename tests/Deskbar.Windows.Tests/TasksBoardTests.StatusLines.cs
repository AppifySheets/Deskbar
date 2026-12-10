using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// The status lines in a task's chat (Deskbar task 7cbffc3d, TasksBoard.ThreadOf): each change option A of the mockup
// shows (closed, reopened, Done, Backlog) is a Deskbar line among the comments, by time, with no Settle or Edit; the
// chip's tooltip names the latest change.
public partial class TasksBoardTests
{
    [Fact]
    public void A_close_and_a_reopen_are_lines_in_the_thread_and_the_chip_names_the_latest() => StaThread.Run(() =>
    {
        using var t = Build();
        var id = t.Tasks.AddNote("Review the diff", t.Gepha).Value.Id;
        Assert.True(t.Tasks.SetStatus(id, TaskStatus.InProgress).IsSuccess);
        Assert.True(t.Tasks.Comment(id, CSharpFunctionalExtensions.Maybe<string>.None, "first look").IsSuccess);
        using (t.Tasks.Because(new StatusCause(StatusActor.Claude) { Session = "s1" }))
            Assert.True(t.Tasks.Close(id).IsSuccess);
        Assert.True(t.Tasks.Reopen(id).IsSuccess);
        t.Controller.ToggleThread(id);

        var row = t.Controller.Row(t.Tasks.Board.Tasks.Single(x => x.Id == id));
        var lines = row.Comments.Where(c => c.IsStatus).ToArray();
        Assert.Equal(["Closed by Claude (session s1)", "Reopened to Backlog"], lines.Select(c => c.Markdown));
        // Each with its own id, so the session stream, which keys comments by id, keeps them apart.
        Assert.Equal(2, lines.Select(c => c.Id).Distinct().Count(c => c != Guid.Empty));
        Assert.All(lines, c => Assert.Equal(CommentAuthor.Deskbar, c.Who));
        // After the comment written before them: the thread reads in time order.
        Assert.Equal("first look", row.Comments.First().Markdown);
        Assert.StartsWith("Reopened to Backlog at ", row.StatusTip);
        // In progress alone gets no line.
        Assert.DoesNotContain(row.Comments, c => c.Markdown.StartsWith("In progress", StringComparison.Ordinal));
    });
}
