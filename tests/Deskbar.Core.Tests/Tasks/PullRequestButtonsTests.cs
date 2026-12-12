using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The button atop a recorded pull request's description (PullRequestButtons, spec
// docs/superpowers/specs/2026-12-10-task-issue-design.md, "The button"). GitHub is a fake: a list of bodies the reads
// answer in turn, and every edit kept, so a test reads what was written and how often the body was read.
public sealed class PullRequestButtonsTests
{
    static readonly IssueLink Pull = new("octo-me", "shop", 7, IssueKind.PullRequest);
    const string Marker = "<!-- deskbar:start -->";

    sealed class Fake
    {
        public Queue<string> Bodies { get; } = new();
        public string Author { get; set; } = "octo-me";
        public int Reads { get; private set; }
        public List<string> Edits { get; } = [];
        public Result EditAnswer { get; set; } = Result.Success();
        // The second read of a call (the one right before the write) fails.
        public bool SecondReadFails { get; set; }
        public List<string> Traces { get; } = [];

        public Fake(params string[] bodies) => bodies.ToList().ForEach(Bodies.Enqueue);

        // The last body keeps answering once the queue holds one.
        public PullRequestButtons Make(Maybe<string>? login = null) => new(
            _ =>
            {
                Reads++;
                if (SecondReadFails && Reads % 2 == 0) return Task.FromResult(Result.Failure<PullRequestBody>("HTTP 502"));
                return Task.FromResult(Result.Success(new PullRequestBody(Bodies.Count > 1 ? Bodies.Dequeue() : Bodies.Peek(), Author)));
            },
            (_, body) =>
            {
                Edits.Add(body);
                return Task.FromResult(EditAnswer);
            },
            () => login ?? "octo-me",
            Scheduler.Immediate, Scheduler.Immediate, Traces.Add);
    }

    static string Button => TaskLink.StartButton(Pull);

    [Fact]
    public void A_pull_request_body_gets_the_button_and_keeps_the_text()
    {
        var fake = new Fake("Fixes the cart.\n\n- one\n- two  \n");
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Equal([$"{Marker}\n{Button}\n\nFixes the cart.\n\n- one\n- two  \n"], fake.Edits);
    }

    [Fact]
    public void A_body_already_carrying_the_button_is_left_alone()
    {
        var fake = new Fake($"{Marker}\n{Button}\n\nText");
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Empty(fake.Edits);
    }

    [Fact]
    public void The_body_is_read_again_right_before_the_write()
    {
        // The person edited the description between the two reads: the write is built on the second.
        var fake = new Fake("First text", "Second text");
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Equal(2, fake.Reads);
        Assert.Equal([$"{Marker}\n{Button}\n\nSecond text"], fake.Edits);
    }

    [Fact]
    public void A_failed_edit_is_not_retried()
    {
        var fake = new Fake("Text") { EditAnswer = Result.Failure("HTTP 403") };
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Single(fake.Edits);
        Assert.Contains(fake.Traces, t => t.Contains("403"));
    }

    [Fact]
    public void The_task_issue_link_sits_beside_the_button_when_there_is_one()
    {
        var fake = new Fake("Text");
        using var buttons = fake.Make();
        var issue = new IssueLink("octo-me", "shop", 12);

        buttons.Recorded(Pull, issue);

        Assert.Equal([$"{Marker}\n{Button} · [Task issue]({issue.Url})\n\nText"], fake.Edits);
    }

    [Fact]
    public void A_pull_request_opened_by_someone_else_is_left_alone()
    {
        var fake = new Fake("Text") { Author = "a-colleague" };
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Empty(fake.Edits);
        Assert.Contains(fake.Traces, t => t.Contains("left alone"));
    }

    [Fact]
    public void An_unknown_login_leaves_the_pull_request_alone()
    {
        var fake = new Fake("Text");
        using var buttons = fake.Make(Maybe<string>.None);

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Empty(fake.Edits);
    }

    [Fact]
    public void Windows_line_endings_are_kept()
    {
        var fake = new Fake("Line one\r\nLine two");
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Equal([$"{Marker}\r\n{Button}\r\n\r\nLine one\r\nLine two"], fake.Edits);
    }

    // The write replaces the whole description, so a failed second read (the one that guards against a person's edit in
    // between) means nothing is written.
    [Fact]
    public void A_failed_second_read_writes_nothing()
    {
        var fake = new Fake("Text") { SecondReadFails = true };
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Equal(2, fake.Reads);
        Assert.Empty(fake.Edits);
        Assert.Contains(fake.Traces, t => t.Contains("again") && t.Contains("502"));
    }

    // A person (or the session) added the button between the two reads: the write would double it, so it is left alone.
    [Fact]
    public void A_button_added_between_reads_is_left_alone()
    {
        var fake = new Fake("Text", $"{Marker}\n{Button}\n\nText");
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None);

        Assert.Equal(2, fake.Reads);
        Assert.Empty(fake.Edits);
    }

    // Task 137c3233: the task's own link goes first on the button's line, so the way back to the task is there even when
    // the session left it out of the description.
    static readonly Guid TaskId = Guid.Parse("137c3233-68c6-4e52-baaf-56a5353c1537");

    [Fact]
    public void The_task_link_goes_first_on_the_button_line()
    {
        var fake = new Fake("Text");
        using var buttons = fake.Make();
        var issue = new IssueLink("octo-me", "shop", 12);

        buttons.Recorded(Pull, issue, TaskId);

        Assert.Equal([$"{Marker}\n{TaskLink.Markdown(TaskId)} · {Button} · [Task issue]({issue.Url})\n\nText"], fake.Edits);
    }

    // A session that followed the briefing already linked its task: the line does not link it twice.
    [Theory]
    [InlineData("[Deskbar task 137c3233](https://deskbar.app/task#137c3233-68c6-4e52-baaf-56a5353c1537)\n\nText")]
    [InlineData("See <a href=\"https://deskbar.app/task#137C3233-68C6-4E52-BAAF-56A5353C1537\">the task</a>")]
    [InlineData("deskbar://task/137c3233-68c6-4e52-baaf-56a5353c1537")]
    public void A_description_already_linking_the_task_gets_only_the_button(string body)
    {
        var fake = new Fake(body);
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None, TaskId);

        Assert.Equal([$"{Marker}\n{Button}\n\n{body}"], fake.Edits);
    }

    // Another task's link in the description does not stand in for this one's.
    [Fact]
    public void A_link_to_another_task_does_not_count()
    {
        var other = TaskLink.Markdown(Guid.Parse("ee0bf0c4-0000-0000-0000-000000000000"));
        var fake = new Fake($"Part 1 of 2 for {other}");
        using var buttons = fake.Make();

        buttons.Recorded(Pull, Maybe<IssueLink>.None, TaskId);

        Assert.Equal([$"{Marker}\n{TaskLink.Markdown(TaskId)} · {Button}\n\nPart 1 of 2 for {other}"], fake.Edits);
    }

    // The task issue is linked only from the pull request's own repository (a private companion would show its name in a
    // public pull request); owner and repository compare without case.
    [Fact]
    public void The_task_issue_is_linked_only_from_the_same_repository()
    {
        var same = new IssueLink("Octo-Me", "SHOP", 12);
        var companion = new IssueLink("octo-me", "shop-tasks", 3);

        Assert.Equal(same, PullRequestButtons.TaskIssueFor(Pull, same).Value);
        Assert.False(PullRequestButtons.TaskIssueFor(Pull, companion).HasValue);
        Assert.False(PullRequestButtons.TaskIssueFor(Pull, Maybe<IssueLink>.None).HasValue);
    }
}
