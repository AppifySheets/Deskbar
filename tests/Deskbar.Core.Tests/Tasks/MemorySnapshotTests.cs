using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The memory snapshot's pure rules (spec 2026-12-05-memory-investigator-design.md, section 2), on a process list modelled on
// the machine of 2026-12-05: Claude's daemon pty host, the session under it, Serena and its python chain, a 6.8 GB python.
public sealed class MemorySnapshotTests
{
    const long Gib = 1024L * 1024 * 1024;
    const string SessionId = "4ca42453-42c0-44e9-bf8a-1b7db4736e1f";
    static readonly DateTimeOffset Now = new(2026, 12, 5, 15, 0, 0, TimeSpan.Zero);

    static ProcessSample P(int pid, string name, int parent, long bytes, DateTimeOffset? started = null) => new(pid, name, parent, bytes, started, false);

    static readonly IReadOnlyList<ProcessSample> Processes =
    [
        P(1, "explorer", 0, 1 * Gib),
        P(10, "claude", 1, 1 * Gib),              // the daemon's pty host
        P(11, "claude", 10, 2 * Gib),             // the session under it
        P(12, "serena", 11, 1 * Gib),
        P(13, "python", 12, 1 * Gib),
        P(14, "python", 13, (long)(6.8 * Gib), Now - TimeSpan.FromMinutes(192)),
        P(15, "cmd", 14, 1 * Gib),
        P(16, "dotnet", 15, 1 * Gib),
        P(20, "Code", 1, 3 * Gib),
    ];

    static readonly IReadOnlyDictionary<int, ProcessSample> ByPid = Processes.ToDictionary(p => p.ProcessId);

    static Maybe<string> CommandLine(int pid) => pid switch
    {
        10 => @"claude.exe --bg-pty-host \\.\pipe\cc-daemon-37b43e613ddb8ec4-pty-4ca42453 200 50 -- claude.exe --resume x",
        11 => @"claude --resume C:\Users\p\.claude\projects\E--repos-x\" + SessionId + ".jsonl --model opus",
        14 => @"python.exe -m something",
        _ => Maybe<string>.None,
    };

    static TaskBoard BoardWithSession() => new(
    [
        new TaskItem(Guid.Parse("11111111-2222-3333-4444-555555555555"), "Fix the bar", Maybe<Guid>.None, TaskStatus.InProgress, "", Maybe<string>.None,
            Now, Now, Now, [new TaskSession(SessionId, @"E:\repos\x", Now, Maybe<DateTimeOffset>.None)], []),
    ]);

    static MemorySnapshot Build(IReadOnlyList<ProcessSample>? processes = null, Func<int, Maybe<string>>? commandLine = null, TaskBoard? board = null,
        Func<int, Result>? stoppable = null) =>
        MemorySnapshots.Build(processes ?? Processes, commandLine ?? CommandLine, board ?? BoardWithSession(), 96, 63.8, 95, Now, stoppable ?? (_ => Result.Success()));

    // Two readings within a minute must not carry the same heading (Deskbar-reports #199), and an unread command line says so.
    [Fact]
    public void Markdown_tells_the_second_and_an_unread_command_line()
    {
        var text = Build().Markdown(TimeZoneInfo.Utc);
        Assert.StartsWith("**Memory snapshot 2026-12-05 15:00:00:** ", text);
        Assert.Contains("| (not readable) |", text);
    }

    [Fact]
    public void Owner_walks_through_shells_and_interpreters()
    {
        var owner = ProcessOwners.Of(16, ByPid, CommandLine, BoardWithSession());
        Assert.True(owner.HasValue);
        Assert.Equal(SessionId, owner.Value.SessionId);
        Assert.Equal(11, owner.Value.ClaudeProcessId);
        Assert.Equal("Fix the bar", owner.Value.Task.Value.Title);
    }

