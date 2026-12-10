using System.Diagnostics;
using System.IO;
using System.Text;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// The retry hook's script, claude-retry-hook.cmd (ClaudeSkill.RetryScript; task 686bc5c6: a call auto mode refused goes to
// the user when the session makes it again), run for real by cmd beside a stub deskbar.cmd, as ClaudeMailScriptTests runs
// the mail script. Claude Code runs it before EVERY tool call, so it must reach Deskbar only while the session's marker
// (<session>.refused in claude-inbox) is there, and then print Deskbar's answer as it is. The stub writes down each call it
// gets and prints answer.txt.
public sealed class ClaudeRetryScriptTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("deskbar-retry-script-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    const string Answer = """{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"ask"}}""";

    string Prepared()
    {
        var folder = Path.Combine(root, "Deskbar");
        Directory.CreateDirectory(Path.Combine(folder, "claude-inbox"));
        File.WriteAllText(Path.Combine(folder, "answer.txt"), Answer, new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(folder, "deskbar.cmd"), "@echo %* >> \"%~dp0calls.txt\"\r\n@type \"%~dp0answer.txt\"\r\n");
        var script = Path.Combine(folder, ClaudeSkill.RetryHookScriptName);
        File.WriteAllText(script, ClaudeSkill.RetryScript());
        return script;
    }

    static void Marked(string script, string session) =>
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(script)!, "claude-inbox", session + ".refused"), "");

    static string[] Calls(string script) =>
        Path.Combine(Path.GetDirectoryName(script)!, "calls.txt") is var file && File.Exists(file) ? File.ReadAllLines(file) : [];

    // Runs the script as Claude Code does: the hook's JSON on stdin, CLAUDE_CODE_SESSION_ID in its environment.
    static (int ExitCode, string Stdout) Ran(string script, string session)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/d /c \"\"{script}\"\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.Environment.Remove("CLAUDE_PROJECT_DIR");
        start.Environment["CLAUDE_CODE_SESSION_ID"] = session;
        using var process = Process.Start(start)!;
        // As ClaudeMailScriptTests: the script may exit before reading its input, which Claude Code does not mind either.
        try { process.StandardInput.BaseStream.Write(Encoding.UTF8.GetBytes("""{"session_id":"s1","hook_event_name":"PreToolUse","tool_name":"Bash"}""")); }
        catch (IOException) { }
        try { process.StandardInput.Close(); }
        catch (IOException) { }
        var stdout = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(20)))
        {
            process.Kill(entireProcessTree: true);
            return (-1, "still running");
        }
        return (process.ExitCode, stdout.Result);
    }

    [Fact]
    public void Without_a_marker_the_script_never_reaches_deskbar()
    {
        var script = Prepared();

        var (exit, stdout) = Ran(script, "s1");

        Assert.Equal(0, exit);
        Assert.Equal("", stdout.Trim());
        Assert.Empty(Calls(script));
    }

    [Fact]
    public void With_a_marker_the_script_asks_deskbar_and_prints_its_answer()
    {
        var script = Prepared();
        Marked(script, "s1");

        var (exit, stdout) = Ran(script, "s1");

        Assert.Equal(0, exit);
        Assert.Equal(Answer, stdout.Trim());
        Assert.StartsWith("claude-retry --entry", Calls(script).Single());
    }

    // An id that is not a plain name never reaches a line cmd parses, even with a marker of its name there (a ";" is the
    // case MailScript's comment names: with for /f's default end-of-line character it slipped through).
    [Fact]
    public void An_unsafe_session_id_ends_the_script()
    {
        var script = Prepared();
        Marked(script, "s1;x");

        var (exit, _) = Ran(script, "s1;x");

        Assert.Equal(0, exit);
        Assert.Empty(Calls(script));
    }
}
