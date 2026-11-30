using System.Diagnostics;
using System.IO;
using System.Text;
using Deskbar.App;

namespace Deskbar.Windows.Tests;

// The mail hook's script, claude-mail-hook.cmd (ClaudeSkill.MailScript; task 7bd78518: a comment reaches a working session
// at its next step), run for real by cmd in a scratch folder beside a stub deskbar.cmd. Claude Code runs it after EVERY
// tool call, so the script must reach Deskbar only when the session's inbox file is there. When it is, the script claims
// the file by renaming it, calls `claude-mail --claimed <name>`, prints the answer and deletes the claim, or, with no
// answer, puts the claim back into the inbox. The stub writes down each call it gets and prints answer.txt (empty: no
// answer, as when Deskbar refuses or is not running).
public sealed class ClaudeMailScriptTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("deskbar-mail-script-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    const string Answer = """{"hookSpecificOutput":{"hookEventName":"PostToolUse","additionalContext":"hi"}}""";

    // A Deskbar folder (where the shim and the script sit, as in %APPDATA%\Deskbar) with the stub shim and the script.
    // `folderName` lets a test put a ! or a space in the path; `meanwhile` is a line the stub runs during the call.
    string Prepared(string? answer = Answer, string folderName = "Deskbar", string meanwhile = "")
    {
        var folder = Path.Combine(root, folderName);
        Directory.CreateDirectory(Path.Combine(folder, "claude-inbox"));
        File.WriteAllText(Path.Combine(folder, "answer.txt"), answer ?? "", new UTF8Encoding(false));
        File.WriteAllText(Path.Combine(folder, "deskbar.cmd"),
            "@echo %* >> \"%~dp0calls.txt\"\r\n" + meanwhile + "@type \"%~dp0answer.txt\"\r\n");
        var script = Path.Combine(folder, ClaudeSkill.MailHookScriptName);
        File.WriteAllText(script, ClaudeSkill.MailScript());
        return script;
    }

    static string Box(string script) => Path.Combine(Path.GetDirectoryName(script)!, "claude-inbox");

    static string Inbox(string script, string session) => Path.Combine(Box(script), session + ".md");

    static string[] Calls(string script) =>
        Path.Combine(Path.GetDirectoryName(script)!, "calls.txt") is var file && File.Exists(file) ? File.ReadAllLines(file) : [];

    // Whatever is in the inbox folder besides the session's inbox file: claims and reply files left behind.
    static string[] Leftovers(string script) =>
        Directory.GetFiles(Box(script)).Select(Path.GetFileName).Where(name => !name!.EndsWith(".md", StringComparison.Ordinal)).ToArray()!;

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

    // A comment waits and Deskbar answers: the answer reaches stdout as it is, and the comment is gone from disk, claim and
    // reply file included.
    [Fact]
    public void An_answered_comment_is_printed_and_its_claim_deleted()
    {
        var script = Prepared();
        File.WriteAllText(Inbox(script, "s1"), "Deskbar: the user commented: hi\n");

        var (exit, stdout) = Ran(script, "s1");

        Assert.Equal(0, exit);
        Assert.Equal(Answer, stdout.Trim());
        var call = Assert.Single(Calls(script));
        Assert.StartsWith("claude-mail --entry", call);
        Assert.Matches(@"--claimed ""s1\.mail-\d+-\d+""", call);
        Assert.False(File.Exists(Inbox(script, "s1")));
        Assert.Empty(Leftovers(script));
    }

    // No answer (Deskbar refused, is not running, or did not answer in time): the comment goes back into the inbox, word
    // for word, for the waiter at the turn's end, and nothing is printed.
    [Fact]
    public void An_unanswered_comment_goes_back_into_the_inbox()
    {
        var script = Prepared(answer: null);
        File.WriteAllText(Inbox(script, "s1"), "Deskbar: the user commented: hi\n");

        var (exit, stdout) = Ran(script, "s1");

        Assert.Equal(0, exit);
        Assert.Equal("", stdout.Trim());
        Assert.Equal("Deskbar: the user commented: hi\n", File.ReadAllText(Inbox(script, "s1")));
        Assert.Empty(Leftovers(script));
    }

    // A comment that arrived during the call is kept beside the one put back.
    [Fact]
    public void A_comment_that_arrived_meanwhile_is_kept_with_the_one_put_back()
    {
        var script = Prepared(answer: null, meanwhile: "@echo Deskbar: the user commented: second>> \"%~dp0claude-inbox\\s1.md\"\r\n");
        File.WriteAllText(Inbox(script, "s1"), "Deskbar: the user commented: first\n");

        Ran(script, "s1");

        var inbox = File.ReadAllText(Inbox(script, "s1"));
        Assert.Contains("first", inbox);
        Assert.Contains("second", inbox);
        Assert.Empty(Leftovers(script));
    }

    // Another session's mail is not this session's business.
    [Fact]
    public void Another_sessions_inbox_does_not_call_deskbar()
    {
        var script = Prepared();
        File.WriteAllText(Inbox(script, "s2"), "Deskbar: the user commented: hi\n");

        Ran(script, "s1");

        Assert.Empty(Calls(script));
        Assert.True(File.Exists(Inbox(script, "s2")));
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

    // A session id with cmd's special characters is text, never a command, and the script stops before using it.
    [Theory]
    [InlineData("x\" & echo pwned > \"{0}\" & \"")]
    [InlineData("s1&echo pwned>\"{0}\"")]
    [InlineData(";s1&echo pwned>\"{0}\"")]
    public void A_session_id_with_cmd_characters_runs_nothing(string shape)
    {
        var script = Prepared();
        var marker = Path.Combine(root, "injected.txt");
        var session = string.Format(shape, marker);
        // An inbox file under the odd name too, where the file system allows one, so the look for it cannot stop the script.
        try { File.WriteAllText(Inbox(script, session), "hi"); } catch (Exception e) when (e is IOException or ArgumentException or NotSupportedException) { }

        var (exit, _) = Ran(script, session);

        Assert.Equal(0, exit);
        Assert.False(File.Exists(marker));
        Assert.Empty(Calls(script));
    }

    // A ! and a space in the profile path (the folder %~dp0 names) do not break the look for the inbox or the claim.
    [Fact]
    public void A_folder_with_a_bang_and_a_space_still_works()
    {
        var script = Prepared(folderName: "Desk bar!");
        File.WriteAllText(Inbox(script, "s1"), "Deskbar: the user commented: hi\n");

        var (_, stdout) = Ran(script, "s1");

        Assert.Equal(Answer, stdout.Trim());
        Assert.Single(Calls(script));
        Assert.Empty(Leftovers(script));
    }
}
