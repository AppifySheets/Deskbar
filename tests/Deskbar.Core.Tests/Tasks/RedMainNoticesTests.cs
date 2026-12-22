using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task cc516790: a session that takes a task up hears about a red main another task already owns, with that
// owner's open fix pull requests and their CI, so it does not build a second fix (RedMainNotices, SessionBriefing.RedMains).
public sealed class RedMainNoticesTests
{
    static readonly DateTimeOffset At = new(2026, 12, 14, 19, 12, 0, TimeSpan.Zero);
    static readonly Guid DeskbarSpace = Guid.NewGuid();
    static readonly Guid OtherSpace = Guid.NewGuid();
    static readonly PullRequestLink Fix = new("AppifySheets", "Deskbar", 1312);
    static readonly string[] Dashes = ["—", "–"];

    static TaskItem Task(string title, Guid space, TaskStatus status = TaskStatus.InProgress) =>
        new(Guid.NewGuid(), title, space, status, "", Maybe<string>.None, At, At, At, [], []);

    // The owner has a live session: RepoWatch.Flying counts only Claude's tasks still at work.
    static readonly TaskItem Owner = Task("One main Deskbar takes labelled threads", DeskbarSpace, TaskStatus.WaitingOnYou)
        with
        {
            PullRequests = [Fix], Question = "Merge deskbar #1312",
            Sessions = [new TaskSession("8875a256-0000-0000-0000-000000000001", @"E:\repos\TaskSpaces", At, Maybe<DateTimeOffset>.None)],
        };

    static RepoWatchState Watch(Guid owner, HeadChecks checks = HeadChecks.Success, bool owned = true) =>
        RepoWatchState.Empty with
        {
            Seen = new Dictionary<string, PullRequestState> { [Fix.Key] = PullRequestState.Open },
            ChecksSeen = new Dictionary<string, SeenChecks> { [Fix.Key] = new("abc123", checks, At) },
            RedMains = new Dictionary<string, RedMain>
            {
                ["appifysheets/deskbar"] = new RedMain("main", "def456", ["Release"], "https://github.com/AppifySheets/Deskbar/actions/runs/1", At)
                    with { Owner = owned ? owner : Maybe<Guid>.None, Awaits = owned ? Maybe<Guid>.None : owner },
            },
        };

    [Fact]
    public void A_new_task_in_the_owners_workspace_hears_the_owner_and_its_green_fix()
    {
        var asker = Task("why are mains red?", DeskbarSpace);
        var notices = RedMainNotices.For(asker, Watch(Owner.Id), new TaskBoard([Owner, asker]));

        var notice = Assert.Single(notices);
        Assert.Equal(Owner.Id, notice.Owner.Id);
        Assert.True(notice.WaitsOnMerge);
        var text = SessionBriefing.RedMains(notices);
        Assert.Contains("Main of appifysheets/deskbar is red (Release failed, first seen 2026-12-14 19:12 UTC: https://github.com/AppifySheets/Deskbar/actions/runs/1).", text);
        Assert.Contains($"Task {Owner.Id.ToString()[..8]} \"One main Deskbar takes labelled threads\"", text);
        Assert.Contains("owns the fix, with [Deskbar PR #1312](https://github.com/AppifySheets/Deskbar/pull/1312) (CI green) open; it waits only on the user's merge.", text);
        Assert.Contains($"Do not fix that main yourself, even when your task asks why it is red: read that task (deskbar.cmd task show {Owner.Id.ToString()[..8]})", text);
        Assert.DoesNotContain(Dashes, d => text.Contains(d));
    }

    [Fact]
    public void The_owner_itself_hears_nothing_from_the_briefing()
    {
        Assert.Empty(RedMainNotices.For(Owner, Watch(Owner.Id), new TaskBoard([Owner])));
    }

    [Fact]
    public void A_task_in_another_workspace_hears_nothing_unless_it_has_a_pull_request_in_that_repository()
    {
        var elsewhere = Task("Fix the clinic upload", OtherSpace);
        Assert.Empty(RedMainNotices.For(elsewhere, Watch(Owner.Id), new TaskBoard([Owner, elsewhere])));

        var merging = elsewhere with { PullRequests = [new PullRequestLink("AppifySheets", "Deskbar", 1400)] };
        Assert.Single(RedMainNotices.For(merging, Watch(Owner.Id), new TaskBoard([Owner, merging])));
    }

    [Fact]
    public void A_red_fix_or_a_running_one_is_not_called_a_wait_on_the_merge()
    {
        var asker = Task("why are mains red?", DeskbarSpace);
        var red = Assert.Single(RedMainNotices.For(asker, Watch(Owner.Id, HeadChecks.Failure), new TaskBoard([Owner, asker])));
        Assert.False(red.WaitsOnMerge);
        Assert.Contains("(CI red) open.", SessionBriefing.RedMains([red]));

        var running = Assert.Single(RedMainNotices.For(asker, Watch(Owner.Id, HeadChecks.Pending), new TaskBoard([Owner, asker])));
        Assert.False(running.WaitsOnMerge);
    }

    [Fact]
    public void A_main_handed_to_a_snoozed_task_names_it_as_next_and_one_nobody_owns_is_left_out()
    {
        var asker = Task("why are mains red?", DeskbarSpace);
        var awaited = Assert.Single(RedMainNotices.For(asker, Watch(Owner.Id, owned: false), new TaskBoard([Owner, asker])));
        Assert.Contains("gets the fix next", SessionBriefing.RedMains([awaited]));

        var nobody = RepoWatchState.Empty with
        {
            RedMains = new Dictionary<string, RedMain> { ["appifysheets/deskbar"] = new("main", "def456", ["Release"], "u", At) },
        };
        Assert.Empty(RedMainNotices.For(asker, nobody, new TaskBoard([Owner, asker])));
    }

    [Fact]
    public void A_done_owner_left_in_a_stale_record_is_not_named()
    {
        var asker = Task("why are mains red?", DeskbarSpace);
        var done = Owner with { Status = TaskStatus.Done };
        Assert.Empty(RedMainNotices.For(asker, Watch(done.Id), new TaskBoard([done, asker])));
    }

    [Fact]
    public void An_owner_with_no_open_pull_request_says_so()
    {
        var asker = Task("why are mains red?", DeskbarSpace);
        var bare = Owner with { PullRequests = [], Status = TaskStatus.InProgress };
        var notice = Assert.Single(RedMainNotices.For(asker, Watch(bare.Id), new TaskBoard([bare, asker])));
        Assert.False(notice.WaitsOnMerge);
        Assert.Contains("owns the fix, with no pull request open yet.", SessionBriefing.RedMains([notice]));
    }
}
