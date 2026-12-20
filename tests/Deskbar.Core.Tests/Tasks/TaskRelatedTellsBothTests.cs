using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// A RELATED LINK REACHES BOTH TASKS (Deskbar-reports #158, TaskService.Relate): a new link writes a Deskbar line into
// both chats, a task being built whose own session did not make the link is told at once by a watch nudge, and a task
// waiting on the user hears of it on its next comment's wake (TaskService.RelatedSince, SessionBriefing.Commented).
public sealed class TaskRelatedTellsBothTests
{
    DateTimeOffset clock = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
    readonly Guid ws = Guid.NewGuid();
    readonly InMemoryStore store = new();
    readonly List<WatchNudge> heard = [];

    TaskService NewService()
    {
        var s = new TaskService(store, () => clock);
        s.WatchNudges.Subscribe(heard.Add);
        return s;
    }

    TaskSession Session(string id) => new(id, @"C:\repos\Deskbar", clock, Maybe<DateTimeOffset>.None);

    static TaskItem Of(TaskService s, Guid id) => s.Board.Tasks.Single(t => t.Id == id);

    [Fact]
    public void Each_chat_gets_a_deskbar_line_linking_the_other_task()
    {
        var s = NewService();
        var a = s.AddNote("Minimize a portal thread", ws).Value;
        var b = s.AddNote("Minimized threads in the portal", ws).Value;

        Assert.True(s.Relate(b.Id, a.Id).IsSuccess);

        var onA = Assert.Single(Of(s, a.Id).Comments);
        Assert.True(onA.ByDeskbar);
        Assert.Equal($"Linked as related to [Minimized threads in the portal]({TaskLink.Web(b.Id)})", onA.Markdown);
        var onB = Assert.Single(Of(s, b.Id).Comments);
        Assert.Equal($"Linked as related to [Minimize a portal thread]({TaskLink.Web(a.Id)})", onB.Markdown);
    }

    [Fact]
    public void Relating_again_writes_no_more_lines()
    {
        var s = NewService();
        var a = s.AddNote("A", ws).Value;
        var b = s.AddNote("B", ws).Value;
        s.Relate(a.Id, b.Id);

        s.Relate(b.Id, a.Id);

        Assert.Single(Of(s, a.Id).Comments);
        Assert.Single(Of(s, b.Id).Comments);
    }

    [Fact]
    public void The_other_task_being_built_is_told_at_once_and_the_actor_is_not()
    {
        var s = NewService();
        var a = s.Create("Minimize a portal thread", ws, Session("s-a")).Value;
        var b = s.Create("Minimized threads in the portal", ws, Session("s-b")).Value;

        Assert.True(s.Relate(b.Id, a.Id, actor: Maybe.From(b.Id)).IsSuccess);

        var nudge = Assert.Single(heard);
        Assert.Equal(a.Id, nudge.TaskId);
        Assert.Contains(b.Id.ToString()[..8], nudge.Text);
        Assert.Contains("Minimized threads in the portal", nudge.Text);
        Assert.Contains("linked to yours as related", nudge.Text);
    }

    [Fact]
    public void Without_an_actor_both_tasks_being_built_are_told()
    {
        var s = NewService();
        var a = s.Create("A", ws, Session("s-a")).Value;
        var b = s.Create("B", ws, Session("s-b")).Value;

        s.Relate(a.Id, b.Id);

        Assert.Equal([a.Id, b.Id], heard.Select(n => n.TaskId).OrderBy(id => id == a.Id ? 0 : 1));
    }

    [Fact]
    public void A_task_waiting_on_the_user_is_not_woken_but_its_next_comment_lists_the_link()
    {
        var s = NewService();
        var a = s.Create("Minimize a portal thread", ws, Session("s-a")).Value;
        s.Ask(a.Id, "Which design?", Maybe.From("s-a"));
        clock = clock.AddHours(30);
        var b = s.Create("Minimized threads in the portal", ws, Session("s-b")).Value;

        s.Relate(b.Id, a.Id, actor: Maybe.From(b.Id));

        Assert.Empty(heard);
        var since = Assert.Single(s.RelatedSince(a.Id));
        Assert.Equal(b.Id, since.Id);
        var wake = SessionBriefing.Commented(Of(s, a.Id), "multiple minimized windows", related: s.RelatedSince(a.Id));
        Assert.Contains("Since your last turn, these tasks were linked to yours as related", wake);
        Assert.Contains(b.Id.ToString()[..8], wake);
    }

    [Fact]
    public void A_link_older_than_the_sessions_last_turn_is_not_listed_again()
    {
        var s = NewService();
        var a = s.Create("A", ws, Session("s-a")).Value;
        var b = s.AddNote("B", ws).Value;
        s.Relate(a.Id, b.Id);
        clock = clock.AddMinutes(5);

        // The session has had a turn since: it asked the user.
        s.Ask(a.Id, "Which one?", Maybe.From("s-a"));

        Assert.Empty(s.RelatedSince(a.Id));
        Assert.DoesNotContain("Since your last turn", SessionBriefing.Commented(Of(s, a.Id), "this one", related: s.RelatedSince(a.Id)));
    }

    [Fact]
    public void A_task_with_no_session_of_its_own_lists_nothing()
    {
        var s = NewService();
        var a = s.AddNote("A", ws).Value;
        var b = s.AddNote("B", ws).Value;
        s.Relate(a.Id, b.Id);

        Assert.Empty(s.RelatedSince(a.Id));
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
