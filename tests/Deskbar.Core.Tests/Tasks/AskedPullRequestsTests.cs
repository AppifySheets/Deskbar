using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Microsoft.Reactive.Testing;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A merged pull request settles the question that asked for the merge (task b7f987b4; AskedPullRequests holds the rule,
// PullRequestWatch the look every half minute, TaskBoard.SettleQuestion the change). GitHub is a fake here: a dictionary
// the test fills, so no test runs gh.
public sealed class AskedPullRequestsTests
{
    static readonly DateTimeOffset Asked = new(2026, 11, 25, 7, 0, 0, TimeSpan.Zero);

    const string Url504 = "https://github.com/AppifySheets/Deskbar/pull/504";
    const string Url505 = "https://github.com/AppifySheets/Deskbar/pull/505";
    const string Key504 = "appifysheets/deskbar#504";
    const string Key505 = "appifysheets/deskbar#505";

    static readonly PullRequestFacts Open = new(PullRequestState.Open, Maybe<DateTimeOffset>.None);

    static PullRequestFacts Merged(DateTimeOffset at) => new(PullRequestState.Merged, at);

    static PullRequestFacts ClosedAt(DateTimeOffset at) => new(PullRequestState.Closed, at);

    static TaskSession Session(string id) => new(id, @"C:\repos\TaskSpaces", Asked.AddHours(-1), Maybe<DateTimeOffset>.None);

    // A board with one Claude task whose session asked `question` at Asked.
    static (TaskBoard Board, Guid Id) Waiting(string question)
    {
        var made = TaskBoard.Empty.Create("Floating bar over panel", Maybe<Guid>.None, Session("s1"), Asked.AddHours(-1), Guid.NewGuid()).Value;
        return (made.Board.Ask(made.Task.Id, question, Asked).Value, made.Task.Id);
    }

    // --- the links in a question ---------------------------------------------------------------------------------------

    [Fact]
    public void A_markdown_link_to_a_pull_request_is_read()
    {
        var links = AskedPullRequests.In($"Merge [Deskbar #504]({Url504}): CI is green");

        var link = Assert.Single(links);
        Assert.Equal(("AppifySheets", "Deskbar", 504), (link.Owner, link.Repo, link.Number));
        Assert.Equal(Url504, link.Url);
        Assert.Equal("Deskbar PR #504", link.Label);
    }

    [Fact]
    public void Two_spellings_of_one_pull_request_are_one_and_a_trailing_path_is_ignored()
    {
        var links = AskedPullRequests.In($"Merge {Url504}/files, see https://GITHUB.com/appifysheets/deskbar/pull/504#issuecomment-1 and [#505]({Url505})");

        Assert.Equal([Key504, Key505], links.Select(l => l.Key));
    }

    [Fact]
    public void A_bare_number_and_an_issue_link_are_not_pull_requests()
    {
        Assert.Empty(AskedPullRequests.In("Merge #504, it fixes https://github.com/AppifySheets/Deskbar/issues/12"));
        Assert.Empty(AskedPullRequests.In(null));
    }

    [Fact]
    public void Only_waiting_tasks_with_a_linked_pull_request_are_watched()
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        var plain = board.Create("Other", Maybe<Guid>.None, Session("s2"), Asked, Guid.NewGuid()).Value;
        var noLink = plain.Board.Ask(plain.Task.Id, "Option A or B?", Asked).Value;

        var watched = AskedPullRequests.Watched(noLink);

        Assert.Equal(id, Assert.Single(watched).Task.Id);
    }

    // --- another task's pull request, only mentioned (task 41201c83) -----------------------------------------------------

    // A board where the task "Other work" records #504 as its own pull request, and a second task waits on `question`.
    static (TaskBoard Board, Guid Id) WaitingBesideOwnerOf504(string question, params string[] options)
    {
        var owner = TaskBoard.Empty.Create("Other work", Maybe<Guid>.None, Session("s0"), Asked.AddHours(-2), Guid.NewGuid()).Value;
        var withPr = owner.Board.AddPullRequest(owner.Task.Id, AskedPullRequests.In(Url504).Single(), Asked.AddHours(-2)).Value;
        var made = withPr.Create("Watch question", Maybe<Guid>.None, Session("s1"), Asked.AddHours(-1), Guid.NewGuid()).Value;
        return (made.Board.Ask(made.Task.Id, question, Asked, default, options).Value, made.Task.Id);
    }

    // Seen on 2026-11-30: a session asked "Decide whether rebase nudges should skip the usage pace ... For [Deskbar #814]
    // the trace shows ...". #814 was another task's pull request, and when it merged three minutes later Deskbar settled the
    // decision, which nobody had made. A decision that only mentions another task's pull request is not watched at all.
    [Fact]
    public void A_decision_that_only_mentions_another_tasks_pull_request_is_not_settled_by_its_merge()
    {
        var (board, id) = WaitingBesideOwnerOf504($"Decide whether nudges skip the pace. For [Deskbar #504]({Url504}) the trace shows a hold.", "Do it", "Leave it");
        var merged = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(3)) };

        Assert.DoesNotContain(AskedPullRequests.Watched(board), x => x.Task.Id == id);
        Assert.Empty(AskedPullRequests.Settlements(board, merged, Asked.AddMinutes(4)));
    }

    // "Merge [#504] so I can rebase" asks for the other task's merge and nothing else, so that merge still settles it (the
    // case TaskService.SettleQuestion's OthersOwn was written for).
    [Fact]
    public void A_merge_only_question_on_another_tasks_pull_request_is_still_settled_by_its_merge()
    {
        var (board, id) = WaitingBesideOwnerOf504($"Merge [Deskbar #504]({Url504}) so I can rebase mine on it");
        var merged = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(3)) };

        Assert.Equal(id, Assert.Single(AskedPullRequests.Settlements(board, merged, Asked.AddMinutes(4))).TaskId);
    }

    // A question about the task's own pull request that also mentions another task's: only its own counts, so the other's
    // merge settles nothing and its own merge settles it even while the other's is still open.
    [Fact]
    public void Only_the_tasks_own_pull_request_counts_when_a_question_also_mentions_another_tasks()
    {
        var (asked, id) = WaitingBesideOwnerOf504($"Try [Deskbar #505]({Url505}) live before it merges; it builds on [Deskbar #504]({Url504})");
        var board = asked.AddPullRequest(id, AskedPullRequests.In(Url505).Single(), Asked).Value;
        var theirsMerged = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(3)), [Key505] = Open };
        var mineMerged = new Dictionary<string, PullRequestFacts> { [Key504] = Open, [Key505] = Merged(Asked.AddMinutes(3)) };

        Assert.Equal([Key505], Assert.Single(AskedPullRequests.Watched(board), x => x.Task.Id == id).Links.Select(l => l.Key));
        Assert.Empty(AskedPullRequests.Settlements(board, theirsMerged, Asked.AddMinutes(4)));
        Assert.Equal([Key505], Assert.Single(AskedPullRequests.Settlements(board, mineMerged, Asked.AddMinutes(4))).Ended.Select(e => e.Link.Key));
    }

    // A pull request both tasks record is this task's own as well, so it still counts.
    [Fact]
    public void A_pull_request_this_task_records_too_is_its_own()
    {
        var (board, id) = WaitingBesideOwnerOf504($"Try [Deskbar #504]({Url504}) live once it lands");
        var shared = board.AddPullRequest(id, AskedPullRequests.In(Url504).Single(), Asked).Value;
        var merged = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(3)) };

        Assert.Equal(id, Assert.Single(AskedPullRequests.Settlements(shared, merged, Asked.AddMinutes(4))).TaskId);
    }

    // --- a link no task records, and a question that asks for decisions (Deskbar-reports #28, #53, #55) ---------------

    // A board with one task waiting on `question`, which records `own` as its pull requests.
    static (TaskBoard Board, Guid Id) WaitingWithOwn(string question, string[] options, params string[] own)
    {
        var (board, id) = Waiting("placeholder");
        var recorded = own.Aggregate(board, (b, url) => b.AddPullRequest(id, AskedPullRequests.In(url).Single(), Asked.AddMinutes(-30)).Value);
        return (recorded.Ask(id, question, Asked, default, options).Value, id);
    }

    // Report #53: a design question quoted a colleague's pull request, which no task recorded, as background. Its merge
    // settled the question, though nobody had answered it.
    [Fact]
    public void A_question_that_only_quotes_a_pull_request_no_task_records_is_not_settled_by_its_merge()
    {
        var (board, id) = WaitingWithOwn($"Tell me whether she runs Deskbar. [Deskbar #504]({Url504}) has no comments yet. What's your question for her session?", []);
        var merged = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(30)) };

        Assert.DoesNotContain(AskedPullRequests.Watched(board), x => x.Task.Id == id);
        Assert.Empty(AskedPullRequests.Settlements(board, merged, Asked.AddMinutes(31)));
    }

    // Report #55: a three-way choice written as lines, with no "?" and no buttons, linked a rules pull request only to name
    // the rule it cited. A link the task does not record counts only in a question that only asks for its merge.
    [Fact]
    public void A_choice_linking_a_pull_request_the_task_does_not_record_is_not_settled_by_its_merge()
    {
        var (board, id) = WaitingWithOwn($"Choose what happens to the lab values.\n\nHold: leave both unfiled.\nFile the 23 now.\n\nThe labs were named by rule [R-values-0001]({Url504}).", []);
        var merged = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(30)) };

        Assert.Empty(AskedPullRequests.Settlements(board, merged, Asked.AddMinutes(31)));
    }

    // Report #28: "Merge #505 once CI is green ... Three more need you ... Yes or no?". #505 is the task's own, but its merge
    // makes none of the decisions, so the question waits; the minute poll wakes the session on the merge.
    [Fact]
    public void A_question_that_also_asks_for_decisions_is_not_settled_by_its_own_pull_request()
    {
        var (withQuestionMark, a) = WaitingWithOwn($"Merge [Deskbar #505]({Url505}) once CI is green. Three more need you: build the window close, yes or no?", [], Url505);
        var (withButtons, b) = WaitingWithOwn($"Decide A or B for [Deskbar #505]({Url505}) once it lands", ["A", "B"], Url505);
        var merged = new Dictionary<string, PullRequestFacts> { [Key505] = Merged(Asked.AddMinutes(3)) };

        Assert.Empty(AskedPullRequests.Settlements(withQuestionMark, merged, Asked.AddMinutes(4)));
        Assert.Empty(AskedPullRequests.Settlements(withButtons, merged, Asked.AddMinutes(4)));
    }

    // What still settles: a question about the task's own pull request that asks no decision, and a merge-only question on
    // a pull request nobody records.
    [Fact]
    public void The_tasks_own_pull_request_and_a_plain_merge_ask_still_settle()
    {
        var (own, a) = WaitingWithOwn($"Try [Deskbar #505]({Url505}) live once it lands", [], Url505);
        var (mergeAsk, b) = WaitingWithOwn($"Merge [Deskbar #504]({Url504}), CI is green", []);
        var merged = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(3)), [Key505] = Merged(Asked.AddMinutes(3)) };

        Assert.Equal(a, Assert.Single(AskedPullRequests.Settlements(own, merged, Asked.AddMinutes(4))).TaskId);
        Assert.Equal(b, Assert.Single(AskedPullRequests.Settlements(mergeAsk, merged, Asked.AddMinutes(4))).TaskId);
    }

    // --- when a question is settled ------------------------------------------------------------------------------------

    [Fact]
    public void A_pull_request_merged_after_the_ask_settles_it()
    {
        var links = AskedPullRequests.In(Url504);

        Assert.True(AskedPullRequests.Settles(links, new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(5)) }, Asked));
    }

    [Fact]
    public void An_open_pull_request_does_not_settle_it()
    {
        var links = AskedPullRequests.In(Url504);

        Assert.False(AskedPullRequests.Settles(links, new Dictionary<string, PullRequestFacts> { [Key504] = Open }, Asked));
    }

    // A question that only mentions a pull request already merged ("now that #500 is in, A or B?") is still for Petre.
    [Fact]
    public void A_pull_request_merged_before_the_ask_does_not_settle_it()
    {
        var links = AskedPullRequests.In(Url504);

        Assert.False(AskedPullRequests.Settles(links, new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(-5)) }, Asked));
    }

    // Task b7b41050: a session asked "Merge [Deskbar #912]" three minutes after the user had merged it. A question that only
    // asks for a merge has nothing left to ask once nothing it links is open, whenever the merge happened.
    [Fact]
    public void A_merge_only_question_settles_on_a_merge_from_before_the_ask()
    {
        var links = AskedPullRequests.In(Url504);
        var mergedBefore = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(-3)) };

        Assert.True(AskedPullRequests.Settles(links, mergedBefore, Asked, asksMerge: true));
        Assert.False(AskedPullRequests.Settles(links, new Dictionary<string, PullRequestFacts> { [Key504] = Open }, Asked, asksMerge: true));
        Assert.False(AskedPullRequests.Settles(links, new Dictionary<string, PullRequestFacts>(), Asked, asksMerge: true));
    }

    // Review finding: links all closed WITHOUT a merge before the ask settle nothing, or the question would vanish with
    // nobody told (Ended would be empty).
    [Fact]
    public void A_merge_only_question_does_not_settle_on_old_closes_alone()
    {
        var links = AskedPullRequests.In($"Merge {Url505}, which replaces {Url504}");
        var closed = new Dictionary<string, PullRequestFacts> { [Key504] = ClosedAt(Asked.AddDays(-1)), [Key505] = ClosedAt(Asked.AddMinutes(-2)) };

        Assert.False(AskedPullRequests.Settles(links, closed, Asked, asksMerge: true));
    }

    // Review finding: when a link ended after the ask, a merge from before it is only mentioned, not this task's work.
    [Fact]
    public void A_merge_after_the_ask_leaves_an_earlier_merge_out()
    {
        var links = AskedPullRequests.In($"Merge {Url505}, stacked on {Url504}, merged yesterday");
        var facts = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddDays(-1)), [Key505] = Merged(Asked.AddMinutes(4)) };

        Assert.Equal([Key505], AskedPullRequests.Ended(links, facts, Asked, asksMerge: true).Select(l => l.Key));
    }

    [Fact]
    public void Every_linked_pull_request_must_be_done_and_one_of_them_after_the_ask()
    {
        var links = AskedPullRequests.In($"Merge {Url505}, which replaces {Url504}");
        var oldClosed = ClosedAt(Asked.AddDays(-1));

        Assert.False(AskedPullRequests.Settles(links, new Dictionary<string, PullRequestFacts> { [Key504] = oldClosed, [Key505] = Open }, Asked));
        Assert.True(AskedPullRequests.Settles(links, new Dictionary<string, PullRequestFacts> { [Key504] = oldClosed, [Key505] = Merged(Asked.AddMinutes(1)) }, Asked));
    }

    // gh missing, offline or without access: unknown is never read as closed.
    [Fact]
    public void A_pull_request_GitHub_could_not_tell_about_settles_nothing()
    {
        var links = AskedPullRequests.In($"{Url504} {Url505}");

        Assert.False(AskedPullRequests.Settles(links, new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(1)) }, Asked));
    }

    [Fact]
    public void The_note_says_what_happened_to_each_pull_request()
    {
        var links = AskedPullRequests.In($"{Url504} {Url505}");
        var facts = new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked), [Key505] = ClosedAt(Asked) };

        var note = AskedPullRequests.Note(links, facts);

        Assert.Equal($"Question settled: [Deskbar PR #504]({Url504}) was merged and "
            + $"[Deskbar PR #505]({Url505}) was closed without merging.", note);
    }

    // --- what gh prints (measured 2026-11-25) --------------------------------------------------------------------------

    [Fact]
    public void Gh_output_is_read()
    {
        var merged = AskedPullRequests.Parse("""{"closedAt":"2026-11-25T07:06:18Z","state":"MERGED"}""").Value;
        var open = AskedPullRequests.Parse("""{"closedAt":null,"state":"OPEN"}""").Value;

        Assert.Equal(new PullRequestFacts(PullRequestState.Merged, new DateTimeOffset(2026, 11, 25, 7, 6, 18, TimeSpan.Zero)), merged);
        Assert.Equal(Open, open);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"closedAt":null}""")]
    [InlineData("""{"state":"DRAFTY"}""")]
    [InlineData("[]")]
    public void Anything_else_gh_prints_is_a_failure(string output) =>
        Assert.True(AskedPullRequests.Parse(output).IsFailure);

    // --- the board's change ---------------------------------------------------------------------------------------------

    [Fact]
    public void Settling_takes_the_task_off_Petre_and_writes_why()
    {
        var question = $"Merge [Deskbar #504]({Url504})";
        var (board, id) = Waiting(question);
        board = board.Comment(id, "s1", "CI is green, details in the PR", Asked.AddMinutes(1), Guid.NewGuid()).Value;
        var at = Asked.AddMinutes(10);

        var settled = board.SettleQuestion(id, question, "Deskbar settled the question at 07:10.", at, Guid.NewGuid());

        var task = settled.Tasks.Single(t => t.Id == id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.True(task.Question.HasNoValue);
        Assert.True(task.Assignee.IsClaude);
        Assert.Equal(at, task.Comments[0].Settled);
        Assert.True(task.Comments[1].ByDeskbar);
        Assert.Equal("Deskbar settled the question at 07:10.", task.Comments[1].Markdown);
        // The session's own `task answered`, coming later, finds nothing to do.
        Assert.Same(settled, settled.Answered("s1", at.AddMinutes(1)));
    }

    // The session asked again while GitHub was being asked: the new question is not the one that was read.
    [Fact]
    public void A_question_asked_since_it_was_read_is_left_alone()
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        var askedAgain = board.Ask(id, "Option A or B?", Asked.AddMinutes(1)).Value;

        Assert.Same(askedAgain, askedAgain.SettleQuestion(id, $"Merge [Deskbar #504]({Url504})", "note", Asked.AddMinutes(2), Guid.NewGuid()));
    }

    [Fact]
    public void A_task_no_longer_waiting_is_left_alone()
    {
        var question = $"Merge [Deskbar #504]({Url504})";
        var (board, id) = Waiting(question);
        var answered = board.Answered("s1", Asked.AddMinutes(1));

        Assert.Same(answered, answered.SettleQuestion(id, question, "note", Asked.AddMinutes(2), Guid.NewGuid()));
    }

    // --- the watch -------------------------------------------------------------------------------------------------------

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
        public List<string> Looked { get; } = [];
        public TaskService Tasks { get; }
        public PullRequestWatch Watcher { get; }

        public Watch(TaskBoard board)
        {
            Clock.AdvanceTo(Asked.AddMinutes(1).UtcTicks);
            Tasks = new TaskService(new MemoryStore { Stored = board }, () => Clock.Now);
            Tasks.Load();
            Watcher = new PullRequestWatch(Tasks, link =>
            {
                Looked.Add(link.Key);
                return Task.FromResult(GitHub.TryGetValue(link.Key, out var answer) ? answer : Result.Failure<PullRequestFacts>("unknown"));
            }, Clock, System.Reactive.Concurrency.Scheduler.Immediate);
        }

        public void Dispose() => Watcher.Dispose();
    }

    [Fact]
    public void The_watch_settles_a_question_once_its_pull_request_merges()
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        using var watch = new Watch(board);
        watch.GitHub[Key504] = Open;

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        Assert.Equal(TaskStatus.WaitingOnYou, watch.Tasks.Board.Tasks.Single().Status);
        Assert.Equal([Key504], watch.Looked);

        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));
        watch.Clock.AdvanceBy(PullRequestWatch.Poll.Ticks);

        var task = watch.Tasks.Board.Tasks.Single(t => t.Id == id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Contains("[Deskbar PR #504]", task.Comments.Last().Markdown);
    }

    // --- a settled question wakes its session (task ede8dbe8) -------------------------------------------------------------

    // The colleague's case: the question linked a pull request that was not recorded on the task, so the minute poll never
    // watched it. Settling must tell the session, or the session sits idle with its deploy check undone. It does not
    // record the pull request (Deskbar-reports #217): it says how to, since only the session knows whose work it is.
    [Fact]
    public void A_merge_that_settles_a_question_wakes_the_session_and_says_how_to_record_the_pull_request()
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        using var watch = new Watch(board);
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Tasks.Board.Tasks.Single(t => t.Id == id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Empty(task.PullRequests);
        Assert.Empty(task.Issues);
        var nudge = Assert.Single(heard);
        Assert.Contains("No task records Deskbar PR #504.", nudge.Text);
        Assert.Contains("task pr <url>", nudge.Text);
        Assert.Equal(id, nudge.TaskId);
        Assert.Contains("Deskbar PR #504", nudge.Text);
        Assert.Contains("merged", nudge.Text);

        // The next look finds no waiting question: nothing more is said.
        watch.Clock.AdvanceBy(PullRequestWatch.Poll.Ticks);
        Assert.Single(heard);
    }

    // Deskbar-reports #217: a reminder task listed the open pull requests of other sessions, one of them its own here, and
    // took every one no task recorded as its own once they merged. It keeps what it had, watches no new thread as an
    // author, and is told only about the unrecorded one that it may not be its work.
    [Fact]
    public void Listed_pull_requests_are_not_taken_as_the_tasks_own_when_they_merge()
    {
        var (board, id) = WaitingWithOwn($"Merge these pull requests:\n\n- [Deskbar #504]({Url504})\n- [Deskbar #505]({Url505})", [], Url505);
        using var watch = new Watch(board);
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));
        watch.GitHub[Key505] = Merged(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Tasks.Board.Tasks.Single(t => t.Id == id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Equal([Key505], task.PullRequests.Select(p => p.Key));
        Assert.DoesNotContain(task.Issues, i => i.Link.Key == Key504);
        Assert.Contains("No task records Deskbar PR #504.", Assert.Single(heard).Text);
    }

    // Another task's DEPLOY pull request is that task's work too, so this session is not invited to take it.
    [Fact]
    public void Another_tasks_deploy_pull_request_is_not_called_unrecorded()
    {
        var (asked, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        var owner = asked.Create("Deploys 504", Maybe<Guid>.None, Session("s2"), Asked.AddHours(-1), Guid.NewGuid()).Value;
        var board = owner.Board.AddDeployPullRequest(owner.Task.Id, AskedPullRequests.In(Url504).Single(), Asked).Value;
        using var watch = new Watch(board);
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var nudge = Assert.Single(heard, n => n.TaskId == id);
        Assert.DoesNotContain("No task records", nudge.Text);
        Assert.Contains("another task's work", nudge.Text);
    }

    // The session registers the pull request the wake named, as its own work or as its deploy: it heard of the merge
    // already, so no later look may tell it again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_merge_told_by_the_settlement_and_then_registered_is_remembered_as_told(bool deploy)
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        using var watch = new Watch(board);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));
        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
        var link = AskedPullRequests.In(Url504).Single();

        Assert.True((deploy ? watch.Tasks.AddDeployPullRequest(id, link) : watch.Tasks.AddPullRequest(id, link)).IsSuccess);

        var task = watch.Tasks.Board.Tasks.Single(t => t.Id == id);
        Assert.Equal(deploy ? [Key504] : [], task.DeployPullRequestsEnded);
        Assert.Equal(PullRequestState.Merged, watch.Tasks.Watch.Seen[Key504]);
    }

    // Task b7b41050, end to end: the merge came before the ask, so the question is settled on the first look and the
    // session hears it is merged.
    [Fact]
    public void A_merge_asked_for_after_it_happened_settles_and_wakes()
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504}) (CI green). The section moved.");
        using var watch = new Watch(board);
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(-3));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Tasks.Board.Tasks.Single(t => t.Id == id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Empty(task.PullRequests);
        Assert.Contains("Deskbar PR #504", Assert.Single(heard).Text);
    }

    // The fallback is for merge-only questions: one that opens with merge but also asks something ("?") still waits.
    [Fact]
    public void A_merge_question_that_asks_something_else_still_waits()
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504}), or should I close it?");
        using var watch = new Watch(board);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(-3));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal(TaskStatus.WaitingOnYou, watch.Tasks.Board.Tasks.Single(t => t.Id == id).Status);
    }

    // A deploy hand-over asks for more than the merge (the redeploy after it), so a merge from before the ask settles nothing.
    [Fact]
    public void A_deploy_hand_over_keeps_the_timing_rule()
    {
        var made = TaskBoard.Empty.Create("Floating bar over panel", Maybe<Guid>.None, Session("s1"), Asked.AddHours(-1), Guid.NewGuid()).Value;
        var board = made.Board.Ask(made.Task.Id, $"Merge [Deskbar #504]({Url504}) and redeploy", Asked, deploy: true).Value;
        using var watch = new Watch(board);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(-3));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal(TaskStatus.WaitingOnYou, watch.Tasks.Board.Tasks.Single(t => t.Id == made.Task.Id).Status);
    }

    // A merge-only question that also links a pull request closed without a merge long before the ask ("Merge #505, which
    // replaces #504"): settled once #505 is in, and only #505 is told; #504 was history when it was asked.
    [Fact]
    public void An_old_close_in_a_merge_only_question_is_not_told()
    {
        var (board, id) = Waiting($"Merge [Deskbar #505]({Url505}), which replaces [Deskbar #504]({Url504})");
        using var watch = new Watch(board);
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = ClosedAt(Asked.AddDays(-1));
        watch.GitHub[Key505] = Merged(Asked.AddMinutes(-3));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        var task = watch.Tasks.Board.Tasks.Single(t => t.Id == id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.DoesNotContain("#504", Assert.Single(heard).Text);
    }

    // A pull request closed without a merge also settles the question and is told, but is not recorded: it never ran
    // anywhere, so it must not count for a deploy.
    [Fact]
    public void A_close_without_a_merge_wakes_the_session_but_records_nothing()
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        using var watch = new Watch(board);
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = ClosedAt(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Empty(watch.Tasks.Board.Tasks.Single(t => t.Id == id).PullRequests);
        Assert.Contains("closed without merging", Assert.Single(heard).Text);
    }

    // When the minute poll already watches the pull request (recorded on the task, last seen open, polled recently), it
    // tells the merge itself, so the settlement does not tell it a second time.
    [Fact]
    public void A_merge_the_minute_poll_covers_is_not_told_twice()
    {
        var (asked, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        var board = asked.AddPullRequest(id, AskedPullRequests.In(Url504).Single(), Asked).Value;
        using var watch = new Watch(board);
        watch.Tasks.Watched(new RepoWatchStep(RepoWatchState.Empty with
        {
            Seen = new Dictionary<string, PullRequestState> { [Key504] = PullRequestState.Open },
            LastSuccess = new Dictionary<string, DateTimeOffset> { ["appifysheets/deskbar"] = watch.Clock.Now },
        }, []));
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal(TaskStatus.InProgress, watch.Tasks.Board.Tasks.Single(t => t.Id == id).Status);
        Assert.Empty(heard);
    }

    // Review finding: the minute poll has no rule for a close, so a covered pull request closed without a merge is still
    // told by the settlement, or nobody tells it.
    [Fact]
    public void A_covered_close_is_still_told()
    {
        var (asked, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        var board = asked.AddPullRequest(id, AskedPullRequests.In(Url504).Single(), Asked).Value;
        using var watch = new Watch(board);
        watch.Tasks.Watched(new RepoWatchStep(RepoWatchState.Empty with
        {
            Seen = new Dictionary<string, PullRequestState> { [Key504] = PullRequestState.Open },
            LastSuccess = new Dictionary<string, DateTimeOffset> { ["appifysheets/deskbar"] = watch.Clock.Now },
        }, []));
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = ClosedAt(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Contains("closed without merging", Assert.Single(heard).Text);
    }

    // Review finding: a pull request another task recorded is that task's work. The asking task hears of the merge but
    // does not take the pull request, or the minute poll would tell it again and its deploy would count it.
    [Fact]
    public void Another_tasks_pull_request_is_told_but_not_recorded()
    {
        var (asked, id) = Waiting($"Merge [Deskbar #504]({Url504}) so I can rebase");
        var owner = asked.Create("Owner of 504", Maybe<Guid>.None, Session("s2"), Asked.AddHours(-1), Guid.NewGuid()).Value;
        var board = owner.Board.AddPullRequest(owner.Task.Id, AskedPullRequests.In(Url504).Single(), Asked).Value;
        using var watch = new Watch(board);
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Empty(watch.Tasks.Board.Tasks.Single(t => t.Id == id).PullRequests);
        Assert.Equal(id, Assert.Single(heard).TaskId);
        // The other task records it, so this session is told whose it is, not asked, and gets no runs to check.
        Assert.DoesNotContain("No task records", heard[0].Text);
        Assert.Contains("Deskbar PR #504 is another task's work", heard[0].Text);
        Assert.DoesNotContain("released, deployed, done", heard[0].Text);
        Assert.False(watch.Tasks.Watch.Seen.ContainsKey(Key504));
    }

    // Review finding: a merge the settlement told itself is remembered as seen merged, so the minute poll, back from a
    // spell of failed looks with the link still seen Open, does not take it for a new merge.
    [Fact]
    public void A_merge_told_by_the_settlement_is_remembered_as_seen_merged()
    {
        var (asked, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        var board = asked.AddPullRequest(id, AskedPullRequests.In(Url504).Single(), Asked).Value;
        using var watch = new Watch(board);
        // Seen Open, but the last successful poll is long past: the poll does not cover it now.
        watch.Tasks.Watched(new RepoWatchStep(RepoWatchState.Empty with
        {
            Seen = new Dictionary<string, PullRequestState> { [Key504] = PullRequestState.Open },
            LastSuccess = new Dictionary<string, DateTimeOffset> { ["appifysheets/deskbar"] = watch.Clock.Now.AddHours(-1) },
        }, []));
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Single(heard);
        Assert.Equal(PullRequestState.Merged, watch.Tasks.Watch.Seen[Key504]);
    }

    // Review nit: a link that merged before the task began waiting is neither told nor recorded.
    [Fact]
    public void A_link_merged_before_the_ask_is_left_out()
    {
        var (board, id) = WaitingWithOwn($"Now that [Deskbar #505]({Url505}) is in, merge [Deskbar #504]({Url504})", [], Url504);
        using var watch = new Watch(board);
        var heard = new List<WatchNudge>();
        using var _ = watch.Tasks.WatchNudges.Subscribe(heard.Add);
        watch.GitHub[Key505] = Merged(Asked.AddDays(-1));
        watch.GitHub[Key504] = Merged(Asked.AddMinutes(2));

        watch.Clock.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);

        Assert.Equal([Key504], watch.Tasks.Board.Tasks.Single(t => t.Id == id).PullRequests.Select(p => p.Key));
        Assert.DoesNotContain("#505", Assert.Single(heard).Text);
    }

    [Fact]
    public void With_no_question_linking_a_pull_request_the_watch_asks_GitHub_nothing()
    {
        var (board, _) = Waiting("Option A or B?");
        using var watch = new Watch(board);

        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(5).Ticks);

        Assert.Empty(watch.Looked);
        Assert.Equal(TaskStatus.WaitingOnYou, watch.Tasks.Board.Tasks.Single().Status);
    }

    [Fact]
    public void A_failed_look_leaves_the_question_waiting()
    {
        var (board, _) = Waiting($"Merge [Deskbar #504]({Url504})");
        using var watch = new Watch(board);

        watch.Clock.AdvanceBy(TimeSpan.FromMinutes(2).Ticks);

        Assert.NotEmpty(watch.Looked);
        Assert.Equal(TaskStatus.WaitingOnYou, watch.Tasks.Board.Tasks.Single().Status);
    }
    // --- a question that only asks for a merge (task b99e5596: the merge mark, not the "?" bubble) ---------------------

    // The opening, the words before the first link, says merge: first, or after "... and" within a few words.
    [Theory]
    [InlineData("Merge [Deskbar #504](" + Url504 + "): CI is green")]
    [InlineData("**Merge** [Deskbar #504](" + Url504 + ")")]
    [InlineData("Review and merge [Deskbar #504](" + Url504 + "), the tailnet policy")]
    [InlineData("Mark it ready and merge " + Url504)]
    [InlineData("merge " + Url504 + " once you have read it")]
    [InlineData("Merge [Deskbar #504](" + Url504 + "?tab=files): CI is green")]
    public void A_question_opening_with_merge_and_linking_a_pull_request_asks_a_merge(string question) =>
        Assert.True(AskedPullRequests.AsksMerge(question));

    // A decision first, a deploy, merge said too late or in another sense, or nothing to merge: still a question.
    [Theory]
    [InlineData("Answer in the session: should it stay with the person? Then merge [PR 504](" + Url504 + ")")]
    [InlineData("Redeploy the back office stack in Portainer: [stacks 311](" + Url504 + ") is merged")]
    [InlineData("Decide whether we should merge the two settings pages, see [Deskbar #504](" + Url504 + ")")]
    [InlineData("Merged [Deskbar #504](" + Url504 + "); should I release it?")]
    [InlineData("Merge the branch locally and try it")]
    [InlineData("Merge [the mockup](https://claude.ai/artifact/x) into the plan")]
    [InlineData("Start a session on task 18758102: releases are blocked since [Deskbar #504](" + Url504 + ")")]
    [InlineData("Merge conflicts on [Deskbar #504](" + Url504 + "): keep mine or theirs?")]
    [InlineData("Merge or close [Deskbar #504](" + Url504 + ")? It is superseded")]
    [InlineData("Should I squash and merge [Deskbar #504](" + Url504 + ")?")]
    public void Any_other_question_does_not_ask_a_merge(string question) =>
        Assert.False(AskedPullRequests.AsksMerge(question));

    // On a task: only an open question with no answer buttons and no deploy hand-over; the Inbox marks it ReadyToMerge.
    [Fact]
    public void A_task_waiting_only_for_a_merge_wears_the_merge_mark()
    {
        var question = $"Merge [Deskbar #504]({Url504}): CI is green";
        var (board, id) = Waiting(question);
        var task = board.Tasks.Single();
        var withOptions = board.Ask(id, question, Asked, default, ["Merge it", "Not yet"]).Value.Tasks.Single();
        var handOver = board.Ask(id, question, Asked, deploy: true).Value.Tasks.Single();
        var plain = Waiting("Which colour, blue or green?").Board.Tasks.Single();

        Assert.True(AskedPullRequests.AsksMerge(task));
        Assert.Equal(InboxMark.ReadyToMerge, InboxTabs.MarkOf(task, _ => false));
        Assert.Equal(task.WaitingSince.GetValueOrDefault(task.Raised), InboxTabs.SinceOf(task, InboxMark.ReadyToMerge));
        Assert.Equal(InboxMark.Asks, InboxTabs.MarkOf(withOptions, _ => false));
        Assert.NotEqual(InboxMark.ReadyToMerge, InboxTabs.MarkOf(handOver, _ => false));
        Assert.Equal(InboxMark.Asks, InboxTabs.MarkOf(plain, _ => false));
    }

    // Once the merge settles the question the task is no longer waiting, so the mark goes with it.
    [Fact]
    public void A_settled_merge_question_no_longer_asks_a_merge()
    {
        var (board, id) = Waiting($"Merge [Deskbar #504]({Url504})");
        var settled = AskedPullRequests.Settlements(board, new Dictionary<string, PullRequestFacts> { [Key504] = Merged(Asked.AddMinutes(5)) }, Asked.AddMinutes(6));
        var after = board.SettleQuestion(id, settled.Single().Question, settled.Single().Note, Asked.AddMinutes(6), Guid.NewGuid()).Tasks.Single();

        Assert.False(AskedPullRequests.AsksMerge(after));
    }
}
