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

    static ProcessSample P(int pid, string name, int parent, long bytes = Gib, bool window = false) => new(pid, name, parent, bytes, null, window);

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
        P(OwnPid, "Deskbar", 1),
        P(60, "python", 11),                    // another python under the same session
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

    static TaskComment Comment(bool byClaude, int minute, string text, bool asks = false) =>
        new(Guid.NewGuid(), byClaude ? Maybe<string>.From(SessionId) : Maybe<string>.None, Now.AddMinutes(minute), text) { Asks = asks };

    static TaskItem Investigation(params TaskComment[] comments) =>
        new(Guid.NewGuid(), "Memory", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None, Now, Now, Now, [], comments);

    [Fact]
    public void Approved_needs_the_pid_in_the_latest_question_and_a_later_user_reply()
    {
        // the pid in the latest question, then a user reply
        Assert.True(MemoryStops.Approved(Investigation(Comment(true, 0, "Stop 4242?", asks: true), Comment(false, 1, "yes")), 4242));
        // the pid only in an older question
        Assert.False(MemoryStops.Approved(Investigation(
            Comment(true, 0, "Stop 4242?", asks: true), Comment(true, 1, "Stop 5000?", asks: true), Comment(false, 2, "yes")), 4242));
        // no reply
        Assert.False(MemoryStops.Approved(Investigation(Comment(true, 0, "Stop 4242?", asks: true)), 4242));
        // reply before the question
        Assert.False(MemoryStops.Approved(Investigation(Comment(false, 0, "yes"), Comment(true, 1, "Stop 4242?", asks: true)), 4242));
        // a pid that only contains the number is not a whole word
        Assert.False(MemoryStops.Approved(Investigation(Comment(true, 0, "Stop 42421?", asks: true), Comment(false, 1, "yes")), 4242));
        // a comment that does not ask is no question
        Assert.False(MemoryStops.Approved(Investigation(Comment(true, 0, "Stop 4242?"), Comment(false, 1, "yes")), 4242));
    }
}
