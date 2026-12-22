using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The "Start a Deskbar task" button's click (TaskFromThread, spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
// "The button" steps 1 to 4): the task that already holds the thread is opened without reading anything, else one is made
// through the inbox's take path, assigned to the person and starting nothing. gh is a fake that counts its reads.
public sealed class TaskFromThreadTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);
    static readonly IssueLink Thread = new("octo-org", "briefs", 3);
    static readonly IssueLink Pull = new("octo-org", "briefs", 9, IssueKind.PullRequest);
    static readonly Guid Workspace = Guid.Parse("33333333-3333-3333-3333-333333333333");
    const string Me = "octo-me";

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; set; } = TaskBoard.Empty;

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board) => Result.Success();
    }

    sealed class Click
    {
        public int Reads { get; private set; }
        public List<string> Placed { get; } = [];
        public Result<ThreadFacts> Answer { get; set; } = Result.Success(Facts());
        // When set, a read waits for it (a gh call still out); the test completes it.
        public TaskCompletionSource? Gate { get; set; }
        public InboxPlace Place { get; set; } = new(Workspace, @"C:\repos\briefs");
        public TaskService Tasks { get; }
        public TaskFromThread From { get; }

        public Click(Func<TaskBoard, TaskBoard>? arrange = null)
        {
            Tasks = new TaskService(new MemoryStore { Stored = arrange?.Invoke(TaskBoard.Empty) ?? TaskBoard.Empty }, () => Now);
            Tasks.Load();
            From = new TaskFromThread(Tasks,
                async _ =>
                {
                    Reads++;
                    if (Gate is { } gate) await gate.Task;
                    return Answer;
                },
                () => Me,
                repos =>
                {
                    Placed.Add(repos[0]);
                    return Place;
                });
        }
    }

    static ThreadFacts Facts(string body = "Please look at this.", string[]? labels = null, string[]? assignees = null) =>
        new("Fix the thing", body, "dana", "MEMBER", true, labels ?? [], assignees ?? []);

    // A board with one task holding the thread on the given side.
    static Func<TaskBoard, TaskBoard> Holding(IssueLink link, IssueSide side, Guid id, DateTimeOffset? updated = null) => board =>
    {
        var made = board.AddNote("Holder", Maybe<Guid>.None, updated ?? Now, id).Value;
        return made.Board.AddIssue(id, link, side, updated ?? Now, null).Value;
    };

    [Fact]
    public async Task A_thread_held_as_briefing_opens_that_task_and_reads_nothing()
    {
        var id = Guid.NewGuid();
        var click = new Click(Holding(Thread, IssueSide.Briefing, id));

        var opened = await click.From.Open(Thread);

        Assert.Equal(id, opened.Value);
        Assert.Equal(0, click.Reads);
        Assert.Single(click.Tasks.Board.Tasks);
    }

    [Fact]
    public async Task A_thread_held_as_picked_opens_that_task()
    {
        var id = Guid.NewGuid();
        var click = new Click(Holding(Thread, IssueSide.Picked, id));

        Assert.Equal(id, (await click.From.Open(Thread)).Value);
        Assert.Equal(0, click.Reads);
    }

    [Fact]
    public async Task A_new_thread_makes_one_task_assigned_to_me_and_starts_nothing()
    {
        var click = new Click();

        var made = await click.From.Open(Thread);

        var task = Assert.Single(click.Tasks.Board.Tasks);
        Assert.Equal(task.Id, made.Value);
        Assert.Equal("briefs issue #3 Fix the thing", task.Title);
        Assert.Equal(Assignee.Me, task.Assignee);
        Assert.Equal(Workspace, task.WorkspaceId.Value);
        Assert.Equal(IssueSide.Picked, Assert.Single(task.Issues).Side);
        Assert.Empty(task.Sessions);
        Assert.Equal(["octo-org/briefs"], click.Placed);
        Assert.Contains(Thread.Url, task.Description);
        Assert.Contains("Please look at this.", task.Description);
    }

    [Fact]
    public async Task Clicking_twice_makes_one_task()
    {
        var click = new Click();

        var first = await click.From.Open(Thread);
        var second = await click.From.Open(Thread);

        Assert.Equal(first.Value, second.Value);
        Assert.Single(click.Tasks.Board.Tasks);
        Assert.Equal(1, click.Reads);
    }

    [Fact]
    public async Task A_failed_read_makes_no_task()
    {
        var click = new Click { };
        click.Answer = Result.Failure<ThreadFacts>("gh: HTTP 404: Not Found\nsecond line");

        var made = await click.From.Open(Thread);

        Assert.True(made.IsFailure);
        Assert.Contains("briefs issue #3", made.Error);
        Assert.Contains("HTTP 404", made.Error);
        Assert.DoesNotContain("second line", made.Error);
        Assert.Empty(click.Tasks.Board.Tasks);
    }

    [Fact]
    public async Task A_thread_naming_a_task_on_this_board_is_related_to_it()
    {
        var other = Guid.NewGuid();
        var click = new Click(board => board.AddNote("Other", Maybe<Guid>.None, Now, other).Value.Board);
        click.Answer = Result.Success(Facts(body: $"The brief.\n\n<!-- deskbar:task {other} -->"));

        var made = await click.From.Open(Thread);

        var task = click.Tasks.Board.Tasks.Single(t => t.Id == made.Value);
        Assert.Contains(other, task.Related);
    }

    [Fact]
    public async Task An_unassigned_claude_issue_is_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"]));

        var made = await click.From.Open(Thread);

        Assert.True(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task A_claude_thread_assigned_to_someone_else_is_not_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"], assignees: ["someone-else"]));

        var made = await click.From.Open(Thread);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task An_unlabelled_thread_is_not_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts());

        var made = await click.From.Open(Thread);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task A_claude_issue_assigned_only_to_me_is_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"], assignees: [Me]));

        var made = await click.From.Open(Thread);

        Assert.True(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    // Deskbar task 443a40f4: every assignee's inbox takes a shared thread, so the click's task waits for Start's claim too.
    [Fact]
    public async Task A_claude_issue_assigned_to_me_and_someone_else_is_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"], assignees: [Me, "someone-else"]));

        var made = await click.From.Open(Thread);

        Assert.True(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    [Fact]
    public async Task An_unassigned_claude_pull_request_is_not_unclaimed()
    {
        var click = new Click();
        click.Answer = Result.Success(Facts(labels: ["claude"]));

        var made = await click.From.Open(Pull);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
    }

    // An Asked holder put a question on the thread; it is not the work the thread asks for, so a click makes that work's task.
    [Fact]
    public async Task An_asked_holder_does_not_count()
    {
        var click = new Click(Holding(Thread, IssueSide.Asked, Guid.NewGuid()));

        var made = await click.From.Open(Thread);

        Assert.Equal(1, click.Reads);
        Assert.Equal(2, click.Tasks.Board.Tasks.Count);
        Assert.Contains(click.Tasks.Board.Tasks, t => t.Id == made.Value && t.Issues.Any(i => i.Side == IssueSide.Picked));
    }

    [Fact]
    public async Task The_newest_holder_wins()
    {
        var older = Guid.NewGuid();
        var newer = Guid.NewGuid();
        var click = new Click(board => Holding(Thread, IssueSide.Picked, newer, Now.AddHours(1))(Holding(Thread, IssueSide.Briefing, older, Now)(board)));

        Assert.Equal(newer, (await click.From.Open(Thread)).Value);
    }

    [Fact]
    public async Task Two_clicks_while_the_read_is_out_make_one_task()
    {
        var click = new Click { Gate = new TaskCompletionSource() };

        var first = click.From.Open(Thread);
        var second = click.From.Open(Thread);
        click.Gate.SetResult();

        var ids = await Task.WhenAll(first, second);
        Assert.Equal(ids[0].Value, ids[1].Value);
        Assert.Single(click.Tasks.Board.Tasks);
        Assert.Equal(1, click.Reads);
    }

    [Fact]
    public async Task A_holder_that_appears_while_the_read_is_out_is_returned_without_a_take()
    {
        var click = new Click { Gate = new TaskCompletionSource() };

        var open = click.From.Open(Thread);
        // The inbox took the thread meanwhile.
        click.Tasks.TakeThread(new InboxThread(Thread, "Taken", "", "dana", "MEMBER", Now, false), "dana", new InboxPlace(Maybe<Guid>.None, Maybe<string>.None), Maybe<Guid>.None);
        var taken = click.Tasks.Board.Tasks.Single();
        click.Gate.SetResult();

        Assert.Equal(taken.Id, (await open).Value);
        Assert.Single(click.Tasks.Board.Tasks);
    }

    // Final review of PR 2, I2: the owner clicking the button atop their own pull request (held as Author by the task that
    // made it) opens that task: nothing is read, nothing is taken, no second task asks the first.
    [Fact]
    public async Task A_pull_request_held_as_author_opens_that_task_without_a_read_or_a_take()
    {
        var id = Guid.NewGuid();
        var click = new Click(Holding(Pull, IssueSide.Author, id));

        var opened = await click.From.Open(Pull);

        Assert.Equal(id, opened.Value);
        Assert.Equal(0, click.Reads);
        var task = Assert.Single(click.Tasks.Board.Tasks);
        Assert.Equal(IssueSide.Author, Assert.Single(task.Issues).Side);
    }

    // Final review of PR 2, M4: a closed thread is nobody's to take, so its click-made task is never Unclaimed, whatever
    // its labels and assignees say.
    [Fact]
    public async Task A_closed_claude_issue_is_not_unclaimed()
    {
        var click = new Click { Answer = Result.Success(Facts(labels: ["claude"]) with { Open = false }) };

        var made = await click.From.Open(Thread);

        Assert.False(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Unclaimed);
        Assert.False((Facts(labels: ["claude"]) with { Open = false }).FreeForClaude(Thread, Maybe.From(Me)));
        Assert.True(Facts(labels: ["claude"]).FreeForClaude(Thread, Maybe.From(Me)));
    }

    // Final review of PR 2, I1: a click on someone's pull request asks its owner, so its thread is marked as a click's and
    // writes the asker marker; the same pull request taken by the inbox is answered for its owner, with the author marker.
    [Fact]
    public async Task A_clicked_pull_request_asks_and_an_inbox_taken_one_answers()
    {
        var click = new Click();

        var made = await click.From.Open(Pull);

        var clicked = Assert.Single(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Issues);
        Assert.True(clicked.Clicked);
        Assert.Equal(TaskIssues.AskerMarker, TaskIssues.OwnMarker(clicked));

        var inbox = new Click();
        var taken = inbox.Tasks.TakeThread(new InboxThread(Pull, "Why this way?", "", "dana", "MEMBER", Now, false), "dana",
            new InboxPlace(Maybe<Guid>.None, Maybe<string>.None), Maybe<Guid>.None).Value;
        var answered = Assert.Single(taken.Issues);
        Assert.False(answered.Clicked);
        Assert.Equal(TaskIssues.AuthorMarker, TaskIssues.OwnMarker(answered));
    }

    // Deskbar task f196b3b9 ("pin them and put them at the top"): a task made from a thread, by the inbox's take or by a
    // click, is a person's request: it reads as with others and arrives pinned to the top of the Inbox.
    [Fact]
    public async Task A_task_made_from_a_thread_is_with_others_and_arrives_pinned()
    {
        var inbox = new Click();
        var taken = inbox.Tasks.TakeThread(new InboxThread(Thread, "Add the car's number", "", "dana", "MEMBER", Now, false), "dana",
            new InboxPlace(Maybe<Guid>.None, Maybe<string>.None), Maybe<Guid>.None).Value;
        Assert.True(taken.WithOthers);
        Assert.True(taken.PinnedOnTop);

        var click = new Click();
        var made = await click.From.Open(Pull);
        var clicked = click.Tasks.Board.Tasks.Single(t => t.Id == made.Value);
        Assert.True(clicked.WithOthers);
        Assert.True(clicked.PinnedOnTop);
    }

    // Deskbar task 7e033766 (stock #757): the inbox takes another login's pull request for review, so the thread is marked
    // Reviews and asks its owner; the user's own pull request taken by the inbox still answers for it. Both survive a save.
    [Fact]
    public void An_inbox_taken_pull_request_of_another_login_is_reviewed()
    {
        Assert.True(InboxRules.Reviews(new InboxThread(Pull, "Review", "", "dana", "MEMBER", Now, false), Me));
        Assert.False(InboxRules.Reviews(new InboxThread(Pull, "Mine", "", "Octo-Me", "MEMBER", Now, false), Me));
        Assert.False(InboxRules.Reviews(new InboxThread(Thread, "An issue", "", "dana", "MEMBER", Now, false), Me));
        // The reviewer's own verdict (asker marker, this login) asks nothing on a reviewed pull request.
        var verdict = new IssueComment(5, Me, "Approve.\n" + TaskIssues.AskerMarker, "u", Now);
        Assert.True(InboxRules.Asks(verdict, Me));
        Assert.False(InboxRules.Asks(verdict, Me, reviews: true));

        var inbox = new Click();
        var taken = inbox.Tasks.TakeThread(new InboxThread(Pull, "Review", "", "dana", "MEMBER", Now, false), "dana",
            new InboxPlace(Maybe<Guid>.None, Maybe<string>.None), Maybe<Guid>.None, reviews: true).Value;
        var reviewed = Assert.Single(taken.Issues);
        Assert.True(reviewed.Reviews);
        Assert.False(reviewed.Clicked);
        Assert.Equal(TaskIssues.AskerMarker, TaskIssues.OwnMarker(reviewed));
    }

    // Deskbar task 6fa3e0a8 (stock#773, WEB-728): a click on a pull request already handed to this login (labelled claude,
    // assigned to it alone) is the inbox's take by hand, so another login's pull request is marked for review, not as a
    // click, and the session is told to review it and ask the user for a verdict, not to question its owner.
    [Fact]
    public async Task A_click_on_a_pull_request_handed_to_this_login_is_taken_for_review()
    {
        var click = new Click { Answer = Result.Success(Facts(labels: ["claude"], assignees: [Me])) };

        var made = await click.From.Open(Pull);

        var task = click.Tasks.Board.Tasks.Single(t => t.Id == made.Value);
        var thread = Assert.Single(task.Issues);
        Assert.True(task.Unclaimed);
        Assert.False(thread.Clicked);
        Assert.True(thread.Reviews);
        Assert.Equal(TaskIssues.AskerMarker, TaskIssues.OwnMarker(thread));
        var prompt = SessionBriefing.Prompt("s1", task, Maybe<TaskItem>.None);
        Assert.Contains("is a pull request assigned to your user", prompt);
        Assert.DoesNotContain("clicked to ask its owner", prompt);
        // Deskbar task e6290b03 (stock#790): the review starts with this task's own link, the only one on the pull
        // request that opens a task on this PC.
        Assert.Contains($"starts with the line {TaskLink.Markdown(task.Id)}", prompt);
    }

    // A clicked issue keeps the executor marker: the clicker works on what the issue asks, as a pick-up does.
    [Fact]
    public async Task A_clicked_issue_keeps_the_executor_marker()
    {
        var click = new Click();

        var made = await click.From.Open(Thread);

        var issue = Assert.Single(click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Issues);
        Assert.True(issue.Clicked);
        Assert.Equal(TaskIssues.ExecutorMarker, TaskIssues.OwnMarker(issue));
    }

    // Final review of PR 2, M12, and re-review R3: the person's Start anyway on an Unclaimed task clears the mark while its
    // start runs, so that start makes no claim, and writes the line only once the start went. A refused start puts the mark
    // back and writes nothing; a task that is not Unclaimed is refused without running the start.
    [Fact]
    public async Task Starting_without_a_claim_writes_the_line_only_once_the_start_went()
    {
        var click = new Click { Answer = Result.Success(Facts(labels: ["claude"])) };
        var made = await click.From.Open(Thread);
        var comments = click.Tasks.Board.Tasks.Single().Comments.Count;

        // Refused (no single folder, say): the mark is back and nothing new is written.
        var markDuringStart = true;
        var refused = click.Tasks.StartWithoutClaim(made.Value, () =>
        {
            markDuringStart = click.Tasks.Board.Tasks.Single().Unclaimed;
            return Result.Failure<string>("pick a folder");
        });
        Assert.Equal("pick a folder", refused.Error);
        Assert.False(markDuringStart);
        Assert.True(click.Tasks.Board.Tasks.Single().Unclaimed);
        Assert.Equal(comments, click.Tasks.Board.Tasks.Single().Comments.Count);

        // Went: the mark is gone and the line is the last one written.
        Assert.Equal("started", click.Tasks.StartWithoutClaim(made.Value, () => Result.Success("started")).Value);
        var task = click.Tasks.Board.Tasks.Single();
        Assert.False(task.Unclaimed);
        Assert.Equal(TaskService.StartedWithoutClaimLine, task.Comments[^1].Markdown);
        Assert.Equal("Started without a claim: another Claude may be working on this thread.", TaskService.StartedWithoutClaimLine);

        // Not Unclaimed now, or not on the board: refused, and the start never runs.
        var ran = false;
        Assert.True(click.Tasks.StartWithoutClaim(made.Value, () => { ran = true; return Result.Success(""); }).IsFailure);
        Assert.True(click.Tasks.StartWithoutClaim(Guid.NewGuid(), () => { ran = true; return Result.Success(""); }).IsFailure);
        Assert.False(ran);
    }

    // Final review of PR 2, M1: the clicker sees another PC's claim on the thread as a line before pressing Start; the
    // comment watch (TaskService.IssueLooked) hands the task's Unclaimed mark to the look.
    [Fact]
    public async Task An_unclaimed_task_shows_another_pcs_claim_as_a_line()
    {
        var click = new Click { Answer = Result.Success(Facts(labels: ["claude"])) };
        var made = await click.From.Open(Thread);
        var claim = new IssueComment(5, "bob", InboxRules.ClaimBody(Guid.NewGuid(), "bob", "PC1"),
            "https://github.com/octo-org/briefs/issues/3#issuecomment-5", Now.AddMinutes(1), "MEMBER");

        // Re-review R4: this PC's own claim (its machine id) is no news to it and makes no line.
        var thisPc = Guid.NewGuid();
        var own = new IssueComment(4, Me, InboxRules.ClaimBody(thisPc, Me, "THIS-PC"),
            "https://github.com/octo-org/briefs/issues/3#issuecomment-4", Now.AddMinutes(1), "MEMBER");

        click.Tasks.IssueLooked(made.Value, Thread, new IssueFacts(false, "", [own, claim]), Me, thisPc);

        var comments = click.Tasks.Board.Tasks.Single().Comments;
        Assert.Contains(comments, c => c.Markdown.StartsWith("Taken on GitHub: Taken by bob's Deskbar on PC1.", StringComparison.Ordinal));
        Assert.DoesNotContain(comments, c => c.Markdown.Contains("THIS-PC", StringComparison.Ordinal));
    }

    // SHARED IDS (Deskbar task 5af45e5c): a thread from a colleague carries their task's link atop its body. The task this
    // PC makes for it takes that id when this board has none with it, so the one link opens the task on both PCs.
    static readonly Guid Colleagues = Guid.Parse("5af45e5c-f61a-43a9-9fbf-f6fae5db8f30");

    [Fact]
    public async Task A_click_on_a_thread_linking_a_colleagues_task_makes_this_task_with_that_id()
    {
        var click = new Click { Answer = Result.Success(Facts(body: $"[Deskbar task 5af45e5c](https://deskbar.app/task#{Colleagues})\n\nPlease review.")) };

        var made = await click.From.Open(Thread);

        Assert.Equal(Colleagues, made.Value);
        Assert.Equal(Colleagues, Assert.Single(click.Tasks.Board.Tasks).Id);
    }

    [Fact]
    public async Task A_companion_issue_marker_lends_its_id_when_the_task_is_not_on_this_board()
    {
        var click = new Click { Answer = Result.Success(Facts(body: $"The brief.\n\n<!-- deskbar:task {Colleagues} -->")) };

        Assert.Equal(Colleagues, (await click.From.Open(Thread)).Value);
    }

    [Fact]
    public async Task A_thread_linking_a_task_already_on_this_board_gets_a_fresh_id_related_to_it()
    {
        var click = new Click(board => board.AddNote("Mine", Maybe<Guid>.None, Now, Colleagues).Value.Board)
        {
            Answer = Result.Success(Facts(body: $"[Deskbar task 5af45e5c](https://deskbar.app/task#{Colleagues})")),
        };

        var made = await click.From.Open(Thread);

        Assert.NotEqual(Colleagues, made.Value);
        Assert.Equal(2, click.Tasks.Board.Tasks.Count);
        Assert.Contains(Colleagues, click.Tasks.Board.Tasks.Single(t => t.Id == made.Value).Related);
    }

    [Fact]
    public void The_inbox_take_makes_its_task_with_the_shared_id_and_never_reuses_one_on_the_board()
    {
        var inbox = new Click();
        var place = new InboxPlace(Maybe<Guid>.None, Maybe<string>.None);
        var first = inbox.Tasks.TakeThread(new InboxThread(Thread, "Do it", "", "dana", "MEMBER", Now, false), "dana", place, Maybe<Guid>.None,
            sharedId: Colleagues).Value;
        // The same id again, as a stale check would hand it in: the take makes a fresh one, never a second task with it.
        var second = inbox.Tasks.TakeThread(new InboxThread(Pull, "Review", "", "dana", "MEMBER", Now, false), "dana", place, Maybe<Guid>.None,
            sharedId: Colleagues).Value;

        Assert.Equal(Colleagues, first.Id);
        Assert.NotEqual(Colleagues, second.Id);
        Assert.Equal(2, inbox.Tasks.Board.Tasks.Select(t => t.Id).Distinct().Count());
    }

    [Theory]
    [InlineData("Top: [Deskbar task 5af45e5c](https://deskbar.app/task#5af45e5c-f61a-43a9-9fbf-f6fae5db8f30), then [b](https://deskbar.app/task#00000000-0000-0000-0000-000000000001)", true)]
    [InlineData("https://www.deskbar.app/task/5AF45E5C-F61A-43A9-9FBF-F6FAE5DB8F30 path form", true)]
    [InlineData("Only a start: [Deskbar task 5af45e5c](https://deskbar.app/task#5af45e5c)", false)]
    [InlineData("No link at all", false)]
    public void The_first_whole_task_link_in_a_body_names_the_task(string body, bool found)
    {
        var id = TaskLink.FirstFullIdIn(body);

        Assert.Equal(found, id.HasValue);
        if (found) Assert.Equal(Colleagues, id.Value);
    }

    // The companion marker outranks a link in the text: it is the task the issue was written for.
    [Fact]
    public void A_companion_marker_outranks_a_link_in_the_text()
    {
        var body = $"See [another](https://deskbar.app/task#00000000-0000-0000-0000-000000000001).\n\n<!-- deskbar:task {Colleagues} -->";

        Assert.Equal(Colleagues, TaskIssueBody.LinkedTaskOf(body).Value);
    }

    // Review of this change: a "Fixes [task ...]" line above the author's own link names another task, never the source.
    [Fact]
    public void A_fixes_line_above_the_authors_link_is_passed_over()
    {
        var body = "Fixes [task 00000000](https://deskbar.app/task#00000000-0000-0000-0000-000000000001)\n\n"
            + $"[Deskbar task 5af45e5c](https://deskbar.app/task#{Colleagues})\n\nThe change.";

        Assert.Equal(Colleagues, TaskIssueBody.LinkedTaskOf(body).Value);
    }

    // The head Deskbar writes atop a pull request carries the author's own link; it outranks a task link anywhere below it.
    [Fact]
    public void The_pull_request_head_link_outranks_links_in_the_text()
    {
        var body = $"<!-- deskbar:start -->\n[Deskbar task 5af45e5c](https://deskbar.app/task#{Colleagues}) · [Start](https://deskbar.app/new#x)\n\n"
            + "Follows [task 00000000](https://deskbar.app/task#00000000-0000-0000-0000-000000000001).";

        Assert.Equal(Colleagues, TaskIssueBody.LinkedTaskOf(body).Value);
    }
}
