using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// THE CLOSE IS SAID IN BOTH CHATS (Deskbar task 3c6918f0, TaskService.WithDuplicateLines): closing a task as a duplicate
// writes a Deskbar line into each chat, "Closed as a duplicate of <original>" on the duplicate and "<duplicate> was
// folded into this task" on the original, each title a link to the other task. The lines are history: a reopen keeps them.
public sealed class TaskDuplicateLinesTests
{
    static readonly DateTimeOffset At = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    readonly Guid ws = Guid.NewGuid();
    readonly InMemoryStore store = new();

    TaskService NewService() => new(store, () => At);

    static TaskItem Of(TaskService s, Guid id) => s.Board.Tasks.Single(t => t.Id == id);

    [Fact]
    public void Each_chat_gets_a_deskbar_line_linking_the_other_task()
    {
        var s = NewService();
        var original = s.AddNote("Session ended shown while Claude works", ws).Value;
        var folded = s.AddNote("Waiting on a question shown as idle", ws).Value;

        Assert.True(s.MarkDuplicate(folded.Id, original.Id).IsSuccess);

        var onFolded = Assert.Single(Of(s, folded.Id).Comments);
        Assert.True(onFolded.ByDeskbar);
        Assert.Equal($"Closed as a duplicate of [Session ended shown while Claude works]({TaskLink.Web(original.Id)})", onFolded.Markdown);
        Assert.Equal(At, onFolded.At);
        var onOriginal = Assert.Single(Of(s, original.Id).Comments);
        Assert.True(onOriginal.ByDeskbar);
        Assert.Equal($"[Waiting on a question shown as idle]({TaskLink.Web(folded.Id)}) was folded into this task", onOriginal.Markdown);
    }

    [Fact]
    public void The_lines_reach_the_disk_with_the_close()
    {
        var s = NewService();
        var original = s.AddNote("Original", ws).Value;
        var folded = s.AddNote("Folded", ws).Value;

        s.MarkDuplicate(folded.Id, original.Id);

        var saved = store.Load().Value;
        Assert.Single(saved.Tasks.Single(t => t.Id == folded.Id).Comments);
        Assert.Single(saved.Tasks.Single(t => t.Id == original.Id).Comments);
        Assert.True(saved.Tasks.Single(t => t.Id == folded.Id).IsDuplicate);
    }

    [Fact]
    public void Marking_it_again_writes_nothing_more()
    {
        var s = NewService();
        var original = s.AddNote("Original", ws).Value;
        var folded = s.AddNote("Folded", ws).Value;
        s.MarkDuplicate(folded.Id, original.Id);

        Assert.True(s.MarkDuplicate(folded.Id, original.Id).IsSuccess);

        Assert.Single(Of(s, folded.Id).Comments);
        Assert.Single(Of(s, original.Id).Comments);
    }

    [Fact]
    public void The_triage_form_writes_no_lines_of_its_own()
    {
        // The triage passes lines: false and writes its own pair with its reason (TaskService.ApplyTriage).
        var s = NewService();
        var original = s.AddNote("Original", ws).Value;
        var folded = s.AddNote("Folded", ws).Value;

        Assert.True(s.MarkDuplicate(folded.Id, original.Id, lines: false).IsSuccess);

        Assert.True(Of(s, folded.Id).IsDuplicate);
        Assert.Empty(Of(s, folded.Id).Comments);
        Assert.Empty(Of(s, original.Id).Comments);
    }

    [Fact]
    public void A_chain_names_the_task_at_its_end()
    {
        var s = NewService();
        var original = s.AddNote("Original", ws).Value;
        var middle = s.AddNote("Middle", ws).Value;
        s.MarkDuplicate(middle.Id, original.Id);
        var folded = s.AddNote("Folded", ws).Value;

        s.MarkDuplicate(folded.Id, middle.Id);

        Assert.Contains(TaskLink.Web(original.Id), Assert.Single(Of(s, folded.Id).Comments).Markdown);
        Assert.Equal(2, Of(s, original.Id).Comments.Count);
        // The middle task is closed and named nowhere in the new close: it gets no line of its own.
        Assert.Single(Of(s, middle.Id).Comments);
    }

    [Fact]
    public void A_reopen_drops_the_link_and_keeps_the_lines()
    {
        var s = NewService();
        var original = s.AddNote("Original", ws).Value;
        var folded = s.AddNote("Folded", ws).Value;
        s.MarkDuplicate(folded.Id, original.Id);

        s.Reopen(folded.Id);

        Assert.False(Of(s, folded.Id).DuplicateOf.HasValue);
        Assert.Single(Of(s, folded.Id).Comments);
        Assert.Single(Of(s, original.Id).Comments);
    }

    [Fact]
    public void Brackets_in_a_title_cannot_end_the_link_early()
    {
        var original = NewService().AddNote("Fix [the] bar\nsecond line", ws).Value;

        Assert.Equal($"[Fix (the) bar]({TaskLink.Web(original.Id)})", TaskService.LinkTo(original));
    }

    sealed class InMemoryStore : ITaskStore
    {
        TaskBoard stored = TaskBoard.Empty;

        public Result<TaskBoard> Load() => stored;

        public Result Save(TaskBoard board)
        {
            stored = board;
            return Result.Success();
        }
    }
}
