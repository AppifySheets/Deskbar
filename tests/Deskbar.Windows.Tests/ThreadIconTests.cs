using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// A task's thread chip (TasksWindow.ThreadIcon): the icon says whether the link is an issue or a pull request, by the
// thread's kind alone (Deskbar task d9270294). A pull request a colleague handed to the task (side Picked) drew the issue
// icon, because the icon was "pr" only for a pull request the session had asked on.
public class ThreadIconTests
{
    [Fact]
    public void A_pull_request_draws_the_pull_request_icon() =>
        Assert.Equal("pr", TasksWindow.ThreadIcon(new IssueLink("owner", "stock", 754, IssueKind.PullRequest)));

    [Fact]
    public void An_issue_draws_the_issue_icon() =>
        Assert.Equal("issue", TasksWindow.ThreadIcon(new IssueLink("owner", "stock", 753)));
}
