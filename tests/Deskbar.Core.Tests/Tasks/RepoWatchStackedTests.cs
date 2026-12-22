using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// A MERGE INTO ANOTHER FEATURE BRANCH WAITS FOR THE PULL REQUEST THAT TAKES IT ON (Deskbar-reports #179; the rule is in
// RepoWatch.Stacked.cs). The numbers are the report's: stock #826 went into dev-web-625, which #819 takes to main.
public sealed class RepoWatchStackedTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 22, 10, 0, 0, TimeSpan.Zero);
    const string Repository = "gepha-geo/stock";
    const string Branch = "dev-web-625";
    static readonly PullRequestLink Stacked = new("gepha-geo", "stock", 826);
    static readonly PullRequestLink Carrier = new("gepha-geo", "stock", 819);
    static readonly PullRequestLink Next = new("gepha-geo", "stock", 700);

    static (TaskBoard Board, Guid Id) Board(params PullRequestLink[] links)
    {
        var made = TaskBoard.Empty.Create("Stacked", Maybe<Guid>.None, new TaskSession("s1", @"C:\x", Now, Maybe<DateTimeOffset>.None), Now, Guid.NewGuid()).Value;
        return (links.Aggregate(made.Board, (board, link) => board.AddPullRequest(made.Task.Id, link, Now).Value), made.Task.Id);
    }

    static PullFacts Facts(PullRequestLink link, PullRequestState state, string into, params Taker[] takers) =>
        new(link, state, Mergeable.Mergeable, into, "h1", state == PullRequestState.Merged ? $"merge{link.Number}" : Maybe<string>.None)
        {
            MergedAt = state == PullRequestState.Merged ? Now : null,
            Takers = takers.ToValueList(),
            Main = new MainFacts("main", "head", []),
        };

    static PullFacts Open(PullRequestLink link, string into) => Facts(link, PullRequestState.Open, into);
    static PullFacts Merged(PullRequestLink link, string into, params Taker[] takers) => Facts(link, PullRequestState.Merged, into, takers);
    static Taker OpenTaker(int number, string into = "main") => new(number, Maybe<DateTimeOffset>.None, into);

    static RepoWatchStep Poll(RepoWatchState state, TaskBoard board, params PullFacts[] facts) =>
        RepoWatch.Poll(state, board, Repository, facts, Now);

    // The report: #826 merged into dev-web-625 while #819, which takes that branch to main, is open.
    static RepoWatchStep Waiting(TaskBoard board) =>
        Poll(Poll(RepoWatchState.Empty, board, Open(Stacked, Branch)).State, board, Merged(Stacked, Branch, OpenTaker(819)));

    [Fact]
    public void A_merge_into_a_branch_another_pull_request_takes_on_waits_for_that_one()
    {
        var (board, id) = Board(Stacked);
        var step = Waiting(board);

        var text = Assert.Single(step.Nudges).Text;
        Assert.Contains("stock PR #826 merged into dev-web-625, not into main, so it has not shipped", text);
        Assert.Contains("stock PR #819 (https://github.com/gepha-geo/stock/pull/819) takes dev-web-625 to main", text);
        Assert.DoesNotContain("follows the runs", text);
        var wait = Assert.Single(step.State.Following);
        Assert.True(wait.Waiting);
        Assert.Equal([Carrier], RepoWatch.CarriersIn(step.State, Repository));
        Assert.Equal("Waits for stock PR #819 to merge", RepoWatch.RunWaitOf(step.State, id).Value.Words);
        // Watched all the while, and no three-hour limit: the base pull request may stay open for days.
        Assert.True(RepoWatch.Watched(step.State, board.Tasks.Single(), Now));
        Assert.Same(step.State, RepoWatch.GiveUp(step.State, wait, Now.AddDays(3)).State);

        // The next minutes, #819 still open, say nothing and keep the wait; #819 is not taken for the task's own work.
        var later = Poll(step.State, board, Merged(Stacked, Branch), Open(Carrier, "main") with { Mergeable = Mergeable.Conflicting });
        var again = Poll(later.State, board, Merged(Stacked, Branch), Open(Carrier, "main") with { Mergeable = Mergeable.Conflicting });
        Assert.Empty(later.Nudges);
        Assert.Empty(again.Nudges);
        Assert.Equal([wait], again.State.Following);
    }

    [Fact]
    public void Once_the_base_pull_request_reaches_the_default_branch_its_runs_are_followed()
    {
        var (board, id) = Board(Stacked);
        var step = Poll(Waiting(board).State, board, Merged(Stacked, Branch), Merged(Carrier, "main"));

        Assert.Contains("merged into main and took your stock PR #826 with it. Deskbar follows the runs", Assert.Single(step.Nudges).Text);
        var follow = Assert.Single(step.State.Following);
        Assert.Equal(("merge819", "main", false, Stacked), (follow.MergeCommit, follow.Base, follow.Waiting, follow.Link));

        var done = RepoWatch.Follow(step.State, follow, [new RunFacts("Release", "https://x/1", true, "success")], Now);
        Assert.Contains("The runs on the merge commit of stock PR #819 finished", Assert.Single(done.Nudges).Text);
        Assert.Empty(done.State.Following);
    }

    [Fact]
    public void A_base_pull_request_closed_without_merging_is_told_and_ends_the_wait()
    {
        var (board, _) = Board(Stacked);
        var step = Poll(Waiting(board).State, board, Merged(Stacked, Branch), Facts(Carrier, PullRequestState.Closed, "main"));

        Assert.Contains("stock PR #819 (https://github.com/gepha-geo/stock/pull/819) was closed without merging", Assert.Single(step.Nudges).Text);
        Assert.Empty(step.State.Following);
    }

    // A stack of three: #819 goes into another feature branch, which #700 takes to main.
    [Fact]
    public void A_base_pull_request_that_is_stacked_too_moves_the_wait_on()
    {
        var (board, _) = Board(Stacked);
        var step = Poll(Waiting(board).State, board, Merged(Stacked, Branch), Merged(Carrier, "dev-web-600", OpenTaker(700)));

        Assert.Contains("That is not main yet. stock PR #700", Assert.Single(step.Nudges).Text);
        Assert.Equal([Next], RepoWatch.CarriersIn(step.State, Repository));

        var landed = Poll(step.State, board, Merged(Stacked, Branch), Merged(Next, "main"));
        Assert.Equal("merge700", Assert.Single(landed.State.Following).MergeCommit);
    }

    // Both merged between two polls: one message, a minute later, about both.
    [Fact]
    public void A_base_pull_request_merged_in_the_same_minute_is_told_once()
    {
        var (board, _) = Board(Stacked);
        var first = Poll(Poll(RepoWatchState.Empty, board, Open(Stacked, Branch)).State, board,
            Merged(Stacked, Branch, new Taker(819, Now.AddSeconds(20), "main")));
        Assert.Empty(first.Nudges);

        var second = Poll(first.State, board, Merged(Stacked, Branch), Merged(Carrier, "main"));
        Assert.Contains("took your stock PR #826 with it", Assert.Single(second.Nudges).Text);
        Assert.Equal("merge819", Assert.Single(second.State.Following).MergeCommit);
    }

    // The task holds both pull requests of the stack: the base one's merge is followed once, as its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_task_with_both_pull_requests_follows_the_base_one_once(bool together)
    {
        var (board, _) = Board(Stacked, Carrier);
        var open = Poll(RepoWatchState.Empty, board, Open(Stacked, Branch), Open(Carrier, "main")).State;
        var step = together
            ? Poll(open, board, Merged(Stacked, Branch, new Taker(819, Now, "main")), Merged(Carrier, "main"))
            : Poll(Early(), board, Merged(Stacked, Branch), Merged(Carrier, "main"));

        // The base one still open is this session's own work: it is told to carry on with it, and nothing waits.
        RepoWatchState Early()
        {
            var early = Poll(open, board, Merged(Stacked, Branch, OpenTaker(819)), Open(Carrier, "main"));
            Assert.Contains("ships with stock PR #819, your task's own pull request", Assert.Single(early.Nudges).Text);
            Assert.Empty(early.State.Following);
            return early.State;
        }

        Assert.Contains("stock PR #819 merged. Deskbar follows the runs", Assert.Single(step.Nudges).Text);
        Assert.Equal(Carrier, Assert.Single(step.State.Following).Link);
    }

    // A repository that releases from another branch on purpose: nothing takes the branch on, so its runs are followed.
    [Fact]
    public void A_merge_into_a_release_branch_is_followed_and_says_what_was_assumed()
    {
        var (board, _) = Board(Stacked);
        var step = Poll(Poll(RepoWatchState.Empty, board, Open(Stacked, "release")).State, board, Merged(Stacked, "release"));

        var text = Assert.Single(step.Nudges).Text;
        Assert.Contains("stock PR #826 merged into release. Deskbar follows the runs on its merge commit", text);
        Assert.Contains("release is not the default branch (main)", text);
        var follow = Assert.Single(step.State.Following);
        Assert.Equal(("merge826", false), (follow.MergeCommit, follow.Waiting));

        // The texts that end the follow, which the session acts on, say it too.
        Assert.Contains("unless the repository releases from release, it has not shipped yet",
            Assert.Single(RepoWatch.Follow(step.State, follow, [new RunFacts("CI", "https://x/1", true, "success")], Now).Nudges).Text);
        Assert.Contains("it has not shipped yet", Assert.Single(RepoWatch.Follow(step.State, follow, [], Now.AddMinutes(11)).Nudges).Text);
    }

    // Two pull requests of one task folded into the same branch ship with one merge: one text, one follow.
    [Fact]
    public void Two_merges_waiting_on_one_pull_request_go_on_as_one()
    {
        var second = new PullRequestLink("gepha-geo", "stock", 827);
        var (board, _) = Board(Stacked, second);
        var open = Poll(RepoWatchState.Empty, board, Open(Stacked, Branch), Open(second, Branch)).State;
        var waiting = Poll(open, board, Merged(Stacked, Branch, OpenTaker(819)), Merged(second, Branch, OpenTaker(819))).State;
        Assert.Equal(2, waiting.Following.Count);

        var step = Poll(waiting, board, Merged(Stacked, Branch), Merged(second, Branch), Merged(Carrier, "main"));

        Assert.Contains("took your stock PR #826 and stock PR #827 with it", Assert.Single(step.Nudges).Text);
        Assert.Equal("merge819", Assert.Single(step.State.Following).MergeCommit);
    }

    // A question "merge #819" on the waiting task is settled by its merge, which the watch tells, so it is told once.
    [Fact]
    public void The_pull_request_waited_on_is_covered_by_the_watch()
    {
        var (board, _) = Board(Stacked);
        var task = board.Tasks.Single();

        Assert.True(RepoWatch.Covers(Waiting(board).State, task, Carrier, Now));
        Assert.False(RepoWatch.Covers(Waiting(board).State, task, Next, Now));
    }

    [Fact]
    public void Takers_are_asked_for_only_when_a_pull_request_just_merged_into_another_branch()
    {
        var (board, _) = Board(Stacked);
        var open = Poll(RepoWatchState.Empty, board, Open(Stacked, Branch)).State;
        IEnumerable<PullRequestLink> Needed(RepoWatchState state, params PullFacts[] facts) =>
            RepoWatch.NeedTakers(state, board, Repository, facts).Select(f => f.Link);

        Assert.Equal([Stacked], Needed(open, Merged(Stacked, Branch)));
        Assert.Empty(Needed(open, Open(Stacked, Branch)));
        Assert.Empty(Needed(open, Merged(Stacked, "main")));
        var waiting = Waiting(board).State;
        Assert.Empty(Needed(waiting, Merged(Stacked, Branch), Merged(Carrier, "main")));
        Assert.Equal([Carrier], Needed(waiting, Merged(Stacked, Branch), Merged(Carrier, "dev-web-600")));
    }

    // A branch already merged on before this change outlives its merges (develop), so it is no feature branch to wait for.
    [Fact]
    public void The_taker_is_the_first_merged_since_else_the_oldest_open_one_and_none_for_a_lasting_branch()
    {
        Taker Done(int number, int minutes) => new(number, Now.AddMinutes(minutes), "main");

        Assert.Equal(3, StackedMerges.TakerOf([OpenTaker(1), Done(4, 9), Done(3, 0)], Now, "main").Value.Number);
        Assert.Equal(5, StackedMerges.TakerOf([OpenTaker(7), OpenTaker(5)], Now, "main").Value.Number);
        Assert.True(StackedMerges.TakerOf([], Now, "main").HasNoValue);
        Assert.True(StackedMerges.TakerOf([OpenTaker(9), Done(2, -60)], Now, "main").HasNoValue);
        // A branch that goes to staging and to main ships with the one into main, whatever staging already took.
        Assert.Equal(11, StackedMerges.TakerOf([OpenTaker(10, "staging"), OpenTaker(11)], Now, "main").Value.Number);
        Assert.Equal(11, StackedMerges.TakerOf([new Taker(10, Now.AddHours(-1), "staging"), OpenTaker(11)], Now, "main").Value.Number);
        Assert.Equal(11, StackedMerges.TakerOf([new Taker(10, Now.AddHours(1), "staging"), OpenTaker(11)], Now, "main").Value.Number);
    }

    [Fact]
    public void The_takers_answer_is_read_or_refused()
    {
        Assert.Equal("repos/gepha-geo/stock/pulls?state=all&head=gepha-geo:dev-web-625&per_page=30", StackedMerges.TakersPath(Stacked, Branch));
        Assert.Equal([new Taker(819, Maybe<DateTimeOffset>.None, "main"), new Taker(700, Now, "main")], StackedMerges.ParseTakers(
            """[{"base":"main","mergedAt":null,"number":819},{"base":"main","mergedAt":"2026-12-22T10:00:00Z","number":700}]""").Value);
        Assert.True(StackedMerges.ParseTakers("""[{"number":819}]""").IsFailure);
        Assert.True(StackedMerges.ParseTakers("{}").IsFailure);
        Assert.True(StackedMerges.ParseTakers("oops").IsFailure);
    }

    [Fact]
    public void The_wait_survives_a_restart_and_a_file_from_before_reads_as_a_plain_follow()
    {
        var wait = new FollowedMerge(Guid.NewGuid(), Stacked, "m", Now) { Base = Branch, Carrier = Carrier, Waiting = true, Default = "main" };
        Assert.Equal([wait], FollowsFile.Parse(FollowsFile.Serialize([wait])));

        var old = FollowsFile.Parse($$"""[{"TaskId":"{{wait.TaskId}}","Owner":"gepha-geo","Repo":"stock","Number":826,"MergeCommit":"m","Since":"2026-12-22T10:00:00+00:00","Base":"main"}]""");
        Assert.Equal([new FollowedMerge(wait.TaskId, Stacked, "m", Now) { Base = "main" }], old);
    }

    sealed class MemoryStore(TaskBoard board) : ITaskStore
    {
        public Result<TaskBoard> Load() => board;
        public Result Save(TaskBoard saved) => Result.Success();
    }

    // The clock's side: the base's taker is asked for once, a failed look at it is tried again the next minute without a word
    // to the session, and the taker then rides in the repository's one query while no run is looked at.
    [Fact]
    public void The_poll_asks_who_takes_the_base_on_and_then_watches_it()
    {
        var clock = new TestScheduler();
        clock.AdvanceTo(Now.UtcTicks);
        var tasks = new TaskService(new MemoryStore(Board(Stacked).Board), () => clock.Now);
        tasks.Load();
        var (nudges, looks, takerLooks, runLooks) = (new List<WatchNudge>(), new List<string>(), new List<string>(), new List<string>());
        tasks.WatchNudges.Subscribe(nudges.Add);
        var facts = new Dictionary<int, PullFacts> { [826] = Open(Stacked, Branch), [819] = Open(Carrier, "main") };
        var takers = Result.Failure<IReadOnlyList<Taker>>("rate limited");
        using var watcher = new RepoWatchPoll(tasks,
            (_, links) =>
            {
                looks.Add(string.Join(",", links.Select(l => l.Number)));
                return System.Threading.Tasks.Task.FromResult(Result.Success<IReadOnlyList<PullFacts>>([.. links.Select(l => facts[l.Number])]));
            },
            (_, sha) =>
            {
                runLooks.Add(sha);
                return System.Threading.Tasks.Task.FromResult(Result.Success<IReadOnlyList<RunFacts>>([new RunFacts("Release", "https://x/1", false, "")]));
            },
            clock, Scheduler.Immediate,
            lookTakers: (link, branch) =>
            {
                takerLooks.Add($"{link.Number}:{branch}");
                return System.Threading.Tasks.Task.FromResult(takers);
            });
        void Minute() => clock.AdvanceBy(RepoWatchPoll.Every.Ticks);

        clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        facts[826] = Merged(Stacked, Branch);
        Minute();
        Assert.Empty(nudges);
        Assert.Empty(tasks.Watch.Following);

        takers = Result.Success<IReadOnlyList<Taker>>([OpenTaker(819)]);
        Minute();
        Assert.Contains("has not shipped", Assert.Single(nudges).Text);
        Minute();
        Assert.Equal(["826", "826", "826", "826,819"], looks);
        Assert.Equal(["826:dev-web-625", "826:dev-web-625"], takerLooks);
        Assert.Empty(runLooks);

        facts[819] = Merged(Carrier, "main");
        Minute();
        Assert.Equal(2, nudges.Count);
        Assert.Equal(["merge819"], runLooks);
    }

    // The merged pull request taken off the task: nothing asks about the one it waited on any more, so the wait ends.
    [Fact]
    public void A_wait_whose_pull_request_left_the_task_ends()
    {
        var clock = new TestScheduler();
        clock.AdvanceTo(Now.UtcTicks);
        var (board, id) = Board(Next);
        var tasks = new TaskService(new MemoryStore(board), () => clock.Now);
        tasks.Load();
        tasks.RestoreFollows([new FollowedMerge(id, Stacked, "m", Now) { Base = Branch, Carrier = Carrier, Waiting = true }]);
        using var watcher = new RepoWatchPoll(tasks,
            (_, links) => System.Threading.Tasks.Task.FromResult(Result.Success<IReadOnlyList<PullFacts>>([.. links.Select(l => Open(l, "main"))])),
            (_, _) => System.Threading.Tasks.Task.FromResult(Result.Failure<IReadOnlyList<RunFacts>>("not asked")),
            clock, Scheduler.Immediate);

        clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Empty(tasks.Watch.Following);
    }
}
