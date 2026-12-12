using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// What a server shows of the sessions it runs for its client (Deskbar task ee0bf0c4): the view built from the records, the
// mirrored task copies, the repos and the memory (HostedViews), its summary line for the bar, and the memory counted per
// session (SessionMemory).
public class HostedViewTests
{
    static readonly DateTimeOffset T0 = new(2026, 12, 13, 9, 0, 0, TimeSpan.Zero);
    static readonly Guid A = Guid.Parse("11111111-1111-1111-1111-111111111111");
    static readonly Guid B = Guid.Parse("22222222-2222-2222-2222-222222222222");
    static readonly Guid C = Guid.Parse("33333333-3333-3333-3333-333333333333");
    const long Gb = 1024L * 1024 * 1024;

    static HostedSession Running(Guid id, string shortId, bool busy, DateTimeOffset since) =>
        new HostedSession(id, HostedState.Running, shortId, shortId + "-0000-0000-0000-000000000000", @$"D:\work\{shortId}", $"Task {shortId}", null, since) { Busy = busy };

    static HostedView View(HostedBook book, IReadOnlyDictionary<Guid, string>? mirrored = null, IReadOnlyDictionary<string, long>? memory = null) =>
        HostedViews.Of("DESKTOP-EUMPUNP", book,
            id => mirrored is not null && mirrored.TryGetValue(id, out var r) ? r : Maybe<string>.None,
            folder => folder.EndsWith("aaaaaaaa") ? "appifysheets/deskbar" : Maybe<string>.None,
            memory ?? new Dictionary<string, long>());

    [Fact]
    public void A_running_session_shows_its_status_line_repo_and_memory()
    {
        var view = View(new HostedBook([Running(A, "aaaaaaaa", true, T0)]),
            new Dictionary<Guid, string> { [A] = """{"id":"x","statusLine":"Writing PR 3\nsecond line","question":null}""" },
            new Dictionary<string, long> { ["aaaaaaaa"] = 2 * Gb });

        var line = Assert.Single(view.Lines);
        Assert.Equal("Writing PR 3", line.StatusLine);
        Assert.Equal("appifysheets/deskbar", line.Repo);
        Assert.Equal(2 * Gb, line.MemoryBytes);
        Assert.True(line.Busy);
        Assert.True(line.CanAttach);
    }

    [Fact]
    public void An_open_question_is_the_news_over_the_status_line() =>
        Assert.Equal("Asks: Merge the PR?", HostedViews.StatusLineIn("""{"statusLine":"Done","question":"Merge the PR?\nDetails"}""").Value);

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"statusLine":""}""")]
    [InlineData("[]")]
    public void A_record_with_nothing_to_say_says_nothing(string record) =>
        Assert.True(HostedViews.StatusLineIn(record).HasNoValue);

    [Fact]
    public void Live_sessions_come_first_then_newest_first()
    {
        var ended = new HostedSession(C, HostedState.Ended, "cccccccc", null, @"D:\work\c", "Ended one", null, T0.AddHours(2));
        var view = View(new HostedBook([Running(A, "aaaaaaaa", false, T0), ended, Running(B, "bbbbbbbb", false, T0.AddHours(1))]));

        Assert.Equal([B, A, C], view.Lines.Select(l => l.TaskId));
        // An ended session is not measured and cannot be attached to.
        Assert.Null(view.Lines[2].MemoryBytes);
        Assert.False(view.Lines[2].CanAttach);
    }

    [Fact]
    public void The_summary_counts_live_sessions_the_working_ones_and_their_memory()
    {
        var view = View(new HostedBook([Running(A, "aaaaaaaa", true, T0), Running(B, "bbbbbbbb", false, T0)]),
            memory: new Dictionary<string, long> { ["aaaaaaaa"] = 2 * Gb, ["bbbbbbbb"] = Gb + Gb / 2 });

        Assert.Equal("2 sessions for DESKTOP-EUMPUNP · 1 working · 3.5 GB", view.Summary().Value);
    }

    [Fact]
    public void One_idle_unmeasured_session_says_only_that() =>
        Assert.Equal("1 session for DESKTOP-EUMPUNP",
            View(new HostedBook([Running(A, "aaaaaaaa", false, T0)])).Summary().Value);

    [Fact]
    public void Nothing_live_gives_no_summary_line() =>
        Assert.True(View(new HostedBook([new HostedSession(C, HostedState.Refused, null, null, "", "x", "busy", T0)])).Summary().HasNoValue);

    [Fact]
    public void An_unknown_client_is_another_pc() =>
        Assert.Equal("another PC", new HostedView(null, []).ClientName);

    // ---- memory per session ----

    [Fact]
    public void Each_process_counts_for_the_nearest_claude_that_names_a_session()
    {
        // pty host (names aaaaaaaa by its pipe) <- session claude (full id) <- node <- dotnet; a second session beside it;
        // and a process under no claude at all.
        ProcessSample P(int pid, string name, int parent, long bytes) => new(pid, name, parent, bytes, null, false);
        var processes = new[]
        {
            P(10, "claude", 1, 100), P(11, "claude", 10, 1000), P(12, "node", 11, 50), P(13, "dotnet", 12, 500),
            P(20, "claude", 1, 300), P(21, "python", 20, 700),
            P(30, "explorer", 1, 9999),
        };
        var lines = new Dictionary<int, string>
        {
            [10] = @"claude.exe --bg-pty-host \\.\pipe\cc-daemon-1234-pty-aaaaaaaa",
            [11] = "claude.exe --session-id aaaaaaaa-1111-2222-3333-444444444444",
            [20] = "claude.exe --session-id BBBBBBBB-1111-2222-3333-444444444444",
        };

        var memory = SessionMemory.ByShortId(processes, pid => lines.TryGetValue(pid, out var l) ? l : Maybe<string>.None);

        Assert.Equal(1650, memory["aaaaaaaa"]);
        Assert.Equal(1000, memory["bbbbbbbb"]);
        Assert.Equal(2, memory.Count);
    }
}
