using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A MERGE THE USER CANNOT MAKE IS NOT A QUESTION FOR THE USER (task 4d890f8c; MergePermissions holds the fact,
// AskedPullRequests rule 1, StalledTasks rule 2). A user, 2026-12-08: a task that only waited for the repository's owner to
// merge its pull request read "Waits for your answer". GitHub is a fake here: no test runs gh. The repository the user
// cannot merge in is a made-up one, example/site; Deskbar's own stands for one they can.
public sealed class OthersMergeTests
{
    static readonly DateTimeOffset Asked = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);

    static readonly PullRequestLink Site18 = new("example", "site", 18);
    static readonly PullRequestLink Site19 = new("example", "site", 19);
    static readonly PullRequestLink Deskbar504 = new("AppifySheets", "Deskbar", 504);

    static string Linked(PullRequestLink link) => $"[{link.Label}]({link.Url})";

    // The question of the report, with a made-up repository.
    static readonly string Reported = $"Wait for the owner to merge {Linked(Site18)}, or tell them it is there. Nothing else is needed from you.";

    static readonly PullRequestFacts Open = new(PullRequestState.Open, Maybe<DateTimeOffset>.None);

    static TaskSession Session(string id) => new(id, @"C:\repos\TaskSpaces", Asked.AddHours(-1), Maybe<DateTimeOffset>.None);

    // Every link open, and the user unable to merge in example/site and able to in Deskbar's repository.
    static Maybe<PullRequestState> AllOpen(PullRequestLink link) => PullRequestState.Open;

    static Maybe<bool> SiteIsNotMine(PullRequestLink link) => link.Repository == "example/site" ? false : true;

    static bool NotTheUsers(string question, int options = 0, bool deploy = false, IReadOnlyList<PullRequestLink>? own = null,
        Func<PullRequestLink, Maybe<PullRequestState>>? stateOf = null, Func<PullRequestLink, Maybe<bool>>? canMerge = null) =>
        AskedPullRequests.WaitsOnOthersMerge(question, options, deploy, own ?? [Site18, Site19, Deskbar504], stateOf ?? AllOpen, canMerge ?? SiteIsNotMine);

    // A Claude task with the given pull requests recorded, then (when given) its session's question.
    static (TaskBoard Board, Guid Id) Task(string? question, params PullRequestLink[] links)
    {
        var made = TaskBoard.Empty.Create("Contact page", Maybe<Guid>.None, Session("s1"), Asked.AddHours(-1), Guid.NewGuid()).Value;
        var board = links.Aggregate(made.Board, (b, l) => b.AddPullRequest(made.Task.Id, l, Asked.AddMinutes(-1)).Value);
        return (question is null ? board : board.Ask(made.Task.Id, question, Asked).Value, made.Task.Id);
    }

    // --- the fact ----------------------------------------------------------------------------------------------------------

    [Fact]
    public void GitHubs_permissions_say_whether_the_user_can_push()
    {
        Assert.False(MergePermissions.ParsePush("""{"admin":false,"maintain":false,"pull":true,"push":false,"triage":false}""").Value);
        Assert.True(MergePermissions.ParsePush("""{"admin":true,"maintain":true,"pull":true,"push":true,"triage":true}""" + "\n").Value);
    }

    // Anything else is unknown, never a guess, and unknown reads as "can merge".
    [Theory]
    [InlineData("""{"admin":false,"pull":true}""")]
    [InlineData("""{"push":"false"}""")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("gh: Not Found (HTTP 404)")]
    [InlineData("")]
    public void Anything_but_a_boolean_push_is_a_failure(string printed) =>
        Assert.True(MergePermissions.ParsePush(printed).IsFailure);

    [Fact]
    public void Each_repository_is_asked_once_and_a_known_one_not_at_all()
    {
        var known = new Dictionary<string, bool> { ["appifysheets/deskbar"] = true };

        var toAsk = MergePermissions.ToAsk([Site18, Deskbar504, Site19],
            link => known.TryGetValue(link.Repository, out var push) ? push : Maybe<bool>.None);

        Assert.Equal([Site18], toAsk);
    }

    // --- rule 1: which questions are not the user's --------------------------------------------------------------------

    [Theory]
    [InlineData("Wait for the owner to merge {0}, or tell them it is there. Nothing else is needed from you.")]
    [InlineData("Waits for the owner's merge of {0}.")]
    [InlineData("Waiting for the merge of {0}")]
    [InlineData("Merge {0}")]
    public void A_merge_only_question_about_an_open_pull_request_the_user_cannot_merge_is_not_theirs(string question) =>
        Assert.True(NotTheUsers(string.Format(question, Linked(Site18))));

    [Fact]
    public void Where_the_user_can_merge_the_question_stays() =>
        Assert.False(NotTheUsers($"Merge {Linked(Deskbar504)}, or leave it for the owner."));

    [Fact]
    public void An_unknown_permission_keeps_the_question() =>
        Assert.False(NotTheUsers(Reported, canMerge: _ => Maybe<bool>.None));

    [Fact]
    public void An_unknown_or_ended_pull_request_keeps_the_question()
    {
        Assert.False(NotTheUsers(Reported, stateOf: _ => Maybe<PullRequestState>.None));
        Assert.False(NotTheUsers(Reported, stateOf: _ => PullRequestState.Merged));
        Assert.False(NotTheUsers(Reported, stateOf: _ => PullRequestState.Closed));
    }

    [Fact]
    public void A_question_mark_keeps_the_question() =>
        Assert.False(NotTheUsers($"Wait for the owner to merge {Linked(Site18)}, or should I ping them?"));

    [Fact]
    public void Answer_buttons_and_a_deploy_hand_over_keep_the_question()
    {
        Assert.False(NotTheUsers(Reported, options: 2));
        Assert.False(NotTheUsers(Reported, deploy: true));
    }

    // Only the task's own recorded pull requests: another task's would leave this one idle and asked again.
    [Fact]
    public void A_pull_request_the_task_does_not_record_keeps_the_question() =>
        Assert.False(NotTheUsers(Reported, own: [Site19]));

    [Fact]
    public void One_of_two_links_in_a_repository_the_user_can_merge_keeps_the_question() =>
        Assert.False(NotTheUsers($"Merge {Linked(Site18)} and {Linked(Deskbar504)}"));

    [Fact]
    public void A_wait_that_names_no_merge_keeps_the_question() =>
        Assert.False(NotTheUsers($"Wait for CI on {Linked(Site18)}, then try the page."));

    // A wait that speaks to the user asks them for something (review finding), so it stays a question. The words after
    // the link do not count: the first case of the theory above ends "Nothing else is needed from you."
    [Theory]
    [InlineData("Wait for your OK to merge {0}")]
    [InlineData("Waiting for you to check the build before the merge of {0}")]
    [InlineData("Waits for you to merge {0}")]
    public void A_wait_that_speaks_to_the_user_keeps_the_question(string question) =>
        Assert.False(NotTheUsers(string.Format(question, Linked(Site18))));

    // "X and merge" asks the user to do X, which needs no merge right, and a "you" or "your" in the opening speaks to them,
    // even after the bare word merge (review finding), so these stay questions too.
    [Theory]
    [InlineData("Review and merge {0}")]
    [InlineData("Check your build and merge {0}")]
    [InlineData("Try the build and merge {0}")]
    [InlineData("Merge your branch first, then {0}")]
    public void An_x_and_merge_or_a_you_in_the_opening_keeps_the_question(string question) =>
        Assert.False(NotTheUsers(string.Format(question, Linked(Site18))));

    [Fact]
    public void The_thread_line_says_why_in_plain_words()
    {
        Assert.Equal($"Not a question for you: GitHub says you cannot merge {Linked(Site18)}. The task waits for its merge.",
            AskedPullRequests.OthersMergeNote([Site18]));
        Assert.Equal($"Not a question for you: GitHub says you cannot merge {Linked(Site18)} and {Linked(Site19)}. The task waits for its merges.",
            AskedPullRequests.OthersMergeNote([Site18, Site19]));
    }

    // --- rule 1 through the watch ------------------------------------------------------------------------------------------

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    sealed class Watch : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public Dictionary<string, Result<PullRequestFacts>> GitHub { get; } = [];
        public TaskService Tasks { get; }
        public PullRequestWatch Watcher { get; }
        public List<WatchNudge> Woken { get; } = [];
        readonly IDisposable wakes;

        public Watch(TaskBoard board)
        {
            Clock.AdvanceTo(Asked.AddMinutes(1).UtcTicks);
            Tasks = new TaskService(new MemoryStore { Stored = board }, () => Clock.Now);
            Tasks.Load();
            wakes = Tasks.WatchNudges.Subscribe(Woken.Add);
            Watcher = new PullRequestWatch(Tasks, link =>
                System.Threading.Tasks.Task.FromResult(GitHub.TryGetValue(link.Key, out var answer) ? answer : Result.Failure<PullRequestFacts>("unknown")),
                Clock, System.Reactive.Concurrency.Scheduler.Immediate);
        }

        public TaskItem Task => Tasks.Board.Tasks.Single();

        public void Dispose()
        {
            Watcher.Dispose();
            wakes.Dispose();
        }
    }

    [Fact]
    public void The_watch_takes_the_question_back_without_waking_the_session()
    {
        var (board, _) = Task(Reported, Site18);
        using var watch = new Watch(board);
        watch.Tasks.Permitted(Site18, false);
        watch.GitHub[Site18.Key] = Open;

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Task;
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Equal(Assignee.Claude, task.Assignee);
        Assert.True(task.Question.HasNoValue);
        Assert.Equal(AskedPullRequests.OthersMergeNote([Site18]), task.Comments.Last().Markdown);
        Assert.Equal([Site18.Key], task.PullRequests.Select(p => p.Key));
        Assert.Empty(watch.Woken);

        // Claude's, idle, its own pull request open: the existing rules draw it as waiting for a merge, not as a question.
        Assert.Equal(InboxMark.WaitsForMerge, InboxTabs.MarkOf(task, _ => false, busy: _ => false,
            waitsForMerge: t => InboxTabs.HasOpenPullRequest(t, _ => PullRequestState.Open)));
    }

    // A question that was set aside by the user's reply and came back (`task ask --again`, or Deskbar's own restore) has lost
    // its answer buttons, so Deskbar cannot know it was not a choice: it is never taken back. The same question asked fresh is.
    [Fact]
    public void A_question_that_was_set_aside_and_came_back_is_not_taken_back()
    {
        var (board, id) = Task(Reported, Site18);
        var facts = new Dictionary<string, PullRequestFacts> { [Site18.Key] = Open };
        Assert.Single(AskedPullRequests.OthersMerge(board, facts, SiteIsNotMine));

        var back = board.SetQuestionAside(id, Reported, "note", Asked.AddMinutes(1), Guid.NewGuid())
            .RestoreQuestion(id, Asked.AddMinutes(2));

        Assert.Equal(TaskStatus.WaitingOnYou, back.Tasks.Single().Status);
        Assert.Equal(Reported, back.Tasks.Single().Question.Value);
        Assert.Empty(AskedPullRequests.OthersMerge(back, facts, SiteIsNotMine));
    }

    [Fact]
    public void Where_the_user_can_merge_or_nothing_is_known_the_question_waits()
    {
        var (board, _) = Task($"Merge {Linked(Deskbar504)}", Deskbar504);
        using var can = new Watch(board);
        can.Tasks.Permitted(Deskbar504, true);
        can.GitHub[Deskbar504.Key] = Open;
        using var unknown = new Watch(Task(Reported, Site18).Board);
        unknown.GitHub[Site18.Key] = Open;

        can.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        unknown.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal(TaskStatus.WaitingOnYou, can.Task.Status);
        Assert.Equal(TaskStatus.WaitingOnYou, unknown.Task.Status);
    }

    // A merge still settles its question the way it always did: recorded, told, the session woken.
    [Fact]
    public void A_merged_pull_request_is_settled_as_a_merge()
    {
        var (board, _) = Task($"Merge {Linked(Site18)}", Site18);
        using var watch = new Watch(board);
        watch.Tasks.Permitted(Site18, false);
        watch.GitHub[Site18.Key] = new PullRequestFacts(PullRequestState.Merged, Asked.AddMinutes(1));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal(TaskStatus.InProgress, watch.Task.Status);
        Assert.StartsWith("Question settled:", watch.Task.Comments.Last().Markdown);
        Assert.Contains("merged", Assert.Single(watch.Woken).Text);
    }

    // --- rule 2: the stall rule leaves it alone ----------------------------------------------------------------------------

    static readonly ImmutableDictionary<Guid, DateTimeOffset> NoneBusy = ImmutableDictionary<Guid, DateTimeOffset>.Empty;
    static readonly IReadOnlySet<string> Nobody = new HashSet<string>();

    [Fact]
    public void A_task_waiting_for_a_merge_the_user_cannot_make_is_neither_asked_nor_handed_back()
    {
        var (board, id) = Task(null, Site18);
        var waits = new HashSet<Guid> { id };

        var quiet = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, Asked.AddMinutes(30), othersMerge: waits);
        Assert.Empty(quiet.Nudge);
        Assert.Same(board, quiet.Board);

        // An ask that stood before is not turned into a hand-back either.
        var asked = StalledTasks.Step(board, Nobody, Nobody, NoneBusy, Asked.AddMinutes(30));
        Assert.Equal([id], asked.Nudge);
        var later = StalledTasks.Step(asked.Board, Nobody, Nobody, asked.LastBusy, Asked.AddMinutes(30) + StalledTasks.Answer, asked.Nudged,
            othersMerge: waits);
        Assert.Empty(later.HandedBack);
        Assert.Equal(Assignee.Claude, later.Board.Tasks.Single().Assignee);
    }

    static readonly RunningBuild Build = new("AppifySheets", "Deskbar", "2.6.23", "0123456789abcdef0123456789abcdef01234567");

    // TaskService works the set out from the watches' answers: only an open pull request in a repository the user is known
    // not to be able to merge in leaves the task alone; merged, unknown or can-merge are asked as today.
    [Theory]
    [InlineData(PullRequestState.Open, false, false)]
    [InlineData(PullRequestState.Merged, false, true)]
    [InlineData(PullRequestState.Closed, false, true)]
    [InlineData(PullRequestState.Open, true, true)]
    [InlineData(PullRequestState.Open, null, true)]
    [InlineData(null, false, true)]
    public void The_service_asks_a_quiet_task_unless_it_waits_for_a_merge_the_user_cannot_make(PullRequestState? state, bool? push, bool asked)
    {
        var (board, id) = Task(null, Site18);
        var clock = Asked.AddMinutes(30);
        var tasks = new TaskService(new MemoryStore { Stored = board }, () => clock);
        tasks.Load();
        if (state is { } known)
            tasks.Arrived(Build, new Dictionary<string, PullRequestArrival> { [Site18.Key] = new(known, false) });
        if (push is { } permitted) tasks.Permitted(Site18, permitted);
        var nudged = new List<Guid>();
        using var _ = tasks.StalledNudges.Subscribe(nudged.Add);

        tasks.Stalled(Nobody, Nobody);

        Assert.Equal(asked ? new[] { id } : [], nudged);
    }

    // --- the fact through RunningChangeWatch -------------------------------------------------------------------------------

    sealed class ChangeWatch : IDisposable
    {
        public TestScheduler Clock { get; } = new();
        public Dictionary<string, Result<bool>> Permissions { get; } = [];
        public List<string> Asked { get; } = [];
        public List<string> Looked { get; } = [];
        public List<string> Traced { get; } = [];
        public TaskService Tasks { get; }
        public RunningChangeWatch Watcher { get; }

        public ChangeWatch(TaskBoard board)
        {
            Clock.AdvanceTo(OthersMergeTests.Asked.AddMinutes(1).UtcTicks);
            Tasks = new TaskService(new MemoryStore { Stored = board }, () => Clock.Now);
            Tasks.Load();
            Watcher = new RunningChangeWatch(Tasks, Build, (link, _) =>
                {
                    Looked.Add(link.Key);
                    return System.Threading.Tasks.Task.FromResult(Result.Success(new PullRequestArrival(PullRequestState.Open, false)));
                }, Clock, System.Reactive.Concurrency.Scheduler.Immediate, Traced.Add,
                canPush: link =>
                {
                    Asked.Add(link.Repository);
                    return System.Threading.Tasks.Task.FromResult(Permissions.TryGetValue(link.Repository, out var answer) ? answer : Result.Failure<bool>("offline"));
                });
        }

        public void Dispose() => Watcher.Dispose();
    }

    [Fact]
    public void The_watch_asks_each_repository_once_per_run()
    {
        var (board, _) = Task(null, Site18, Site19, Deskbar504);
        using var watch = new ChangeWatch(board);
        watch.Permissions["example/site"] = false;
        watch.Permissions["appifysheets/deskbar"] = true;

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks * 5);

        Assert.Equal(["example/site", "appifysheets/deskbar"], watch.Asked);
        Assert.Equal(Maybe.From(false), watch.Tasks.CanMerge(Site19));
        Assert.Equal(Maybe.From(true), watch.Tasks.CanMerge(Deskbar504));
        // The open pull requests are still asked every minute, as before.
        Assert.Equal(6, watch.Looked.Count(key => key == Site18.Key));
    }

    // A failed look is asked again at the watch's own pace, then waits out the backoff; it never piles calls up.
    [Fact]
    public void A_failed_permission_look_is_retried_at_the_watchs_pace_then_backs_off()
    {
        var (board, _) = Task(null, Site18);
        using var watch = new ChangeWatch(board);

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks * 5);

        Assert.Equal(RunningChangeWatch.FailuresBeforeBackoff, watch.Asked.Count);
        Assert.True(watch.Tasks.CanMerge(Site18).HasNoValue);
        Assert.Single(watch.Traced, line => line.Contains("permissions of example/site"));

        watch.Permissions["example/site"] = false;
        watch.Clock.AdvanceBy(RunningChangeWatch.FailureBackoff.Ticks);
        Assert.Equal(Maybe.From(false), watch.Tasks.CanMerge(Site18));
    }

    [Fact]
    public void Without_a_pull_request_nothing_is_asked()
    {
        var (board, _) = Task(null);
        using var watch = new ChangeWatch(board);

        watch.Clock.AdvanceBy(RunningChangeWatch.Poll.Ticks * 3);

        Assert.Empty(watch.Asked);
    }

    // The report's case: the session asks seconds after `gh pr create`. The pull requests the hook records together are
    // looked at at once, in one look, so the facts are known before the ask, not a minute later.
    [Fact]
    public void Pull_requests_just_recorded_are_looked_at_at_once_in_one_look()
    {
        var (board, id) = Task(null);
        using var watch = new ChangeWatch(board);
        watch.Permissions["example/site"] = false;
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Empty(watch.Looked);

        Assert.True(watch.Tasks.AddPullRequest(id, Site18).IsSuccess);
        Assert.True(watch.Tasks.AddPullRequest(id, Site19).IsSuccess);
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal([Site18.Key, Site19.Key], watch.Looked);
        Assert.Equal(["example/site"], watch.Asked);
        Assert.Equal(Maybe.From(PullRequestState.Open), watch.Tasks.StateOf(Site18));
        Assert.Equal(Maybe.From(false), watch.Tasks.CanMerge(Site18));

        // Recorded again, nothing new: no look until the next minute.
        Assert.True(watch.Tasks.AddPullRequest(id, Site18).IsSuccess);
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Equal(2, watch.Looked.Count);
    }

    // --- the words a session reads -----------------------------------------------------------------------------------------

    [Fact]
    public void A_session_hears_at_its_pull_request_that_a_merge_not_the_users_is_not_asked() =>
        Assert.Contains("then say what it waits on in your status line and end your turn; Deskbar shows the task as waiting for merge and wakes you when it merges.",
            SessionBriefing.Opened([Site18], []));

    // Deskbar task 14257f63: a pull request reaches the merger's board only assigned to them with `claude`, so the session
    // is told to hand it over and where to find the merger, in any repository, with no CLAUDE.md naming them; only inside
    // the not-the-user's-merge condition, so a repository the user merges never has their own pull request assigned to them.
    [Fact]
    public void A_session_hears_at_its_pull_request_to_hand_it_to_whoever_merges() =>
        Assert.Contains("If the merge is not the user's to make (someone else merges pull requests here), do not ask them for it: once it is out of draft, hand it to whoever merges so it reaches their Deskbar, gh pr edit <n> --add-assignee <login> --add-label claude (gh label create claude first",
            SessionBriefing.Opened([Site18], []));

    [Fact]
    public void The_stalled_nudge_names_a_merge_not_the_users_among_the_other_waits() =>
        Assert.Contains("a merge that is not the user's to make", SessionBriefing.StalledNudge(Task(null, Site18).Board.Tasks.Single()));
}
