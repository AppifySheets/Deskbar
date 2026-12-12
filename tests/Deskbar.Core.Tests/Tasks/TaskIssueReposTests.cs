using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Which repository a task's issue goes to and whether it is on (spec docs/superpowers/specs/2026-12-10-task-issue-design.md).
public class TaskIssueReposTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    static TaskItem Task(TaskStatus status = TaskStatus.InProgress, params TaskSession[] sessions) =>
        new(Guid.NewGuid(), "t", Maybe<Guid>.None, status, "", Maybe<string>.None, T0, T0, T0, sessions, []);

    static TaskSession Session(string folder, int minutes) =>
        new("s-" + folder, folder, T0.AddMinutes(minutes), Maybe<DateTimeOffset>.None);

    static Maybe<string> Origin(string folder) => folder.StartsWith("gh:") ? folder[3..] : Maybe<string>.None;

    static IssueRepoSwitches Switches(IEnumerable<(string, bool)>? owners = null, IEnumerable<(string, bool)>? repos = null) =>
        new((owners ?? []).ToDictionary(p => p.Item1, p => p.Item2), (repos ?? []).ToDictionary(p => p.Item1, p => p.Item2));

    static bool Mine(string owner) => owner == "me";

    [Fact]
    public void The_newest_session_names_the_repository()
    {
        var task = Task(sessions: [Session("gh:O/A", 1), Session("gh:O/B", 5)]);

        Assert.Equal("o/b", TaskIssueRepos.RepoOf(task, Origin).Value);
    }

    [Fact]
    public void A_task_without_a_github_folder_has_no_repository()
    {
        Assert.True(TaskIssueRepos.RepoOf(Task(sessions: [Session("C:/scratch", 1)]), Origin).HasNoValue);
        Assert.True(TaskIssueRepos.RepoOf(Task(), Origin).HasNoValue);
    }

    [Fact]
    public void A_public_repository_starts_off_even_for_my_own_owner() =>
        Assert.False(TaskIssueRepos.IsOn("me/r", RepoKind.Public, IssueRepoSwitches.None, Mine));

    [Fact]
    public void My_own_owner_starts_on_and_others_start_off()
    {
        Assert.True(TaskIssueRepos.IsOn("me/r", RepoKind.Private, IssueRepoSwitches.None, Mine));
        Assert.False(TaskIssueRepos.IsOn("them/r", RepoKind.Private, IssueRepoSwitches.None, Mine));
    }

    [Fact]
    public void A_repository_switch_beats_its_owner_switch()
    {
        Assert.True(TaskIssueRepos.IsOn("o/r", RepoKind.Private, Switches([("o", false)], [("o/r", true)]), Mine));
        Assert.False(TaskIssueRepos.IsOn("o/r", RepoKind.Private, Switches([("o", true)], [("o/r", false)]), Mine));
        Assert.True(TaskIssueRepos.IsOn("O/Other", RepoKind.Private, Switches([("o", true)]), Mine));
    }

    // Final review F2: an owner's switch is the default for its PRIVATE repositories; a public one is on only by its own
    // repository switch, so ticking an owner never starts writing about public code.
    [Fact]
    public void An_owner_switch_covers_private_repositories_and_never_a_public_one()
    {
        Assert.False(TaskIssueRepos.IsOn("o/site", RepoKind.Public, Switches([("o", true)]), Mine));
        Assert.False(TaskIssueRepos.IsOn("me/site", RepoKind.Public, Switches([("me", true)]), Mine));
        Assert.True(TaskIssueRepos.IsOn("o/site", RepoKind.Public, Switches([("o", true)], [("o/site", true)]), Mine));
        Assert.True(TaskIssueRepos.IsOn("o/site", RepoKind.Public, Switches([("o", false)], [("o/site", true)]), Mine));
        Assert.True(TaskIssueRepos.IsOn("o/app", RepoKind.Private, Switches([("o", true)]), Mine));
        Assert.False(TaskIssueRepos.IsOn("me/app", RepoKind.Private, Switches([("me", false)]), Mine));
    }

    [Fact]
    public void A_public_repository_targets_its_tasks_companion()
    {
        Assert.Equal("o/r-tasks", TaskIssueRepos.Target("o/r", RepoKind.Public));
        Assert.Equal("o/r", TaskIssueRepos.Target("o/r", RepoKind.Private));
    }

    [Fact]
    public void A_picked_up_task_wants_no_issue_of_its_own()
    {
        var link = new IssueLink("o", "r", 1);

        Assert.True(TaskIssueRepos.Wants(Task()));
        Assert.False(TaskIssueRepos.Wants(Task() with { Issues = [new TaskIssue(link, IssueSide.Picked, null, false)] }));
        Assert.False(TaskIssueRepos.Wants(Task() with { Issues = [new TaskIssue(link, IssueSide.Briefing, null, false)] }));
        Assert.False(TaskIssueRepos.Wants(Task(TaskStatus.Done)));
        Assert.False(TaskIssueRepos.Wants(Task(TaskStatus.Closed)));
    }

    [Fact]
    public void A_switch_key_is_an_owner_or_an_owner_slash_repo_and_nothing_else()
    {
        Assert.Equal("o/r.x", TaskIssueRepos.SwitchKey(" O/R.x ").Value);
        Assert.Equal("owner-1", TaskIssueRepos.SwitchKey("Owner-1").Value);
        Assert.True(TaskIssueRepos.SwitchKey("a/b/c").IsFailure);
        Assert.True(TaskIssueRepos.SwitchKey("a b").IsFailure);
        Assert.True(TaskIssueRepos.SwitchKey("").IsFailure);
    }
}
