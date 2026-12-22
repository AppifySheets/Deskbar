using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar-reports #169: a task whose pull request is red while main is red, and another task fixes main, says so on its
// line and page (RedMainWaits), naming the fix pull request and whether it waits for the user's merge.
public sealed class RedMainWaitsTests
{
    static readonly DateTimeOffset At = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
    static readonly Guid Space = Guid.NewGuid();
    static readonly PullRequestLink Fix = new("AppifySheets", "personalized-health", 1994);
    static readonly PullRequestLink Css = new("AppifySheets", "personalized-health", 1998);
    static readonly string[] Dashes = ["—", "–"];

    static TaskItem Task(string title, TaskStatus status = TaskStatus.InProgress) =>
        new(Guid.NewGuid(), title, Space, status, "", Maybe<string>.None, At, At, At, [], [])
        {
            Sessions = [new TaskSession(Guid.NewGuid().ToString(), @"E:\repos\personalized-health", At, Maybe<DateTimeOffset>.None)],
        };

    static readonly TaskItem Owner = Task("Fix the notes page heading test", TaskStatus.WaitingOnYou) with { PullRequests = [Fix] };
    static readonly TaskItem Waiter = Task("Fix the CSS of the notes page") with { PullRequests = [Css] };

    static RepoWatchState Watch(HeadChecks waiterChecks = HeadChecks.Failure, HeadChecks fixChecks = HeadChecks.Success, bool merged = false,
        PullRequestState waiterState = PullRequestState.Open) =>
        RepoWatchState.Empty with
        {
            Seen = new Dictionary<string, PullRequestState> { [Fix.Key] = PullRequestState.Open, [Css.Key] = waiterState },
            ChecksSeen = new Dictionary<string, SeenChecks>
            {
                [Fix.Key] = new("abc123", fixChecks, At),
                [Css.Key] = new("def456", waiterChecks, At),
            },
            RedMains = new Dictionary<string, RedMain>
            {
                ["appifysheets/personalized-health"] = new RedMain("main", "0123456", ["Build"], "https://github.com/AppifySheets/personalized-health/actions/runs/50615431574", At)
                    with { Owner = Owner.Id, Told = [new StoodDown(Waiter.Id, Css) { Merged = merged }] },
            },
        };

    static TaskBoard Board => new([Owner, Waiter]);

    [Fact]
    public void A_red_pull_request_waiting_on_a_green_fix_says_the_fix_waits_for_the_merge()
    {
        var wait = RedMainWaits.Of(Waiter, Watch(), Board);

        Assert.True(wait.HasValue);
        Assert.Equal(Owner.Id, wait.Value.Fixer.Id);
        Assert.Equal(Css, wait.Value.Pull);
        Assert.True(wait.Value.WaitsOnMerge);
        var words = RedMainWaits.WordsOf(wait.Value);
        Assert.Equal("Red with main · fix personalized-health PR #1994 waits for your merge", words);
        Assert.DoesNotContain(Dashes, d => words.Contains(d));
    }

    [Fact]
    public void A_fix_still_running_is_named_as_open_not_as_waiting_for_the_merge()
    {
        var wait = RedMainWaits.Of(Waiter, Watch(fixChecks: HeadChecks.Pending), Board).Value;
        Assert.Equal("Red with main · fix personalized-health PR #1994 is open", RedMainWaits.WordsOf(wait));
    }

    [Fact]
    public void A_fixer_with_no_pull_request_open_is_named_by_its_task()
    {
        var bare = Owner with { PullRequests = [] };
        var wait = RedMainWaits.Of(Waiter, Watch(), new TaskBoard([bare, Waiter])).Value;
        Assert.Equal($"Red with main · task {Owner.Id.ToString()[..8]} fixes it", RedMainWaits.WordsOf(wait));
    }

    [Fact]
    public void Green_or_running_pull_requests_show_nothing()
    {
        Assert.True(RedMainWaits.Of(Waiter, Watch(waiterChecks: HeadChecks.Success), Board).HasNoValue);
        Assert.True(RedMainWaits.Of(Waiter, Watch(waiterChecks: HeadChecks.Pending), Board).HasNoValue);
        Assert.True(RedMainWaits.Of(Waiter, Watch(waiterState: PullRequestState.Merged), Board).HasNoValue);
    }

