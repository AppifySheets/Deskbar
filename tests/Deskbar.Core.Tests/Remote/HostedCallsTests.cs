using CSharpFunctionalExtensions;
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

    static ProxyCall Call(string session = Session, params string[] args) =>
        new(Guid.NewGuid(), Guid.NewGuid(), session, args.Length == 0 ? ["task", "show"] : [.. args], 3000);

    static readonly ControlReply Fallback = ControlReply.Fail("fallback");
    static readonly ControlReply NotSent = ControlReply.Fail("not sent");

    // ---- the tickets ----

    [Fact]
    public void Open_answers_pending_with_the_ticket_and_the_budget()
    {
        var call = Call();

        var reply = Calls().Open(call, Fallback, NotSent);

        Assert.Equal(ControlReply.Pending, reply.ExitCode);
        Assert.Equal($"{call.Id:N} 3000", reply.Output);
    }

    [Fact]
    public void A_poll_waits_then_gets_the_reply()
    {
        var calls = Calls();
        var call = Call();
        calls.Open(call, Fallback, NotSent);

        Assert.Equal(ControlReply.Pending, calls.Poll(call.Id.ToString("N")).ExitCode);
        Assert.True(calls.Replied(new ProxyReply(call.Id, 0, "done")));
        Assert.Equal(new ControlReply(0, "done"), calls.Poll(call.Id.ToString("N")));
        // Asked again a moment later, the same answer.
        Assert.Equal(new ControlReply(0, "done"), calls.Poll(call.Id.ToString("N")));
    }

    // Report Deskbar-reports #166: the server reads the session and task of the call an answer resolves, to record the wake
    // a Stop nudge names, once: a repeated answer resolves nothing.
    [Fact]
    public void Resolve_gives_back_the_call_it_resolved_once()
    {
        var calls = Calls();
        var call = Call();
        calls.Open(call, Fallback, NotSent);

        Assert.Equal(call, calls.Resolve(new ProxyReply(call.Id, 0, "done") { Wake = "parked" }).GetValueOrDefault());
        Assert.True(calls.Resolve(new ProxyReply(call.Id, 0, "done") { Wake = "parked" }).HasNoValue);
    }

    // An older client's answer has no "wake" and reads as none; a newer one's carries the name across the link.
    [Fact]
    public void A_reply_carries_its_wake_across_the_link()
    {
        var named = new ProxyReply(Guid.NewGuid(), 0, "{}") { Wake = "parked" };

        Assert.Equal("parked", ((ProxyReply)LinkJson.Read(LinkJson.Write(named)).Value).Wake);
        Assert.Null(((ProxyReply)LinkJson.Read($"{{\"type\":\"proxy-reply\",\"id\":\"{Guid.NewGuid()}\",\"exitCode\":0,\"output\":\"\"}}").Value).Wake);
    }

    [Fact]
    public void Past_the_deadline_the_poll_gets_the_fallback_and_a_late_reply_is_dropped()
    {
        var calls = Calls();
        var call = Call();
        calls.Open(call, Fallback, NotSent);

        clock = T0 + TimeSpan.FromSeconds(4);

        Assert.Equal(Fallback, calls.Poll(call.Id.ToString("N")));
        Assert.False(calls.Replied(new ProxyReply(call.Id, 0, "late")));
        Assert.Equal(Fallback, calls.Poll(call.Id.ToString("N")));
    }

    [Fact]
    public void A_failed_send_gives_the_not_sent_answer_at_once()
    {
        var calls = Calls();
        var call = Call();
        calls.Open(call, Fallback, NotSent);

        calls.Failed(call.Id);

        Assert.Equal(NotSent, calls.Poll(call.Id.ToString("N")));
    }

    // The final answer of a poll is wrapped, so a caller can tell it from a poll that broke on the way; Pending is not.
    [Fact]
    public void A_final_poll_answer_is_wrapped_and_pending_is_not()
    {
        var pending = new ControlReply(ControlReply.Pending, "t 100");
        var refused = ControlReply.Fail("refused");

        Assert.Equal(pending, HostedCalls.ForPoll(pending));
        var wrapped = HostedCalls.ForPoll(refused);
        Assert.Equal(HostedCalls.Answered, wrapped.ExitCode);
        Assert.Equal(refused, ControlWire.DecodeReply(wrapped.Output).Value);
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
        calls.Open(call, Fallback, NotSent);
        calls.Replied(new ProxyReply(call.Id, 0, "done"));

        clock = T0 + HostedCalls.KeepResolved + TimeSpan.FromSeconds(1);

        Assert.Equal(HostedCalls.Unknown, calls.Poll(call.Id.ToString("N")));
    }

    // ---- the launch window: held until the launch names its session ----

    [Fact]
    public void A_held_call_is_released_with_the_launching_task_and_a_fresh_budget()
    {
        var calls = Calls();
        var ours = Call();
        var other = Call(session: "ffff0000-0000-0000-0000-000000000000");
        var task = Guid.NewGuid();
        calls.Open(ours, Fallback, NotSent, @"D:\work\Deskbar");
        calls.Open(other, Fallback, NotSent, @"D:\work\Deskbar");
        clock = T0 + TimeSpan.FromSeconds(10);

        var released = calls.Confirm(@"D:\work\Deskbar", "abcd1234", task);

        Assert.Equal([ours with { TaskId = task }], released);
        // Its budget runs from the release: 3 s left, though it was opened 10 s ago.
        Assert.Equal($"{ours.Id:N} 3000", calls.Poll(ours.Id.ToString("N")).Output);
        // The other session in the folder stays held: it may be another launch's in the same folder.
        Assert.Equal(ControlReply.Pending, calls.Poll(other.Id.ToString("N")).ExitCode);
    }

    [Fact]
    public void Calls_still_held_when_no_launch_is_left_get_the_not_sent_answer()
    {
        var calls = Calls();
        var held = Call();
        calls.Open(held, Fallback, NotSent, @"D:\work\Deskbar");

        calls.Unconfirmed(@"D:\work\Deskbar");

        Assert.Equal(NotSent, calls.Poll(held.Id.ToString("N")));
    }

    [Fact]
    public void A_held_call_that_outlasts_its_hold_was_never_sent()
    {
        var calls = Calls();
        var held = Call();
        var reply = calls.Open(held, Fallback, NotSent, @"D:\work\Deskbar");
        Assert.Equal($"{held.Id:N} {(long)HostedCalls.HoldBudget.TotalMilliseconds}", reply.Output);

        clock = T0 + HostedCalls.HoldBudget + TimeSpan.FromSeconds(1);

        Assert.Equal(NotSent, calls.Poll(held.Id.ToString("N")));
    }

    [Fact]
    public void Confirm_leaves_calls_held_for_another_folder()
    {
        var calls = Calls();
        var elsewhere = Call();
        calls.Open(elsewhere, Fallback, NotSent, @"D:\work\Other");

        Assert.Empty(calls.Confirm(@"D:\work\Deskbar", "abcd1234", Guid.NewGuid()));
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

    // ---- the answer's size (HostedCallFallback.Fitted, task 09d9e800) ----

    [Fact]
    public void A_small_answer_goes_back_as_it_is()
    {
        var reply = new ProxyReply(Guid.NewGuid(), ControlReply.Ok, "[]");

        Assert.Same(reply, HostedCallFallback.Fitted(reply, ["task", "list"]));
    }

    // `task list` on a long-used board is several MB: sent whole it made the server cut the link, and the session heard
    // its PC was away. Now a short failure goes instead, naming the brief form.
    [Fact]
    public void An_answer_over_the_link_s_limit_goes_back_as_a_short_failure_naming_the_brief_list()
    {
        var reply = new ProxyReply(Guid.NewGuid(), ControlReply.Ok, new string('a', 2 * 1024 * 1024));

        var fitted = HostedCallFallback.Fitted(reply, ["task", "list"]);

        Assert.Equal(reply.Id, fitted.Id);
        Assert.Equal(ControlReply.Failed, fitted.ExitCode);
        Assert.Contains("task list --brief", fitted.Output);
        Assert.True(fitted.Output.Length < 1024);
    }

    // The frame limit counts UTF-8 bytes: Georgian text takes three bytes a character, so an answer under the limit in
    // characters can still be over it on the wire.
    [Fact]
    public void The_answer_is_measured_in_bytes_not_characters()
    {
        var reply = new ProxyReply(Guid.NewGuid(), ControlReply.Ok, new string('ა', 400 * 1024));

        Assert.Equal(ControlReply.Failed, HostedCallFallback.Fitted(reply, ["task", "show", "1a2b3c4d"]).ExitCode);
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

    // Deskbar task 54972e42: the answer to `task show` gives the calling session its folder on the server, the one a
    // command handed to the Run button runs in; another session's entry keeps this PC's folder.
    [Fact]
    public void The_answer_gives_the_caller_its_folder_on_the_server()
    {
        var output = $$"""
            {
              "id": "t",
              "sessions": [
                { "id": "{{Session}}", "folder": "E:\\repos\\Deskbar", "live": true, "hosted": true },
                { "id": "other", "folder": "E:\\repos\\Deskbar", "live": false, "hosted": false },
                { "id": "{{Session}}", "folder": "E:\\repos\\Deskbar", "live": false, "hosted": false }
              ]
            }

            """;
        var server = HostedCallArgs.ServerFolder(["task", "show", "--from", @"C:\typed", "--from", @"D:\repos\Deskbar"]);

        var reply = HostedCallArgs.ReplyForServer(output, Session, server);

        var sessions = JsonNode.Parse(reply)!["sessions"]!.AsArray();
        Assert.Equal(@"D:\repos\Deskbar", (string?)sessions[0]!["folder"]);
        Assert.Equal(@"E:\repos\Deskbar", (string?)sessions[1]!["folder"]);
        // Its older entry from before it moved to the server ran on this PC, and keeps this PC's folder.
        Assert.Equal(@"E:\repos\Deskbar", (string?)sessions[2]!["folder"]);
        Assert.EndsWith("\n", reply);
    }

    [Theory]
    [InlineData("Joined.")]
    [InlineData("""{"sessions":[{"id":"other","folder":"E:\\x"}]}""")]
    [InlineData("{ not json")]
    public void An_answer_without_the_callers_entry_is_left_alone(string output) =>
        Assert.Equal(output, HostedCallArgs.ReplyForServer(output, Session, @"D:\repos\Deskbar"));

    [Fact]
    public void A_call_without_a_folder_leaves_the_answer_alone() =>
        Assert.Equal("", HostedCallArgs.ServerFolder(["task", "show"]));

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
    public void The_caller_session_is_appended_to_the_task_lists_verbs_only_and_split_off_again()
    {
        Assert.Equal(["task", "list", "--from", "x", ControlArguments.CallerSessionOption, Session],
            ControlArguments.WithCallerSession(["task", "list", "--from", "x"], Session));
        // `move` carries it too (Deskbar task 683b662c, a task's own workspace), but is never carried to the other PC:
        // HostedCommand still reads AboutTheCallerSession, which leaves it out.
        Assert.Equal(["move", "w", ControlArguments.CallerSessionOption, Session], ControlArguments.WithCallerSession(["move", "w"], Session));
        Assert.DoesNotContain("move", ControlArguments.AboutTheCallerSession);
        // The task list's projects and goals are the owning PC's too (Deskbar-reports #132 and #133); the bar's are not.
        Assert.Equal(["project", "suggest", ControlArguments.CallerSessionOption, Session],
            ControlArguments.WithCallerSession(["project", "suggest"], Session));
        Assert.Equal(["goal", "list", ControlArguments.CallerSessionOption, Session],
            ControlArguments.WithCallerSession(["goal", "list"], Session));
        Assert.Equal(["workspaces"], ControlArguments.WithCallerSession(["workspaces"], Session));
        Assert.Equal(["task", "list"], ControlArguments.WithCallerSession(["task", "list"], null));

        var (args, caller) = ControlArguments.SplitCallerSession(["task", "list", ControlArguments.CallerSessionOption, Session]);
        Assert.Equal(["task", "list"], args);
        Assert.Equal(Session, caller);
        Assert.Null(ControlArguments.SplitCallerSession(["task", "list"]).CallerSession);
    }
}
