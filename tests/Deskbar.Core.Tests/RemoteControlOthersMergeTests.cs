using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests;

// A MERGE THE USER CANNOT MAKE IS NEVER ASKED (task 4d890f8c, RemoteControl.ClaudeHook's NotAsked). When Deskbar already
// knows that a `task ask` only waits for the task's own open pull request in a repository where GitHub gives the user no
// push access, the question is not raised and the reply says why. Anything else is asked as before. The repository is a
// made-up one; GitHub's answers are put on TaskService by hand, as RunningChangeWatch would.
public sealed class RemoteControlOthersMergeTests
{
    static readonly DateTimeOffset Clock = new(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
    const string Repo = @"C:\repos\TaskSpaces";
    static readonly PullRequestLink Site18 = new("example", "site", 18);
    static readonly RunningBuild Build = new("AppifySheets", "Deskbar", "2.6.23", "0123456789abcdef0123456789abcdef01234567");

    // The service's clock: a test moves it where a question must be older than the one before it.
    DateTimeOffset now = Clock;
    readonly TaskService tasks;
    readonly RemoteControl control;
    static readonly IReadOnlySet<string> Session = new HashSet<string> { "s1" };

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    public RemoteControlOthersMergeTests()
    {
        tasks = new TaskService(new MemoryTaskStore(), () => now);
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore(), ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        control = new RemoteControl(manager, tasks: tasks);
        control.Execute(["task", "new", "Contact page", "--session", "s1", "--from", Repo]);
        Assert.True(tasks.AddPullRequest(Task().Id, Site18).IsSuccess);
    }

    TaskItem Task() => tasks.Board.Tasks.Single();

    ControlReply Ask(string question) => control.Execute(["task", "ask", question, "--session", "s1", "--from", Repo]);

    // What the watches would have learned: the pull request open, and (given) the user's push access to its repository.
    void Known(bool? push)
    {
        tasks.Arrived(Build, new Dictionary<string, PullRequestArrival> { [Site18.Key] = new(PullRequestState.Open, false) });
        if (push is { } permitted) tasks.Permitted(Site18, permitted);
    }

    [Fact]
    public void A_merge_the_user_cannot_make_is_not_asked_and_the_reply_says_why()
    {
        Known(push: false);

        var reply = Ask($"Wait for the owner to merge [{Site18.Label}]({Site18.Url}). Nothing else is needed from you.");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(TaskStatus.InProgress, Task().Status);
        Assert.True(Task().Question.HasNoValue);
        using var json = JsonDocument.Parse(reply.Output);
        Assert.Equal(AskedPullRequests.NotAskedText([Site18]), json.RootElement.GetProperty("notAsked").GetString());
    }

    // Deskbar-reports #194: where a repository requires its tests green, a merge ask is refused while they are known not to be
    // and stores nothing, and the merge commands list the pull request as held. Once green, both offer it.
    [Fact]
    public void A_merge_is_neither_asked_nor_offered_before_its_required_check_is_green()
    {
        var health = new PullRequestLink("AppifySheets", "personalized-health", 12);
        Assert.True(tasks.AddPullRequest(Task().Id, health).IsSuccess);
        void Polled(OwnTests tests) => tasks.Watched(RepoWatch.Poll(tasks.Watch, tasks.Board, health.Repository,
            [new PullFacts(health, PullRequestState.Open, Mergeable.Mergeable, "main", "abc", Maybe<string>.None) { HeadCommit = "head1", Tests = tests }], now));
        string Commands() => control.Execute(["task", "merge-commands", "--repo", "AppifySheets/personalized-health"]).Output;
        var question = $"Merge [{health.Label}]({health.Url}): CI is green";

        Polled(OwnTests.Failed);
        var refused = Ask(question);
        Assert.NotEqual(ControlReply.Ok, refused.ExitCode);
        Assert.Contains("\"Tests passed\" check is red", refused.Output);
        Assert.True(Task().Question.HasNoValue);

        Polled(OwnTests.Passed);
        Assert.Equal(ControlReply.Ok, Ask(question).ExitCode);
        Assert.EndsWith("--rebase --match-head-commit head1", Commands());

        // A push after the ask starts the tests again.
        Polled(OwnTests.Running);
        Assert.Contains("HELD, 1 pull request: its \"Tests passed\" check is still running.", Commands());
        Assert.DoesNotContain("gh pr merge", Commands());

        // Set aside by a reply that made the session push again: neither road puts the ask back while the tests run, and the
        // session hears how to keep the old one from coming back on its own.
        SetAside();
        var again = control.Execute(["task", "ask", "--again", "--session", "s1", "--from", Repo]);
        Assert.NotEqual(ControlReply.Ok, again.ExitCode);
        Assert.Contains("run task answered", again.Output);
        Assert.Contains("run task answered", Ask(question).Output);
        Assert.Equal(TaskStatus.InProgress, Task().Status);
        Polled(OwnTests.Passed);
        Assert.Equal(ControlReply.Ok, control.Execute(["task", "ask", "--again", "--session", "s1", "--from", Repo]).ExitCode);
    }

    // Only the exact rule skips the ask. A "?" asks something besides the merge, so it is raised.
    [Fact]
    public void A_question_mark_in_a_repository_the_user_cannot_merge_is_still_asked()
    {
        Known(push: false);

        var reply = Ask($"Wait for the owner to merge [{Site18.Label}]({Site18.Url}), or should I close it?");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(TaskStatus.WaitingOnYou, Task().Status);
        Assert.DoesNotContain("notAsked", reply.Output);
    }

    // Buttons, lettered choices and a wait that speaks to the user all ask the user for something, so they are raised.
    [Theory]
    [InlineData("Wait for the owner to merge {0}\n--options\nPing them\nLeave it")]
    [InlineData("Wait for the owner to merge {0}\nA: ping them\nB: leave it")]
    [InlineData("Wait for your OK to merge {0}")]
    public void A_choice_or_a_word_to_the_user_in_a_repository_the_user_cannot_merge_is_still_asked(string question)
    {
        Known(push: false);

        var reply = Ask(string.Format(question, $"[{Site18.Label}]({Site18.Url})"));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(TaskStatus.WaitingOnYou, Task().Status);
        Assert.DoesNotContain("notAsked", reply.Output);
    }

    // The user's reply while the session works sets the question aside (RepliedTasks): In progress, the question kept.
    void SetAside()
    {
        now = now.AddMinutes(1);
        Assert.True(tasks.Comment(Task().Id, Maybe<string>.None, "remove the footnote").IsSuccess);
        now = now.AddMinutes(1);
        tasks.Stalled(Session, Session);
        Assert.True(Task().QuestionSetAside.HasValue);
    }

    // PullRequestWatch's look, with GitHub saying Site18 is open: what takes a merge-only question back.
    void WatchLooks()
    {
        var scheduler = new Microsoft.Reactive.Testing.TestScheduler();
        using var watch = new PullRequestWatch(tasks,
            _ => System.Threading.Tasks.Task.FromResult(Result.Success(new PullRequestFacts(PullRequestState.Open, Maybe<DateTimeOffset>.None))),
            scheduler, System.Reactive.Concurrency.Scheduler.Immediate);
        scheduler.AdvanceBy(TimeSpan.FromSeconds(1).Ticks);
    }

    string MergeOnly => $"Wait for the owner to merge [{Site18.Label}]({Site18.Url}). Nothing else is needed from you.";

    // A question with answer buttons is never taken back. Set aside it loses them, and `task ask --again` puts it back
    // without (TaskBoard.Restored), so what Deskbar then sees is a merge-only text it cannot tell from a plain one: it stays.
    [Fact]
    public void A_question_with_buttons_set_aside_and_asked_again_is_not_taken_back()
    {
        Known(push: false);
        Assert.Equal(ControlReply.Ok, Ask(MergeOnly + "\n--options\nPing them\nLeave it").ExitCode);
        Assert.Equal(2, Task().QuestionOptions.Count);
        SetAside();
        now = now.AddMinutes(1);

        Assert.Equal(ControlReply.Ok, control.Execute(["task", "ask", "--again", "--session", "s1", "--from", Repo]).ExitCode);
        Assert.Equal(TaskStatus.WaitingOnYou, Task().Status);
        Assert.Empty(Task().QuestionOptions);
        now = now.AddMinutes(1);
        WatchLooks();

        Assert.Equal(TaskStatus.WaitingOnYou, Task().Status);
        Assert.Equal(MergeOnly, Task().Question.Value);
    }

    // With a question set aside, an ask goes the normal way: `notAsked` would leave the old question to come back later.
    [Fact]
    public void Another_merge_only_text_asked_while_a_question_is_set_aside_is_raised()
    {
        Known(push: false);
        Assert.Equal(ControlReply.Ok, Ask("Which page first?\n--options\nContact\nAbout").ExitCode);
        SetAside();
        now = now.AddMinutes(1);

        var reply = Ask(MergeOnly);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.DoesNotContain("notAsked", reply.Output);
        Assert.Equal(TaskStatus.WaitingOnYou, Task().Status);
        Assert.Equal(MergeOnly, Task().Question.Value);
        Assert.True(Task().QuestionSetAside.HasNoValue);
    }

    [Fact]
    public void The_very_text_that_was_set_aside_comes_back_and_the_watch_leaves_it()
    {
        Known(push: null);
        Assert.Equal(ControlReply.Ok, Ask(MergeOnly).ExitCode);
        SetAside();
        tasks.Permitted(Site18, false);
        now = now.AddMinutes(1);

        var reply = Ask(MergeOnly);

        Assert.DoesNotContain("notAsked", reply.Output);
        Assert.Equal(TaskStatus.WaitingOnYou, Task().Status);
        Assert.True(Task().QuestionSetAside.HasNoValue);
        now = now.AddMinutes(1);
        WatchLooks();

        Assert.Equal(TaskStatus.WaitingOnYou, Task().Status);
        Assert.Equal(MergeOnly, Task().Question.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(null)]
    public void Where_the_user_can_merge_or_nothing_is_known_the_merge_is_asked(bool? push)
    {
        Known(push);

        Ask($"Merge [{Site18.Label}]({Site18.Url})");

        Assert.Equal(TaskStatus.WaitingOnYou, Task().Status);
    }
}
