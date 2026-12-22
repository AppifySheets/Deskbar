using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Task b0fd7957: tokens and dollars per task, read from Claude Code transcripts (ClaudeUsage), owned by stints (TaskCosts),
// kept on the task (TaskBoard.RecordCosts) and in tasks.json (JsonTaskStore).
public sealed class TaskCostTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 11, 28, 15, 0, 0, TimeSpan.Zero);
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-task-cost-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir))
            Directory.Delete(dir, recursive: true);
    }

    // An assistant line as Claude Code writes it: one per content block, each repeating the response's usage.
    static string Line(string id, string at, string model = "claude-opus-5-5", long input = 2, long written1h = 1000,
        long written5m = 0, long read = 10_000, long output = 100, string requestId = "req_1", string speed = "standard") =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            type = "assistant", timestamp = at, requestId,
            message = new
            {
                id, model,
                usage = new
                {
                    input_tokens = input, cache_creation_input_tokens = written1h + written5m, cache_read_input_tokens = read,
                    output_tokens = output,
                    cache_creation = new { ephemeral_1h_input_tokens = written1h, ephemeral_5m_input_tokens = written5m },
                    speed,
                },
            },
        });

    [Fact]
    public void A_response_written_as_several_lines_counts_once()
    {
        var calls = ClaudeUsage.CallsOf([
            Line("msg_a", "2026-11-28T10:00:00Z"), Line("msg_a", "2026-11-28T10:00:01Z"), Line("msg_b", "2026-11-28T10:01:00Z"),
        ]);

        Assert.Equal(["msg_a|req_1", "msg_b|req_1"], calls.Select(c => c.Key));
    }

    [Fact]
    public void Refused_calls_user_turns_and_broken_lines_are_skipped()
    {
        var calls = ClaudeUsage.CallsOf([
            Line("msg_a", "2026-11-28T10:00:00Z", model: "<synthetic>"),
            """{"type":"assistant","isApiErrorMessage":true,"timestamp":"2026-11-28T10:00:00Z","message":{"id":"m","model":"claude-opus-5-5","usage":{"output_tokens":5}}}""",
            """{"type":"user","timestamp":"2026-11-28T10:00:00Z","message":{"role":"user","content":"usage"}}""",
            """{"type":"assistant","timestamp":"2026-11-28T10:0""",
            "",
        ]);

        Assert.Empty(calls);
    }

    [Fact]
    public void A_call_is_priced_by_its_model_lifetime_and_speed()
    {
        // Opus 5.5: $4 in, $20 out, $0.20 read; a 1-hour write at 2x input, a 5-minute one at 1.25x.
        var call = ClaudeUsage.CallOf(Line("m", "2026-11-28T10:00:00Z", input: 1_000_000, written1h: 1_000_000,
            written5m: 1_000_000, read: 1_000_000, output: 1_000_000)).Value;
        Assert.Equal(4m + 8m + 5m + 0.20m + 20m, call.Dollars);

        var fast = ClaudeUsage.CallOf(Line("m", "2026-11-28T10:00:00Z", input: 1_000_000, written1h: 0, read: 0, output: 0,
            speed: "fast")).Value;
        Assert.Equal(8m, fast.Dollars);

        // Fable 5.2's cache read is 2.5% of its input, not the usual 10%.
        Assert.Equal(0.20m, ClaudePrices.RateOf("claude-fable-5-2").Read);
        // An id the table does not know is priced as its family's current model, a newer minor version included; a date
        // suffix or a platform prefix does not hide a known one.
        Assert.Equal(ClaudePrices.RateOf("claude-opus-5-5"), ClaudePrices.RateOf("claude-opus-9"));
        Assert.Equal(ClaudePrices.RateOf("claude-opus-5-5"), ClaudePrices.RateOf("claude-opus-5-6"));
        Assert.Equal(ClaudePrices.RateOf("claude-opus-5-6"), ClaudePrices.RateOf("claude-opus-5-7"));
        Assert.Equal(ClaudePrices.RateOf("claude-fable-5-2"), ClaudePrices.RateOf("claude-fable-5-3"));
        Assert.Equal(ClaudePrices.RateOf("claude-sonnet-5-5"), ClaudePrices.RateOf("claude-sonnet-6"));
        Assert.Equal(3m, ClaudePrices.RateOf("claude-sonnet-4-5-20250929").Input);
        Assert.Equal(15m, ClaudePrices.RateOf("us.anthropic.claude-opus-4-1").Input);
        Assert.Equal(3m, ClaudePrices.RateOf("claude-3-5-sonnet-20241022").Input);
    }

    [Fact]
    public void A_line_without_the_lifetime_split_counts_its_writes_as_five_minute_ones()
    {
        var call = ClaudeUsage.CallOf(
            """{"type":"assistant","timestamp":"2026-11-28T10:00:00Z","message":{"id":"m","model":"claude-opus-5-5","usage":{"input_tokens":0,"cache_creation_input_tokens":1000000,"output_tokens":0}}}""").Value;

        Assert.Equal(1_000_000, call.Written5m);
        Assert.Equal(5m, call.Dollars);
    }

    // Two tasks the same session worked on one after the other, and a second session on the first task.
    static (TaskBoard Board, Guid First, Guid Second) TwoTasks()
    {
        var first = TaskBoard.Empty.Create("First", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\repos\x", Now.AddHours(-5), Maybe<DateTimeOffset>.None), Now.AddHours(-5), Guid.NewGuid()).Value;
        var second = first.Board.Create("Second", Maybe<Guid>.None,
            new TaskSession("s1", @"C:\repos\x", Now.AddHours(-2), Maybe<DateTimeOffset>.None), Now.AddHours(-2), Guid.NewGuid()).Value;
        return (second.Board, first.Task.Id, second.Task.Id);
    }

    [Fact]
    public void A_call_belongs_to_the_task_its_session_joined_last_and_the_first_task_has_the_calls_before_joining()
    {
        var (board, first, second) = TwoTasks();
        var calls = ClaudeUsage.CallsOf([
            Line("before", Now.AddHours(-6).ToString("O")),     // before the first join: the first task's
            Line("during", Now.AddHours(-3).ToString("O")),     // on the first task
            Line("after", Now.AddHours(-1).ToString("O")),      // after joining the second
        ]);
        var costs = TaskCosts.CostsOf(board.Tasks, board.Tasks, _ => calls, TimeZoneInfo.Utc);
        TaskCost CostOf(Guid id) => costs.Single(c => c.Id == id).Cost;

        Assert.Equal(2, CostOf(first).Calls);
        Assert.Equal(1, CostOf(second).Calls);
        Assert.Equal(Now.AddHours(-1), CostOf(second).Through);
    }

    [Fact]
    public void A_session_that_rejoins_a_task_keeps_its_early_calls_there()
    {
        var (board, first, second) = TwoTasks();
        // The session goes back to the first task an hour ago: the join restamps its entry there.
        var rejoined = board.Join(first, new TaskSession("s1", @"C:\repos\x", Now.AddHours(-1), Maybe<DateTimeOffset>.None), Now.AddHours(-1));
        Assert.True(rejoined.IsSuccess, rejoined.IsFailure ? rejoined.Error : "");
        var calls = ClaudeUsage.CallsOf([
            Line("early", Now.AddHours(-4).ToString("O")),      // on the first task, before the second existed
            Line("middle", Now.AddHours(-1.5).ToString("O")),   // on the second task
            Line("late", Now.AddHours(-0.5).ToString("O")),     // back on the first
        ]);

        var costs = TaskCosts.CostsOf(rejoined.Value.Tasks, rejoined.Value.Tasks, _ => calls, TimeZoneInfo.Utc);

        Assert.Equal(2, costs.Single(c => c.Id == first).Cost.Calls);
        Assert.Equal(1, costs.Single(c => c.Id == second).Cost.Calls);
    }

    [Fact]
    public void A_fork_on_another_task_does_not_count_its_parents_calls_again()
    {
        var parent = TaskBoard.Empty.Create("Parent", Maybe<Guid>.None,
            new TaskSession("parent", @"C:\repos\x", Now.AddHours(-5), Maybe<DateTimeOffset>.None), Now.AddHours(-5), Guid.NewGuid()).Value;
        var fork = parent.Board.Create("Fork", Maybe<Guid>.None,
            new TaskSession("fork", @"C:\repos\x", Now.AddHours(-1), Maybe<DateTimeOffset>.None), Now.AddHours(-1), Guid.NewGuid()).Value;
        var board = fork.Board.Tasks;
        var parentCalls = ClaudeUsage.CallsOf([Line("p1", Now.AddHours(-4).ToString("O")), Line("p2", Now.AddHours(-3).ToString("O"))]);
        // The fork's transcript starts with its parent's lines, under the same keys and times.
        var forkCalls = ClaudeUsage.CallsOf([Line("p1", Now.AddHours(-4).ToString("O")), Line("p2", Now.AddHours(-3).ToString("O")),
            Line("f1", Now.AddMinutes(-30).ToString("O"))]);

        var costs = TaskCosts.CostsOf(board, board, id => id == "parent" ? parentCalls : forkCalls, TimeZoneInfo.Utc);

        Assert.Equal(2, costs.Single(c => c.Id == parent.Task.Id).Cost.Calls);
        Assert.Equal(1, costs.Single(c => c.Id == fork.Task.Id).Cost.Calls);
    }

    [Fact]
    public void The_cost_splits_by_model_and_by_local_day()
    {
        var cost = SessionCost.Of("s1", ClaudeUsage.CallsOf([
            Line("a", "2026-11-27T23:30:00Z", model: "claude-opus-5-5"),
            Line("b", "2026-11-28T00:30:00Z", model: "claude-sonnet-5-5"),
        ]), TimeZoneInfo.CreateCustomTimeZone("plus4", TimeSpan.FromHours(4), "plus4", "plus4")).Value;

        Assert.Equal(["claude-opus-5-5", "claude-sonnet-5-5"], cost.Models.Select(m => m.Model));
        Assert.Equal([new DateOnly(2026, 11, 28)], cost.Days.Select(d => d.Day));
        Assert.Equal(cost.Dollars, cost.Models.Sum(m => m.Dollars));
    }

    static SessionCost Part(string session, int calls, decimal dollars) =>
        new(session, 1, 2, 3, 4, dollars, calls, 10, Now, [new ModelCost("claude-opus-5-5", 10, dollars)], [new DayCost(new DateOnly(2026, 11, 28), 10, dollars)]);

    static TaskCost Cost(int calls, decimal dollars) => new([Part("s1", calls, dollars)]);

    [Fact]
    public void A_recorded_cost_never_shrinks_and_an_unchanged_one_is_not_saved_again()
    {
        var (board, first, _) = TwoTasks();
        var recorded = board.RecordCosts([(first, Cost(10, 5m))]);
        TaskCost CostOn(TaskBoard b) => b.Tasks.Single(t => t.Id == first).Cost.Value;

        Assert.Equal(5m, CostOn(recorded).Dollars);
        // Fewer calls: a transcript went missing, the task did not get cheaper.
        Assert.Same(recorded, recorded.RecordCosts([(first, Cost(4, 1m))]));
        // The same calls again: nothing to save.
        Assert.Same(recorded, recorded.RecordCosts([(first, Cost(10, 5m))]));
        Assert.Equal(7m, CostOn(recorded.RecordCosts([(first, Cost(12, 7m))])).Dollars);
        // Recording does not make the task look freshly changed.
        Assert.Equal(board.Tasks.Single(t => t.Id == first).UpdatedAt, recorded.Tasks.Single(t => t.Id == first).UpdatedAt);
    }

    [Fact]
    public void A_session_whose_transcript_is_gone_keeps_its_part_while_the_others_grow()
    {
        var (board, first, _) = TwoTasks();
        var recorded = board.RecordCosts([(first, new TaskCost([Part("old", 100, 50m), Part("new", 5, 2m)]))]);

        // The old session's transcript is gone: the recount has only the new one, which has grown.
        var later = recorded.RecordCosts([(first, new TaskCost([Part("new", 7, 3m)]))]);

        var cost = later.Tasks.Single(t => t.Id == first).Cost.Value;
        Assert.Equal(53m, cost.Dollars);
        Assert.Equal(107, cost.Calls);
    }

    [Fact]
    public void A_cost_survives_the_file_and_a_damaged_one_reads_as_none()
    {
        var (board, first, second) = TwoTasks();
        var store = new JsonTaskStore(dir);
        Assert.True(store.Save(board.RecordCosts([(first, Cost(10, 5.1234m))])).IsSuccess);

        var loaded = store.Load().Value;
        var cost = loaded.Tasks.Single(t => t.Id == first).Cost.Value;
        Assert.Equal(5.1234m, cost.Dollars);
        Assert.Equal(10, cost.Calls);
        Assert.Equal(new DateOnly(2026, 11, 28), cost.Days.Single().Day);
        Assert.Equal("claude-opus-5-5", cost.Models.Single().Model);
        Assert.True(loaded.Tasks.Single(t => t.Id == second).Cost.HasNoValue);

        var path = Path.Combine(dir, "tasks.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"calls\": 10", "\"calls\": \"many\""));
        var damaged = new JsonTaskStore(dir).Load();
        Assert.True(damaged.IsSuccess, damaged.IsFailure ? damaged.Error : "");
        Assert.True(damaged.Value.Tasks.Single(t => t.Id == first).Cost.HasNoValue);
    }

    [Fact]
    public void A_closed_task_is_counted_until_a_day_after_its_last_change_or_once_when_it_has_no_cost()
    {
        var task = TwoTasks().Board.Tasks.First() with { Status = TaskStatus.Closed, UpdatedAt = Now.AddDays(-2) };

        Assert.True(TaskCosts.Due(task, Now));
        Assert.False(TaskCosts.Due(task with { Cost = Cost(1, 1m) }, Now));
        Assert.True(TaskCosts.Due(task with { Cost = Cost(1, 1m), UpdatedAt = Now.AddHours(-3) }, Now));
    }

    [Fact]
    public void The_chip_says_dollars_and_tokens_the_way_people_say_them()
    {
        Assert.Equal("$14.20 · 3.1M tokens", TaskCostText.Chip(new([Part("s1", 1, 14.2m) with { Input = 3_100_000, Written = 0, Read = 0, Output = 0 }])));
        Assert.Equal("96k", TaskCostText.Tokens(96_400));
        Assert.Equal("812", TaskCostText.Tokens(812));
        Assert.Equal("<$0.01", TaskCostText.Dollars(0.004m));
        Assert.Contains("By model: opus-5-5 $14.20", TaskCostText.Breakdown(Cost(1, 14.2m)));
    }

    [Fact]
    public void The_reader_reads_only_whole_lines_appended_since_and_counts_subagents()
    {
        Directory.CreateDirectory(Path.Combine(dir, "s1", "subagents"));
        var transcript = Path.Combine(dir, "s1.jsonl");
        File.WriteAllText(transcript, Line("a", "2026-11-28T10:00:00Z") + "\n" + Line("b", "2026-11-28T10:01:00Z")[..40]);
        File.WriteAllText(Path.Combine(dir, "s1", "subagents", "agent-x.jsonl"), Line("sub", "2026-11-28T10:00:30Z") + "\n");
        var reader = new UsageReader();

        // The second line is still being written: it waits.
        Assert.Equal(["a|req_1", "sub|req_1"], reader.CallsOf(transcript).Select(c => c.Key).Order());

        File.WriteAllText(transcript, Line("a", "2026-11-28T10:00:00Z") + "\n" + Line("b", "2026-11-28T10:01:00Z") + "\n");
        Assert.Equal(["a|req_1", "b|req_1", "sub|req_1"], reader.CallsOf(transcript).Select(c => c.Key).Order());

        // A file that got shorter was replaced: read again from the start.
        File.WriteAllText(transcript, Line("c", "2026-11-28T10:02:00Z") + "\n");
        Assert.Equal(["c|req_1", "sub|req_1"], reader.CallsOf(transcript).Select(c => c.Key).Order());
    }
}