    [Fact]
    public void SessionIdIn_reads_pty_host_session_id_and_resume()
    {
        Assert.Equal("4ca42453", ProcessOwners.SessionIdIn(CommandLine(10).Value).Value);
        Assert.Equal(SessionId, ProcessOwners.SessionIdIn(CommandLine(11).Value).Value);
        Assert.Equal(SessionId, ProcessOwners.SessionIdIn($"claude.exe --session-id {SessionId} --model opus").Value);
        Assert.Equal(SessionId, ProcessOwners.SessionIdIn($"claude.exe --resume {SessionId}").Value);
        Assert.True(ProcessOwners.SessionIdIn("claude.exe --model opus \"say --resume abc\"").HasNoValue);
    }

    [Fact]
    public void The_pty_host_id_finds_the_task_by_prefix()
    {
        var owner = ProcessOwners.Of(10, ByPid, CommandLine, BoardWithSession());
        Assert.Equal("4ca42453", owner.Value.SessionId);
        Assert.True(owner.Value.Task.HasValue);
    }

    [Fact]
    public void Groups_sum_by_name_largest_first()
    {
        var groups = Build().Groups;
        Assert.Equal("python.exe", groups[0].Name);
        Assert.Equal(2, groups[0].Count);
        Assert.Equal((long)(6.8 * Gib) + 1 * Gib, groups[0].Bytes);
        Assert.True(groups.Zip(groups.Skip(1)).All(p => p.First.Bytes >= p.Second.Bytes));
    }

    [Fact]
    public void Top_rows_cut_command_lines_at_160()
    {
        var snapshot = Build(commandLine: pid => pid == 14 ? new string('x', 400) : Maybe<string>.None);
        Assert.Equal(160, snapshot.Top.First(r => r.Process.ProcessId == 14).CommandLine.Length);
        Assert.Equal(14, snapshot.Top[0].Process.ProcessId);
    }

    [Fact]
    public void Sessions_sum_everything_under_each_owner()
    {
        var sessions = Build().Sessions;
        var session = Assert.Single(sessions);
        Assert.Equal(SessionId, session.Owner.SessionId);
        // pty host 1 + session 2 + serena 1 + python 1 + python 6.8 + cmd 1 + dotnet 1 = 13.8
        Assert.Equal((long)(6.8 * Gib) + 7 * Gib, session.Bytes);
    }

    // Deskbar-reports #214: another account's claude processes cannot be read, so they get a line saying so instead of the
    // table passing over them. Claude Code's daemon and a `claude agents` poll are no session and are never counted.
    [Fact]
    public void Claude_processes_no_session_could_be_named_for_are_counted_under_the_table()
    {
        var snapshot = Build(
        [
            .. Processes.Select(p => p with { WindowsSession = 2 }),
            P(30, "claude", 0, 1 * Gib) with { WindowsSession = 3 },   // another account's: nothing can be read
            P(31, "claude", 30, 1 * Gib) with { WindowsSession = 3 },
            P(32, "node", 31, 1 * Gib) with { WindowsSession = 3 },
            P(40, "claude", 0, 1 * Gib) with { WindowsSession = 2 },   // its own, with no id anywhere
            P(50, "claude", 0, 1 * Gib) with { WindowsSession = 2 },   // the daemon
            P(51, "conhost", 50, 1 * Gib) with { WindowsSession = 2 },
            P(60, "claude", 0, 1 * Gib) with { WindowsSession = 2 },   // Deskbar's own poll
        ],
        pid => pid switch { 40 => "claude.exe", 50 => "claude.exe daemon run --origin transient", 60 => "claude.exe agents --json", _ => CommandLine(pid) });

        Assert.Single(snapshot.Sessions);
        Assert.Equal([new UnnamedClaudes(3, false, 2, 3 * Gib), new UnnamedClaudes(2, true, 1, 1 * Gib)], snapshot.Unnamed);
        var text = snapshot.Markdown(TimeZoneInfo.Utc);
        Assert.Contains("Not in the table: 2 claude.exe in Windows sign-in session 3, 3.0 GB with everything under them. Deskbar could not read", text);
        Assert.Contains("Not in the table: 1 claude.exe in Windows sign-in session 2, 1.0 GB", text);
        Assert.DoesNotContain("Not in the table", Build().Markdown(TimeZoneInfo.Utc));
    }

