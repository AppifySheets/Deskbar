using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The memory stop guard (spec 2026-12-05-memory-investigator-design.md, section 4), on a small process list shaped like
// the machine of 2026-12-05: a claude session, its python chain, and processes with no Claude ancestor.
public sealed class MemoryStopTests
{
    const long Gib = 1024L * 1024 * 1024;
    const string SessionId = "4ca42453-42c0-44e9-bf8a-1b7db4736e1f";
    const int OwnPid = 99;
    static readonly DateTimeOffset Now = new(2026, 12, 5, 15, 0, 0, TimeSpan.Zero);

    static ProcessSample P(int pid, string name, int parent, long bytes = Gib, bool window = false, bool started = true) =>
        new(pid, name, parent, bytes, started ? Now.AddHours(-1) : null, window);

    static readonly IReadOnlyList<ProcessSample> Processes =
    [
        P(1, "explorer", 0),
        P(11, "claude", 1),
        P(12, "serena", 11),
        P(13, "python", 12, 2 * Gib),
        P(14, "python", 13, 3 * Gib),
        P(20, "Code", 1, window: true),
        P(30, "node", 1),                       // no Claude ancestor
        P(40, "host", 1),                       // windowless root ...
        P(41, "mid", 40),
        P(42, "ui", 41, window: true),          // ... with a window under it
        P(50, "lsass", 1),
        P(60, "python", 11),                    // another python under the same session
        P(70, "pwsh", 1),                       // a windowless shell that launched a claude
        P(71, "claude", 70),
        P(72, "cmd", 1),                        // a windowless shell that launched Deskbar
        P(73, "Deskbar", 72),
        P(74, "Deskbar-2.6.169-win-x64", 1),    // the installed copy, named after its version
        P(80, "mystery", 11, started: false),   // a session's child whose start time could not be read
        P(81, "wrapper", 11),
        P(82, "inner", 81, started: false),     // ... and one under a readable parent
        P(90, "vmmemWSL", 0),
        P(100, "claude", 1),                    // a pty host, its session, and the `deskbar ctl claude-hold` client every
        P(101, "claude", 100),                  // session keeps running under it (Deskbar-reports #208)
        P(102, "bash", 101),
        P(103, "Deskbar-2.6.301-win-x64", 102),
        P(110, "pwsh", 1),                      // a windowless shell that launched the app itself
        P(98, "Deskbar", 110),                  // ... and a client, found first in the tree: the app is still the one named
        P(OwnPid, "Deskbar", 110),
    ];

    static readonly IReadOnlyDictionary<int, ProcessSample> ByPid = Processes.ToDictionary(p => p.ProcessId);

    static Maybe<string> CommandLine(int pid) => pid == 11
        ? @"claude --resume C:\Users\p\.claude\projects\x\" + SessionId + ".jsonl"
        : Maybe<string>.None;

    static readonly TaskBoard Board = new([]);

    static Result<StopPlan> Check(int pid, bool approved = false, IReadOnlyList<StopRecord>? recent = null) =>
        MemoryStops.Check(pid, ByPid, CommandLine, Board, OwnPid, approved, recent ?? [], Now);

    static string Error(Result<StopPlan> result) => Assert.IsType<string>(result.Error);

    [Fact]
    public void Unknown_pid_is_refused() => Assert.Equal("no process 777", Error(Check(777)));

    [Fact]
    public void Deskbar_itself_is_refused() => Assert.Equal("that is Deskbar itself", Error(Check(OwnPid)));

    [Fact]
    public void Claude_is_refused() =>
        Assert.Equal("that is a Claude Code process: closing a session is task close --stop-claude, the user's choice", Error(Check(11)));

    [Fact]
    public void Versioned_deskbar_name_is_refused() => Assert.Equal("that is a Deskbar process", Error(Check(74)));

    [Fact]
    public void Process_without_start_time_is_refused_even_when_approved() =>
        Assert.Equal("mystery (pid 80) has no readable start time, so it cannot be stopped safely", Error(Check(80, approved: true)));

    [Fact]
    public void Member_without_start_time_refuses_the_tree() =>
        Assert.Equal("inner (pid 82) has no readable start time, so it cannot be stopped safely", Error(Check(81)));

    // Windows' refusal comes with the reason and what the user can do, and no approval lifts it (Deskbar-reports #197, #198).
    [Theory]
    [InlineData(EndBlock.Service, "services.msc")]
    [InlineData(EndBlock.OtherSignIn, "someone else signed in")]
    [InlineData(EndBlock.MoreRights, "runs as administrator")]
    public void A_process_windows_protects_is_refused_with_the_way_to_stop_it(EndBlock block, string says)
    {
        var error = Error(Blocked(30, 30, block));
        Assert.StartsWith("node (pid 30) ", error);
        Assert.Contains(says, error);
    }

