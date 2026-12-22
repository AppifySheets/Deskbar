using System.Text.Json;
using System.Text.Json.Nodes;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// Part B of step 4 (plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md): the server's outbox file, what a
// hosted session is told while its PC is away (HostedAway), the client's record of what it applied (HostedApplied), and
// the new messages on the wire.
public sealed class HostedOutboxTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 12, 11, 2, 0, 0, TimeSpan.Zero);
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-outbox-test-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }

    HostedOutbox Outbox() => new(folder, () => T0, _ => { });

    static ProxyCall Call(params string[] args) => new(Guid.NewGuid(), Guid.NewGuid(), "abcd1234-aaaa", [.. args], 20000);

    static string Hook(string name, string? command = null) =>
        new JsonObject
        {
            ["hook_event_name"] = name,
            ["session_id"] = "abcd1234-aaaa",
            ["tool_input"] = command is null ? null : new JsonObject { ["command"] = command },
        }.ToJsonString();

    // ---- the outbox file ----

    [Fact]
    public void Entries_are_numbered_in_order_and_survive_a_restart()
    {
        var outbox = Outbox();
        var first = Call("task", "status-line", "A");
        var second = Call("task", "ask", "B");

        Assert.Equal((1L, true), outbox.Append(OutboxKind.Call, first).Value);
        Assert.Equal((2L, false), outbox.Append(OutboxKind.Call, second).Value);

        var again = Outbox();
        Assert.True(again.Any);
        var entries = again.After(0);
        Assert.Equal([1L, 2L], entries.Select(e => e.Seq));
        Assert.Equal(first, entries[0].Call);
        Assert.Equal(second, entries[1].Call);
    }

    [Fact]
    public void Acknowledged_entries_go_and_the_rest_stay()
    {
        var outbox = Outbox();
        outbox.Append(OutboxKind.Call, Call("task", "status-line", "A"));
        outbox.Append(OutboxKind.Call, Call("task", "status-line", "B"));

        outbox.Acknowledged(1);

        Assert.Equal([2L], outbox.After(0).Select(e => e.Seq));
        Assert.Equal([2L], Outbox().After(0).Select(e => e.Seq));
    }

    // Review V5: once everything is acknowledged the file is empty, and a restart must not count from 1 again, or the
    // client, which remembers it applied 2, would skip the next entry.
    [Fact]
    public void Numbers_go_on_after_an_emptying_trim_and_a_restart()
    {
        var outbox = Outbox();
        outbox.Append(OutboxKind.Call, Call("task", "status-line", "A"));
        outbox.Append(OutboxKind.Call, Call("task", "status-line", "B"));
        outbox.Acknowledged(2);
        Assert.False(outbox.Any);

        var restarted = Outbox();

        Assert.Equal((3L, true), restarted.Append(OutboxKind.Call, Call("task", "done")).Value);
    }

    [Fact]
    public void A_batch_stays_under_its_size_but_always_carries_one()
    {
        var outbox = Outbox();
        var big = new string('a', 200 * 1024);
        outbox.Append(OutboxKind.Call, Call("task", "comment", big));
        outbox.Append(OutboxKind.Call, Call("task", "comment", big));

        Assert.Single(outbox.After(0));
        Assert.Equal([2L], outbox.After(1).Select(e => e.Seq));
    }

    [Fact]
    public void A_torn_last_line_is_skipped()
    {
        var outbox = Outbox();
        outbox.Append(OutboxKind.Call, Call("task", "status-line", "A"));
        File.AppendAllText(Path.Combine(folder, "outbox.jsonl"), "{\"seq\":2,\"kind\":");

        var again = Outbox();

        Assert.Equal([1L], again.After(0).Select(e => e.Seq));
        Assert.Equal(2, again.Append(OutboxKind.Call, Call("task", "done")).Value.Seq);
        // The fragment was rewritten away, so the entry after it survives the next restart too (review of PR B, finding 6).
        Assert.Equal([1L, 2L], Outbox().After(0).Select(e => e.Seq));
    }

    [Fact]
    public void Entries_past_their_age_are_dropped_unapplied()
    {
        var at = T0;
        var outbox = new HostedOutbox(folder, () => at, _ => { });
        outbox.Append(OutboxKind.Call, Call("task", "status-line", "old"));

        at = T0 + HostedOutbox.MaxAge + TimeSpan.FromMinutes(1);

        Assert.False(outbox.Any);
        Assert.Equal((2L, true), outbox.Append(OutboxKind.Call, Call("task", "done")).Value);
        Assert.Equal([2L], outbox.After(0).Select(e => e.Seq));
    }

    // Review of PR B, finding 1: an acknowledgement that empties the outbox between a look and an append must not hide
    // that the new entry is the first and has to be sent.
    [Fact]
    public void An_append_after_the_last_acknowledgement_is_first_again()
    {
        var outbox = Outbox();
        outbox.Append(OutboxKind.Call, Call("task", "status-line", "A"));
        outbox.Acknowledged(1);

        Assert.True(outbox.Append(OutboxKind.Call, Call("task", "status-line", "B")).Value.First);
    }

    // ---- the roads while the PC is away ----

    [Fact]
    public void Changes_queue_reads_read_and_hooks_take_their_own_road()
    {
        Assert.Equal(HostedAway.Road.Queue, HostedAway.RoadOf(["task", "status-line", "Busy", "--session", "x"]));
        Assert.Equal(HostedAway.Road.Queue, HostedAway.RoadOf(["task", "done", "--session", "x"]));
        Assert.Equal(HostedAway.Road.Queue, HostedAway.RoadOf(["report", "Broken"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["task", "show", "--session", "x"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["task", "list"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["task", "family"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["task", "red-main", "holds", "appifysheets/deskbar#1"]));
        Assert.Equal(HostedAway.Road.Queue, HostedAway.RoadOf(["task", "red-main", "take", "--session", "x"]));
        // Projects and goals (Deskbar-reports #132 and #133): a project read says the PC is away and a project change
        // queues; every goal call says the PC is away, since a queued one would work out "this week" when it replays.
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["project", "list"]));
        // set and suggest only fail since projects became the bar's groups (task 715d31b6): read road, so the session hears why.
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["project", "suggest", "--apply"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["project", "set", "Gepha", "ecom"]));
        Assert.Equal(HostedAway.Road.Queue, HostedAway.RoadOf(["project", "snooze", "Gepha", "monday"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["goal", "list", "--week"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["goal", "prompt"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["goal", "add", "Ship", "--week"]));
        Assert.Equal(HostedAway.Road.Read, HostedAway.RoadOf(["goal", "prompt", "dismiss"]));
        Assert.Equal(HostedAway.Road.Briefing, HostedAway.RoadOf(["claude-hook", "--json", Hook("SessionStart")]));
        Assert.Equal(HostedAway.Road.Quiet, HostedAway.RoadOf(["claude-hook", "--json", Hook("Stop")]));
        Assert.Equal(HostedAway.Road.Queue, HostedAway.RoadOf(["claude-hook", "--json", Hook("PostToolUse", "gh pr create --title x")]));
        Assert.Equal(HostedAway.Road.Quiet, HostedAway.RoadOf(["claude-hook", "--json", Hook("PostToolUse", "ls")]));
        Assert.Equal(HostedAway.Road.Quiet, HostedAway.RoadOf(["claude-hook", "--json", Hook("UserPromptSubmit")]));
    }

    // Deskbar-reports #121: the server brings an ended record back on the session's SessionStart, and on nothing else.
    [Fact]
    public void Only_a_session_start_hook_is_a_session_start()
    {
        Assert.True(HostedAway.IsSessionStart(["claude-hook", "--json", Hook("SessionStart")]));
        Assert.False(HostedAway.IsSessionStart(["claude-hook", "--json", Hook("SessionEnd")]));
        Assert.False(HostedAway.IsSessionStart(["claude-hook", "--json", Hook("UserPromptSubmit")]));
        Assert.False(HostedAway.IsSessionStart(["task", "show", "SessionStart"]));
        Assert.False(HostedAway.IsSessionStart(["claude-hook", "--json", "not json"]));
        Assert.False(HostedAway.IsSessionStart([]));
    }

    [Fact]
    public void A_read_answers_from_the_last_record_and_only_for_the_sessions_task()
    {
        var task = Guid.Parse("ffe77577-bfc8-460f-af2f-146f5348c7ef");

        var shown = HostedAway.Read(["task", "show", "--session", "x"], task, "the record", "LAPTOP");
        var other = HostedAway.Read(["task", "show", "12345678"], task, "the record", "LAPTOP");
        var mine = HostedAway.Read(["task", "show", "ffe77577"], task, "the record", "LAPTOP");
        var none = HostedAway.Read(["task", "show"], task, Maybe<string>.None, "LAPTOP");
        var link = HostedAway.Read(["task", "link", task.ToString()], task, Maybe<string>.None, "LAPTOP");
        var list = HostedAway.Read(["task", "list"], task, "the record", "LAPTOP");

        Assert.Equal(ControlReply.Ok, shown.ExitCode);
        Assert.Contains("the record", shown.Output);
        Assert.Equal(ControlReply.Failed, other.ExitCode);
        Assert.Equal(ControlReply.Ok, mine.ExitCode);
        Assert.Equal(ControlReply.Failed, none.ExitCode);
        Assert.Contains("deskbar.app/task#ffe77577", link.Output);
        // --all on either side of the id (Deskbar-reports #189): another task is still refused, and the own one says it is cut.
        Assert.Equal(ControlReply.Failed, HostedAway.Read(["task", "show", "--all", "12345678"], task, "the record", "LAPTOP").ExitCode);
        Assert.Contains("--all needs that PC back", HostedAway.Read(["task", "show", "ffe77577", "--all"], task, "the record", "LAPTOP").Output);
        Assert.DoesNotContain("--all", mine.Output);
        Assert.Equal(ControlReply.Failed, list.ExitCode);
    }

    [Fact]
    public void A_project_or_goal_read_while_away_says_whose_list_it_is_and_queues_nothing()
    {
        var task = Guid.Parse("ffe77577-bfc8-460f-af2f-146f5348c7ef");

        var projects = HostedAway.Read(["project", "list", "--from", @"D:\x"], task, "the record", "LAPTOP");
        var goals = HostedAway.Read(["goal", "list", "--week"], task, "the record", "LAPTOP");

        Assert.Equal(ControlReply.Failed, projects.ExitCode);
        Assert.Contains("LAPTOP", projects.Output);
        Assert.Contains("`project list`", projects.Output);
        Assert.DoesNotContain("the record", projects.Output);
        Assert.Contains("`goal list`", goals.Output);
    }

    [Fact]
    public void A_briefing_while_away_is_the_hooks_context_with_the_record()
    {
        var reply = HostedAway.Briefing("the record", "LAPTOP");

        var context = (string?)JsonNode.Parse(reply.Output)!["hookSpecificOutput"]!["additionalContext"];
        Assert.Contains("LAPTOP", context);
        Assert.Contains("the record", context);
        // Deskbar task 54972e42: it says where the session's Run blocks run, as the client's briefing does.
        Assert.Contains("never one on LAPTOP", context);
    }

    [Fact]
    public void Queued_is_quiet_for_a_hook_and_says_so_for_a_command()
    {
        Assert.Equal(HostedCallFallback.Quiet, HostedAway.Queued(hook: true, "LAPTOP"));
        var command = HostedAway.Queued(hook: false, "LAPTOP");
        Assert.Equal(ControlReply.Ok, command.ExitCode);
        Assert.Contains("Queued", command.Output);
    }

    // ---- the client's record of what it applied ----

    [Fact]
    public void Applied_seq_only_moves_forward_and_ran_ids_last_a_week()
    {
        var server = Guid.NewGuid();
        var call = Guid.NewGuid();

        var applied = HostedApplied.Empty.WithSeq(server, 5).WithSeq(server, 3).WithRun(call, T0);

        Assert.Equal(5, applied.SeqOf(server));
        Assert.Equal(0, applied.SeqOf(Guid.NewGuid()));
        Assert.True(applied.HasRun(call));
        Assert.True(applied.Pruned(T0 + TimeSpan.FromDays(6)).HasRun(call));
        Assert.False(applied.Pruned(T0 + TimeSpan.FromDays(8)).HasRun(call));
    }

    [Fact]
    public void Applied_survives_its_file()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var applied = HostedApplied.Empty.WithSeq(Guid.NewGuid(), 7).WithRun(Guid.NewGuid(), T0);

        var read = JsonSerializer.Deserialize<HostedApplied>(JsonSerializer.Serialize(applied, options), options)!;

        Assert.Equal(applied.LastSeq, read.LastSeq);
        Assert.Equal(applied.Ran, read.Ran);
    }

    // ---- the wire ----

    [Fact]
    public void Part_b_messages_survive_the_wire()
    {
        LinkMessage task = new HostedTask(Guid.NewGuid(), "{\"title\":\"x\"}");
        LinkMessage from = new OutboxFrom(42);
        var entries = new OutboxEntries([new OutboxEntry(1, OutboxKind.Call, Call("task", "done"), T0)]);

        Assert.Equal(task, LinkJson.Read(LinkJson.Write(task)).Value);
        Assert.Equal(from, LinkJson.Read(LinkJson.Write(from)).Value);
        var read = (OutboxEntries)LinkJson.Read(LinkJson.Write(entries)).Value;
        Assert.Equal(entries.Entries.Single(), read.Entries.Single());
    }
}
