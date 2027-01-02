using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The pure rules of issues on tasks (TaskIssues): which links count, which comments are the other side's, and what one
// look at an issue tells the task's session.
public sealed class TaskIssuesTests
{
    static readonly IssueLink Issue3 = new("octo-org", "briefs", 3);

    // Comments wake a session only from a trusted association, so the fixtures are members unless a test says otherwise.
    static IssueComment Comment(long id, string login, string body, string association = "MEMBER", bool bot = false) =>
        new(id, login, body, $"https://github.com/octo-org/briefs/issues/3#issuecomment-{id}", null, association, bot);

    [Fact]
    public void Stranger_comment_is_not_the_other_side()
    {
        Assert.False(TaskIssues.FromOtherSide(Comment(1, "bob", "hi", "NONE"), IssueSide.Filed, "jane"));
        Assert.False(TaskIssues.FromOtherSide(Comment(2, "bob", "hi", "CONTRIBUTOR"), IssueSide.Filed, "jane"));
        // Even a Deskbar marker does not vouch for a stranger.
        Assert.False(TaskIssues.FromOtherSide(Comment(3, "bob", TaskIssues.ExecutorMarker + "\nhi", "NONE"), IssueSide.Filed, "jane"));
    }

    [Fact]
    public void Bot_comment_is_not_the_other_side()
    {
        Assert.False(TaskIssues.FromOtherSide(Comment(1, "someone", "hi", "MEMBER", bot: true), IssueSide.Filed, "jane"));
        Assert.False(TaskIssues.FromOtherSide(Comment(2, "github-actions[bot]", "hi"), IssueSide.Filed, "jane"));
    }

    [Fact]
    public void Member_comment_is_the_other_side()
    {
        Assert.True(TaskIssues.FromOtherSide(Comment(1, "bob", "hi", "MEMBER"), IssueSide.Filed, "jane"));
        Assert.True(TaskIssues.FromOtherSide(Comment(2, "bob", "hi", "collaborator"), IssueSide.Filed, "jane"));
        Assert.True(TaskIssues.FromOtherSide(Comment(3, "bob", "hi", "OWNER"), IssueSide.Filed, "jane"));
    }

    [Fact]
    public void Parse_reads_association_and_bot()
    {
        var facts = TaskIssues.Parse("""{"state":"open"}""",
            """
            {"id":1,"login":"a","body":"x","url":"u","association":"COLLABORATOR","bot":true}
            {"id":2,"login":"b","body":"x","url":"u"}
            """).Value;
        Assert.Equal("COLLABORATOR", facts.Comments[0].Association);
        Assert.True(facts.Comments[0].Bot);
        Assert.Equal("", facts.Comments[1].Association);
        Assert.False(facts.Comments[1].Bot);
    }

    [Fact]
    public void Step_tells_nothing_from_strangers()
    {
        var issue = new TaskIssue(Issue3, IssueSide.Filed, 1, false);
        var facts = new IssueFacts(false, "", [Comment(2, "bob", "hi", "NONE"), Comment(3, "ci[bot]", "built", "MEMBER", true)]);
        var step = TaskIssues.Step(issue, facts, "jane");
        Assert.Empty(step.NewComments);
        Assert.Equal(3, step.Issue.LastComment);
    }

    static readonly DateTimeOffset PickedAt = new(2026, 12, 2, 10, 0, 0, TimeSpan.Zero);

    // Thread reads pull request links as well as issue links, each with its kind; In stays issues-only.
    [Fact]
    public void Thread_reads_issue_and_pull_links()
    {
        var links = TaskIssues.Thread("see https://github.com/o/r/pull/7 and https://github.com/o/r/issues/8");

        Assert.Equal([new IssueLink("o", "r", 7, IssueKind.PullRequest), new IssueLink("o", "r", 8, IssueKind.Issue)], links);
        Assert.Equal("https://github.com/o/r/pull/7", links[0].Url);
        Assert.Equal("https://github.com/o/r/issues/8", links[1].Url);
        Assert.Equal("o/r#7", links[0].Key);
        Assert.Equal([new IssueLink("o", "r", 8)], TaskIssues.In("https://github.com/o/r/pull/7 https://github.com/o/r/issues/8"));
    }

    [Fact]
    public void Thread_reads_a_comment_link_as_its_thread()
    {
        var links = TaskIssues.Thread("https://github.com/o/r/pull/7#issuecomment-1");

        Assert.Equal(7, links.Single().Number);
    }

    // Review finding 2: a picked-up issue's first look counts what the other side wrote AFTER the pick-up, so an answer
    // that lands before that look (a minute later, or after a run of gh failures) is not swallowed as already read.
    [Fact]
    public void A_picked_issue_tells_what_came_after_the_pick_up_on_its_first_look()
    {
        var picked = new TaskIssue(Issue3, IssueSide.Picked, null, false, PickedAt);
        var before = Comment(5, "jane", TaskIssues.BusinessMarker + "\nThe brief itself.") with { Created = PickedAt.AddMinutes(-5) };
        var after = Comment(7, "jane", TaskIssues.BusinessMarker + "\nThe GPC shop.") with { Created = PickedAt.AddSeconds(30) };

        var step = TaskIssues.Step(picked, new IssueFacts(false, "", [before, after]), "jane");

        Assert.Equal([after], step.NewComments);
        Assert.Equal(7, step.Issue.LastComment);
    }

    // Review finding 3: a closed issue that is opened again is told once, and remembered open.
    [Fact]
    public void A_reopened_issue_is_told_once()
    {
        var closed = new TaskIssue(Issue3, IssueSide.Picked, 7, true);

        var step = TaskIssues.Step(closed, new IssueFacts(false, "reopened", []), "jane");

        Assert.True(step.Reopened);
        Assert.True(step.Tells);
        Assert.False(step.Issue.Closed);
        Assert.Contains("reopened", TaskIssues.Nudge(Issue3, step));
        Assert.False(TaskIssues.Step(step.Issue, new IssueFacts(false, "reopened", []), "jane").Tells);
    }

    // Deskbar-reports #138: a pull request the inbox took for its assignment, put back in draft or unassigned from the
    // user, is told once as withdrawn and remembered so; coming back out of draft and assigned again is told once too.
    static readonly IssueLink Pr5 = new("octo-org", "briefs", 5, IssueKind.PullRequest);

    static IssueFacts PrFacts(bool draft, params string[] assignees) =>
        new(false, "", []) { Draft = draft, Assignees = assignees, AssigneesRead = true };

    [Fact]
    public void A_picked_pull_request_back_in_draft_is_withdrawn_once()
    {
        // The previous look saw it ready.
        var picked = new TaskIssue(Pr5, IssueSide.Picked, 7, false, Draft: false);

        var step = TaskIssues.Step(picked, PrFacts(true, "jane"), "jane");

        Assert.True(step.Withdrew);
        Assert.True(step.Tells);
        Assert.True(step.Issue.Withdrawn);
        Assert.Contains("is a draft now", TaskIssues.Nudge(Pr5, step));
        Assert.Contains("task answered", TaskIssues.Nudge(Pr5, step));
        Assert.False(TaskIssues.Step(step.Issue, PrFacts(true, "jane"), "jane").Tells);
        var ready = TaskIssues.Step(step.Issue, PrFacts(false, "jane"), "jane");
        Assert.True(ready.Returned);
        Assert.True(ready.ReturnedFromDraft);
    }

    [Fact]
    public void A_picked_pull_request_that_loses_the_user_is_withdrawn_and_comes_back()
    {
        var picked = new TaskIssue(Pr5, IssueSide.Picked, 7, false);

        var lost = TaskIssues.Step(picked, PrFacts(false, "bob"), "Jane");
        Assert.True(lost.Withdrew);
        Assert.Contains("is no longer assigned to Jane", TaskIssues.WithdrawnNote(Pr5, lost));

        var back = TaskIssues.Step(lost.Issue, PrFacts(false, "JANE"), "Jane");
        Assert.True(back.Returned);
        // Back by re-assignment, not out of draft: the inbox wakes the task for that itself.
        Assert.False(back.ReturnedFromDraft);
        Assert.False(back.Issue.Withdrawn);
        Assert.Contains("assigned again", TaskIssues.Nudge(Pr5, back));
    }