    // The whole tree is ended, so one protected member refuses it, by its own name.
    [Fact]
    public void A_protected_member_refuses_the_tree() => Assert.StartsWith("python (pid 14) ", Error(Blocked(12, 14, EndBlock.MoreRights)));

    [Fact]
    public void A_virtual_machines_memory_is_freed_by_shutting_it_down() =>
        Assert.Contains("wsl --shutdown", Error(Blocked(90, 90, EndBlock.MoreRights)));

    static Result<StopPlan> Blocked(int pid, int protectedPid, EndBlock block) =>
        MemoryStops.Check(pid, ByPid, CommandLine, Board, OwnPid, approved: true, [], Now,
            endBlockOf: process => process.ProcessId == protectedPid ? block : Maybe<EndBlock>.None);

    [Fact]
    public void System_process_is_refused() => Assert.Equal("lsass is a system process", Error(Check(50)));

    [Fact]
    public void Window_in_the_process_is_refused() =>
        Assert.Equal("Code (or a process under it) has a window: the user closes their own apps", Error(Check(20)));

    [Fact]
    public void Window_anywhere_in_the_tree_refuses() =>
        Assert.Equal("host (or a process under it) has a window: the user closes their own apps", Error(Check(40)));

    [Fact]
    public void No_claude_ancestor_is_refused_without_approval() =>
        Assert.Equal("no Claude session started node: ask the user, then use --approved", Error(Check(30)));

    [Fact]
    public void Came_back_is_refused_without_approval()
    {
        var at = Now - TimeSpan.FromMinutes(10);
        var error = Error(Check(13, recent: [new StopRecord(SessionId, "python", at)]));
        Assert.Equal($"python came back after a stop at {at.ToLocalTime():HH:mm}: ask the user, then use --approved", error);
    }

    // The plan ends the whole tree, so claude and Deskbar are refused wherever they sit in it, approved or not.
    [Fact]
    public void A_windowless_parent_of_claude_or_deskbar_is_refused_even_approved()
    {
        Assert.Equal("pwsh has a Claude Code process under it: closing a session is task close --stop-claude, the user's choice", Error(Check(70, approved: true)));
        Assert.Equal("cmd has a Deskbar process under it", Error(Check(72, approved: true)));
        Assert.Equal("pwsh has Deskbar itself under it", Error(Check(110, approved: true)));
    }

    // Every live session has a Deskbar client under it, so the reason must be the claude, not that client (Deskbar-reports #208).
    [Theory]
    [InlineData(100)]
    [InlineData(101)]
    public void A_claude_with_a_deskbar_client_under_it_is_refused_as_claude(int pid) =>
        Assert.Equal("that is a Claude Code process: closing a session is task close --stop-claude, the user's choice", Error(Check(pid, approved: true)));

    // The client and the shell over it are still refused: ending them cuts the session off from Deskbar.
    [Fact]
    public void A_sessions_deskbar_client_is_refused_without_being_called_deskbar_itself()
    {
        Assert.Equal("bash has a Deskbar process under it", Error(Check(102, approved: true)));
        Assert.Equal("that is a Deskbar process", Error(Check(103, approved: true)));
    }

    [Fact]
    public void Approved_lifts_no_claude_ancestor_and_came_back_only()
    {
        Assert.True(Check(30, approved: true).IsSuccess);
        Assert.True(Check(13, approved: true, recent: [new StopRecord(SessionId, "python", Now - TimeSpan.FromMinutes(1))]).IsSuccess);

        // the hard rules hold whatever approved says
        Assert.True(Check(20, approved: true).IsFailure);
        Assert.True(Check(40, approved: true).IsFailure);
        Assert.True(Check(11, approved: true).IsFailure);
        Assert.True(Check(OwnPid, approved: true).IsFailure);
        Assert.True(Check(50, approved: true).IsFailure);
        Assert.True(Check(777, approved: true).IsFailure);
    }

    [Fact]
    public void Came_back_counts_the_same_program_for_the_same_session_only()
    {
        Assert.True(Check(13, recent: [new StopRecord("other-session", "python", Now - TimeSpan.FromMinutes(5))]).IsSuccess);
        Assert.True(Check(13, recent: [new StopRecord(SessionId, "python", Now - TimeSpan.FromMinutes(31))]).IsSuccess);
        Assert.True(Check(13, recent: [new StopRecord(SessionId, "node", Now - TimeSpan.FromMinutes(5))]).IsSuccess);
        Assert.True(Check(13, recent: [new StopRecord(SessionId, "python.exe", Now - TimeSpan.FromMinutes(5))]).IsFailure);
    }

