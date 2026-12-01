using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// THE QUESTION CHIME (Deskbar-reports #12, QuestionChime): a sound once when a task starts waiting on the user, never on
// the first look after start, not for the same question asked again or reworded, once per burst.
public sealed class QuestionChimeTests
{
    static readonly DateTimeOffset t0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
    static readonly Guid id1 = Guid.Parse("11111111-0000-0000-0000-000000000001");
    static readonly Guid id2 = Guid.Parse("22222222-0000-0000-0000-000000000002");
    static readonly IReadOnlySet<string> NoPermissions = ImmutableHashSet<string>.Empty;

    static DateTimeOffset At(double seconds) => t0.AddSeconds(seconds);

    static TaskItem Task(Guid id, TaskStatus status = TaskStatus.InProgress) =>
        new(id, "Bar blink", Maybe<Guid>.None, status, "", Maybe<string>.None, t0.AddDays(-1), t0.AddDays(-1), t0.AddDays(-1), [], []);

    // A task waiting on the user with `question`, asked at `at` (TaskBoard.Ask sets Raised on every ask).
    static TaskItem Asked(Guid id, DateTimeOffset at, string question = "Merge PR 512?") =>
        Task(id, TaskStatus.WaitingOnYou) with { Question = question, Raised = at, WaitingSince = at };

    static ImmutableDictionary<Guid, QuestionChime.Asked> Waiting(params TaskItem[] tasks) =>
        QuestionChime.Waiting(new TaskBoard(tasks));

    // The chime after a first look at `tasks` at t0, which only learns.
    static QuestionChime Learned(params TaskItem[] tasks) =>
        QuestionChime.Start.After(Waiting(tasks), NoPermissions, t0).Next;

    [Fact]
    public void The_first_look_only_learns()
    {
        var (_, ring) = QuestionChime.Start.After(Waiting(Asked(id1, At(-60))), ImmutableHashSet.Create("req-1-1"), t0);

        Assert.False(ring);
    }

    [Fact]
    public void A_task_that_starts_waiting_rings()
    {
        var (_, ring) = Learned(Task(id1)).After(Waiting(Asked(id1, At(10))), NoPermissions, At(10));

        Assert.True(ring);
    }

    [Fact]
    public void A_task_still_waiting_does_not_ring_again()
    {
        var (chime, first) = Learned(Task(id1)).After(Waiting(Asked(id1, At(10))), NoPermissions, At(10));
        var (_, second) = chime.After(Waiting(Asked(id1, At(10))), NoPermissions, At(60));

        Assert.True(first);
        Assert.False(second);
    }

    // A session re-running `task ask` with the same words moves Raised; the words are the same, so nothing new was asked.
    [Fact]
    public void The_same_question_asked_again_does_not_ring()
    {
        var (_, ring) = Learned(Asked(id1, At(-60))).After(Waiting(Asked(id1, At(30))), NoPermissions, At(30));

        Assert.False(ring);
    }

    // TaskBoard.RewordQuestion replaces the words and leaves Raised alone.
    [Fact]
    public void A_question_reworded_in_place_does_not_ring()
    {
        var (_, ring) = Learned(Asked(id1, At(-60), "Pick one"))
            .After(Waiting(Asked(id1, At(-60), "Pick one: A or B")), NoPermissions, At(30));

        Assert.False(ring);
    }

    [Fact]
    public void A_different_question_from_a_waiting_task_rings()
    {
        var (_, ring) = Learned(Asked(id1, At(-60), "Merge PR 512?"))
            .After(Waiting(Asked(id1, At(30), "Redeploy the portal?")), NoPermissions, At(30));

        Assert.True(ring);
    }

    [Fact]
    public void A_new_permission_question_rings_and_an_old_one_does_not()
    {
        var chime = QuestionChime.Start.After(Waiting(), ImmutableHashSet.Create("req-1-1"), t0).Next;

        Assert.False(chime.After(Waiting(), ImmutableHashSet.Create("req-1-1"), At(30)).Ring);
        Assert.True(chime.After(Waiting(), ImmutableHashSet.Create("req-1-1", "req-2-1"), At(30)).Ring);
    }

    // A snoozed task has been seen and put off; a closed one asks nothing; a question needs words.
    [Fact]
    public void Snoozed_closed_and_wordless_tasks_do_not_count()
    {
        var waiting = Waiting(
            Asked(id1, At(10)) with { SnoozedUntil = At(3600) },
            Asked(id2, At(10)) with { Status = TaskStatus.Closed },
            Task(Guid.NewGuid(), TaskStatus.WaitingOnYou));

        Assert.Empty(waiting);
    }

    // A burst rings once: what arrives inside the gap is taken as seen and does not ring later either.
    [Fact]
    public void A_burst_rings_once()
    {
        var (chime, first) = Learned(Task(id1), Task(id2)).After(Waiting(Asked(id1, At(10)), Task(id2)), NoPermissions, At(10));
        var (afterBurst, second) = chime.After(Waiting(Asked(id1, At(10)), Asked(id2, At(12))), NoPermissions, At(12));
        var (_, later) = afterBurst.After(Waiting(Asked(id1, At(10)), Asked(id2, At(12))), NoPermissions, At(60));

        Assert.True(first);
        Assert.False(second);
        Assert.False(later);
    }

    [Fact]
    public void A_question_after_the_gap_rings_again()
    {
        var (chime, _) = Learned(Task(id1), Task(id2)).After(Waiting(Asked(id1, At(10)), Task(id2)), NoPermissions, At(10));
        var (_, ring) = chime.After(Waiting(Asked(id1, At(10)), Asked(id2, At(10) + QuestionChime.Gap)), NoPermissions,
            At(10) + QuestionChime.Gap);

        Assert.True(ring);
    }

    // A snoozed question has been put off; its snooze ending puts it back on the user, so it rings then.
    [Fact]
    public void A_snoozed_question_rings_when_the_snooze_ends()
    {
        var (_, ring) = Learned(Asked(id1, At(-60)) with { SnoozedUntil = At(30) })
            .After(Waiting(Asked(id1, At(-60))), NoPermissions, At(30));

        Assert.True(ring);
    }

    // A task that was answered and later asks again (it left the waiting set in between) rings.
    [Fact]
    public void A_task_that_asks_again_after_an_answer_rings()
    {
        var (answered, _) = Learned(Asked(id1, At(-60))).After(Waiting(Task(id1)), NoPermissions, At(10));
        var (_, ring) = answered.After(Waiting(Asked(id1, At(-60))), NoPermissions, At(60));

        Assert.True(ring);
    }
}
