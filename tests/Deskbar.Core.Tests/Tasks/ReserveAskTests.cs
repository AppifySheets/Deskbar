using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Ask first past the reserve (ReserveAsk, task 7b445bda, Petre's "ask me first" on 2026-12-01): inside the usage reserve
// his own start, comment, Reevaluate or Wake now asks before it wakes a session; outside it, or for a comment that wakes
// nothing, nothing is asked.
public sealed class ReserveAskTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    static readonly PaceSettings Settings = new(true, 5, 15, 10);

    static TaskItem Task(params TaskSession[] sessions) =>
        new(Guid.NewGuid(), "Fix the login page", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, Now.AddDays(-1),
            Now.AddHours(-2), Now.AddDays(-1), sessions, Array.Empty<TaskComment>());

    static readonly TaskItem Claudes = Task(new TaskSession("s1", @"E:\repos\X", Now.AddHours(-3), Maybe<DateTimeOffset>.None));
    static readonly TaskItem Plain = Task();

    // The pace's reserve decision with the five-hour window at `used` (0..1), four hours from its reset.
    static Maybe<PaceDecision> At(double used) =>
        UsagePace.Reserve(new PaceInput(Now, new UsageReading(new UsageWindow(used, Now.AddHours(4), "allowed", Now), null), null,
            Settings, 0, Maybe<string>.None));

    [Fact]
    public void Inside_the_reserve_a_start_asks_with_where_usage_stands_and_the_task()
    {
        var question = ReserveAsk.Question(At(0.96), Plain, OwnWork.Start);

        Assert.True(question.HasValue);
        Assert.StartsWith("The five-hour window is at 96%, inside the 15% kept for you.", question.Value);
        Assert.Contains("\"Fix the login page\"", question.Value);
        Assert.Contains("Start anyway?", question.Value);
    }

    [Fact]
    public void Under_the_line_nothing_is_asked() =>
        Assert.True(ReserveAsk.Question(At(0.60), Claudes, OwnWork.Start).HasNoValue);

    [Fact]
    // Deskbar task 3fa342e8: No posts the comment held, so the question says so.
    public void A_comment_on_a_task_with_a_session_asks_and_says_no_holds_it_until_the_limits_are_back() =>
        Assert.Contains("No posts it and holds it: Claude gets it once the limits are back", ReserveAsk.Question(At(0.96), Claudes, OwnWork.Comment).Value);

    [Fact]
    public void Send_now_on_a_held_comment_asks_and_says_no_keeps_it_held() =>
        Assert.Contains("No keeps it held until the limits are back", ReserveAsk.Question(At(0.96), Claudes, OwnWork.SendHeld).Value);

    [Fact]
    public void Send_now_on_a_task_no_session_works_on_is_not_asked_about() =>
        Assert.True(ReserveAsk.Question(At(0.96), Plain, OwnWork.SendHeld).HasNoValue);

    // A comment on a task no Claude works on (and with no repeat) wakes nothing, so it goes without a question.
    [Fact]
    public void A_comment_on_a_task_no_session_works_on_is_not_asked_about() =>
        Assert.True(ReserveAsk.Question(At(0.96), Plain, OwnWork.Comment).HasNoValue);

    [Theory]
    [InlineData(OwnWork.Reevaluate, "Reevaluate anyway?")]
    [InlineData(OwnWork.RunNow, "Start anyway?")]
    public void Every_act_that_starts_work_asks(OwnWork work, string choice) =>
        Assert.Contains(choice, ReserveAsk.Question(At(0.90), Claudes, work).Value);

    // An add box's start (Deskbar task b120db86): the task is already added when this is asked, so the box says No keeps it,
    // where a start on an existing task still says No starts nothing. Since task 6ea4e6fb No also queues its start until the
    // usage allows, and the box says that too.
    [Fact]
    public void An_add_box_start_says_no_keeps_the_task()
    {
        var question = ReserveAsk.Question(At(0.94), Plain, OwnWork.AddAndStart).Value;

        Assert.Contains("Starting Claude on \"Fix the login page\" spends from that reserve.", question);
        Assert.EndsWith("Start anyway? No adds the task and starts Claude on it once the usage allows.", question);
        Assert.DoesNotContain("No starts nothing", question);
    }
}