    [Fact]
    public void Plan_sums_the_tree_bytes()
    {
        var plan = Check(12).Value;
        Assert.Equal([12, 13, 14], plan.Tree);
        Assert.Equal(1 * Gib + 2 * Gib + 3 * Gib, plan.Bytes);
        Assert.Equal(SessionId, plan.Owner.Value.SessionId);
    }

    // author: the investigator's own session, the user, another session, Deskbar, the manager, or a session's
    // `task comment --from-claude` (stored with no session id, marked FromClaude).
    static TaskComment Comment(string author, int minute, string text, bool asks = false, bool settled = false) =>
        new(Guid.NewGuid(), author switch
        {
            "claude" => Maybe<string>.From(SessionId),
            "other" => Maybe<string>.From("99999999-0000-0000-0000-000000000000"),
            "deskbar" => Maybe<string>.From(TaskComment.DeskbarAuthor),
            "manager" => Maybe<string>.From(TaskComment.ManagerAuthor),
            _ => Maybe<string>.None,
        }, Now.AddMinutes(minute), text)
        {
            Asks = asks,
            FromClaude = author == "fromclaude",
            Settled = settled ? Now.AddMinutes(minute + 1) : Maybe<DateTimeOffset>.None,
        };

    static TaskItem Investigation(params TaskComment[] comments) =>
        new(Guid.NewGuid(), "Memory", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, Now, Now, Now, [], comments);

    static bool Approved(int pid, params TaskComment[] comments) => MemoryStops.Approved(Investigation(comments), pid, SessionId);

    [Fact]
    public void Approved_needs_the_pid_in_the_latest_question_and_a_later_user_reply()
    {
        Assert.True(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true), Comment("user", 1, "yes")));
        // the pid only in an older question
        Assert.False(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true), Comment("claude", 1, "Stop 5000?", asks: true), Comment("user", 2, "yes")));
        // no reply
        Assert.False(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true)));
        // reply before the question
        Assert.False(Approved(4242, Comment("user", 0, "yes"), Comment("claude", 1, "Stop 4242?", asks: true)));
        // a pid that only contains the number is not a whole word
        Assert.False(Approved(4242, Comment("claude", 0, "Stop 42421?", asks: true), Comment("user", 1, "yes")));
        // a comment that does not ask is no question
        Assert.False(Approved(4242, Comment("claude", 0, "Stop 4242?"), Comment("user", 1, "yes")));
    }

    [Fact]
    public void A_comment_run_from_inside_a_claude_session_is_not_the_users_reply() =>
        Assert.False(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true), Comment("fromclaude", 1, "yes")));

    [Fact]
    public void A_later_ask_by_deskbar_or_the_manager_supersedes_the_investigators_question()
    {
        Assert.False(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true), Comment("deskbar", 1, "Something else?", asks: true), Comment("user", 2, "yes")));
        Assert.False(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true), Comment("manager", 1, "Stop 4242?", asks: true), Comment("user", 2, "yes")));
    }

    [Fact]
    public void A_question_by_another_session_or_the_manager_is_not_the_investigators()
    {
        Assert.False(Approved(4242, Comment("other", 0, "Stop 4242?", asks: true), Comment("user", 1, "yes")));
        Assert.False(Approved(4242, Comment("manager", 0, "Stop 4242?", asks: true), Comment("user", 1, "yes")));
    }

    // `task answered` settles the question once the reply is read; the investigator then runs the approved stop.
    [Fact]
    public void An_approval_holds_after_the_question_was_settled() =>
        Assert.True(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true, settled: true), Comment("user", 2, "yes")));

    [Fact]
    public void A_user_comment_before_a_settled_question_is_no_approval() =>
        Assert.False(Approved(4242, Comment("user", 0, "yes"), Comment("claude", 1, "Stop 4242?", asks: true, settled: true)));

    // The user answers on the phone through the manager, which relays his words ("The user says: ...").
    [Fact]
    public void A_reply_the_manager_relays_for_the_user_approves() =>
        Assert.True(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true), Comment("manager", 1, "The user says: yes, stop 4242")));

    [Fact]
    public void A_plain_manager_comment_is_not_the_users_reply()
    {
        Assert.False(Approved(4242, Comment("claude", 0, "Stop 4242?", asks: true), Comment("manager", 1, "I think 4242 can go")));
        // a relay posted BEFORE the question is no answer to it
        Assert.False(Approved(4242, Comment("manager", 0, "The user says: yes"), Comment("claude", 1, "Stop 4242?", asks: true)));
    }

    [Fact]
    public void The_investigators_session_id_matches_by_prefix_either_way() =>
        Assert.True(MemoryStops.Approved(
            Investigation(Comment("claude", 0, "Stop 4242?", asks: true), Comment("user", 1, "yes")), 4242, SessionId[..8].ToUpperInvariant()));
}

