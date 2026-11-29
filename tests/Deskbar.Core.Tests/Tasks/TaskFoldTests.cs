using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A new task folded into work still being built (Deskbar task c82d2d6c, design
// docs/superpowers/specs/2026-11-28-fold-into-design.md, approach B): when a session closes its own task as a duplicate
// of a task that is open, not Done and has sessions, that task's session is sent the duplicate's brief as a watch nudge.
public sealed class TaskFoldTests
{
    static readonly DateTimeOffset At = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);
    readonly Guid ws = Guid.NewGuid();
    readonly InMemoryStore store = new();
    readonly List<WatchNudge> heard = [];

    TaskService NewService()
    {
        var s = new TaskService(store, () => At);
        s.WatchNudges.Subscribe(heard.Add);
        return s;
    }

    static TaskSession Session(string id) => new(id, @"C:\repos\Deskbar", At, Maybe<DateTimeOffset>.None);

    // A task a session is building: created by that session, so it is in progress with one session.
    TaskItem Building(TaskService s, string title = "Bar tiles") => s.Create(title, ws, Session("s-builder")).Value;

    // The new task: a note with a description, taken up by its own session, as the session form needs.
    TaskItem NewTask(TaskService s, string description = "Make the tile wider on the strip")
    {
        var task = s.AddNote("Wider tiles", ws).Value;
        s.Describe(task.Id, description);
        s.Join(task.Id, Session("s-new"));
        return task;
    }

    [Fact]
    public void A_session_folding_its_task_into_work_being_built_tells_that_builder()
    {
        var s = NewService();
        var original = Building(s);
        var folded = NewTask(s);

        var result = s.MarkDuplicate(folded.Id, original.Id, stoppingClaude: true);

        Assert.True(result.IsSuccess);
        var nudge = Assert.Single(heard);
        Assert.Equal(original.Id, nudge.TaskId);
        Assert.Contains(folded.Id.ToString()[..8], nudge.Text);
        Assert.Contains("Wider tiles", nudge.Text);
        Assert.Contains("Make the tile wider on the strip", nudge.Text);
        Assert.Contains("task reopen", nudge.Text);
    }

    [Fact]
    public void The_menu_form_tells_nobody()
    {
        var s = NewService();
        var original = Building(s);
        // Petre's own filing: a note no session works on, closed from the menu.
        var folded = s.AddNote("Wider tiles", ws).Value;

        Assert.True(s.MarkDuplicate(folded.Id, original.Id).IsSuccess);

        Assert.Empty(heard);
    }

    [Fact]
    public void Finished_work_is_not_told()
    {
        var s = NewService();
        var original = Building(s);
        s.MarkDone(original.Id);
        var folded = NewTask(s);

        s.MarkDuplicate(folded.Id, original.Id, stoppingClaude: true);

        Assert.Empty(heard);
    }

    [Fact]
    public void Closed_work_is_not_told()
    {
        var s = NewService();
        var original = Building(s);
        s.Close(original.Id, stoppingClaude: true);
        var folded = NewTask(s);

        s.MarkDuplicate(folded.Id, original.Id, stoppingClaude: true);

        Assert.Empty(heard);
    }

    [Fact]
    public void A_task_with_no_session_is_not_told()
    {
        var s = NewService();
        var original = s.AddNote("Nobody builds this", ws).Value;
        var folded = NewTask(s);

        s.MarkDuplicate(folded.Id, original.Id, stoppingClaude: true);

        Assert.Empty(heard);
    }

    [Fact]
    public void A_duplicate_of_a_duplicate_tells_the_original_of_the_chain()
    {
        var s = NewService();
        var original = Building(s);
        var middle = s.AddNote("Middle", ws).Value;
        s.MarkDuplicate(middle.Id, original.Id);
        var folded = NewTask(s);

        s.MarkDuplicate(folded.Id, middle.Id, stoppingClaude: true);

        var nudge = Assert.Single(heard);
        Assert.Equal(original.Id, nudge.TaskId);
        Assert.Contains(folded.Id.ToString()[..8], nudge.Text);
    }

    [Fact]
    public void A_task_waiting_on_the_user_is_not_told()
    {
        var s = NewService();
        var original = Building(s);
        // The builder asked a question: the user may be testing its pull request, so nothing is pushed at it.
        Assert.True(s.Ask(original.Id, "Merge the pull request?").IsSuccess);
        Assert.Equal(TaskStatus.WaitingOnYou, s.Board.Tasks.Single(t => t.Id == original.Id).Status);
        var folded = NewTask(s);

        s.MarkDuplicate(folded.Id, original.Id, stoppingClaude: true);

        Assert.Empty(heard);
    }

    [Fact]
    public void A_backlog_task_with_only_ended_sessions_is_not_told()
    {
        var s = NewService();
        var original = Building(s);
        // The builder's session ended and the user took the task back: it is in the backlog with sessions that are over.
        s.SessionEnded("s-builder");
        s.Close(original.Id);
        s.Reopen(original.Id);
        var task = s.Board.Tasks.Single(t => t.Id == original.Id);
        Assert.Equal(TaskStatus.Backlog, task.Status);
        Assert.True(task.IsClaudes);
        var folded = NewTask(s);

        s.MarkDuplicate(folded.Id, original.Id, stoppingClaude: true);

        Assert.Empty(heard);
    }

    [Fact]
    public void The_nudge_names_the_three_commands_of_the_hand_back_with_the_duplicates_id()
    {
        var s = NewService();
        var original = Building(s);
        var folded = NewTask(s);
        var id = folded.Id.ToString()[..8];

        s.MarkDuplicate(folded.Id, original.Id, stoppingClaude: true);

        var text = Assert.Single(heard).Text;
        Assert.Contains($"task reopen {id}", text);
        Assert.Contains($"task comment {id}", text);
        Assert.Contains($"task start {id}", text);
    }

    [Fact]
    public void FoldedIn_says_it_was_closed_before_it_gives_the_pictures()
    {
        var text = SessionBriefing.FoldedIn(Duplicate("Like this\n\n![image](task-images/t/1.png)"),
            markdown => markdown.Replace("task-images/t/1.png", @"C:\S\task-images\t\1.png"));

        var closed = text.IndexOf("was closed as a duplicate of yours", StringComparison.Ordinal);
        var image = text.IndexOf(@"C:\S\task-images\t\1.png", StringComparison.Ordinal);
        Assert.True(closed >= 0);
        Assert.True(image > closed);
    }

    static TaskItem Duplicate(string description) =>
        new TaskItem(Guid.NewGuid(), "Wider tiles", Guid.NewGuid(), TaskStatus.Closed, "", Maybe<string>.None, At, At, At, [], []) with { Description = description };

    [Fact]
    public void FoldedIn_gives_image_paths_absolute()
    {
        var text = SessionBriefing.FoldedIn(Duplicate("Like this\n\n![image](task-images/t/1.png)"),
            markdown => markdown.Replace("task-images/t/1.png", @"C:\S\task-images\t\1.png"));

        Assert.Contains("Like this", text);
        Assert.Contains(@"C:\S\task-images\t\1.png", text);
        Assert.DoesNotContain("![image]", text);
    }

    [Fact]
    public void FoldedIn_cuts_a_long_description()
    {
        var text = SessionBriefing.FoldedIn(Duplicate(new string('a', 3000)), markdown => markdown);

        Assert.Contains(new string('a', 1497) + "...", text);
        Assert.DoesNotContain(new string('a', 1498), text);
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
