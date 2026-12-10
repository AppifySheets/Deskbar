using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// StartOrder.Of decides which waiting start goes when a slot frees (task 6f5463e6). Each test is a queue in the order
// the starts were asked for (a minute apart unless a test says otherwise), and the order they go in.
public class StartOrderTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    static TaskItem Task(string title, int updatedMinutesAgo = 60, TaskStatus status = TaskStatus.Backlog, bool important = false,
        bool hadSession = false) =>
        new(Guid.NewGuid(), title, Maybe<Guid>.None, status, "", Maybe<string>.None, Now.AddDays(-1),
            Now.AddMinutes(-updatedMinutesAgo), Now.AddDays(-1),
            hadSession ? [new TaskSession("s-" + title, @"E:\repos\X", Now.AddHours(-2), Now.AddHours(-1))] : [],
            Array.Empty<TaskComment>()) { Important = important };

    static IReadOnlyList<string> Order(params TaskItem[] askedInOrder) =>
        StartOrder.Of(askedInOrder.Select((task, i) => (Task: task, Asked: Now.AddMinutes(i))), pending => Maybe.From(pending.Task), pending => pending.Asked)
            .Select(pending => pending.Task.Title).ToList();

    [Fact]
    public void The_start_asked_for_first_goes_first_however_recently_the_others_were_touched()
    {
        // 2026-11-30: 7b445bda asked at 15:02, 80d999cf at 15:05, e2e5a6e3 at 15:43; the later two were touched since,
        // and the old order (most recently updated first) let them both go ahead.
        var order = Order(Task("7b445bda", updatedMinutesAgo: 180), Task("80d999cf", updatedMinutesAgo: 30), Task("e2e5a6e3", updatedMinutesAgo: 5));

        Assert.Equal(["7b445bda", "80d999cf", "e2e5a6e3"], order);
    }

    [Fact]
    public void A_task_that_never_had_a_session_goes_before_one_that_had()
    {
        var order = Order(Task("second session", hadSession: true), Task("never ran"));

        Assert.Equal(["never ran", "second session"], order);
    }

    [Fact]
    public void Waiting_on_you_does_not_put_a_start_ahead()
    {
        var order = Order(Task("backlog"), Task("waiting", status: TaskStatus.WaitingOnYou));

        Assert.Equal(["backlog", "waiting"], order);
    }

    [Fact]
    public void An_important_task_goes_first_among_those_that_never_ran()
    {
        var order = Order(Task("plain"), Task("important", important: true), Task("ran, important", important: true, hadSession: true));

        Assert.Equal(["important", "plain", "ran, important"], order);
    }

    [Fact]
    public void A_start_whose_task_is_gone_goes_last()
    {
        var kept = Task("kept");
        var order = StartOrder.Of(["gone", "kept"], title => title == "kept" ? Maybe.From(kept) : Maybe<TaskItem>.None, _ => Now).ToList();

        Assert.Equal(["kept", "gone"], order);
    }

    [Fact]
    public void The_moment_asked_decides_not_the_place_in_the_queue()
    {
        // ReleaseStarts writes its sorted queue back every poll. B was marked important, sorted ahead of A, then unmarked:
        // the queue now holds B before A, and A, asked first, must still go first (review of the branch).
        var (a, b) = (Task("A"), Task("B"));
        var queue = new[] { (Task: b, Asked: Now.AddMinutes(1)), (Task: a, Asked: Now) };

        var order = StartOrder.Of(queue, pending => Maybe.From(pending.Task), pending => pending.Asked).Select(pending => pending.Task.Title);

        Assert.Equal(["A", "B"], order);
    }

    [Fact]
    public void A_start_back_after_a_restart_goes_before_one_asked_since()
    {
        // RequeueStart dates a start that waited across a restart by its task's Created, which is before now.
        var restored = Task("restored");
        var queue = new[] { (Task: Task("asked since"), Asked: Now), (Task: restored, Asked: restored.Created) };

        var order = StartOrder.Of(queue, pending => Maybe.From(pending.Task), pending => pending.Asked).Select(pending => pending.Task.Title);

        Assert.Equal(["restored", "asked since"], order);
    }

    // Deskbar task 861bbb5a: a priority task's start goes ahead of a never-started important one asked for earlier.
    [Fact]
    public void A_priority_start_goes_before_a_never_started_important_one()
    {
        var order = Order(Task("important, never ran", important: true), Task("priority", hadSession: true) with { Priority = true });

        Assert.Equal(["priority", "important, never ran"], order);
    }
}
