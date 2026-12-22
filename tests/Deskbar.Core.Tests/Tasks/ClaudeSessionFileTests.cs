using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// Deskbar-reports #186 and #187: a session opened in VS Code has no id on its command line, so `memory processes` left it
// out and `memory stop` refused what it had started. The file text and command line below are what Claude Code 2.1.355
// wrote on 2026-12-22 for a claude started the way VS Code starts one.
public sealed class ClaudeSessionFileTests
{
    const string SessionId = "bd714ba8-88cb-4bb4-b481-9cd63d84fc89";
    const string OuterId = "1b727f7c-058b-4e80-b7b3-3dd690fd0338";
    const long ProcStart = 134423933208159752;
    static readonly DateTimeOffset Started = DateTimeOffset.FromFileTime(ProcStart);
    static readonly DateTimeOffset Now = Started.AddMinutes(10);

    static string Json(int pid = 61592, long procStart = ProcStart, string entrypoint = "claude-vscode", string id = SessionId) =>
        $$"""{"pid":{{pid}},"sessionId":"{{id}}","cwd":"d:\\repos\\x","procStart":"{{procStart}}","kind":"interactive","entrypoint":"{{entrypoint}}"}""";

    static ProcessSample P(int pid, string name, int parent, DateTimeOffset? started = null) => new(pid, name, parent, 100, started ?? Started, false);

    static readonly ProcessSample VsCodeClaude = P(61592, "claude", 101);

    // Pids above 4, which the stop guard keeps for Windows itself.
    // Code > claude (VS Code's) > cmd > dotnet: a test run; and the same claude's `claude -p` helper with a node under it.
    static readonly IReadOnlyList<ProcessSample> Processes =
    [
        P(101, "Code", 0),
        VsCodeClaude,
        P(102, "cmd", 61592),
        P(103, "dotnet", 102),
        P(104, "claude", 102),
        P(105, "node", 104),
        P(109, "node", 101),
    ];

    static IReadOnlyDictionary<int, ProcessSample> ByPid(IReadOnlyList<ProcessSample> processes) => processes.ToDictionary(p => p.ProcessId);

    static Maybe<string> NoIdOnTheLine(int pid) => "claude.exe --output-format stream-json --verbose --input-format stream-json";

    static Func<ProcessSample, Maybe<ClaudeSessionFile>> Files(params (int Pid, string Json)[] files) => process =>
        files.TryFirst(f => f.Pid == process.ProcessId).Bind(f => ClaudeSessionFile.For(process, f.Json));

    static readonly Func<ProcessSample, Maybe<ClaudeSessionFile>> BothFiles =
        Files((61592, Json()), (104, Json(104, entrypoint: "sdk-cli", id: OuterId)));

    static readonly TaskBoard Board = new(
    [
        new TaskItem(Guid.Parse("11111111-2222-3333-4444-555555555555"), "Fix the bar", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None,
            Now, Now, Now, [new TaskSession(SessionId, @"d:\repos\x", Now, Maybe<DateTimeOffset>.None)], []),
    ]);

    static Result<StopPlan> Check(int pid, Func<ProcessSample, Maybe<ClaudeSessionFile>> files) =>
        MemoryStops.Check(pid, ByPid(Processes), NoIdOnTheLine, Board, 99, approved: false, [], Now, files);

    [Fact]
    public void The_file_names_the_session_of_the_process_it_was_written_by()
    {
        var file = ClaudeSessionFile.For(VsCodeClaude, Json()).Value;
        Assert.Equal(SessionId, file.SessionId);
        Assert.False(file.Headless);
        Assert.True(ClaudeSessionFile.For(VsCodeClaude, Json(entrypoint: "sdk-cli")).Value.Headless);
    }

    // Ownership lets `memory stop` end a process, so anything short of proof names nothing.
    [Fact]
    public void A_file_not_certainly_about_the_process_names_nothing()
    {
        Assert.True(ClaudeSessionFile.For(VsCodeClaude, Json(procStart: ProcStart + 1)).HasNoValue); // the pid was reused
        Assert.True(ClaudeSessionFile.For(VsCodeClaude, Json(pid: 5)).HasNoValue);
        Assert.True(ClaudeSessionFile.For(VsCodeClaude with { Started = null }, Json()).HasNoValue);
        Assert.True(ClaudeSessionFile.For(VsCodeClaude, $$"""{"pid":61592,"sessionId":"{{SessionId}}"}""").HasNoValue);
        Assert.True(ClaudeSessionFile.For(VsCodeClaude, Json(id: "x")).HasNoValue);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{\"pid\":61592,\"sess")]
    [InlineData("{\"pid\":1,\"pid\":2}")]
    [InlineData("{\"pid\":{},\"procStart\":[]}")]
    [InlineData("{\"pid\":\"\\ud800\"}")]
    public void A_file_that_cannot_be_read_names_nothing(string json) =>
        Assert.True(ClaudeSessionFile.For(VsCodeClaude, json).HasNoValue);

    [Fact]
    public void What_a_vs_code_session_started_is_its_own_and_can_be_stopped()
    {
        var plan = Check(103, BothFiles).Value;
        Assert.Equal(SessionId, plan.Owner.Value.SessionId);
        Assert.Equal("Fix the bar", plan.Owner.Value.Task.Value.Title);
    }

    [Fact]
    public void Without_proof_of_the_owner_the_stop_is_refused()
    {
        Assert.Contains("no Claude session started", Check(103, Files((61592, Json(procStart: ProcStart + 1)))).Error);
        Assert.Contains("no Claude session started", Check(109, BothFiles).Error);   // beside the session, not under it
    }

    [Fact]
    public void A_headless_helper_counts_for_the_session_that_ran_it()
    {
        Assert.Equal(SessionId, ProcessOwners.Of(105, ByPid(Processes), NoIdOnTheLine, Board, BothFiles).Value.SessionId);
        // With no session above it, the helper is a live session of its own.
        Assert.Equal(OuterId, ProcessOwners.Of(105, ByPid(Processes), NoIdOnTheLine, Board, Files((104, Json(104, entrypoint: "sdk-cli", id: OuterId)))).Value.SessionId);
    }

    [Fact]
    public void An_id_on_the_command_line_comes_before_the_file()
    {
        var owner = ProcessOwners.Of(103, ByPid(Processes), _ => $"claude.exe --resume {OuterId}", Board, BothFiles);
        Assert.Equal(OuterId, owner.Value.SessionId);
    }

    [Fact]
    public void Every_live_session_has_its_row()
    {
        // Twelve sessions, as on the server on 2026-12-22, when the table stopped at five.
        var processes = Enumerable.Range(1, 12).Select(pid => P(pid, "claude", 0)).ToArray();
        var snapshot = MemorySnapshots.Build(processes, NoIdOnTheLine, Board, 96, 63.8, 95, Now, _ => Result.Success(),
            process => new ClaudeSessionFile($"{process.ProcessId:x8}-88cb-4bb4-b481-9cd63d84fc89", Headless: false));
        Assert.Equal(12, snapshot.Sessions.Count);
    }
}
