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

    [Fact]
    public void Issue_links_are_read_and_pull_request_links_are_not()
    {
        var links = TaskIssues.In("see https://github.com/octo-org/briefs/issues/3 and https://github.com/octo-org/briefs/pull/4, again https://github.com/Octo-Org/Briefs/issues/3");
        Assert.Equal([Issue3], links);
        Assert.Equal("https://github.com/octo-org/briefs/issues/3", Issue3.Url);
        Assert.Equal("briefs#3", Issue3.Label);
    }

    [Fact]
    public void Only_gh_issue_create_files_an_issue()
    {
        const string output = "Creating issue in octo-org/briefs\n\nhttps://github.com/octo-org/briefs/issues/3\n";
        Assert.Equal([Issue3], TaskIssues.Created("gh issue create --repo octo-org/briefs --title x --body-file b.md", output));
        Assert.Equal([Issue3], TaskIssues.Created("cd x && gh issue create -t x", output));
        Assert.Empty(TaskIssues.Created("gh issue view 3", output));
        Assert.Empty(TaskIssues.Created("echo gh issue create", output));
        Assert.Empty(TaskIssues.Created(Maybe<string>.None, output));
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
    public void Without_a_marker_another_login_counts_and_ones_own_does_not()
    {
        Assert.True(TaskIssues.FromOtherSide(Comment(1, "bob", "Looks good"), IssueSide.Filed, "jane"));
        Assert.False(TaskIssues.FromOtherSide(Comment(2, "Jane", "a note to self"), IssueSide.Filed, "jane"));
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
        Assert.Equal("On [briefs#3](https://github.com/octo-org/briefs/issues/3#issuecomment-7), jane wrote:\n\nDone, see the PR.", note);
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
}