    // Deskbar-reports #172: a merged task whose release waits for the red main names the fix too, while it is still at work.
    [Fact]
    public void A_merged_task_says_its_release_waits_on_the_fix()
    {
        var watch = Watch(waiterChecks: HeadChecks.Success, merged: true, waiterState: PullRequestState.Merged);
        var wait = RedMainWaits.Of(Waiter, watch, Board);

        Assert.True(wait.HasValue && wait.Value.Merged);
        Assert.Equal("Release waits on red main · fix personalized-health PR #1994 waits for your merge", RedMainWaits.WordsOf(wait.Value));
        var done = Waiter with { Status = TaskStatus.Done };
        Assert.True(RedMainWaits.Of(done, watch, new TaskBoard([Owner, done])).HasNoValue);
        // Being marked merged repaints the board.
        Assert.NotEqual(RedMainWaits.SignatureOf(Watch(waiterChecks: HeadChecks.Success)), RedMainWaits.SignatureOf(Watch(waiterChecks: HeadChecks.Success, merged: true)));
    }

    // --- What a red main holds back from merging (RepoWatch.HeldByRedMain, Deskbar-reports #172) -------------------------

    static RepoWatchState SeenAt(RepoWatchState watch, DateTimeOffset at) =>
        watch with { LastSuccess = new Dictionary<string, DateTimeOffset> { ["appifysheets/personalized-health"] = at } };

    [Fact]
    public void A_red_main_holds_every_pull_request_but_the_fixers()
    {
        var watch = SeenAt(Watch(), At);

        var why = RepoWatch.HeldByRedMain(Css, watch, Board, At);
        Assert.True(why.HasValue);
        Assert.StartsWith("main is red: Build failed on main", why.Value);
        Assert.Contains($"task {Owner.Id.ToString()[..8]} \"{Owner.Title}\" fixes it in {Fix.Url}", why.Value);
        Assert.DoesNotContain('\n', why.Value);
        // One no task has is held as well; the fix is not, nor a pull request in another repository.
        Assert.True(RepoWatch.HeldByRedMain(Css with { Number = 5 }, watch, Board, At).HasValue);
        Assert.True(RepoWatch.HeldByRedMain(Fix, watch, Board, At).HasNoValue);
        Assert.True(RepoWatch.HeldByRedMain(new PullRequestLink("AppifySheets", "Deskbar", 1998), watch, Board, At).HasNoValue);
    }

    [Fact]
    public void A_sharers_and_an_awaited_tasks_pull_requests_are_not_held()
    {
        RepoWatchState With(Func<RedMain, RedMain> change) => SeenAt(Watch() with
        {
            RedMains = Watch().RedMains.ToDictionary(kv => kv.Key, kv => change(kv.Value)),
        }, At);

        Assert.True(RepoWatch.HeldByRedMain(Css, With(r => r with { Sharers = [Waiter.Id] }), Board, At).HasNoValue);
        Assert.True(RepoWatch.HeldByRedMain(Css, With(r => r with { Owner = Maybe<Guid>.None, Awaits = Waiter.Id }), Board, At).HasNoValue);
        var nobody = RepoWatch.HeldByRedMain(Css, With(r => r with { Owner = Maybe<Guid>.None }), Board, At);
        Assert.EndsWith("no task fixes it yet", nobody.Value);
    }

    // Right after a restart nothing was looked at yet: a saved red main holds when a task in flight there means a look is
    // coming, and not in a repository nobody works in any more.
    [Fact]
    public void A_red_main_saved_before_a_restart_holds_until_the_first_look()
    {
        Assert.True(RepoWatch.HeldByRedMain(Css, Watch(), Board, At).HasValue);
        var finished = new TaskBoard([Owner with { Status = TaskStatus.Done }, Waiter with { Status = TaskStatus.Done }]);
        Assert.True(RepoWatch.HeldByRedMain(Css, Watch(), finished, At).HasNoValue);
    }

