using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The rule for parking task windows (Deskbar task 878ffef8, TaskWindowParking): when a window stays, parks or comes back.
public sealed class TaskWindowParkingTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    // Untouched for longer than the wait, so only the other conditions decide.
    static readonly DateTimeOffset LongAgo = Now - TaskWindowParking.ParkAfter - TimeSpan.FromSeconds(1);

    static TaskItem Task(TaskStatus status) =>
        new(Guid.NewGuid(), "t", Maybe<Guid>.None, status, "", Maybe<string>.None, Now, Now, Now, [], []);

    static ParkMove Decide(TaskItem task, bool asksYou = false, bool onParked = false, bool isActive = false, bool hasUnsent = false,
        DateTimeOffset? lastTouched = null) =>
        TaskWindowParking.Decide(task, asksYou, onParked, isActive, hasUnsent, lastTouched ?? LongAgo, Now);

    [Theory]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.Backlog)]
    [InlineData(TaskStatus.Done)]
    [InlineData(TaskStatus.WaitingOnOthers)]
    public void A_task_that_does_not_need_you_parks_its_window(TaskStatus status) =>
        Assert.Equal(ParkMove.Park, Decide(Task(status)));

    [Fact]
    public void A_task_waiting_on_you_keeps_its_window() =>
        Assert.Equal(ParkMove.Stay, Decide(Task(TaskStatus.WaitingOnYou)));

    [Fact]
    public void A_snoozed_task_waiting_on_you_parks_its_window() =>
        Assert.Equal(ParkMove.Park, Decide(Task(TaskStatus.WaitingOnYou) with { SnoozedUntil = Now.AddHours(1) }));

    [Fact]
    public void A_working_task_whose_session_waits_on_your_click_keeps_its_window_and_calls_a_parked_one_back()
    {
        Assert.Equal(ParkMove.Stay, Decide(Task(TaskStatus.InProgress), asksYou: true));
        Assert.Equal(ParkMove.Return, Decide(Task(TaskStatus.InProgress), asksYou: true, onParked: true));
    }

    [Fact]
    public void A_closed_task_never_parks_its_window_and_a_parked_one_comes_back()
    {
        Assert.Equal(ParkMove.Stay, Decide(Task(TaskStatus.Closed)));
        Assert.Equal(ParkMove.Return, Decide(Task(TaskStatus.Closed), onParked: true));
    }

    [Fact]
    public void The_active_window_stays() =>
        Assert.Equal(ParkMove.Stay, Decide(Task(TaskStatus.InProgress), isActive: true));

    [Fact]
    public void A_window_with_an_unsent_reply_stays() =>
        Assert.Equal(ParkMove.Stay, Decide(Task(TaskStatus.InProgress), hasUnsent: true));

    [Fact]
    public void A_window_touched_within_the_wait_stays_and_parks_once_it_has_passed()
    {
        var task = Task(TaskStatus.InProgress);
        Assert.Equal(ParkMove.Stay, Decide(task, lastTouched: Now - TaskWindowParking.ParkAfter + TimeSpan.FromSeconds(1)));
        Assert.Equal(ParkMove.Park, Decide(task, lastTouched: Now - TaskWindowParking.ParkAfter));
    }

    [Fact]
    public void A_parked_window_comes_back_when_its_task_waits_on_you_even_while_you_were_typing_in_it() =>
        Assert.Equal(ParkMove.Return, Decide(Task(TaskStatus.WaitingOnYou), onParked: true, hasUnsent: true,
            lastTouched: Now));

    [Fact]
    public void A_parked_window_stays_parked_while_its_task_does_not_need_you()
    {
        Assert.Equal(ParkMove.Stay, Decide(Task(TaskStatus.InProgress), onParked: true));
        Assert.Equal(ParkMove.Stay, Decide(Task(TaskStatus.WaitingOnYou) with { SnoozedUntil = Now.AddHours(1) }, onParked: true));
    }
}