    [Fact]
    public void Withdrawal_is_not_judged_without_assignees_a_first_look_or_on_other_threads()
    {
        // Assignees never read: not an unassignment.
        Assert.False(TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false), new IssueFacts(false, "", []), "jane").Withdrew);
        // First look (no mark yet, Since set as every take sets it): adopted silently. A draft taken as a draft is not
        // withdrawn; an unassignment found there is remembered without a word.
        var since = DateTimeOffset.Parse("2026-12-18T10:00:00Z");
        var first = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, null, false, since), PrFacts(true, "jane"), "jane");
        Assert.False(first.Tells);
        Assert.False(first.Issue.Withdrawn);
        Assert.True(first.Issue.Draft);
        var gone = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, null, false, since), PrFacts(false, "bob"), "jane");
        Assert.False(gone.Tells);
        Assert.True(gone.Issue.Withdrawn);
        // A draft never recorded (a task from before this) is not read as going back to draft.
        Assert.False(TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false), PrFacts(true, "jane"), "jane").Withdrew);
        // Ready again after being taken as a draft, then back to draft: withdrawn. Going ready is told (Deskbar-reports
        // #143, Readied) but is no return from a withdrawal.
        var ready = TaskIssues.Step(first.Issue, PrFacts(false, "jane"), "jane");
        Assert.True(ready.Readied);
        Assert.False(ready.Returned);
        Assert.True(TaskIssues.Step(ready.Issue, PrFacts(true, "jane"), "jane").Withdrew);
        // The user's own pull request, self-assigned for their Claude: never a review, so never withdrawn.
        var own = new IssueFacts(false, "", []) { Draft = true, Assignees = [], AssigneesRead = true, Author = "jane" };
        Assert.False(TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false, Draft: false), own, "Jane").Withdrew);
        // A clicked pull request, an asked one and a picked issue are not reviews by assignment.
        Assert.False(TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false, Clicked: true), PrFacts(true), "jane").Withdrew);
        Assert.False(TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Asked, 7, false), PrFacts(true), "jane").Withdrew);
        Assert.False(TaskIssues.Step(new TaskIssue(Issue3, IssueSide.Picked, 7, false), PrFacts(false, "bob"), "jane").Withdrew);
    }

    // Deskbar-reports #143: a pull request with someone at its other end moving without a word (out of draft, the user's
    // review asked for, a push) is told once, only against a state an earlier look recorded.
    static IssueFacts Pull(bool draft = false, string head = "aaa", params string[] requested) =>
        new(false, "", []) { Draft = draft, Assignees = ["jane"], AssigneesRead = true, PullRead = true, Head = head, RequestedReviewers = requested };

    [Fact]
    public void A_draft_assigned_as_a_draft_is_told_once_when_marked_ready()
    {
        var since = DateTimeOffset.Parse("2026-12-18T10:00:00Z");
        var first = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, null, false, since), Pull(draft: true), "jane");
        Assert.False(first.Tells);

        var ready = TaskIssues.Step(first.Issue, Pull(draft: false), "jane");

        Assert.True(ready.Readied);
        Assert.True(ready.Tells);
        Assert.True(ready.MovedSilently);
        Assert.Contains("was marked ready for review", TaskIssues.Nudge(Pr5, ready));
        Assert.False(TaskIssues.Step(ready.Issue, Pull(draft: false), "jane").Tells);
    }

    [Fact]
    public void An_asked_pull_request_leaving_draft_is_told_too()
    {
        var first = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Asked, 7, false), Pull(draft: true), "jane");
        Assert.False(first.Tells);
        Assert.True(TaskIssues.Step(first.Issue, Pull(draft: false), "jane").Readied);
    }

    [Fact]
    public void A_review_request_is_told_once_and_only_after_one_was_seen_missing()
    {
        // First reading: adopted silently, whatever it says.
        var first = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false), Pull(), "Jane");
        Assert.False(first.Tells);
        Assert.False(first.Issue.Requested);
        Assert.False(TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false), Pull(requested: "jane"), "Jane").ReviewRequested);

        var asked = TaskIssues.Step(first.Issue, Pull(requested: "JANE"), "Jane");

        Assert.True(asked.ReviewRequested);
        Assert.True(asked.Tells);
        Assert.Contains("review is asked for", TaskIssues.Nudge(Pr5, asked));
        Assert.False(TaskIssues.Step(asked.Issue, Pull(requested: "jane"), "Jane").ReviewRequested);
        // Someone else's review asked for is not the user's.
        Assert.False(TaskIssues.Step(first.Issue, Pull(requested: "bob"), "Jane").ReviewRequested);
    }

    [Fact]
    public void A_push_moves_the_thread_but_tells_nothing_on_its_own()
    {
        var first = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false), Pull(head: "aaa"), "jane");
        Assert.Equal("aaa", first.Issue.Head);

        var pushed = TaskIssues.Step(first.Issue, Pull(head: "bbb"), "jane");

        Assert.True(pushed.Pushed);
        Assert.False(pushed.Tells);
        Assert.True(pushed.Moves);
        Assert.Equal("bbb", pushed.Issue.Head);
        // The pull request not read this time: no change, and the last head is kept.
        var unread = TaskIssues.Step(pushed.Issue, PrFacts(false, "jane"), "jane");
        Assert.False(unread.Pushed);
        Assert.Equal("bbb", unread.Issue.Head);
    }

    [Fact]
    public void Silent_moves_are_not_told_on_the_users_own_pull_request_an_author_side_or_a_closed_one()
    {
        var own = Pull(draft: false) with { Author = "jane", Head = "bbb" };
        Assert.False(TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false, Draft: true, Head: "aaa"), own, "jane").Moves);
        Assert.False(TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Author, 7, false, Draft: true, Head: "aaa", Requested: false), Pull(head: "bbb", requested: "jane"), "jane").Moves);
        var closed = Pull(head: "bbb", requested: "jane") with { Closed = true };
        var step = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false, Draft: true, Head: "aaa", Requested: false), closed, "jane");
        Assert.False(step.Readied || step.ReviewRequested || step.Pushed);
    }

    // Review of the first cut: a return by re-assignment alone ends no wait here (the inbox wakes it), and marked ready
    // with the review asked for in the same breath is one line in the nudge.
    [Fact]
    public void A_re_assignment_is_no_silent_move_and_ready_with_a_request_is_said_once()
    {
        var lost = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false, Draft: false), Pull(draft: false) with { Assignees = ["bob"] }, "jane");
        var back = TaskIssues.Step(lost.Issue, Pull(draft: false), "jane");
        Assert.True(back.Returned);
        Assert.False(back.MovedSilently);

        var first = TaskIssues.Step(new TaskIssue(Pr5, IssueSide.Picked, 7, false), Pull(draft: true), "jane");
        var both = TaskIssues.Step(first.Issue, Pull(draft: false, requested: "jane"), "jane");
        Assert.True(both.Readied && both.ReviewRequested);
        Assert.DoesNotContain("review is asked for", TaskIssues.Nudge(Pr5, both));
    }

    [Fact]
    public void WithHeadAuthor_reads_who_made_the_head_commit()
    {
        var facts = TaskIssues.WithHeadAuthor(new IssueFacts(false, "", []), """{"login":"dependabot[bot]","bot":true}""");
        Assert.Equal("dependabot[bot]", facts.HeadBy);
        Assert.True(facts.HeadByBot);
        Assert.Equal("", TaskIssues.WithHeadAuthor(new IssueFacts(false, "", []), null).HeadBy);
    }

    [Fact]
    public void WithPull_reads_the_head_and_the_requested_reviewers()
    {
        var facts = TaskIssues.WithPull(new IssueFacts(false, "", []), """{"head":"abc123","requested":["jane","bob"]}""");
        Assert.True(facts.PullRead);
        Assert.Equal("abc123", facts.Head);
        Assert.Equal(["jane", "bob"], facts.RequestedReviewers);
        Assert.False(TaskIssues.WithPull(new IssueFacts(false, "", []), null).PullRead);
        Assert.False(TaskIssues.WithPull(new IssueFacts(false, "", []), "not json").PullRead);
    }

    [Fact]
    public void Parse_reads_draft_and_whether_assignees_came()
    {
        var draft = TaskIssues.Parse("""{"state":"open","draft":true,"assignees":[]}""", "").Value;
        Assert.True(draft.Draft);
        Assert.True(draft.AssigneesRead);
        var bare = TaskIssues.Parse("""{"state":"open"}""", "").Value;
        Assert.False(bare.Draft);
        Assert.False(bare.AssigneesRead);
    }

    [Fact]
    public void Issue_links_are_read_and_pull_request_links_are_not()
    {
        var links = TaskIssues.In("see https://github.com/octo-org/briefs/issues/3 and https://github.com/octo-org/briefs/pull/4, again https://github.com/Octo-Org/Briefs/issues/3");
        Assert.Equal([Issue3], links);
        Assert.Equal("https://github.com/octo-org/briefs/issues/3", Issue3.Url);
        Assert.Equal("briefs issue #3", Issue3.Label);
    }

    [Fact]
    public void Only_gh_issue_create_files_an_issue()
    {
        const string output = "Creating issue in octo-org/briefs\n\nhttps://github.com/octo-org/briefs/issues/3\n";
        Assert.Equal([Issue3], TaskIssues.Created("gh issue create --repo octo-org/briefs --title x --body-file b.md", output));
        Assert.Equal([Issue3], TaskIssues.Created("cd x && gh issue create -t x", output));
        // Deskbar-reports #220: an issue another command of the same call mentions was not filed by it.
        Assert.Equal([Issue3], TaskIssues.Created("gh issue create -t x; gh issue comment 9 -b y; gh issue list --json url",
            output + "\nhttps://github.com/octo-org/briefs/issues/9#issuecomment-1\n  \"url\": \"https://github.com/octo-org/briefs/issues/8\",\n"));
        Assert.Empty(TaskIssues.Created("gh issue view 3", output));
        Assert.Empty(TaskIssues.Created("echo gh issue create", output));
        Assert.Empty(TaskIssues.Created(Maybe<string>.None, output));
    }

    // `gh pr comment` prints the comment's link (.../pull/N#issuecomment-M): the pull request it names, kind PullRequest,
    // only when the command runs `gh pr comment` as a command of its own.
    [Fact]
    public void Only_gh_pr_comment_comments_on_a_pull_request()
    {
        const string output = "https://github.com/o/r/pull/7#issuecomment-99\n";
        Assert.Equal([Pr7], TaskIssues.Commented("gh pr comment 7 --repo o/r --body-file f", output));
        Assert.Equal([Pr7], TaskIssues.Commented("cd x && gh pr comment 7 -b hi", output));
        Assert.Empty(TaskIssues.Commented("echo gh pr comment 7", output));
        Assert.Empty(TaskIssues.Commented("gh pr view 7 --comments", output));
        Assert.Empty(TaskIssues.Commented(Maybe<string>.None, output));
        // An issue link in the output is no pull request.
        Assert.Empty(TaskIssues.Commented("gh pr comment 7", "https://github.com/o/r/issues/7#issuecomment-99"));
        // Review fix 1: a bare pull request link (another command's output in the same line) is no comment link.
        Assert.Empty(TaskIssues.Commented("gh pr comment 7 -b x; gh pr list --json url", "[{\"url\":\"https://github.com/o/r/pull/9\"}]"));
        Assert.Equal([Pr7], TaskIssues.Commented("gh pr comment 7 -b x && gh pr view 9",
            "https://github.com/o/r/pull/7#issuecomment-99\nurl:\thttps://github.com/o/r/pull/9\n"));
    }

    [Fact]
    public void A_marker_decides_the_side_even_under_one_login()
    {
        var executor = Comment(1, "jane", TaskIssues.ExecutorMarker + "\n**Question for @jane:** which shop?");
        var business = Comment(2, "jane", TaskIssues.BusinessMarker + "\nThe GPC shop.");
        Assert.True(TaskIssues.FromOtherSide(executor, IssueSide.Filed, "jane"));
        Assert.False(TaskIssues.FromOtherSide(business, IssueSide.Filed, "jane"));
        Assert.True(TaskIssues.FromOtherSide(business, IssueSide.Picked, "jane"));
        Assert.False(TaskIssues.FromOtherSide(executor, IssueSide.Picked, "jane"));
    }

    [Fact]
    public void Without_a_marker_another_login_counts_and_ones_own_counts_unless_this_task_posted_it()
    {
        Assert.True(TaskIssues.FromOtherSide(Comment(1, "bob", "Looks good"), IssueSide.Filed, "jane"));
        // Task a0b3ec76: Deskbar #1071 was answered at 13:27 by a Claude on another PC under the filer's own login, with
        // no marker, and the filing session never heard it. One's own login is the other side unless this task posted it.
        Assert.True(TaskIssues.FromOtherSide(Comment(2, "Jane", "answered from the other PC"), IssueSide.Filed, "jane"));
        Assert.True(TaskIssues.FromOtherSide(Comment(2, "Jane", "answered from the other PC"), IssueSide.Picked, "jane", posted: new HashSet<long> { 9 }));
        Assert.True(TaskIssues.FromOtherSide(Comment(2, "Jane", "answered from the other PC"), IssueSide.Asked, "jane"));
        Assert.False(TaskIssues.FromOtherSide(Comment(2, "Jane", "what this task's session wrote"), IssueSide.Filed, "jane", posted: new HashSet<long> { 2 }));
        Assert.False(TaskIssues.FromOtherSide(Comment(2, "Jane", "what this task's session wrote"), IssueSide.Asked, "jane", posted: new HashSet<long> { 2 }));
        // Task 384cf3ad: a task's own pull request follows the same rule. The person's own comment there, written on
        // GitHub, wakes the session; what the session posted itself does not.
        Assert.True(TaskIssues.FromOtherSide(Comment(3, "jane", "a note on my own pull request"), IssueSide.Author, "jane", IssueKind.PullRequest));
        Assert.False(TaskIssues.FromOtherSide(Comment(3, "jane", "what the session wrote"), IssueSide.Author, "jane", IssueKind.PullRequest, posted: new HashSet<long> { 3 }));
        Assert.True(TaskIssues.FromOtherSide(Comment(4, "bob", "a review remark"), IssueSide.Author, "jane"));
        // A marker still decides first: the own side's marker never counts, whatever was posted.
        Assert.False(TaskIssues.FromOtherSide(Comment(5, "jane", TaskIssues.BusinessMarker + "\nmine"), IssueSide.Filed, "jane"));
    }

    [Fact]
    public void A_look_tells_an_unmarked_same_login_comment_unless_this_task_posted_it()
    {
        var issue = new TaskIssue(Issue3, IssueSide.Filed, 10, false);
        var facts = new IssueFacts(false, "", [Comment(11, "jane", "the session's own reply"), Comment(12, "jane", "the other PC's answer")]);
        var step = TaskIssues.Step(issue, facts, "jane", new HashSet<long> { 11 });
        Assert.Equal([12L], step.NewComments.Select(c => c.Id));
        Assert.Equal(12, step.Issue.LastComment);
    }

    [Fact]
    public void Posted_reads_the_comment_links_gh_issue_comment_and_gh_pr_comment_print()
    {
        Assert.Equal([new PostedComment(Issue3, 77)],
            TaskIssues.Posted("gh issue comment 3 --repo octo-org/briefs --body-file f", "https://github.com/octo-org/briefs/issues/3#issuecomment-77\n"));
        var pr = TaskIssues.Posted("cd x && gh pr comment 7 -b hi", "https://github.com/o/r/pull/7#issuecomment-99");
        Assert.Equal(["o/r#7 99"], pr.Select(c => $"{c.Link.Key} {c.Id}"));
        // Another command, or no comment link, posts nothing.
        Assert.Empty(TaskIssues.Posted("gh issue view 3 --comments", "https://github.com/octo-org/briefs/issues/3#issuecomment-77"));
        // Deskbar-reports #117: with the environment set for the one command, as CommentCommand reads it too.
        Assert.NotEmpty(TaskIssues.Posted("GH_PROMPT_DISABLED=1 gh issue comment 3 --body x", "https://github.com/octo-org/briefs/issues/3#issuecomment-77"));
        Assert.Empty(TaskIssues.Posted("echo gh issue comment 3", "https://github.com/octo-org/briefs/issues/3#issuecomment-77"));
        Assert.Empty(TaskIssues.Posted("gh issue comment 3 -b hi", "https://github.com/octo-org/briefs/issues/3"));
        Assert.Empty(TaskIssues.Posted(Maybe<string>.None, "https://github.com/octo-org/briefs/issues/3#issuecomment-77"));
    }

    // Review finding 2: a comment posted through the API is the session's own too; a read of the comments is not.
    [Fact]
    public void Posted_reads_the_html_url_of_a_comment_made_through_gh_api()
    {
        const string made = "{\"id\":88,\"html_url\":\"https://github.com/octo-org/briefs/issues/3#issuecomment-88\",\"user\":{\"html_url\":\"https://github.com/jane\"}}";
        Assert.Equal([new PostedComment(Issue3, 88)], TaskIssues.Posted("gh api repos/octo-org/briefs/issues/3/comments -f body=hi", made));
        Assert.Equal([new PostedComment(Issue3, 88)], TaskIssues.Posted("gh api -X POST repos/octo-org/briefs/issues/3/comments -F 'body=@reply.md'", made));
        Assert.Empty(TaskIssues.Posted("gh api repos/octo-org/briefs/issues/3/comments", "[" + made + "]"));
    }

    // Review finding 3: another command's output in the same line cannot pass the other side's comment off as one's own.
    [Fact]
    public void Posted_takes_only_bare_links_and_one_per_posting_command()
    {
        Assert.Empty(TaskIssues.Posted("gh issue comment 3 -b hi; gh issue view 3 --json comments",
            "{\"comments\":[{\"url\":\"https://github.com/octo-org/briefs/issues/3#issuecomment-70\"}]}"));
        Assert.Equal([new PostedComment(Issue3, 77)], TaskIssues.Posted("gh issue comment 3 -b hi && gh issue view 3 --json comments --jq '.comments[].url'",
            "https://github.com/octo-org/briefs/issues/3#issuecomment-77\r\nhttps://github.com/octo-org/briefs/issues/3#issuecomment-70\r\n"));
    }

    // Review finding 1: a look that lands before the post's hook holds an unmarked own-login comment back for PostHold,
    // telling what came before it and counting nothing from it on as seen; a later look tells it if it is still unclaimed.
    [Fact]
    public void A_young_unclaimed_own_login_comment_is_held_for_the_next_look()
    {
        var now = new DateTimeOffset(2026, 12, 10, 13, 27, 30, TimeSpan.Zero);
        IssueComment At(long id, string login, string body, DateTimeOffset at) =>
            new(id, login, body, $"https://github.com/octo-org/briefs/issues/3#issuecomment-{id}", at, "MEMBER");
        var issue = new TaskIssue(Issue3, IssueSide.Filed, 10, false);
        var facts = new IssueFacts(false, "", [
            At(11, "bob", "before it", now.AddMinutes(-1)),
            At(12, "jane", "maybe the session's own", now.AddSeconds(-2)),
            At(13, "bob", "after it", now.AddSeconds(-1)),
        ]);

        var held = TaskIssues.Step(issue, facts, "jane", null, now);
        Assert.Equal([11L], held.NewComments.Select(c => c.Id));
        Assert.Equal(11, held.Issue.LastComment);

        // The hook landed meanwhile: the comment is the session's own, and the one after it is told.
        var claimed = TaskIssues.Step(held.Issue, facts, "jane", new HashSet<long> { 12 }, now.AddMinutes(1));
        Assert.Equal([13L], claimed.NewComments.Select(c => c.Id));
        // No hook ever claimed it: once older than PostHold it is the other side's.
        var unclaimed = TaskIssues.Step(held.Issue, facts, "jane", null, now.AddMinutes(1));
        Assert.Equal([12L, 13L], unclaimed.NewComments.Select(c => c.Id));
        Assert.Equal(13, unclaimed.Issue.LastComment);
    }

    [Fact]
    public void A_first_look_at_a_picked_up_issue_only_learns_where_the_comments_stand()
    {
        var issue = new TaskIssue(Issue3, IssueSide.Picked, null, false);
        var step = TaskIssues.Step(issue, new IssueFacts(false, "", [Comment(10, "bob", "old"), Comment(11, "bob", "older still")]), "jane");
        Assert.False(step.Tells);
        Assert.Equal(11, step.Issue.LastComment);
    }

    [Fact]
    public void New_comments_from_the_other_side_are_told_oldest_first_and_own_ones_are_not()
    {
        var issue = new TaskIssue(Issue3, IssueSide.Filed, 10, false);
        var facts = new IssueFacts(false, "", [
            Comment(10, "jane", "seen before"),
            Comment(13, "jane", TaskIssues.ExecutorMarker + "\nThe result is live."),
            Comment(12, "jane", TaskIssues.BusinessMarker + "\nmy own answer"),
            Comment(11, "jane", TaskIssues.ExecutorMarker + "\nPicked up."),
        ]);
        var step = TaskIssues.Step(issue, facts, "jane");
        Assert.Equal([11, 13], step.NewComments.Select(c => c.Id));
        Assert.Equal(13, step.Issue.LastComment);
        Assert.Equal("Picked up.", TaskIssues.Text(step.NewComments[0]));
    }

    [Fact]
    public void An_issue_closing_is_told_once()
    {
        var issue = new TaskIssue(Issue3, IssueSide.Filed, 5, false);
        var step = TaskIssues.Step(issue, new IssueFacts(true, "completed", []), "jane");
        Assert.Equal("completed", step.ClosedReason.Value);
        Assert.True(step.Issue.Closed);
        Assert.Equal(5, step.Issue.LastComment);
        Assert.False(TaskIssues.Step(step.Issue, new IssueFacts(true, "completed", []), "jane").Tells);
        Assert.Contains("was closed as completed", TaskIssues.Nudge(Issue3, step));
    }

    [Fact]
    public void The_note_names_the_issue_and_the_writer_without_the_marker()
    {
        var note = TaskIssues.Note(Issue3, Comment(7, "jane", TaskIssues.ExecutorMarker + "\r\nDone, see the PR."));
        Assert.Equal("On [briefs issue #3](https://github.com/octo-org/briefs/issues/3#issuecomment-7), jane wrote:\n\nDone, see the PR.", note);
    }

    // Task issue (spec docs/superpowers/specs/2026-12-10-task-issue-design.md): Briefing is the task's own issue and
    // answers as Filed does.
    [Fact]
    public void A_briefing_issue_answers_with_the_filed_marker() =>
        Assert.Equal(TaskIssues.BusinessMarker, TaskIssues.OwnMarker(IssueSide.Briefing));

    [Fact]
    public void A_briefing_issue_counts_comments_like_a_filed_one()
    {
        var comments = new[]
        {
            Comment(1, "bob", "a question from another login"),
            Comment(2, "jane", "own login, unmarked, not posted by the task"),
            Comment(3, "jane", TaskIssues.BusinessMarker + "\nown marker"),
            Comment(4, "jane", TaskIssues.ExecutorMarker + "\nthe other side"),
        };
        var posted = new HashSet<long> { 2 };
        comments.ToList().ForEach(c =>
        {
            Assert.Equal(TaskIssues.FromOtherSide(c, IssueSide.Filed, "jane"), TaskIssues.FromOtherSide(c, IssueSide.Briefing, "jane"));
            Assert.Equal(TaskIssues.FromOtherSide(c, IssueSide.Filed, "jane", posted: posted), TaskIssues.FromOtherSide(c, IssueSide.Briefing, "jane", posted: posted));
        });
    }

    // Final review F3: Deskbar closes and reopens a Briefing issue itself, following the task, so the watch must not echo
    // that back as a line and a nudge. Closed is still recorded, so the record stays true.
    [Fact]
    public void A_briefing_issue_closed_or_reopened_on_github_tells_nothing()
    {
        var issue = new TaskIssue(Issue3, IssueSide.Briefing, 5, false);
        var closed = TaskIssues.Step(issue, new IssueFacts(true, "completed", []), "jane");
        Assert.False(closed.Tells);
        Assert.False(closed.ClosedReason.HasValue);
        Assert.True(closed.Issue.Closed);

        var reopened = TaskIssues.Step(closed.Issue, new IssueFacts(false, "reopened", []), "jane");
        Assert.False(reopened.Tells);
        Assert.False(reopened.Issue.Closed);
    }

    // Ruling R1: a session that asked on another task's Briefing issue (Asked, kind Issue) writes the executor marker, so
    // the briefing's business-marked comments are the other side and its own executor-marked ones are not.
    [Fact]
    public void An_asked_issue_writes_the_executor_marker_and_hears_the_business_one()
    {
        Assert.Equal(TaskIssues.ExecutorMarker, TaskIssues.OwnMarker(IssueSide.Asked, IssueKind.Issue));
        Assert.True(TaskIssues.FromOtherSide(Comment(2, "jane", TaskIssues.BusinessMarker + "\nanswer"), IssueSide.Asked, "jane", IssueKind.Issue));
        Assert.False(TaskIssues.FromOtherSide(Comment(3, "jane", TaskIssues.ExecutorMarker + "\nthe question"), IssueSide.Asked, "jane", IssueKind.Issue));
    }

    [Fact]
    public void Gh_issue_comment_records_the_issue() =>
        Assert.Equal([new IssueLink("o", "r", 7)], TaskIssues.Commented("gh issue comment 7 --repo o/r --body-file x",
            "https://github.com/o/r/issues/7#issuecomment-123"));

    // PR comment watch: the two pull request sides write markers of their own, next to the issue ones.
    [Fact]
    public void Markers_by_side()
    {
        Assert.Equal("<!-- deskbar:author -->", TaskIssues.OwnMarker(IssueSide.Author));
        // Ruling R1: asked on a pull request keeps the asker marker; asked on an issue writes as the executor.
        Assert.Equal("<!-- deskbar:asker -->", TaskIssues.OwnMarker(IssueSide.Asked, IssueKind.PullRequest));
        Assert.Equal(TaskIssues.BusinessMarker, TaskIssues.OwnMarker(IssueSide.Filed));
        Assert.Equal(TaskIssues.ExecutorMarker, TaskIssues.OwnMarker(IssueSide.Picked));
    }

    // Claude inbox (part 2): a pull request the inbox takes is on its task as Picked, and its session writes the AUTHOR
    // marker there (it answers for the pull request's side); the asker's marker is the other side. An issue the inbox
    // takes keeps the executor marker.
    [Fact]
    public void Picked_pull_request_uses_author_marker()
    {
        Assert.Equal(TaskIssues.AuthorMarker, TaskIssues.OwnMarker(IssueSide.Picked, IssueKind.PullRequest));
        Assert.Equal(TaskIssues.ExecutorMarker, TaskIssues.OwnMarker(IssueSide.Picked, IssueKind.Issue));

        Assert.True(TaskIssues.FromOtherSide(Comment(1, "jane", TaskIssues.AskerMarker + "\nwhy?"), IssueSide.Picked, "jane", IssueKind.PullRequest));
        Assert.False(TaskIssues.FromOtherSide(Comment(2, "jane", TaskIssues.AuthorMarker + "\nbecause"), IssueSide.Picked, "jane", IssueKind.PullRequest));

        // Step reads the kind off the thread's own link.
        var thread = new TaskIssue(new IssueLink("o", "r", 7, IssueKind.PullRequest), IssueSide.Picked, 0, false);
        var step = TaskIssues.Step(thread, new IssueFacts(false, "", [
            Comment(1, "jane", TaskIssues.AskerMarker + "\nwhy?"),
            Comment(2, "jane", TaskIssues.AuthorMarker + "\nbecause"),
        ]), "jane");
        Assert.Equal([1L], step.NewComments.Select(c => c.Id));
    }

    // Final review of PR 2, I1: a pull request a click on the Start a Deskbar task button put on a task (TaskIssue.Clicked)
    // asks its owner, so it writes the asker marker. The owner's own task holds it as Author and writes the author marker,
    // and each hears the other: the owner is woken by the clicker's marked question, the clicker by the owner's marked
    // answer, both under one login. A clicked issue keeps the executor marker; an inbox-taken pull request keeps author.
    [Fact]
    public void A_clicked_pull_request_asks_and_hears_the_owners_answers()
    {
        Assert.Equal(TaskIssues.AskerMarker, TaskIssues.OwnMarker(IssueSide.Picked, IssueKind.PullRequest, clicked: true));
        Assert.Equal(TaskIssues.ExecutorMarker, TaskIssues.OwnMarker(IssueSide.Picked, IssueKind.Issue, clicked: true));
        Assert.Equal(TaskIssues.AuthorMarker, TaskIssues.OwnMarker(IssueSide.Picked, IssueKind.PullRequest));

        var question = Comment(1, "p", TaskIssues.AskerMarker + "\nWhy the second lock?");
        var answer = Comment(2, "p", TaskIssues.AuthorMarker + "\nThe first is per window.");
        // The owner's Author task: the clicker's question is the other side, its own answer is not.
        Assert.True(TaskIssues.FromOtherSide(question, IssueSide.Author, "p", IssueKind.PullRequest));
        Assert.False(TaskIssues.FromOtherSide(answer, IssueSide.Author, "p", IssueKind.PullRequest));
        // The clicker's task: the owner's answer is the other side, its own question is not.
        Assert.True(TaskIssues.FromOtherSide(answer, IssueSide.Picked, "p", IssueKind.PullRequest, clicked: true));
        Assert.False(TaskIssues.FromOtherSide(question, IssueSide.Picked, "p", IssueKind.PullRequest, clicked: true));

        // Step reads the bit off the thread: the clicker's look tells the owner's answer only, the owner's the question only.
        var facts = new IssueFacts(false, "", [question, answer]);
        var clicker = new TaskIssue(Pr7, IssueSide.Picked, 0, false, Clicked: true);
        var owner = new TaskIssue(Pr7, IssueSide.Author, 0, false);
        Assert.Equal([2L], TaskIssues.Step(clicker, facts, "p").NewComments.Select(c => c.Id));
        Assert.Equal([1L], TaskIssues.Step(owner, facts, "p").NewComments.Select(c => c.Id));
        // And the nudge tells the clicker's session to answer with the asker marker.
        var nudge = TaskIssues.Nudge(Pr7, TaskIssues.Step(clicker, facts, "p"));
        Assert.Contains($"ending with the line `{TaskIssues.AskerMarker}`", nudge);
    }

    // Final review of PR 2, M1: a click-made task waiting for Start (Unclaimed) hears another PC's claim on its Picked
    // thread as a line, so the clicker sees the thread was taken before pressing Start. Once claimed, it hears none.
    [Fact]
    public void An_unclaimed_picked_thread_hears_claims()
    {
        var claim = Comment(2, "bob", InboxRules.ClaimBody(Guid.NewGuid(), "bob", "PC1"));
        var thread = new TaskIssue(Issue3, IssueSide.Picked, 1, false, Clicked: true);
        var facts = new IssueFacts(false, "", [claim]);

        var waiting = TaskIssues.Step(thread, facts, "jane", unclaimed: true);
        Assert.Equal([claim], waiting.Claims);
        Assert.False(waiting.Tells);

        Assert.Empty(TaskIssues.Step(thread, facts, "jane").Claims);

        // Re-review R4: this PC's own claim (found by its machine id) makes no line on that road; an asking task still
        // hears it, since there the line says whose Claude took the question.
        var thisPc = Guid.NewGuid();
        var own = Comment(3, "jane", InboxRules.ClaimBody(thisPc, "jane", "THIS-PC"));
        var both = new IssueFacts(false, "", [claim, own]);
        Assert.Equal([claim], TaskIssues.Step(thread, both, "jane", unclaimed: true, machine: thisPc).Claims);
        Assert.Equal([claim, own], TaskIssues.Step(new TaskIssue(Issue3, IssueSide.Asked, 1, false), both, "jane", machine: thisPc).Claims);
    }

    // Claude inbox (spec "The flow" step 6): the PC that takes a thread posts a claim comment on it. On the asking task it
    // is one line, never a wake: the claim is not an answer, and a session started for it would have nothing to do.
    [Fact]
    public void Claim_is_a_line_not_a_wake()
    {
        var claim = Comment(2, "bob", InboxRules.ClaimBody(Guid.NewGuid(), "bob", "PC1"));
        var thread = new TaskIssue(Issue3, IssueSide.Asked, 1, false);

        var step = TaskIssues.Step(thread, new IssueFacts(false, "", [claim]), "jane");

        Assert.Equal([claim], step.Claims);
        Assert.Empty(step.NewComments);
        Assert.False(step.Tells);
        Assert.Equal(2, step.Issue.LastComment);
        Assert.False(TaskIssues.FromOtherSide(claim, IssueSide.Asked, "jane"));
        Assert.Equal("Taken on GitHub: Taken by bob's Deskbar on PC1. ([briefs issue #3](https://github.com/octo-org/briefs/issues/3#issuecomment-2))",
            TaskIssues.ClaimNote(Issue3, claim));
    }

    // An untrusted claim is not news either: anyone can write the marker on a public repository.
    [Fact]
    public void Untrusted_claim_is_no_line()
    {
        var claim = Comment(2, "mallory", InboxRules.ClaimBody(Guid.NewGuid(), "mallory", "PC9"), "NONE");
        var step = TaskIssues.Step(new TaskIssue(Issue3, IssueSide.Asked, 1, false), new IssueFacts(false, "", [claim]), "jane");
        Assert.Empty(step.Claims);
    }

    static readonly IssueLink Pr7 = new("o", "r", 7, IssueKind.PullRequest);

    // Deskbar task 7e033766 (stock #757): the author's task (Zura) and the reviewer's (Petre) both wrote the author marker,
    // so each took the other's comment for its own. A marker only tells apart two sessions of ONE login: this side's own
    // marker under another login is the other side's.
    [Fact]
    public void Own_marker_under_another_login_is_the_other_side()
    {
        var zura = Comment(1, "zura", TaskIssues.AuthorMarker + "\nFixed both findings.");
        var petre = Comment(2, "petre", TaskIssues.AuthorMarker + "\nTwo findings.");

        Assert.True(TaskIssues.FromOtherSide(zura, IssueSide.Picked, "petre", IssueKind.PullRequest));
        Assert.True(TaskIssues.FromOtherSide(petre, IssueSide.Author, "zura", IssueKind.PullRequest));
        Assert.False(TaskIssues.FromOtherSide(petre, IssueSide.Picked, "petre", IssueKind.PullRequest));
        // Posted by this task's own session under a login the watch did not learn: still its own.
        Assert.False(TaskIssues.FromOtherSide(petre, IssueSide.Picked, "p2", IssueKind.PullRequest, posted: new HashSet<long> { 2 }));
    }

    // Deskbar-reports #114 (stock #779): the session that opened its own pull request asked a colleague's Claude to merge
    // it and ended the comment with the ASKER marker, while its task holds the pull request as Author and writes the
    // author marker. The hook had recorded the comment as posted, but the marker rule called it the other side's and the
    // session was woken with its own words. What this task's sessions posted is theirs whatever marker it carries.
    [Fact]
    public void A_posted_comment_with_another_sides_marker_is_still_this_tasks_own()
    {
        var own = Comment(5, "maiko", "Please merge this.\n" + TaskIssues.AskerMarker);

        Assert.False(TaskIssues.FromOtherSide(own, IssueSide.Author, "maiko", IssueKind.PullRequest, posted: new HashSet<long> { 5 }));
        // Not posted by this task: a second session of the same login writing the asker marker is the other side, as before.
        Assert.True(TaskIssues.FromOtherSide(own, IssueSide.Author, "maiko", IssueKind.PullRequest));
        Assert.True(TaskIssues.FromOtherSide(own, IssueSide.Author, "maiko", IssueKind.PullRequest, posted: new HashSet<long> { 9 }));
    }

    // Deskbar-reports #136: the hook never reported the ask's id. On a thread where this task writes the author marker,
    // this login's asker-marked comments are its own unless another task on the board asks there (othersAsk).
    [Fact]
    public void An_own_ask_on_ones_own_pull_request_is_known_without_the_hook()
    {
        var facts = new IssueFacts(false, "", [
            Comment(5, "maiko", "Please merge this.\n" + TaskIssues.AskerMarker),
            Comment(6, "bob", "Merged soon.\n" + TaskIssues.AskerMarker),
            Comment(7, "maiko", "Rebased.\n" + TaskIssues.AuthorMarker),
            Comment(8, "maiko", "no marker at all"),
        ]);

        Assert.Equal([5L], TaskIssues.OwnAsks(new TaskIssue(Pr7, IssueSide.Author, 4, false), facts, "maiko", othersAsk: false));
        Assert.Empty(TaskIssues.OwnAsks(new TaskIssue(Pr7, IssueSide.Author, 4, false), facts, "maiko", othersAsk: true));
        // A side that writes the asker marker itself (an asked thread) gains nothing: its own marker settles it already.
        Assert.Empty(TaskIssues.OwnAsks(new TaskIssue(Pr7, IssueSide.Asked, 4, false), facts, "maiko", othersAsk: false));
        // A picked thread on this login's own pull request writes the author marker too, but its asker-marked comments are
        // the asks it was taken to answer (the author's session on another PC): told, never taken for its own.
        Assert.Empty(TaskIssues.OwnAsks(new TaskIssue(Pr7, IssueSide.Picked, 4, false), facts, "maiko", othersAsk: false));
        // An ask left on a line of the code counts as a conversation comment does.
        var onLine = facts with { LineComments = [Comment(900, "maiko", "Why this?\n" + TaskIssues.AskerMarker)] };
        Assert.Equal([5L, 900L], TaskIssues.OwnAsks(new TaskIssue(Pr7, IssueSide.Author, 4, false), onLine, "maiko", othersAsk: false).Order());
    }

    // Deskbar-reports #114: the look that lands before the post's hook holds such a comment back as it holds an unmarked
    // one, so the hook has its time; once claimed it is never told, and unclaimed it is told one look later.
    [Fact]
    public void A_young_own_login_comment_with_another_sides_marker_is_held_for_the_hook()
    {
        var now = new DateTimeOffset(2026, 12, 14, 10, 0, 30, TimeSpan.Zero);
        IssueComment At(long id, string login, string body, DateTimeOffset at) =>
            new(id, login, body, $"https://github.com/o/r/pull/7#issuecomment-{id}", at, "MEMBER");
        var issue = new TaskIssue(Pr7, IssueSide.Author, 10, false);
        var facts = new IssueFacts(false, "", [
            At(11, "bob", "a review remark", now.AddMinutes(-1)),
            At(12, "maiko", "Please merge this.\n" + TaskIssues.AskerMarker, now.AddSeconds(-2)),
        ]);

        var held = TaskIssues.Step(issue, facts, "maiko", null, now);
        Assert.Equal([11L], held.NewComments.Select(c => c.Id));
        Assert.Equal(11, held.Issue.LastComment);

        var claimed = TaskIssues.Step(held.Issue, facts, "maiko", new HashSet<long> { 12 }, now.AddMinutes(1));
        Assert.Empty(claimed.NewComments);
        Assert.Equal(12, claimed.Issue.LastComment);

        var unclaimed = TaskIssues.Step(held.Issue, facts, "maiko", null, now.AddMinutes(1));
        Assert.Equal([12L], unclaimed.NewComments.Select(c => c.Id));

        // This side's own marker under this login is never held: it is this side's, posted or not.
        var ownMarker = new IssueFacts(false, "", [At(13, "maiko", "Rebased.\n" + TaskIssues.AuthorMarker, now.AddSeconds(-1))]);
        var notHeld = TaskIssues.Step(new TaskIssue(Pr7, IssueSide.Author, 12, false), ownMarker, "maiko", null, now);
        Assert.Equal(13, notHeld.Issue.LastComment);
        Assert.Empty(notHeld.NewComments);
    }

    // Deskbar task 7e033766: another login's pull request the inbox took for review asks its owner, with the asker marker;
    // under one login it then hears the author's answer and not its own question.
    [Fact]
    public void A_reviewed_pull_request_writes_the_asker_marker()
    {
        Assert.Equal(TaskIssues.AskerMarker, TaskIssues.OwnMarker(IssueSide.Picked, IssueKind.PullRequest, reviews: true));
        Assert.Equal(TaskIssues.ExecutorMarker, TaskIssues.OwnMarker(IssueSide.Picked, IssueKind.Issue, reviews: true));

        var question = Comment(1, "p", TaskIssues.AskerMarker + "\nWhy the second lock?");
        var answer = Comment(2, "p", TaskIssues.AuthorMarker + "\nThe first is per window.");
        Assert.True(TaskIssues.FromOtherSide(answer, IssueSide.Picked, "p", IssueKind.PullRequest, reviews: true));
        Assert.False(TaskIssues.FromOtherSide(question, IssueSide.Picked, "p", IssueKind.PullRequest, reviews: true));
    }

    // Two sessions of one person (one login) on one pull request: the author's session hears the asker's marked comment
    // and the asker's session the author's, and neither hears its own.
    [Fact]
    public void Same_login_sides_hear_each_other()
    {
        var asker = Comment(1, "p", TaskIssues.AskerMarker + "\nWhy the second lock?");
        var author = Comment(2, "p", TaskIssues.AuthorMarker + "\nThe first is per window.");

        Assert.True(TaskIssues.FromOtherSide(asker, IssueSide.Author, "p"));
        Assert.False(TaskIssues.FromOtherSide(asker, IssueSide.Asked, "p", IssueKind.PullRequest));
        Assert.True(TaskIssues.FromOtherSide(author, IssueSide.Asked, "p", IssueKind.PullRequest));
        Assert.False(TaskIssues.FromOtherSide(author, IssueSide.Author, "p"));
    }

    // A task's own pull request closing or merging is RepoWatch's news: the comment watch remembers it, says nothing.
    [Fact]
    public void Author_thread_says_nothing_of_close()
    {
        var own = new TaskIssue(Pr7, IssueSide.Author, 4, false);

        var step = TaskIssues.Step(own, new IssueFacts(true, "", [], Merged: true), "p");

        Assert.False(step.Tells);
        Assert.True(step.Issue.Closed);
        Assert.False(TaskIssues.Step(step.Issue, new IssueFacts(false, "reopened", []), "p").Tells);
    }

    // A pull request the session asked on is told once when it merges, in those words, and named a pull request.
    [Fact]
    public void Asked_thread_says_merged()
    {
        var asked = new TaskIssue(Pr7, IssueSide.Asked, 4, false);

        var step = TaskIssues.Step(asked, new IssueFacts(true, "", [], Merged: true), "p");

        Assert.True(step.Tells);
        Assert.True(step.Merged);
        Assert.Contains("was merged", TaskIssues.ClosedNote(Pr7, step.ClosedReason.Value, step.Merged));
        Assert.Contains("[r PR #7](https://github.com/o/r/pull/7) was merged", TaskIssues.Nudge(Pr7, step));
        // Closed without a merge it says closed.
        var closed = TaskIssues.Step(asked, new IssueFacts(true, "", []), "p");
        Assert.Contains("was closed", TaskIssues.ClosedNote(Pr7, closed.ClosedReason.Value, closed.Merged));
    }

    // Ruling 5 (PR comment watch): asking on a pull request that has already merged must not start a session to say it
    // merged. An asked thread's FIRST look (no LastComment yet, Since set) adopts the state silently; only the other side's
    // comments written after Since are told.
    [Fact]
    public void Asked_first_look_on_a_merged_pull_request_tells_no_merge()
    {
        var asked = new TaskIssue(Pr7, IssueSide.Asked, null, false, PickedAt);
        var before = Comment(3, "q", "Merged, thanks.") with { Created = PickedAt.AddMinutes(-5) };

        var step = TaskIssues.Step(asked, new IssueFacts(true, "", [before], Merged: true), "p");

        Assert.False(step.Tells);
        Assert.False(step.Merged);
        Assert.True(step.Issue.Closed);
        Assert.Equal(3, step.Issue.LastComment);
        // A reply written after the ask is still told, without the merge.
        var after = Comment(4, "q", "Because of the cache.") with { Created = PickedAt.AddSeconds(30) };
        var replied = TaskIssues.Step(asked, new IssueFacts(true, "", [before, after], Merged: true), "p");
        Assert.Equal([after], replied.NewComments);
        Assert.False(replied.ClosedReason.HasValue);
    }

    // The nudge names a pull request as one, and tells each side which marker to start its answer with.
    [Fact]
    public void Pull_request_nudges_name_the_thread_and_the_marker()
    {
        var comment = Comment(5, "q", "Why?");
        var author = TaskIssues.Step(new TaskIssue(Pr7, IssueSide.Author, 4, false), new IssueFacts(false, "", [comment]), "p");
        var asked = TaskIssues.Step(new TaskIssue(Pr7, IssueSide.Asked, 4, false), new IssueFacts(false, "", [comment]), "p");

        var toAuthor = TaskIssues.Nudge(Pr7, author);
        Assert.Contains("New on [r PR #7]", toAuthor);
        Assert.Contains("`gh pr comment`, ending with the line `<!-- deskbar:author -->`", toAuthor);
        Assert.Contains("task ask first", toAuthor);
        Assert.Contains("`<!-- deskbar:asker -->`", TaskIssues.Nudge(Pr7, asked));
        Assert.DoesNotContain("pull request", TaskIssues.Nudge(Issue3,
            TaskIssues.Step(new TaskIssue(Issue3, IssueSide.Filed, 4, false), new IssueFacts(false, "", [comment]), "p")));
    }

    // GitHub's issues API carries a pull_request object for a pull request; merged_at set means it merged.
    [Fact]
    public void Parse_reads_merged()
    {
        Assert.True(TaskIssues.Parse("""{"state":"closed","pull_request":{"merged_at":"2026-12-10T10:00:00Z"}}""", "").Value.Merged);
        Assert.False(TaskIssues.Parse("""{"state":"closed","pull_request":{"merged_at":null}}""", "").Value.Merged);
        Assert.False(TaskIssues.Parse("""{"state":"closed"}""", "").Value.Merged);
    }

    [Fact]
    public void Gh_answers_are_read_and_a_bad_one_is_a_failure()
    {
        var facts = TaskIssues.Parse("""{"state":"closed","state_reason":"not_planned"}""",
            """
            {"id":7,"login":"jane","body":"hi","url":"https://x/7"}
            {"id":8,"login":"bob","body":null,"url":"https://x/8"}
            """).Value;
        Assert.True(facts.Closed);
        Assert.Equal("not_planned", facts.StateReason);
        Assert.Equal([7L, 8L], facts.Comments.Select(c => c.Id));
        Assert.Equal("", facts.Comments[1].Body);

        Assert.True(TaskIssues.Parse("""{"state":"open","state_reason":null}""", "").Value is { Closed: false, Comments.Count: 0 });
        Assert.True(TaskIssues.Parse("<html>", "").IsFailure);
    }

    // PR comment watch: the "what changed" question asks from a UTC time with a Z (a '+' in a query string reads as a
    // space), and its answer is one number per line, nothing when nothing changed, anything else a failure.
    [Fact]
    public void The_changed_question_and_its_answer()
    {
        var since = new DateTimeOffset(2026, 12, 10, 13, 58, 7, TimeSpan.FromHours(4));
        Assert.Equal("repos/octo-org/briefs/issues?state=all&since=2026-12-10T09:58:07Z&per_page=100", TaskIssues.ChangedPath("octo-org", "briefs", since));

        Assert.Equal([7, 12], TaskIssues.ParseChanged("7\r\n12\n").Value);
        Assert.Empty(TaskIssues.ParseChanged("").Value);
        Assert.True(TaskIssues.ParseChanged("gh: Not Found (HTTP 404)").IsFailure);
    }

    // Deskbar task 6ac96ad2: the question is asked from the start of the since's UTC hour, so it stays the same for up to
    // an hour and GitHub can answer 304; the answer then covers the whole hour, and only what moved at or after the real
    // since counts. A line that does not read fails the answer, as for the plain question.
    [Fact]
    public void The_hourly_changed_question_keeps_only_what_moved_since()
    {
        var since = new DateTimeOffset(2026, 12, 10, 13, 58, 7, TimeSpan.FromHours(4));
        Assert.Equal("repos/octo-org/briefs/issues?state=all&since=2026-12-10T09:00:00Z&per_page=100", TaskIssues.ChangedHourPath("octo-org", "briefs", since));
        Assert.Equal(TaskIssues.ChangedHourPath("octo-org", "briefs", since), TaskIssues.ChangedHourPath("octo-org", "briefs", since.AddMinutes(1)));

        Assert.Equal([12, 13], TaskIssues.ParseChangedSince("7 2026-12-10T09:58:06Z\r\n12 2026-12-10T09:58:07Z\n13 2026-12-10T10:01:00Z\n", since).Value);
        Assert.Empty(TaskIssues.ParseChangedSince("", since).Value);
        Assert.True(TaskIssues.ParseChangedSince("7", since).IsFailure);
        Assert.True(TaskIssues.ParseChangedSince("gh: Not Found (HTTP 404)", since).IsFailure);
    }

    // Deskbar-reports #60: a side marker as the LAST line, so a comment still starts with its author's words (a
    // colleague's watcher checked that bodies start with "Client:"), reads back as the first-line marker always did.
    [Fact]
    public void A_marker_on_the_last_line_tells_the_side_as_one_on_the_first()
    {
        var theirs = Comment(1, "jane", "Client: the GPC shop.\n\n" + TaskIssues.ExecutorMarker);
        var mine = Comment(2, "jane", "Client: done.\n" + TaskIssues.BusinessMarker);

        Assert.True(TaskIssues.FromOtherSide(theirs, IssueSide.Filed, "jane"));
        Assert.False(TaskIssues.FromOtherSide(mine, IssueSide.Filed, "jane"));
        Assert.Equal("Client: the GPC shop.", TaskIssues.Text(theirs));
        Assert.Equal(TaskIssues.ExecutorMarker, TaskIssues.MarkerOf(theirs.Body).Value);
    }

    // Only the four side markers count at the end: Deskbar's other hidden lines (an issue's task marker, the Start
    // button's) close what it posts, and none of them is a side's word. A marker in the middle counts for nothing.
    [Fact]
    public void Only_a_side_marker_counts_as_the_last_line()
    {
        Assert.False(TaskIssues.HasMarker("Text\n<!-- deskbar:task 2c3b4c5c-0000-0000-0000-000000000000 -->"));
        Assert.False(TaskIssues.HasMarker("Text\n<!-- deskbar:start -->"));
        Assert.False(TaskIssues.HasMarker("First\n" + TaskIssues.AskerMarker + "\nOne\nTwo\nThree"));
        // A signature after the marker (a model-name line, a footer) still leaves it the comment's marker.
        Assert.True(TaskIssues.HasMarker("Answer\n" + TaskIssues.AskerMarker + "\n\n*opus5*", TaskIssues.AskerMarker));
        Assert.Equal("Answer\n\n*opus5*", TaskIssues.WithoutMarker("Answer\n" + TaskIssues.AskerMarker + "\n\n*opus5*"));
        Assert.Equal("Text\n<!-- deskbar:start -->", TaskIssues.WithoutMarker("Text\n<!-- deskbar:start -->"));
        Assert.True(TaskIssues.HasMarker("  " + TaskIssues.AskerMarker + "\r\nOld style", TaskIssues.AskerMarker));
        Assert.True(TaskIssues.HasMarker("New style\r\n" + TaskIssues.AskerMarker + "\r\n", TaskIssues.AskerMarker));
        Assert.Equal("New style", TaskIssues.WithoutMarker("New style\r\n" + TaskIssues.AskerMarker + "\r\n"));
        Assert.Equal("Old style", TaskIssues.WithoutMarker(TaskIssues.AskerMarker + "\nOld style"));
    }

    // An unmarked own-login comment from another PC is still the other side's; one marked at the end with this side's
    // marker is this side's own, posted or not.
    [Fact]
    public void An_own_marker_at_the_end_keeps_an_unposted_comment_this_sides()
    {
        var marked = Comment(9, "jane", "Answered.\n" + TaskIssues.ExecutorMarker);

        Assert.False(TaskIssues.FromOtherSide(marked, IssueSide.Picked, "jane"));
        Assert.True(TaskIssues.FromOtherSide(Comment(10, "jane", "Answered."), IssueSide.Picked, "jane"));
    }

    // ---- Pull request reviews (Deskbar-reports #109, stock #749): a CHANGES_REQUESTED review from the same login on
    // another PC never reached the session that owned the pull request, because the watch read only issue comments. ----

    static readonly IssueLink Pull749 = new("octo-org", "stock", 749, IssueKind.PullRequest);

    static IssueComment Review(long id, string login, string body, string state, DateTimeOffset at) =>
        new(id, login, body, $"https://github.com/octo-org/stock/pull/749#pullrequestreview-{id}", at, "MEMBER", false, state);

    static readonly DateTimeOffset Noon = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_review_marked_by_the_reviewing_side_wakes_the_owner_under_the_same_login()
    {
        // The owner's task holds its own pull request as Author; a look has passed comment 100 and no review yet.
        var owner = new TaskIssue(Pull749, IssueSide.Author, 100, false, LastReview: 0);
        var review = Review(5, "jane", "Two bugs to fix.\n" + TaskIssues.AskerMarker, "CHANGES_REQUESTED", Noon);

        var step = TaskIssues.Step(owner, new IssueFacts(false, "", [], Reviews: [review]), "jane");

        Assert.True(step.Tells);
        Assert.Equal(review, Assert.Single(step.NewComments));
        Assert.Equal(5, step.Issue.LastReview);
        Assert.Equal(100, step.Issue.LastComment);
        Assert.Contains("a review requesting changes", TaskIssues.Nudge(Pull749, step));
        Assert.Contains("Two bugs to fix.", TaskIssues.Nudge(Pull749, step));
        Assert.DoesNotContain("deskbar:asker", TaskIssues.Nudge(Pull749, step));
    }

    [Fact]
    public void Review_ids_and_comment_ids_keep_separate_marks()
    {
        // GitHub's review ids run below its comment ids (stock #749: review 6321814820, comment 7678425376), so a review
        // must not be measured against LastComment, nor a comment against LastReview.
        var owner = new TaskIssue(Pull749, IssueSide.Author, 7678425376, false, LastReview: 0);
        var review = Review(6321814820, "bob", "Please rename it.", "CHANGES_REQUESTED", Noon);
        var comment = Comment(7678425377, "bob", "And one more thing.");

        var step = TaskIssues.Step(owner, new IssueFacts(false, "", [comment], Reviews: [review]), "jane");

        Assert.Equal(2, step.NewComments.Count);
        Assert.Equal(6321814820, step.Issue.LastReview);
        Assert.Equal(7678425377, step.Issue.LastComment);
        Assert.False(TaskIssues.Step(step.Issue, new IssueFacts(false, "", [comment], Reviews: [review]), "jane").Tells);
    }

    [Fact]
    public void An_unmarked_own_login_review_never_wakes_the_reviewer()
    {
        // The reviewing task (Picked for review) submits its review with gh pr review, which the hook cannot learn.
        var reviewer = new TaskIssue(Pull749, IssueSide.Picked, 100, false, Reviews: true, LastReview: 0);
        var own = Review(5, "jane", "Looks good.", "APPROVED", Noon);
        var marked = Review(6, "jane", "Looks good.\n" + TaskIssues.AskerMarker, "APPROVED", Noon);

        Assert.False(TaskIssues.Step(reviewer, new IssueFacts(false, "", [], Reviews: [own, marked]), "jane").Tells);
    }

    [Fact]
    public void Another_logins_review_wakes_even_unmarked()
    {
        var owner = new TaskIssue(Pull749, IssueSide.Author, 100, false, LastReview: 0);

        var step = TaskIssues.Step(owner, new IssueFacts(false, "", [], Reviews: [Review(5, "bob", "", "APPROVED", Noon)]), "jane");

        Assert.True(step.Tells);
        Assert.Contains("a review approving it", TaskIssues.Note(Pull749, step.NewComments[0]));
        Assert.Contains("no summary", TaskIssues.Note(Pull749, step.NewComments[0]));
    }

    [Fact]
    public void A_thread_watched_before_reviews_were_read_only_learns_where_they_stand()
    {
        // LastComment set, LastReview never: an upgrade. Old reviews wake nobody; the next one does.
        var old = new TaskIssue(Pull749, IssueSide.Author, 100, false);
        var first = TaskIssues.Step(old, new IssueFacts(false, "", [], Reviews: [Review(5, "bob", "Old.", "COMMENTED", Noon)]), "jane");

        Assert.False(first.Tells);
        Assert.Equal(5, first.Issue.LastReview);

        var next = TaskIssues.Step(first.Issue, new IssueFacts(false, "", [],
            Reviews: [Review(5, "bob", "Old.", "COMMENTED", Noon), Review(8, "bob", "New.", "COMMENTED", Noon)]), "jane");
        Assert.Equal(8, Assert.Single(next.NewComments).Id);
    }

    [Fact]
    public void A_pull_request_with_no_reviews_yet_still_hears_its_first()
    {
        var old = new TaskIssue(Pull749, IssueSide.Author, 100, false);
        var empty = TaskIssues.Step(old, new IssueFacts(false, "", [], Reviews: []), "jane");

        Assert.Equal(0, empty.Issue.LastReview);
        Assert.True(TaskIssues.Step(empty.Issue, new IssueFacts(false, "", [], Reviews: [Review(3, "bob", "Hm.", "COMMENTED", Noon)]), "jane").Tells);
    }

    [Fact]
    public void A_first_look_tells_reviews_written_after_since()
    {
        var asked = new TaskIssue(Pull749, IssueSide.Asked, null, false, Noon);
        var facts = new IssueFacts(false, "", [], Reviews:
            [Review(4, "bob", "Before.", "COMMENTED", Noon.AddHours(-1)), Review(5, "bob", "After.", "COMMENTED", Noon.AddHours(1))]);

        Assert.Equal(5, Assert.Single(TaskIssues.Step(asked, facts, "jane").NewComments).Id);
    }

    [Fact]
    public void Reviews_not_read_leave_the_mark_alone()
    {
        var owner = new TaskIssue(Pull749, IssueSide.Author, 100, false, LastReview: 7);

        Assert.Equal(7, TaskIssues.Step(owner, new IssueFacts(false, "", []), "jane").Issue.LastReview);
    }

    [Fact]
    public void Reviews_parse_with_their_state_and_only_for_a_pull_request()
    {
        const string line = """{"id":6321814820,"login":"jane","body":"Fix it.","url":"u","created":"2026-12-13T19:42:02Z","association":"MEMBER","bot":false,"review":"CHANGES_REQUESTED"}""";
        var facts = TaskIssues.Parse("""{"state":"open","pull_request":{"merged_at":null}}""", "", line).Value;

        Assert.Equal("CHANGES_REQUESTED", Assert.Single(facts.Reviews!).Review);
        Assert.Null(TaskIssues.Parse("""{"state":"open"}""", "").Value.Reviews);
        Assert.True(TaskIssues.IsPullRequest("""{"pull_request":{}}"""));
        Assert.False(TaskIssues.IsPullRequest("""{"state":"open"}"""));
    }

    // Deskbar task 384cf3ad: "will a comment on a pr or issue wake the corresponding task? it should". The person's own
    // comment on their session's pull request, written on GitHub, now does; one the session posted (the hook named its
    // id) does not, and one younger than PostHold that the hook has not claimed yet waits a look.
    [Fact]
    public void The_persons_own_comment_on_a_sessions_pull_request_wakes_it()
    {
        var now = new DateTimeOffset(2026, 12, 15, 18, 0, 0, TimeSpan.Zero);
        IssueComment At(long id, string body, DateTimeOffset at) =>
            new(id, "petre", body, $"https://github.com/o/r/pull/7#issuecomment-{id}", at, "OWNER");
        var own = new TaskIssue(Pr7, IssueSide.Author, 10, false);
        var facts = new IssueFacts(false, "", [At(11, "Please also rename the field.", now.AddMinutes(-2)), At(12, "Rebased.", now.AddMinutes(-1))]);

        var step = TaskIssues.Step(own, facts, "petre", new HashSet<long> { 12 }, now);

        Assert.Equal([11L], step.NewComments.Select(c => c.Id));
        Assert.Equal(12, step.Issue.LastComment);
        Assert.Contains("Please also rename the field.", TaskIssues.Nudge(Pr7, step));

        var young = TaskIssues.Step(own, new IssueFacts(false, "", [At(11, "Just posted.", now.AddSeconds(-3))]), "petre", null, now);
        Assert.False(young.Tells);
        Assert.Equal(10, young.Issue.LastComment);
    }

    static IssueComment Line(long id, string login, string body, DateTimeOffset at, string path = "src/App.cs") =>
        new(id, login, body, $"https://github.com/octo-org/stock/pull/749#discussion_r{id}", at, "MEMBER", false, "", path);

    static readonly DateTimeOffset NoMark = DateTimeOffset.MinValue;

    // Deskbar task 384cf3ad: a comment on a line of the code wakes the pull request's session as a conversation comment
    // does, named with its file, and keeps a mark of its own: its review's submission time and its id.
    [Fact]
    public void A_comment_on_a_line_of_the_code_wakes_the_session()
    {
        var owner = new TaskIssue(Pull749, IssueSide.Author, 100, false, LastReview: 0, LastLineAt: NoMark, LastLineComment: 0);
        var line = Line(5, "bob", "This null check is backwards.", Noon);

        var step = TaskIssues.Step(owner, new IssueFacts(false, "", [], Reviews: [], LineComments: [line]), "jane");

        Assert.Equal(line, Assert.Single(step.NewComments));
        Assert.Equal(Noon, step.Issue.LastLineAt);
        Assert.Equal(5, step.Issue.LastLineComment);
        Assert.Equal(100, step.Issue.LastComment);
        Assert.Contains("on a line of `src/App.cs`", TaskIssues.Nudge(Pull749, step));
        Assert.Contains("This null check is backwards.", TaskIssues.Nudge(Pull749, step));
        Assert.Contains("bob wrote on a line of `src/App.cs`", TaskIssues.Note(Pull749, line));
        Assert.False(TaskIssues.Step(step.Issue, new IssueFacts(false, "", [], Reviews: [], LineComments: [line]), "jane").Tells);
    }

    // The review finding behind dating line comments by submission: GitHub gives a line comment its id when it is
    // drafted. A review drafted for an hour (comment 100) submitted after someone's quick line comment (105) is still told.
    [Fact]
    public void A_long_drafted_line_comment_is_told_after_a_newer_quick_one()
    {
        var owner = new TaskIssue(Pull749, IssueSide.Author, 100, false, LastLineAt: NoMark, LastLineComment: 0);
        var quick = Line(105, "carol", "Typo here.", Noon);
        var first = TaskIssues.Step(owner, new IssueFacts(false, "", [], LineComments: [quick]), "jane");
        Assert.Equal(105, Assert.Single(first.NewComments).Id);

        var drafted = Line(100, "bob", "Drafted long ago, submitted now.", Noon.AddMinutes(5));
        var second = TaskIssues.Step(first.Issue, new IssueFacts(false, "", [], LineComments: [drafted, quick]), "jane");
        Assert.Equal(100, Assert.Single(second.NewComments).Id);

        // Two reviews submitted in one second: the second, seen a look later, is still told (the id breaks the tie).
        var sameSecond = Line(90, "bob", "Same second.", Noon.AddMinutes(5));
        var third = TaskIssues.Step(second.Issue, new IssueFacts(false, "", [], LineComments: [drafted, quick, sameSecond]), "jane");
        Assert.Empty(third.NewComments);
        var tie = Line(101, "bob", "Same second, higher id.", Noon.AddMinutes(5));
        Assert.Equal(101, Assert.Single(TaskIssues.Step(second.Issue, new IssueFacts(false, "", [], LineComments: [drafted, tie]), "jane").NewComments).Id);
    }

    // On a task's own pull request a line comment follows the comments' rule: the person's own one wakes the session,
    // one the session posted (the hook read its #discussion_r id) does not, and a young unclaimed one waits a look. On a
    // reviewing side an unmarked one under this login stays this side's, as an unmarked review does.
    [Fact]
    public void Line_comments_under_ones_own_login()
    {
        var now = Noon.AddMinutes(10);
        var owner = new TaskIssue(Pull749, IssueSide.Author, 100, false, LastLineAt: NoMark, LastLineComment: 0);
        var mine = Line(5, "jane", "Rename this.", Noon);

        Assert.True(TaskIssues.Step(owner, new IssueFacts(false, "", [], LineComments: [mine]), "jane", null, now).Tells);
        Assert.False(TaskIssues.Step(owner, new IssueFacts(false, "", [], LineComments: [mine]), "jane", new HashSet<long> { 5 }, now).Tells);

        var young = TaskIssues.Step(owner, new IssueFacts(false, "", [], LineComments: [Line(6, "jane", "Just now.", now.AddSeconds(-2))]), "jane", null, now);
        Assert.False(young.Tells);
        Assert.Equal(NoMark, young.Issue.LastLineAt);

        var reviewer = new TaskIssue(Pull749, IssueSide.Picked, 100, false, Reviews: true, LastLineAt: NoMark, LastLineComment: 0);
        Assert.False(TaskIssues.Step(reviewer, new IssueFacts(false, "", [], LineComments: [mine]), "jane").Tells);
        Assert.True(TaskIssues.Step(reviewer, new IssueFacts(false, "", [],
            LineComments: [Line(7, "jane", "Why this?\n" + TaskIssues.AuthorMarker, Noon)]), "jane").Tells);
    }

    [Fact]
    public void A_thread_watched_before_line_comments_were_read_only_learns_where_they_stand()
    {
        var old = new TaskIssue(Pull749, IssueSide.Author, 100, false, LastReview: 3);
        var first = TaskIssues.Step(old, new IssueFacts(false, "", [], LineComments: [Line(5, "bob", "Old.", Noon)]), "jane");

        Assert.False(first.Tells);
        Assert.Equal(Noon, first.Issue.LastLineAt);
        // Line comments not read (null) leave the mark where it was.
        Assert.Equal(Noon, TaskIssues.Step(first.Issue, new IssueFacts(false, "", []), "jane").Issue.LastLineAt);

        var next = TaskIssues.Step(first.Issue, new IssueFacts(false, "", [],
            LineComments: [Line(5, "bob", "Old.", Noon), Line(8, "bob", "New.", Noon.AddMinutes(1))]), "jane");
        Assert.Equal(8, Assert.Single(next.NewComments).Id);

        // A read with none still sets the mark, so the first one written later is told.
        var none = TaskIssues.Step(old, new IssueFacts(false, "", [], LineComments: []), "jane");
        Assert.Equal(NoMark, none.Issue.LastLineAt);
        Assert.True(TaskIssues.Step(none.Issue, new IssueFacts(false, "", [], LineComments: [Line(5, "bob", "First.", Noon)]), "jane").Tells);
    }

    [Fact]
    public void Line_comments_parse_dated_by_their_review()
    {
        const string reviews = """
            {"id":1,"login":"bob","body":"","url":"u1","created":"2026-12-15T10:05:00Z","association":"MEMBER","bot":false,"review":"COMMENTED"}
            {"id":2,"login":"bob","body":"Fix these.","url":"u2","created":"2026-12-15T10:06:00Z","association":"MEMBER","bot":false,"review":"CHANGES_REQUESTED"}
            """;
        const string lines = """
            {"id":9,"login":"bob","body":"Hm.","url":"https://github.com/o/r/pull/7#discussion_r9","created":"2026-12-15T09:00:00Z","association":"MEMBER","bot":false,"path":"src/A.cs","reviewId":1}
            {"id":10,"login":"bob","body":"Draft.","url":"https://github.com/o/r/pull/7#discussion_r10","created":"2026-12-15T09:00:00Z","association":"MEMBER","bot":false,"path":"src/A.cs","reviewId":3}
            """;
        var facts = TaskIssues.Parse("""{"state":"open","pull_request":{}}""", "", reviews, lines).Value;

        var line = Assert.Single(facts.LineComments!);
        Assert.Equal("src/A.cs", line.Path);
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 10, 5, 0, TimeSpan.Zero), line.Created);
        // The empty COMMENTED review is only the line comment's wrapper: not told as a review.
        Assert.Equal(2, Assert.Single(facts.Reviews!).Id);
        Assert.Null(TaskIssues.Parse("""{"state":"open","pull_request":{}}""", "", null, lines).Value.LineComments);
        Assert.Null(TaskIssues.Parse("""{"state":"open"}""", "").Value.LineComments);
    }

    [Fact]
    public void A_posted_line_comment_is_learned_from_gh_api_output()
    {
        var posted = TaskIssues.Posted(Maybe.From("gh api repos/o/r/pulls/7/comments -f body=hi -f path=a.cs"),
            "{\"id\":42,\"html_url\":\"https://github.com/o/r/pull/7#discussion_r42\"}");

        Assert.Equal(42, Assert.Single(posted).Id);
    }

    // Second review, finding 2: a line comment submitted in the last LineSettle waits a look, so a review submitted in the
    // same second that missed this look's reviews read is not left below the mark.
    [Fact]
    public void A_line_comment_from_the_last_seconds_waits_a_look()
    {
        var owner = new TaskIssue(Pull749, IssueSide.Author, 100, false, LastLineAt: NoMark, LastLineComment: 0);
        var fresh = Line(500, "bob", "Just submitted.", Noon);

        var early = TaskIssues.Step(owner, new IssueFacts(false, "", [], LineComments: [fresh]), "jane", null, Noon.AddSeconds(1));
        Assert.False(early.Tells);
        Assert.Equal(NoMark, early.Issue.LastLineAt);

        var late = TaskIssues.Step(early.Issue, new IssueFacts(false, "", [], LineComments: [Line(400, "bob", "Drafted earlier.", Noon), fresh]),
            "jane", null, Noon.AddMinutes(1));
        Assert.Equal([400L, 500L], late.NewComments.Select(c => c.Id).Order());
    }

    // Second review, finding 1: the ids a look has passed are named one by one, a line comment's against its own mark.
    [Fact]
    public void Passed_names_line_comments_by_their_own_mark()
    {
        var issue = new TaskIssue(Pull749, IssueSide.Author, 7_000_000_000, false, LastLineAt: Noon, LastLineComment: 5);
        var facts = new IssueFacts(false, "", [Comment(7_000_000_000, "bob", "seen")],
            LineComments: [Line(5, "bob", "seen", Noon), Line(6, "jane", "not yet", Noon.AddMinutes(1))]);

        Assert.Equal(new HashSet<long> { 7_000_000_000, 5 }, TaskIssues.Passed(issue, facts));
    }
}
