using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// `memory processes <pid>|<name>` (Deskbar-reports #200): the memory investigator's look at one process or one program, in
// place of the PowerShell query its permission mode refuses.
public sealed class ProcessLookTests
{
    const long Mib = 1024L * 1024;
    static readonly DateTimeOffset Now = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);

    static ProcessSample P(int pid, string name, int parent, long mib) => new(pid, name, parent, mib * Mib, Now.AddHours(-2), false);

    // Windows lists its Idle process as pid 0, and 0 is also what a sample gives for a parent that is gone.
    // explorer > claude > node > two pythons, and a python of its own beside them.
    static readonly IReadOnlyList<ProcessSample> Processes =
    [
        P(0, "Idle", 0, 0), P(1, "explorer", 0, 100), P(10, "claude", 1, 300), P(11, "node", 10, 50),
        P(12, "python", 11, 2048), P(13, "python.exe", 11, 20), P(20, "python", 1, 400),
    ];

    static Result<string> Look(string query, IReadOnlyList<ProcessSample>? processes = null, Func<int, Maybe<string>>? commandLine = null) =>
        ProcessLook.Markdown(query, processes ?? Processes, commandLine ?? (pid => $"run {pid}"), TaskBoard.Empty, Now,
            pid => pid == 12 ? Result.Success() : Result.Failure("no | session"));

    static int At(string text, string part) => text.IndexOf(part, StringComparison.Ordinal);

    [Fact]
    public void A_pid_shows_the_process_what_started_it_and_what_runs_under_it()
    {
        var text = Look("11").Value;

        Assert.Contains("**node (pid 11)**", text);
        // Nearest parent first, then what runs under it, largest first; the unrelated python is not there.
        Assert.True(At(text, "| 10 | 1 | claude") < At(text, "| 1 | 0 | explorer"));
        Assert.True(At(text, "| 12 | 11 | python | 2.0 GB | 2h 0m") < At(text, "| 13 | 11 | python.exe | 20 MB"));
        Assert.DoesNotContain("| 20 |", text);
        Assert.DoesNotContain("Idle", text);
        Assert.Contains("stoppable | run 12 |", text);
        Assert.Contains("not stoppable: no \\| session", text);
    }

    [Theory]
    [InlineData("python")]
    [InlineData("PYTHON.exe")]
    public void A_name_shows_every_process_of_that_program_largest_first(string name)
    {
        var text = Look(name).Value;

        Assert.Contains("3 running, 2.4 GB private memory in all", text);
        Assert.True(At(text, "| 12 |") < At(text, "| 20 |") && At(text, "| 20 |") < At(text, "| 13 |"));
        Assert.DoesNotContain("node", text);
    }

    [Fact]
    public void Nothing_that_matches_is_said()
    {
        Assert.Contains("no process has the id 99", Look("99").Error);
        Assert.Contains("no process has the id 0", Look("0").Error);
        Assert.Contains("no process is called \"serena\"", Look("serena").Error);
    }

    [Fact]
    public void A_process_with_no_live_parent_and_no_children_says_both()
    {
        var text = Look("5", [P(0, "Idle", 0, 0), P(5, "alone", 0, 10)]).Value;

        Assert.Contains("What started it is no longer running.", text);
        Assert.Contains("Nothing runs under it.", text);
    }

    [Fact]
    public void Parents_that_loop_end()
    {
        Assert.True(Look("5", [P(5, "a", 6, 1), P(6, "b", 7, 1), P(7, "c", 6, 1)]).IsSuccess);
    }

    [Fact]
    public void A_secret_on_a_command_line_is_masked_and_a_long_line_cut()
    {
        var text = Look("20", commandLine: _ => "python serve.py --token=hunter2 " + string.Concat(Enumerable.Repeat("word ", 400))).Value;

        Assert.DoesNotContain("hunter2", text);
        Assert.Contains("--token=***", text);
        // Cut wherever the limit falls, so the end of the cell is what shows it.
        Assert.Contains("... |", text);
    }

    // The ids and folders are what the line is read for: `claude agents --json` and the logs are found by them.
    [Theory]
    [InlineData(@"claude.exe --resume e6cf0f48-90ea-43b8-a52c-dc395b6072a4")]
    [InlineData(@"python.exe -m serena --project D:\repos\X\.claude\worktrees\fix-memory-investigator-start-and-look2")]
    public void A_session_id_and_a_long_folder_name_stay_readable(string line) =>
        Assert.Contains(line, Look("20", commandLine: _ => line).Value);

    [Fact]
    public void A_bare_key_is_masked() =>
        Assert.DoesNotContain("a1B2", Look("20", commandLine: _ => "serve sk-" + string.Concat(Enumerable.Repeat("a1B2", 10))).Value);

    [Fact]
    public void Many_processes_of_a_name_are_cut_to_thirty_and_only_those_are_read()
    {
        var read = new HashSet<int>();
        var text = Look("svchost", Enumerable.Range(1, 40).Select(i => P(i, "svchost", 0, i)).ToArray(),
            pid => { read.Add(pid); return Maybe<string>.None; }).Value;

        Assert.Contains("40 running", text);
        Assert.Contains("10 smaller ones are left out.", text);
        Assert.Equal(30, read.Count);
    }
}
