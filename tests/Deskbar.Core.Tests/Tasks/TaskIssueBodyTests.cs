using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The markdown body of a task's own GitHub issue (task issue, spec docs/superpowers/specs/2026-12-10-task-issue-design.md,
// "What the issue says"). Pure text from a task and its board: nothing here calls GitHub.
public sealed class TaskIssueBodyTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 11, 9, 30, 0, TimeSpan.Zero);

    static TaskItem NewTask(string title, string description = "") =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, T0, T0, T0, [], [])
        {
            Description = description,
        };

    static TaskBoard BoardOf(params TaskItem[] tasks) => new(tasks);

    static BodyContext Context(Func<Guid, Maybe<IssueLink>>? briefingOf = null, Maybe<string> codeRepo = default) =>
        new("petre", codeRepo, briefingOf ?? (_ => Maybe<IssueLink>.None));

    static string Render(TaskItem task, TaskBoard? board = null, BodyContext? context = null) =>
        TaskIssueBody.Render(task, board ?? BoardOf(task), context ?? Context());

    [Fact]
    public void The_body_carries_the_hidden_task_line()
    {
        var task = NewTask("Cap memory");

        var body = Render(task);

        Assert.Contains($"<!-- deskbar:task {task.Id} -->", body);
        Assert.DoesNotContain("deskbar:repo", body);
        Assert.Contains(TaskLink.Markdown(task.Id), body);
        Assert.Contains("Owner: petre", body);
    }

    [Fact]
    public void A_companion_body_names_the_code_repository()
    {
        var body = Render(NewTask("Cap memory"), context: Context(codeRepo: "o/r"));

        Assert.Contains("<!-- deskbar:repo o/r -->", body);
    }

    [Fact]
    public void Local_images_become_their_alt_text()
    {
        var body = Render(NewTask("Shots", "Look at ![shot](C:\\x\\a.png) here"));

        Assert.Contains("Look at shot here", body);
        Assert.DoesNotContain("C:\\", body);
    }

    [Fact]
    public void No_comment_of_the_task_reaches_the_body()
    {
        var task = NewTask("Talk") with
        {
            Comments = [new TaskComment(Guid.NewGuid(), Maybe<string>.None, T0, "a secret remark from the user")],
        };

        Assert.DoesNotContain("a secret remark", Render(task));
    }

    [Fact]
    public void An_empty_brief_says_no_context_yet()
    {
        var body = Render(NewTask("Fresh"));

        Assert.Contains("No context yet.", body);
    }

    [Fact]
    public void A_brief_is_shown_with_its_date()
    {
        var task = NewTask("Briefed") with { Brief = new TaskBrief("We chose SQLite.", T0) };

        var body = Render(task);

        Assert.Contains("We chose SQLite.", body);
        Assert.Contains("_2026-12-11 09:30 UTC_", body);
        Assert.DoesNotContain("No context yet.", body);
    }

    [Fact]
    public void A_related_task_with_an_issue_is_a_link()
    {
        var other = NewTask("Other work");
        var task = NewTask("Main") with { Related = [other.Id] };
        var issue = new IssueLink("o", "r", 9);

        var linked = Render(task, BoardOf(task, other), Context(id => id == other.Id ? issue : Maybe<IssueLink>.None));
        var plain = Render(task, BoardOf(task, other));

        Assert.Contains(issue.Url, linked);
        Assert.Contains($"task {TaskLink.Short(other.Id)}: Other work", plain);
    }

    [Fact]
    public void Parent_and_subtasks_are_listed_when_they_exist_on_the_board()
    {
        var parent = NewTask("Parent work");
        var task = NewTask("Middle") with { ParentId = parent.Id };
        var child = NewTask("Child work") with { ParentId = task.Id };

        var body = Render(task, BoardOf(parent, task, child));

        Assert.Contains("Parent work", body);
        Assert.Contains("Child work", body);
    }

    [Fact]
    public void A_huge_description_is_cut_to_fit()
    {
        var task = NewTask("Huge", new string('x', 100_000));

        var body = Render(task);

        Assert.True(body.Length <= TaskIssueBody.MaxBody);
        Assert.Contains("_Cut to fit GitHub's limit; the full text is on the task._", body);
        // Only the Brief is cut: the state and the hidden line after it stay whole.
        Assert.Contains($"<!-- deskbar:task {task.Id} -->", body);
        Assert.Contains("## State", body);
    }

    [Fact]
    public void A_huge_description_leaves_the_context_whole()
    {
        var task = NewTask("Huge", new string('x', 100_000)) with { Brief = new TaskBrief("We chose SQLite.", T0) };

        var body = Render(task);

        Assert.Contains("## Context and decisions\n\nWe chose SQLite.\n\n_2026-12-11 09:30 UTC_", body);
    }

    [Fact]
    public void Local_paths_in_free_text_do_not_survive()
    {
        var task = NewTask("Paths", "![a](C:\\x\\a (1).png) and <img src=\"C:\\y\\b.png\"> and [x](file:///C:/z/c.txt) and \\\\srv\\share\\d.txt")
            with
            {
                StatusLine = "see C:\\work\\log.txt",
                Brief = new TaskBrief("kept in D:\\notes\\n.md", T0),
                Deployed = [new DeployedPullRequest("o/r#1", T0, "from C:\\ci\\out")],
            };

        var body = Render(task);

        Assert.DoesNotContain(":\\", body);
        Assert.DoesNotContain("file://", body);
        Assert.DoesNotContain("srv", body);
        Assert.DoesNotContain(".png", body);
        Assert.Contains("(local file)", body);
    }

    [Fact]
    public void A_two_line_question_stays_one_list_item()
    {
        var task = NewTask("Ask") with { Question = "first\n# Forged\n- also" };

        var body = Render(task);

        Assert.Contains("- Open question: first # Forged - also\n", body);
    }

    [Fact]
    public void Mentions_are_neutralised_and_the_owner_is_not_pinged()
    {
        var task = NewTask("Ping") with { Question = "ask @someone", Description = "cc @other" };

        var body = Render(task);

        Assert.DoesNotContain("@someone", body, StringComparison.Ordinal);
        Assert.DoesNotContain("@other", body, StringComparison.Ordinal);
        Assert.Contains("@\u200Bsomeone", body);
        Assert.DoesNotContain("@petre", body, StringComparison.Ordinal);
    }

    [Fact]
    public void A_huge_question_is_capped_and_the_body_fits()
    {
        var task = NewTask("Ask") with { Question = new string('q', 5_000) };

        var body = Render(task);

        Assert.True(body.Length < 5_000);
        Assert.Contains("…", body);
    }

    [Fact]
    public void A_deployment_without_a_note_has_no_trailing_comma()
    {
        var task = NewTask("Dep") with { Deployed = [new DeployedPullRequest("o/r#1", T0, "")] };

        Assert.Contains("- Deployed: o/r#1\n", Render(task));
    }

    [Fact]
    public void The_hash_changes_with_the_body_only()
    {
        var a = TaskIssueBody.Hash("body");

        Assert.Equal(a, TaskIssueBody.Hash("body"));
        Assert.NotEqual(a, TaskIssueBody.Hash("body2"));
        Assert.Equal(16, a.Length);
        Assert.Equal(a.ToLowerInvariant(), a);
    }
}
