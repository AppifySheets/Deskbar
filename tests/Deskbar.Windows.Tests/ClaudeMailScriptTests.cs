using System.Diagnostics;
using System.IO;
using System.Text;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// The mail hook's script, claude-mail-hook.cmd (ClaudeSkill.MailScript; task 7bd78518: a comment reaches a working session
// at its next step), run for real by cmd in a scratch folder beside a stub deskbar.cmd. Claude Code runs it after EVERY
// tool call, so the script must reach Deskbar only when the session's inbox file is there: the stub writes down each call
// it gets, and prints a fixed answer, which the script must pass through on stdout untouched (it is the hook's JSON).
public sealed class ClaudeMailScriptTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("deskbar-mail-script-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    const string Answer = """{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"hi"}}""";

    // A Deskbar folder (where the shim and the script sit, as in %APPDATA%\Deskbar) with the stub shim and the script.
    // `folderName` lets a test put a ! or a space in the path.
    string Prepared(string folderName = "Deskbar")
    {
        var folder = Path.Combine(root, folderName);
        Directory.CreateDirectory(Path.Combine(folder, "claude-inbox"));
        File.WriteAllText(Path.Combine(folder, "answer.txt"), Answer, new UTF8Encoding(false));
        // The stub notes its arguments (one line per call) and prints the answer.
        File.WriteAllText(Path.Combine(folder, "deskbar.cmd"), "@echo %* >> \"%~dp0calls.txt\"\r\n@type \"%~dp0answer.txt\"\r\n");
        var script = Path.Combine(folder, ClaudeSkill.MailHookScriptName);
        File.WriteAllText(script, ClaudeSkill.MailScript());
        return script;
    }

    static string Inbox(string script, string session) => Path.Combine(Path.GetDirectoryName(script)!, "claude-inbox", session + ".md");

    static string[] Calls(string script) =>
        Path.Combine(Path.GetDirectoryName(script)!, "calls.txt") is var file && File.Exists(file) ? File.ReadAllLines(file) : [];

    // Runs the script as Claude Code does: the hook's JSON on stdin, CLAUDE_CODE_SESSION_ID in its environment (null: unset).
    static (int ExitCode, string Stdout) Ran(string script, string? session)
    {
        var start = new ProcessStartInfo("cmd.exe", $"/d /c \"\"{script}\"\"")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // Not inherited from whatever Claude session runs the tests.
        start.Environment.Remove("CLAUDE_CODE_SESSION_ID");
        start.Environment.Remove("CLAUDE_PROJECT_DIR");
        if (session is not null) start.Environment["CLAUDE_CODE_SESSION_ID"] = session;
        using var process = Process.Start(start)!;
        process.StandardInput.Write("""{"session_id":"s1","hook_event_name":"PostToolUse","tool_name":"Bash"}""");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        if (!process.WaitForExit(TimeSpan.FromSeconds(20)))
        {
            process.Kill(entireProcessTree: true);
            return (-1, "still running");
        }
        return (process.ExitCode, stdout.Result);
    }

    // The common case, hundreds of times a session: nothing waits, so Deskbar is never called and nothing is printed.
    [Fact]
    public void With_nothing_waiting_deskbar_is_not_called()
    {
        var script = Prepared();

        var (exit, stdout) = Ran(script, "s1");

        Assert.Equal(0, exit);
        Assert.Equal("", stdout.Trim());
        Assert.Empty(Calls(script));
    }

    // A comment waits: Deskbar is called once with the claude-mail verb, and its answer reaches stdout as it is.
    [Fact]
    public void A_waiting_comment_calls_deskbar_and_passes_its_answer_through()
    {
        var script = Prepared();
        File.WriteAllText(Inbox(script, "s1"), "Deskbar: the user commented: hi\n");

        var (exit, stdout) = Ran(script, "s1");

        Assert.Equal(0, exit);
        Assert.Equal(Answer, stdout.Trim());
        var call = Assert.Single(Calls(script));
        Assert.StartsWith("claude-mail --entry", call);
        // The script never takes the file itself: Deskbar does (CommentInbox.Take), so the waiter's rename rule holds.
        Assert.True(File.Exists(Inbox(script, "s1")));
    }

    // Another session's mail is not this session's business.
    [Fact]
    public void Another_sessions_inbox_does_not_call_deskbar()
    {
        var script = Prepared();
        File.WriteAllText(Inbox(script, "s2"), "Deskbar: the user commented: hi\n");

        Ran(script, "s1");

        Assert.Empty(Calls(script));
    }

    // No session id in the environment (an older Claude Code, or a hook run by hand): nothing.
    [Fact]
    public void Without_a_session_id_nothing_happens()
    {
        var script = Prepared();
        File.WriteAllText(Inbox(script, "s1"), "Deskbar: the user commented: hi\n");

        var (exit, _) = Ran(script, null);

        Assert.Equal(0, exit);
        Assert.Empty(Calls(script));
    }

    // A session id with cmd's special characters is text, never a command: delayed expansion reads it after parsing.
    [Fact]
    public void A_session_id_with_cmd_characters_runs_nothing()
    {
        var script = Prepared();
        var marker = Path.Combine(root, "injected.txt");

        var (exit, _) = Ran(script, $"x\" & echo pwned > \"{marker}\" & \"");

        Assert.Equal(0, exit);
        Assert.False(File.Exists(marker));
        Assert.Empty(Calls(script));
    }

    // A ! and a space in the profile path (the folder %~dp0 names) do not break the look for the inbox.
    [Fact]
    public void A_folder_with_a_bang_and_a_space_still_finds_the_inbox()
    {
        var script = Prepared("Desk bar!");
        File.WriteAllText(Inbox(script, "s1"), "Deskbar: the user commented: hi\n");

        var (_, stdout) = Ran(script, "s1");

        Assert.Equal(Answer, stdout.Trim());
        Assert.Single(Calls(script));
    }
}