    [Fact]
    public void Process_with_no_claude_ancestor_has_no_owner()
    {
        Assert.True(ProcessOwners.Of(20, ByPid, CommandLine, BoardWithSession()).HasNoValue);
        Assert.True(Build().Top.First(r => r.Process.ProcessId == 20).Owner.HasNoValue);
    }

    [Fact]
    public void Each_command_line_is_read_once_per_process()
    {
        var reads = new Dictionary<int, int>();
        Build(commandLine: pid =>
        {
            reads[pid] = reads.GetValueOrDefault(pid) + 1;
            return CommandLine(pid);
        });
        Assert.NotEmpty(reads);
        Assert.All(reads, r => Assert.Equal(1, r.Value));
    }

    [Fact]
    public void Tree_is_the_process_and_all_descendants()
    {
        var tree = ProcessOwners.Tree(12, ByPid);
        Assert.Equal([12, 13, 14, 15, 16], tree);
    }

    [Fact]
    public void Markdown_names_the_owner_task_and_stoppable_flag()
    {
        var markdown = Build(stoppable: pid => pid == 20 ? Result.Failure("a window of yours") : Result.Success()).Markdown(TimeZoneInfo.Utc);
        Assert.Contains("96% in use of 63.8 GB", markdown);
        Assert.Contains("task 11111111 \"Fix the bar\"", markdown);
        Assert.Contains("no Claude session", markdown);
        Assert.Contains("not stoppable: a window of yours", markdown);
        Assert.Contains("stoppable", markdown);
        Assert.Contains("3h 12m", markdown);
        Assert.Contains("| python.exe | 2 | 7.8 GB |", markdown);
    }

    // Deskbar-reports #167: a trip's snapshot and a look a minute later disagreed by 113 claude processes. The young ones
    // (started within MemorySnapshots.NewWithin) are counted apart, with the programs that started them, so a burst shows.
    [Fact]
    public void New_processes_are_counted_apart_with_what_started_them()
    {
        var young = Now - TimeSpan.FromSeconds(30);
        var old = Now - TimeSpan.FromHours(1);
        var snapshot = Build(
        [
            P(1, "Deskbar", 0, 1 * Gib, old),
            P(2, "claude", 1, 1 * Gib, young),      // started by Deskbar
            P(3, "claude", 1, 1 * Gib, young),      // started by Deskbar
            P(4, "claude", 8, 1 * Gib, young),      // its parent exited and pid 8 went to a later process
            P(5, "claude", 1, 2 * Gib, old),        // old: not new
            P(6, "claude", 1, 1 * Gib),             // start unread: not new
            P(7, "node", 1, 1 * Gib, Now - MemorySnapshots.NewWithin - TimeSpan.FromSeconds(1)),
            P(8, "git", 1, 0, Now - TimeSpan.FromSeconds(10)),
        ]);

        var claude = snapshot.Groups.Single(g => g.Name == "claude.exe");
        Assert.Equal(5, claude.Count);
        Assert.Equal(3, claude.New);
        Assert.Equal(3 * Gib, claude.NewBytes);
        Assert.Equal("Deskbar.exe x2, an ended process x1", claude.NewStartedBy);
        Assert.Equal(0, snapshot.Groups.Single(g => g.Name == "node.exe").New);

        var markdown = snapshot.Markdown(TimeZoneInfo.Utc);
        Assert.Contains("| claude.exe | 5 | 6.0 GB | 3 new, 3.0 GB, by Deskbar.exe x2, an ended process x1 |", markdown);
        Assert.Contains("| node.exe | 1 | 1.0 GB | none |", markdown);
        Assert.StartsWith("memory 96%, claude.exe x5 (3 new) 6.0 GB", snapshot.Short());
    }

    [Fact]
    public void Short_names_memory_and_the_top_groups()
    {
        var text = Build().Short();
        Assert.StartsWith("memory 96%, python.exe x2 7.8 GB", text);
    }
}
