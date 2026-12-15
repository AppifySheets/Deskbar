using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// Task 5016d533: a link to a task, written in a pull request or issue, that opens the task in Deskbar when clicked.
// TaskLink builds the web form (the one GitHub keeps) and reads back both it and the deskbar: form Windows hands over.
public class TaskLinkTests
{
    static readonly Guid Id = Guid.Parse("5016d533-39f8-4bb2-a454-6302b3ab2754");

    [Fact]
    public void Builds_the_web_link_the_app_link_and_the_markdown()
    {
        Assert.Equal("https://deskbar.app/task#5016d533-39f8-4bb2-a454-6302b3ab2754", TaskLink.Web(Id));
        Assert.Equal("deskbar://task/5016d533-39f8-4bb2-a454-6302b3ab2754", TaskLink.App(Id));
        Assert.Equal("[Deskbar task 5016d533](https://deskbar.app/task#5016d533-39f8-4bb2-a454-6302b3ab2754)", TaskLink.Markdown(Id));
    }

    // Every form Windows or a browser may hand over names the same id: with or without the slashes, a trailing slash,
    // upper case, escaped, and the web form itself (which Deskbar's own markdown opens without the browser).
    [Theory]
    [InlineData("deskbar://task/5016d533-39f8-4bb2-a454-6302b3ab2754")]
    [InlineData("deskbar://task/5016d533-39f8-4bb2-a454-6302b3ab2754/")]
    [InlineData("deskbar:task/5016d533-39f8-4bb2-a454-6302b3ab2754")]
    [InlineData("DESKBAR://TASK/5016D533-39F8-4BB2-A454-6302B3AB2754")]
    [InlineData("  deskbar://task/5016d533-39f8-4bb2-a454-6302b3ab2754  ")]
    [InlineData("https://deskbar.app/task#5016d533-39f8-4bb2-a454-6302b3ab2754")]
    [InlineData("https://deskbar.app/task/#5016d533-39f8-4bb2-a454-6302b3ab2754")]
    [InlineData("https://www.deskbar.app/task#5016d533-39f8-4bb2-a454-6302b3ab2754")]
    // Task 26df738f: forms a session made up, read so the click opens the task instead of a dead browser tab.
    [InlineData("http://deskbar/task/5016d533-39f8-4bb2-a454-6302b3ab2754")]
    [InlineData("https://deskbar/task/5016d533-39f8-4bb2-a454-6302b3ab2754/")]
    [InlineData("https://deskbar.app/task/5016d533-39f8-4bb2-a454-6302b3ab2754")]
    public void Reads_the_whole_id_back_from_every_form(string link) =>
        Assert.Equal("5016d533-39f8-4bb2-a454-6302b3ab2754", TaskLink.TaskIdOf(link).GetValueOrDefault());

    [Theory]
    [InlineData("deskbar://task/5016d533", "5016d533")]
    [InlineData("deskbar://task/5016d533-39f8", "5016d533-39f8")]
    public void Takes_a_start_of_the_id_as_every_task_command_does(string link, string id) =>
        Assert.Equal(id, TaskLink.TaskIdOf(link).GetValueOrDefault());

    // Task df176d67: a link from a colleague's pull request names a task on their PC. The link client recognises the
    // board's refusal by its start (TaskBoard.NoTaskText) and says where the task lives instead of the bare refusal.
    [Fact]
    public void A_task_the_board_lacks_is_refused_with_the_text_the_link_client_recognises() =>
        Assert.StartsWith(TaskBoard.NoTaskText, new TaskBoard([]).Find("ed73fae0-ef9d-4ef8-a010-2c868a27a5cf").Error);

    [Fact]
    public void Says_a_missing_task_is_on_another_pc_with_its_short_id()
    {
        var text = TaskLink.NotOnThisPc("ed73fae0-ef9d-4ef8-a010-2c868a27a5cf");
        Assert.StartsWith("Task ed73fae0 is not on this PC's Deskbar.", text);
        Assert.Contains("someone else's pull request or issue", text);
        // Deskbar task e6290b03: the way to this PC's own task for the thread is named.
        Assert.Contains("Start a Deskbar task button", text);
    }

    [Fact]
    public void Says_a_missing_task_is_on_another_pc_in_one_line_for_the_problem_line()
    {
        var text = TaskLink.NotOnThisPcLine("ed73fae0-ef9d-4ef8-a010-2c868a27a5cf");
        Assert.StartsWith("Task ed73fae0 is not on this PC's Deskbar:", text);
        Assert.DoesNotContain("\n", text);
        Assert.Contains("Start a Deskbar task button", text);
    }

