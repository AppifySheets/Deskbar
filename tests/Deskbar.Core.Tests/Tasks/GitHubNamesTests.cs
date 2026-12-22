using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar task d7fe85a5: "always show if it's an issue or a pr in text and links; gh-12 is what? give it better names".
public class GitHubNamesTests
{
    const string Pull = "https://github.com/o/stock/pull/812";
    const string Issue = "https://github.com/o/db-scripts/issues/12";

    [Theory]
    // The two links of the screenshot the task came with, and the same without the space.
    [InlineData("stock #812", Pull, "stock PR #812")]
    [InlineData("db-scripts #12", Issue, "db-scripts issue #12")]
    [InlineData("stock#812", Pull, "stock PR #812")]
    [InlineData("o/stock#812", Pull, "o/stock PR #812")]
    [InlineData("#812", Pull, "PR #812")]
    [InlineData("The grid fix (#812)", Pull, "The grid fix (PR #812)")]
    // Any address inside the thread, and one in angle brackets.
    [InlineData("stock #812", Pull + "/files", "stock PR #812")]
    [InlineData("db-scripts #12", Issue + "#issuecomment-99", "db-scripts issue #12")]
    [InlineData("stock #812", "<" + Pull + ">", "stock PR #812")]
    // Said already, in any of the ways sessions say it.
    [InlineData("stock PR #812", Pull, "stock PR #812")]
    [InlineData("PR stock#812", Pull, "PR stock#812")]
    [InlineData("pull request #812", Pull, "pull request #812")]
    [InlineData("db-scripts issue #12", Issue, "db-scripts issue #12")]
    // The word counts only beside the number: here "issue" is part of the title, or of the repository's name.
    [InlineData("Fix the issue with login (#812)", Pull, "Fix the issue with login (PR #812)")]
    [InlineData("db-issues #812", Pull, "db-issues PR #812")]
    [InlineData("Fix the login issue #812", Pull, "Fix the login issue PR #812")]
    [InlineData("Fix issue in #812", Pull, "Fix issue in PR #812")]
    [InlineData("PR: stock #812", Pull, "PR: stock #812")]
    [InlineData("Issue: #12", Issue, "Issue: #12")]
    [InlineData("PR (#812)", Pull, "PR (#812)")]
    // Another number, no number, or no GitHub thread behind the link: left as written.
    [InlineData("stock #8120", Pull, "stock #8120")]
    [InlineData("stock #81", Pull, "stock #81")]
    [InlineData("the grid fix", Pull, "the grid fix")]
    [InlineData("run #812", "https://github.com/o/stock/actions/runs/812", "run #812")]
    [InlineData("order #812", "https://example.com/pull/812", "order #812")]
    public void LinkText_SaysWhetherTheThreadIsAnIssueOrAPullRequest(string text, string url, string shown) =>
        Assert.Equal(shown, GitHubNames.LinkText(text, url));

    [Fact]
    public void PlainLinks_DoesNotRepeatAKindSaidRightBeforeTheLink()
    {
        Assert.Equal("Approve db-scripts issue #12, then stock PR #812.", GitHubNames.PlainLinks($"Approve [db-scripts #12]({Issue}), then [stock #812]({Pull})."));
        Assert.Equal("Merge PR stock #812", GitHubNames.PlainLinks($"Merge PR [stock #812]({Pull})"));
        Assert.Equal("The pull request stock #812 is red", GitHubNames.PlainLinks($"The pull request [stock #812]({Pull}) is red"));
        Assert.Equal("The pull request **stock #812**", GitHubNames.PlainLinks($"The pull request **[stock #812]({Pull})**"));
        Assert.Equal("The stock #812 pull request is green", GitHubNames.PlainLinks($"The [stock #812]({Pull}) pull request is green"));
        // The other kind's word, or a word on another line, says nothing about this thread.
        Assert.Equal("Fixes the login issue: stock PR #812", GitHubNames.PlainLinks($"Fixes the login issue: [stock #812]({Pull})"));
        Assert.Equal("It needs a PR\n\nstock PR #812", GitHubNames.PlainLinks($"It needs a PR\n\n[stock #812]({Pull})"));
    }

    // Tasks titled with the old mark get the thread's name once, and only from a thread that is on the task.
    [Fact]
    public void NameThreadTitles_ReplacesTheOldMarkOfAThreadOnTheTask()
    {
        var at = new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
        TaskBoard With(string title, IssueKind kind) =>
            TaskBoard.Empty.AddNote(title, Maybe<Guid>.None, at, Guid.NewGuid())
                .Bind(made => made.Board.AddIssue(made.Task.Id, new IssueLink("o", "stock", 12, kind), IssueSide.Picked, at)).Value;
        string Named(string title, IssueKind kind = IssueKind.Issue) => With(title, kind).NameThreadTitles().Tasks.Single().Title;

        Assert.Equal("stock issue #12 WEB-695 The role", Named("GH-12 WEB-695 The role"));
        Assert.Equal("stock PR #12 The role", Named("GH-12 The role", IssueKind.PullRequest));
        Assert.Equal("stock PR #12", Named("GH-12 stock#12", IssueKind.PullRequest));
        Assert.Equal("GH-13 The role", Named("GH-13 The role"));
        Assert.Equal("GH-120 The role", Named("GH-120 The role"));
        var untouched = With("stock issue #12 The role", IssueKind.Issue);
        Assert.Same(untouched, untouched.NameThreadTitles());
    }
}
