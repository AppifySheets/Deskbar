using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Task a9ca4329: when Deskbar compacts the manager once it has gone cold (ManagerCompaction.Plan).
public class ManagerCompactionTests
{
    static readonly DateTimeOffset Now = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    static readonly DateOnly Today = new(2026, 11, 29);
    const string Id = "11111111-2222-3333-4444-555555555555";
    static readonly ManagerRecord Record = new(Id, Today);

    // A Fable manager whose last call, two hours ago, sent `prompt` tokens.
    static string[] Tail(long prompt = 100_000) => [ResumeCompactionTests.Call(Now - TimeSpan.FromHours(2), prompt, "claude-fable-5-2")];

    static ClaudeAgent Row(bool busy = false, bool process = true) =>
        new(Id, Maybe<string>.None, @"C:\state\manager", true, busy, "Deskbar manager") { HasProcess = process };

    static Maybe<ManagerCompactionStep> Plan(string[]? tail = null, ManagerRecord? record = null, IReadOnlyCollection<ClaudeAgent>? listed = null,
        bool window = false, bool held = false, DateTimeOffset? resumed = null, string? tried = null) =>
        ManagerCompaction.Plan(record ?? Record, tail ?? Tail(), listed ?? [], Today, Now, window, held, resumed, tried);

    [Fact]
    public void A_big_cold_manager_that_is_not_running_is_compacted() =>
        Assert.True(Plan().HasValue);

    [Fact]
    public void A_big_cold_idle_running_manager_is_compacted_and_its_row_kept_for_the_restore() =>
        Assert.True(Plan(listed: [Row()]).Value.Running.HasValue);

    [Fact]
    public void A_manager_under_the_threshold_is_not() =>
        Assert.False(Plan(Tail(ManagerCompaction.BigPrompt - 1)).HasValue);

    [Fact]
    public void A_warm_manager_is_not() =>
        Assert.False(Plan([ResumeCompactionTests.Call(Now - TimeSpan.FromMinutes(30), 200_000, "claude-fable-5-2")]).HasValue);

    // Task d0f0c630: ResumeCompaction now judges a conversation with no billed call by its size, but the manager's step is
    // keyed on its last call, so a manager with none is left alone rather than read past the end of a Maybe.
    [Fact]
    public void A_manager_with_no_billed_call_is_not_even_when_big() =>
        Assert.False(Plan([.. Enumerable.Repeat("{\"type\":\"attachment\",\"attachment\":{\"content\":\"" + new string('x', 100_000) + "\"}}", 10)]).HasValue);

    [Fact]
    public void Yesterdays_manager_is_not() =>
        Assert.False(Plan(record: Record with { Day = Today.AddDays(-1) }).HasValue);

    [Fact]
    public void A_busy_manager_is_not() =>
        Assert.False(Plan(listed: [Row(busy: true)]).HasValue);

    [Fact]
    public void A_listed_manager_with_no_process_is_not() =>
        Assert.False(Plan(listed: [Row(process: false)]).HasValue);

    [Fact]
    public void Not_while_its_window_is_open() =>
        Assert.False(Plan(window: true).HasValue);

    [Fact]
    public void Not_while_held_by_the_usage_limit() =>
        Assert.False(Plan(held: true).HasValue);

    [Fact]
    public void Not_within_the_grace_after_a_resume() =>
        Assert.False(Plan(resumed: Now - TimeSpan.FromMinutes(2)).HasValue);

    [Fact]
    public void Not_twice_for_the_same_last_call() =>
        Assert.False(Plan(tried: ManagerCompaction.KeyOf(Id, ResumeCompaction.LastCall(Tail()).Value)).HasValue);

    [Fact]
    public void Not_again_once_a_boundary_follows_the_last_call() =>
        Assert.False(Plan([.. Tail(), ResumeCompactionTests.BoundaryLine(Now - TimeSpan.FromHours(1), 100_000, 15_000)]).HasValue);
}
