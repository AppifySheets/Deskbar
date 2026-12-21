using System.Diagnostics;
using System.IO;
using System.Text;
using Deskbar.App;
using Deskbar.Core.Tasks;
using Deskbar.Hosting.Control;

namespace Deskbar.Windows.Tests;

// The waiting Stop hook's script, claude-hold-hook.cmd (ClaudeSkill.WaitScript; a comment wakes its session, plan
// docs/superpowers/plans/2026-11-24-comment-wakes-session.md, Task 4), run for real by cmd in a scratch folder beside a
// stub deskbar.cmd. Claude Code wakes the session when the script exits 2, with its stderr as the message; exit 0 wakes
// nothing.
//
// Since task 10b92dfd the waiting itself is the client's (`claude-hold`, WaiterHold; its rules are tested in
// CommentInboxHoldTests and WaiterHoldTests), so the script only follows the client's protocol, and the stub plays it from
// files in its folder:
//
//   away.txt there: prints it ("<session id> <generation>", LF only, as the client writes it), deletes it and exits 11.
//   killed.txt there: the same, but exits 1, as a client killed while it waited (TerminateProcess's code).
//   crashing.txt there: prints it and exits with an unhandled exception's code, every time.
//   words.txt there: prints it to stderr and exits 10.
//   otherwise: exits with the number in code.txt.
//
// Every call's arguments are added to calls.txt, so a test can see what the script asked. Deskbar running is its mark held
// open, as the app holds it (CommentInbox.MarkRunning).
public sealed class ClaudeWaitScriptTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("deskbar-wait-script-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    static readonly string Stub = $"""
        @echo(%*>>"%~dp0calls.txt"
        @if exist "%~dp0away.txt" (type "%~dp0away.txt" & del "%~dp0away.txt" & exit /b {WaiterHold.Away})
        @if exist "%~dp0killed.txt" (type "%~dp0killed.txt" & del "%~dp0killed.txt" & exit /b 1)
        @if exist "%~dp0crashing.txt" (type "%~dp0crashing.txt" & exit /b -532462766)
        @if exist "%~dp0words.txt" (type "%~dp0words.txt" 1>&2 & exit /b {WaiterHold.Woke})
        @set /p code=<"%~dp0code.txt"
        @exit /b %code%
        """;

    // A Deskbar folder (where the shim and the script sit, as in %APPDATA%\Deskbar) with the stub shim and the script.
    // `code` is what the stub exits with when it has neither an away nor words to play.
    string Prepared(string folderName, int code = 0)
    {
        var folder = Path.Combine(root, folderName);
        Directory.CreateDirectory(Path.Combine(folder, CommentInbox.FolderName));
        File.WriteAllText(Path.Combine(folder, "code.txt"), code.ToString());
        File.WriteAllText(Path.Combine(folder, "deskbar.cmd"), Stub.ReplaceLineEndings("\r\n") + "\r\n");
        var script = Path.Combine(folder, ClaudeSkill.WaitHookScriptName);
        File.WriteAllText(script, ClaudeSkill.WaitScript());
        return script;
    }

    static string Beside(string script, string name) => Path.Combine(Path.GetDirectoryName(script)!, name);

    static string Box(string script) => Beside(script, CommentInbox.FolderName);

    // Deskbar running, as the script sees it: its mark held open, shared for reading only.
    static FileStream Running(string script) =>
        new(Path.Combine(Box(script), CommentInbox.DeskbarMarkName), FileMode.Create, FileAccess.Write, FileShare.Read);

    static IReadOnlyList<string> Calls(string script) =>
        File.Exists(Beside(script, "calls.txt")) ? File.ReadAllLines(Beside(script, "calls.txt"), Encoding.Latin1) : [];

    // The answer folders the script makes for each run, which it must remove however the run ends.
    static string[] Answers(string script) => Directory.GetDirectories(Box(script), "hold-*");

    static Process Started(string script)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/d /c \"\"{script}\"\"")
        {
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        var process = Process.Start(start)!;
        // The stub shim never reads stdin, and a waiter with nothing to wait for ends in a few milliseconds, sometimes
        // before this write: its stdin is then closed and the write throws "The pipe is being closed" (CI run
        // 45999893496). Claude Code does not mind a hook that leaves its input unread, and what the tests check is what
        // the script did, so a closed stdin is not a failure. As in ClaudePermissionScriptTests and ClaudeMailScriptTests:
        // the bytes go to the base stream, so the writer holds nothing for Close to flush, and Close gets its own guard.
        try { process.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes("""{"session_id":"s1","hook_event_name":"Stop"}""")); }
        catch (IOException) { }
        try { process.StandardInput.Close(); }
        catch (IOException) { }
        return process;
    }

    sealed record Run(int ExitCode, string Stdout, string Stderr);

    static Run Finished(Process process, TimeSpan limit)
    {
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(limit))
        {
            process.Kill(entireProcessTree: true);
            return new Run(-1, "", "still waiting");
        }
        return new Run(process.ExitCode, stdout.Result, stderr.Result);
    }

    static Run Ran(string script)
    {
        using var process = Started(script);
        return Finished(process, Limit);
    }

    static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    [Fact]
    public void The_clients_wake_wakes_the_session_with_its_message_and_prints_nothing_else()
    {
        var script = Prepared("Deskbar");
        File.WriteAllText(Beside(script, "words.txt"), "Deskbar: the user commented on your task\n\nlook at this\n");

        var run = Ran(script);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("look at this", run.Stderr);
        Assert.Empty(run.Stdout);
        Assert.Empty(Answers(script));
        var call = Assert.Single(Calls(script));
        Assert.StartsWith($"claude-hold --inbox \"{Box(script)}\" --entry", call);
        Assert.DoesNotContain("--held", call);
    }

    // Deskbar went away while the client held: once it is back (its mark held again), the script starts the client again
    // through the shim with the same waiter, and the second run's wake is the one that reaches the session.
    [Fact]
    public void Away_starts_the_client_again_with_the_same_waiter_once_Deskbar_is_back()
    {
        var script = Prepared("Deskbar");
        using var deskbar = Running(script);
        File.WriteAllText(Beside(script, "away.txt"), "s1 123\n");
        File.WriteAllText(Beside(script, "words.txt"), "after the restart\n");

        var run = Ran(script);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("after the restart", run.Stderr);
        Assert.Empty(Answers(script));
        var calls = Calls(script);
        Assert.Equal(2, calls.Count);
        Assert.DoesNotContain("--held", calls[0]);
        Assert.EndsWith("--held s1 123", calls[1].TrimEnd());
    }

    // While Deskbar is down (its mark not held) the script only waits, starting no client, which would hold the exe file
    // a rebuild must replace; it starts one as soon as Deskbar is back.
    [Fact]
    public void Away_waits_while_Deskbar_is_down()
    {
        var script = Prepared("Deskbar");
        File.WriteAllText(Beside(script, "away.txt"), "s1 123\n");
        File.WriteAllText(Beside(script, "words.txt"), "back again\n");

        using var process = Started(script);
        // The 6 seconds are for a second call that must not come, so they start once the first one was made: on a slow
        // runner cmd had not got that far within them, and the count was 0 (CI, 2026-12-21).
        Assert.True(SpinWait.SpinUntil(() => File.Exists(Beside(script, "calls.txt")), Limit), "the script never called the client");
        Thread.Sleep(TimeSpan.FromSeconds(6));
        var whileDown = Calls(script).Count;
        using var deskbar = Running(script);
        var run = Finished(process, Limit);

        Assert.Equal(1, whileDown);
        Assert.Equal(2, run.ExitCode);
        Assert.Contains("back again", run.Stderr);
        Assert.Equal(2, Calls(script).Count);
    }

    // A client killed while it waited (a Store update closing the package's processes) left its waiter in reply.txt:
    // the script starts another once Deskbar is there, so the session keeps a waiter (second review of the branch).
    [Fact]
    public void A_killed_client_is_started_again_with_the_same_waiter()
    {
        var script = Prepared("Deskbar");
        using var deskbar = Running(script);
        File.WriteAllText(Beside(script, "killed.txt"), "s1 123\n");
        File.WriteAllText(Beside(script, "words.txt"), "after the kill\n");

        var run = Ran(script);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("after the kill", run.Stderr);
        Assert.EndsWith("--held s1 123", Calls(script)[1].TrimEnd());
        Assert.Empty(Answers(script));
    }

    // ...but a client that crashes every time is given up on after the fifth, rather than started for ever.
    [Fact]
    public void A_client_that_crashes_every_time_is_given_up_on()
    {
        var script = Prepared("Deskbar");
        using var deskbar = Running(script);
        File.WriteAllText(Beside(script, "crashing.txt"), "s1 123\n");

        var run = Ran(script);

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Stderr);
        Assert.Equal(5, Calls(script).Count);
        Assert.Empty(Answers(script));
    }

    // An away whose answer does not read (a failed write) ends the waiter rather than looping.
    [Fact]
    public void Away_without_a_waiter_ends_it()
    {
        var script = Prepared("Deskbar");
        File.WriteAllText(Beside(script, "away.txt"), "");

        var run = Ran(script);

        Assert.Equal(0, run.ExitCode);
        Assert.Single(Calls(script));
        Assert.Empty(Answers(script));
    }

    // Final review, I2 and M1: a profile folder with a space, a letter outside ASCII, an ampersand and parentheses still
    // works, because the script never reads a path back from Deskbar (it builds them from its own folder, %~dp0) and
    // every path inside its blocks is quoted.
    [Fact]
    public void An_awkward_folder_name_still_works()
    {
        var script = Prepared("Dé skbar & co (x86)");
        using var deskbar = Running(script);
        File.WriteAllText(Beside(script, "away.txt"), "s1 123\n");
        File.WriteAllText(Beside(script, "words.txt"), "found it\n");

        var run = Ran(script);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("found it", run.Stderr);
        Assert.Equal(2, Calls(script).Count);
        Assert.Empty(Answers(script));
    }

    // Final review, I1: two sessions' turns ending in the same second start two waiters at once; each keeps to its own
    // answer folder (they once shared a temporary file named from %RANDOM%, which cmd seeds by the second).
    [Fact]
    public void Two_waiters_started_together_keep_apart()
    {
        var first = Prepared("one");
        var second = Prepared("two");
        using var firstUp = Running(first);
        using var secondUp = Running(second);
        File.WriteAllText(Beside(first, "away.txt"), "s1 123\n");
        File.WriteAllText(Beside(second, "away.txt"), "s2 456\n");
        File.WriteAllText(Beside(first, "words.txt"), "for one\n");
        File.WriteAllText(Beside(second, "words.txt"), "for two\n");

        using var a = Started(first);
        using var b = Started(second);
        var aRun = Finished(a, Limit);
        var bRun = Finished(b, Limit);

        Assert.Equal((2, 2), (aRun.ExitCode, bRun.ExitCode));
        Assert.Contains("for one", aRun.Stderr);
        Assert.Contains("for two", bRun.Stderr);
        Assert.EndsWith("--held s1 123", Calls(first)[1].TrimEnd());
        Assert.EndsWith("--held s2 456", Calls(second)[1].TrimEnd());
    }

    // The client's quiet end, and anything else behind the shim: an older exe that refuses the verb (1), says Deskbar is
    // not running (2, which must not wake the session), a crash, a missing exe (cmd's 9009). None wakes anything.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(9009)]
    [InlineData(-532462766)]
    public void Any_other_end_wakes_nothing(int code)
    {
        var script = Prepared("Deskbar", code);

        var run = Ran(script);

        Assert.Equal(0, run.ExitCode);
        Assert.Empty(run.Stderr);
        Assert.Single(Calls(script));
        Assert.Empty(Answers(script));
    }

    // cmd reads a running batch file again from where it stopped (review of the branch): a Deskbar that rewrites the
    // script while the client waits changes nothing for the waiter, since everything after the call is in one block.
    [Fact]
    public void A_script_rewritten_while_the_client_waits_still_ends_as_the_client_says()
    {
        var script = Prepared("Deskbar");
        File.WriteAllText(Beside(script, "deskbar.cmd"),
            Stub.ReplaceLineEndings("\r\n").Replace("@echo(%*>>\"%~dp0calls.txt\"", "@echo(%*>>\"%~dp0calls.txt\"\r\n@ping -n 3 127.0.0.1 >nul") + "\r\n");
        File.WriteAllText(Beside(script, "words.txt"), "still here\n");

        using var process = Started(script);
        Thread.Sleep(TimeSpan.FromSeconds(1));
        // A later version: longer, so every line sits elsewhere, but with the labels it must keep.
        File.WriteAllText(script, "@rem a later Deskbar's text, of another length\r\n@rem " + new string('x', 300) + "\r\n"
            + ClaudeSkill.WaitScript());
        var run = Finished(process, Limit);

        Assert.Equal(2, run.ExitCode);
        Assert.Contains("still here", run.Stderr);
    }
}
