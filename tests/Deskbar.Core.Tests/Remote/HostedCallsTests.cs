using System.Text.Json.Nodes;
using Deskbar.Core.Control;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// The pure half of step 4 (plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md, PR A): the server's tickets
// for hosted calls (HostedCalls), what a session is told when its call cannot go (HostedCallFallback), the size cut, the
// client's translation of the server's folders (HostedCallArgs), and the two messages on the wire.
public class HostedCallsTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
    const string Session = "abcd1234-1111-2222-3333-444444444444";

    DateTimeOffset clock = T0;
    HostedCalls Calls() => new(() => clock);

    static ProxyCall Call(string session = Session, DateTimeOffset? deadline = null, params string[] args) =>
        new(Guid.NewGuid(), Guid.NewGuid(), session, args.Length == 0 ? ["task", "show"] : [.. args], deadline ?? T0 + TimeSpan.FromSeconds(3));

    static readonly ControlReply Fallback = ControlReply.Fail("fallback");

    // ---- the tickets ----

    [Fact]
    public void Open_answers_pending_with_the_ticket_and_the_budget()
    {
        var call = Call();

        var reply = Calls().Open(call, Fallback);

        Assert.Equal(ControlReply.Pending, reply.ExitCode);
        Assert.Equal($"{call.Id:N} 3000", reply.Output);
    }

    [Fact]
    public void A_poll_waits_then_gets_the_reply()
    {
        var calls = Calls();
        var call = Call();
        calls.Open(call, Fallback);

        Assert.Equal(ControlReply.Pending, calls.Poll(call.Id.ToString("N")).ExitCode);
        Assert.True(calls.Replied(new ProxyReply(call.Id, 0, "done")));
        Assert.Equal(new ControlReply(0, "done"), calls.Poll(call.Id.ToString("N")));
        // Asked again a moment later, the same answer.
        Assert.Equal(new ControlReply(0, "done"), calls.Poll(call.Id.ToString("N")));
    }

    [Fact]
    public void Past_the_deadline_the_poll_gets_the_fallback_and_a_late_reply_is_dropped()
    {
        var calls = Calls();
        var call = Call();
        calls.Open(call, Fallback);

        clock = T0 + TimeSpan.FromSeconds(4);

        Assert.Equal(Fallback, calls.Poll(call.Id.ToString("N")));
        Assert.False(calls.Replied(new ProxyReply(call.Id, 0, "late")));
        Assert.Equal(Fallback, calls.Poll(call.Id.ToString("N")));
    }

    [Fact]
    public void A_failed_send_gives_the_fallback_at_once()
    {
        var calls = Calls();
        var call = Call();
        calls.Open(call, Fallback);

        calls.Failed(call.Id);

        Assert.Equal(Fallback, calls.Poll(call.Id.ToString("N")));
    }

    [Fact]
    public void An_unknown_or_garbled_ticket_gets_a_definite_answer()
    {
        var calls = Calls();

        Assert.Equal(HostedCalls.Unknown, calls.Poll(Guid.NewGuid().ToString("N")));
        Assert.Equal(HostedCalls.Unknown, calls.Poll("not a ticket"));
        Assert.False(calls.Replied(new ProxyReply(Guid.NewGuid(), 0, "x")));
    }

    [Fact]
    public void Resolved_tickets_are_forgotten_a_minute_later()
    {
        var calls = Calls();
        var call = Call();
        calls.Open(call, Fallback);
        calls.Replied(new ProxyReply(call.Id, 0, "done"));

        clock = T0 + HostedCalls.KeepResolved + TimeSpan.FromSeconds(1);

        Assert.Equal(HostedCalls.Unknown, calls.Poll(call.Id.ToString("N")));
    }

    // ---- the launch window: held until the launch names its session ----

    [Fact]
    public void A_held_call_is_released_when_the_launch_names_its_session()
    {
        var calls = Calls();
        var ours = Call();
        var other = Call(session: "ffff0000-0000-0000-0000-000000000000");
        calls.Open(ours, Fallback, @"D:\work\Deskbar");
        calls.Open(other, Fallback, @"D:\work\Deskbar");

        var released = calls.Confirm(@"D:\work\Deskbar", "abcd1234");

        Assert.Equal([ours], released);
        // The other session in the same folder is not carried: it gets its fallback at once.
        Assert.Equal(Fallback, calls.Poll(other.Id.ToString("N")));
        Assert.Equal(ControlReply.Pending, calls.Poll(ours.Id.ToString("N")).ExitCode);
    }

    [Fact]
    public void A_launch_that_ends_without_an_id_answers_its_held_calls()
    {
        var calls = Calls();
        var held = Call();
        calls.Open(held, Fallback, @"D:\work\Deskbar");

        calls.Unconfirmed(@"D:\work\Deskbar");

        Assert.Equal(Fallback, calls.Poll(held.Id.ToString("N")));
    }

    [Fact]
    public void Confirm_leaves_calls_held_for_another_folder()
    {
        var calls = Calls();
        var elsewhere = Call();
        calls.Open(elsewhere, Fallback, @"D:\work\Other");

        Assert.Empty(calls.Confirm(@"D:\work\Deskbar", "abcd1234"));
        calls.Unconfirmed(@"D:\work\Deskbar");

        Assert.Equal(ControlReply.Pending, calls.Poll(elsewhere.Id.ToString("N")).ExitCode);
    }

    // ---- what the session is told ----

    [Fact]
    public void A_hook_that_cannot_go_is_quiet_and_a_command_says_why()
    {
        Assert.Equal(HostedCallFallback.Quiet, HostedCallFallback.NotSent(hook: true, "LAPTOP"));
        Assert.Equal(HostedCallFallback.Quiet, HostedCallFallback.TimedOut(hook: true, "LAPTOP"));
        Assert.Contains("did not reach", HostedCallFallback.NotSent(hook: false, "LAPTOP").Output);
        Assert.Contains("before repeating", HostedCallFallback.TimedOut(hook: false, "LAPTOP").Output);
    }

    // ---- the size cut ----

    [Fact]
    public void A_small_call_goes_as_it_is()
    {
        var call = Call(args: ["claude-hook", "--json", """{"session_id":"x"}"""]);

        Assert.Equal(call, HostedCallFallback.Sized(call).Value);
    }

    [Fact]
    public void A_big_hook_has_its_long_strings_cut()
    {
        var big = new string('a', 600 * 1024);
        var json = new JsonObject { ["session_id"] = "x", ["tool_response"] = new JsonObject { ["stdout"] = big } }.ToJsonString();
        var call = Call(args: ["claude-hook", "--json", json]);

        var sized = HostedCallFallback.Sized(call);

        Assert.True(sized.HasValue);
        var hook = JsonNode.Parse(sized.Value.Args[2])!;
        Assert.Equal("x", (string?)hook["session_id"]);
        var stdout = (string)hook["tool_response"]!["stdout"]!;
        Assert.EndsWith(HostedCallFallback.CutMarker, stdout);
        Assert.Equal(HostedCallFallback.CutStringsTo + HostedCallFallback.CutMarker.Length, stdout.Length);
    }

    [Fact]
    public void A_call_too_big_even_cut_is_not_sent()
    {
        var call = Call(args: ["task", "comment", new string('a', 1024 * 1024)]);

        Assert.False(HostedCallFallback.Sized(call).HasValue);
    }

    // ---- the client's translation ----

    [Fact]
    public void The_servers_folders_become_this_pcs()
    {
        var json = """{"session_id":"x","cwd":"D:\\work\\Deskbar","transcript_path":"C:\\Users\\s\\t.jsonl","agent_transcript_path":"y"}""";

        var args = HostedCallArgs.Translate(["claude-hook", "--entry", "cli", "--from", @"D:\work\Deskbar", "--json", json], @"E:\repos\Deskbar");

        Assert.Equal(["claude-hook", "--entry", "cli", "--from", @"E:\repos\Deskbar", "--json"], args.Take(6));
        var hook = JsonNode.Parse(args[6])!.AsObject();
        Assert.Equal(@"E:\repos\Deskbar", (string?)hook["cwd"]);
        Assert.False(hook.ContainsKey("transcript_path"));
        Assert.False(hook.ContainsKey("agent_transcript_path"));
    }

    [Fact]
    public void With_no_folder_here_the_servers_folder_is_dropped()
    {
        var args = HostedCallArgs.Translate(["task", "show", "--from", @"D:\work\Deskbar"], "");

        Assert.Equal(["task", "show"], args);
    }

    // ---- the wire ----

    [Fact]
    public void Call_and_reply_survive_the_wire()
    {
        LinkMessage call = Call(args: ["task", "status-line", "Busy", "--session", Session]);
        LinkMessage reply = new ProxyReply(Guid.NewGuid(), 1, "refused");

        Assert.Equal(call, LinkJson.Read(LinkJson.Write(call)).Value);
        Assert.Equal(reply, LinkJson.Read(LinkJson.Write(reply)).Value);
    }

    [Fact]
    public void The_caller_session_is_appended_to_task_and_report_only_and_split_off_again()
    {
        Assert.Equal(["task", "list", "--from", "x", ControlArguments.CallerSessionOption, Session],
            ControlArguments.WithCallerSession(["task", "list", "--from", "x"], Session));
        Assert.Equal(["move", "w"], ControlArguments.WithCallerSession(["move", "w"], Session));
        Assert.Equal(["task", "list"], ControlArguments.WithCallerSession(["task", "list"], null));

        var (args, caller) = ControlArguments.SplitCallerSession(["task", "list", ControlArguments.CallerSessionOption, Session]);
        Assert.Equal(["task", "list"], args);
        Assert.Equal(Session, caller);
        Assert.Null(ControlArguments.SplitCallerSession(["task", "list"]).CallerSession);
    }
}