    [Fact]
    public void A_pull_request_into_another_branch_is_not_held()
    {
        var watch = SeenAt(Watch(), At);
        Assert.True(RepoWatch.HeldByRedMain(Css, watch, Board, At, "main").HasValue);
        Assert.True(RepoWatch.HeldByRedMain(Css, watch, Board, At, "feature/stack").HasNoValue);
    }

    // A fix the owner asks to merge counts as its own even when it was never recorded on the task.
    [Fact]
    public void A_fix_only_named_in_the_owners_merge_question_is_not_held()
    {
        var owner = Owner with { PullRequests = [], Question = $"Merge [the fix]({Fix.Url}): CI is green" };
        var board = new TaskBoard([owner, Waiter]);
        Assert.True(RepoWatch.HeldByRedMain(Fix, SeenAt(Watch(), At), board, At).HasNoValue);
        Assert.True(RepoWatch.HeldByRedMain(Css, SeenAt(Watch(), At), board, At).HasValue);
    }

    // A record nobody has checked lately, as the red chip's rule has it, holds nothing: main may be green for days.
    [Fact]
    public void A_red_main_not_seen_lately_holds_nothing()
    {
        Assert.True(RepoWatch.HeldByRedMain(Css, SeenAt(Watch(), At - InboxProjects.RedMainFreshFor - TimeSpan.FromMinutes(1)), Board, At).HasNoValue);
    }

    [Fact]
    public void The_owner_and_a_task_not_on_the_waiting_list_show_nothing()
    {
        Assert.True(RedMainWaits.Of(Owner, Watch(), Board).HasNoValue);
        var other = Task("Something else") with { PullRequests = [new PullRequestLink("AppifySheets", "personalized-health", 2000)] };
        Assert.True(RedMainWaits.Of(other, Watch(), new TaskBoard([Owner, Waiter, other])).HasNoValue);
    }

    [Fact]
    public void A_green_pull_request_of_the_fixer_in_another_repository_is_not_named_as_the_fix()
    {
        var elsewhere = new PullRequestLink("AppifySheets", "Deskbar", 2000);
        var owner = Owner with { PullRequests = [Fix, elsewhere] };
        var watch = Watch(fixChecks: HeadChecks.Pending);
        watch = watch with
        {
            Seen = new Dictionary<string, PullRequestState>(watch.Seen) { [elsewhere.Key] = PullRequestState.Open },
            ChecksSeen = new Dictionary<string, SeenChecks>(watch.ChecksSeen) { [elsewhere.Key] = new("fff000", HeadChecks.Success, At) },
        };
        var wait = RedMainWaits.Of(Waiter, watch, new TaskBoard([owner, Waiter])).Value;
        Assert.False(wait.WaitsOnMerge);
        Assert.Equal("Red with main · fix personalized-health PR #1994 is open", RedMainWaits.WordsOf(wait));
    }

    [Fact]
    public void A_pull_request_no_longer_the_tasks_shows_nothing()
    {
        var moved = Waiter with { PullRequests = [] };
        Assert.True(RedMainWaits.Of(moved, Watch(), new TaskBoard([Owner, moved])).HasNoValue);
    }

    [Fact]
    public void The_signature_changes_when_a_waiting_pull_request_goes_from_red_to_running()
    {
        Assert.NotEqual(RedMainWaits.SignatureOf(Watch()), RedMainWaits.SignatureOf(Watch(waiterChecks: HeadChecks.Pending)));
        Assert.NotEqual(RedMainWaits.SignatureOf(Watch()), RedMainWaits.SignatureOf(Watch(fixChecks: HeadChecks.Failure)));
    }

    [Fact]
    public void A_fixer_no_longer_at_work_is_not_pointed_at()
    {
        var done = Owner with { Status = TaskStatus.Done };
        Assert.True(RedMainWaits.Of(Waiter, Watch(), new TaskBoard([done, Waiter])).HasNoValue);
    }
}