    // Anything else stays out, so the protocol cannot carry a command, a path or a shorter prefix into the pipe.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("deskbar://task/")]
    [InlineData("deskbar://task/5016d5")]
    [InlineData("deskbar://task/5016d533 --close-windows")]
    [InlineData("deskbar://task/5016d533/../windows")]
    [InlineData("deskbar://workspace/5016d533")]
    [InlineData("deskbar://task/zzzzzzzz")]
    [InlineData("https://evil.example/task#5016d533")]
    [InlineData("https://deskbar.app.evil.example/task#5016d533")]
    [InlineData("https://deskbar.app/other#5016d533")]
    [InlineData("https://deskbar.evil.example/task/5016d533")]
    [InlineData("https://deskbar/other/5016d533")]
    [InlineData("https://deskbar.app/task/5016d533/../x")]
    [InlineData("ctl")]
    public void Refuses_anything_that_is_not_a_task_link(string? link) =>
        Assert.False(TaskLink.TaskIdOf(link).HasValue);

    // THE "START A DESKBAR TASK" BUTTON (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button").
    [Theory]
    [InlineData("deskbar://new/https%3A%2F%2Fgithub.com%2FAppifySheets%2FDeskbar%2Fissues%2F12", "appifysheets", "deskbar", 12, IssueKind.Issue)]
    [InlineData("deskbar:new/https%3A%2F%2Fgithub.com%2Fo%2Fr%2Fpull%2F7", "o", "r", 7, IssueKind.PullRequest)]
    [InlineData("https://github.com/o/r/issues/3", "o", "r", 3, IssueKind.Issue)]
    [InlineData("deskbar://NEW/https%3A%2F%2Fgithub.com%2Fo%2Fr%2Fissues%2F3", "o", "r", 3, IssueKind.Issue)]
    [InlineData("deskbar://new/https%3A%2F%2Fgithub.com%2Fo%2Fr%2Fissues%2F3%0A", "o", "r", 3, IssueKind.Issue)]
    public void A_new_link_names_its_thread(string link, string owner, string repo, int number, IssueKind kind)
    {
        var thread = TaskLink.ThreadOf(link);
        Assert.True(thread.HasValue);
        Assert.Equal(new IssueLink(owner, repo, number, kind), thread.Value);
        // A new link is never a task link, however it is written.
        Assert.False(TaskLink.TaskIdOf(link).HasValue);
        Assert.False(TaskLink.Is(link));
    }

    [Theory]
    [InlineData("deskbar://new/https%3A%2F%2Fevil.example%2Fo%2Fr%2Fissues%2F1")]
    [InlineData("deskbar://new/javascript%3Aalert(1)")]
    [InlineData("deskbar://new/https%3A%2F%2Fgithub.com%2Fo%2Fr%2Fissues%2F1%2Fextra")]
    [InlineData("deskbar://new/https%3A%2F%2Fgist.github.com%2Fo%2F1")]
    [InlineData("deskbar://new/https%253A%252F%252Fgithub.com%252Fo%252Fr%252Fissues%252F1")] // double-encoded
    [InlineData("deskbar://new/")]
    [InlineData("https://github.com/o/../issues/1")]
    [InlineData("https://github.com/o/./issues/1")]
    [InlineData("https://github.com/../r/issues/1")]
    [InlineData("https://github.com/\u212Aevin/r/issues/1")] // Kelvin sign is not ASCII K
    [InlineData("https://github.com/o/r/issues/0")]
    [InlineData("https://github.com/o/r/issues/99999999999")]
    // Final review of PR 2, M2: the address must be exactly the thread's, so a query or a fragment is refused, not dropped.
    [InlineData("https://github.com/o/r/pull/7?tab=files")]
    [InlineData("https://github.com/o/r/issues/3#issuecomment-5")]
    [InlineData("deskbar://new/https%3A%2F%2Fgithub.com%2Fo%2Fr%2Fpull%2F7%3Ftab%3Dfiles")]
    [InlineData("deskbar://new/https%3A%2F%2Fgithub.com%2Fo%2Fr%2Fissues%2F3%23issuecomment-5")]
    public void Anything_but_a_github_issue_or_pull_request_is_refused(string link) =>
        Assert.False(TaskLink.ThreadOf(link).HasValue);

    [Fact]
    public void A_new_link_is_never_a_task_link()
    {
        var thread = new IssueLink("o", "r", 3);
        Assert.False(TaskLink.TaskIdOf(TaskLink.NewApp(thread)).HasValue);
        Assert.False(TaskLink.Is(TaskLink.NewApp(thread)));
        Assert.False(TaskLink.TaskIdOf(TaskLink.NewWeb(thread)).HasValue);
    }

    [Fact]
    public void The_button_links_to_the_new_page_with_the_thread() =>
        Assert.Equal(
            "[![Start a Deskbar task](https://deskbar.app/badge/start-task.svg)](https://deskbar.app/new#https://github.com/o/r/issues/3)",
            TaskLink.StartButton(new IssueLink("o", "r", 3)));

    [Fact]
    public void NewApp_round_trips_through_ThreadOf()
    {
        var thread = new IssueLink("o", "r", 9, IssueKind.PullRequest);
        Assert.Equal(thread, TaskLink.ThreadOf(TaskLink.NewApp(thread)).Value);
    }
}
