using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests;

// The Run button beside a command (Deskbar task 5b367f87): which text is a command, which shell runs it, what the run
// writes and opens, and the reply its output becomes.
[Trait("Category", "WindowsOnly")]
public class CommandRunTests
{
    static readonly RunTools WithBash = new(@"C:\Program Files\PowerShell\7\pwsh.exe", @"C:\Program Files\Git\bin\bash.exe");
    static readonly RunTools NoBash = new("powershell.exe", Maybe<string>.None);

    [Theory]
    [InlineData("```bash", CommandShell.GitBash)]
    [InlineData("```sh", CommandShell.GitBash)]
    [InlineData("```pwsh", CommandShell.PowerShell)]
    [InlineData("```PowerShell", CommandShell.PowerShell)]
    [InlineData("```cmd", CommandShell.Cmd)]
    [InlineData("  ```bat", CommandShell.Cmd)]
    public void A_fence_in_a_shell_s_language_is_a_command(string opening, CommandShell shell)
    {
        var run = CommandRun.OfFence(opening, ["gh run list", "  --limit 3"]);
        Assert.Equal(new CommandToRun("gh run list\n  --limit 3", shell), run.Value);
    }

    [Theory]
    [InlineData("```json")]
    [InlineData("```csharp")]
    [InlineData("```text")]
    public void A_fence_in_any_other_language_is_not(string opening) =>
        Assert.True(CommandRun.OfFence(opening, ["{ \"a\": 1 }"]).HasNoValue);

    // Deskbar-reports #57 and #73: a fence with no language word never gets the Run button, whatever it holds. A
    // command (the first rows) included: only a shell word the session wrote makes a block runnable. The rest are the
    // blocks that ran: a drafted message (#57), a layout sketch in Georgian (#73), and the openings the earlier
    // first-word guess (commit 62f1cdac) let through or caught.
    [Theory]
    [InlineData("git status")]
    [InlineData("Get-ChildItem -Recurse")]
    [InlineData("./build.sh")]
    [InlineData("rm -rf build")]
    [InlineData("Thank you, that helps. A few follow-ups:")]
    [InlineData("1. Please confirm the address")]
    [InlineData("გამარჯობა, რამდენიმე კითხვა")]
    [InlineData("+---------+----------+")]
    [InlineData("header  | ლოგო | მენიუ")]
    [InlineData("[ Search ]   [ Filters ]")]
    public void A_fence_with_no_language_is_never_a_command(string first)
    {
        Assert.True(CommandRun.OfFence("```", [first]).HasNoValue);
        Assert.True(CommandRun.OfFence("  ``` ", ["", first, "", "git status"]).HasNoValue);
    }

    [Fact]
    public void A_shell_word_keeps_the_button_whatever_the_first_word() =>
        Assert.True(CommandRun.OfFence("```bash", ["Thanks,"]).HasValue);

    [Fact]
    public void An_empty_fence_is_not_a_command() =>
        Assert.True(CommandRun.OfFence("```bash", ["", "  "]).HasNoValue);

    [Fact]
    public void A_bang_line_runs_in_git_bash_without_its_bang()
    {
        Assert.Equal(new CommandToRun("cd \"C:/x\" && dotnet script roles.csx", CommandShell.GitBash),
            CommandRun.OfBangLine("! cd \"C:/x\" && dotnet script roles.csx").Value);
        Assert.True(CommandRun.OfBangLine("!important").HasNoValue);
        Assert.True(CommandRun.OfBangLine("! ").HasNoValue);
        Assert.True(CommandRun.OfBangLine("Run it: ! ls").HasNoValue);
    }

    [Fact]
    public void Backticked_text_runs_as_written_or_as_its_bang_line()
    {
        Assert.Equal(new CommandToRun("deskbar.cmd windows", CommandShell.GitBash), CommandRun.OfCode("deskbar.cmd windows"));
        Assert.Equal(new CommandToRun("git status", CommandShell.GitBash), CommandRun.OfCode("! git status"));
    }

    [Fact]
    public void Git_bash_s_work_goes_to_powershell_where_git_bash_is_missing()
    {
        Assert.Equal(CommandShell.GitBash, CommandRun.ShellOn(CommandShell.GitBash, WithBash));
        Assert.Equal(CommandShell.PowerShell, CommandRun.ShellOn(CommandShell.GitBash, NoBash));
        Assert.Equal(CommandShell.Cmd, CommandRun.ShellOn(CommandShell.Cmd, NoBash));
    }

    [Fact]
    public void The_title_is_the_first_line_cut_and_never_has_a_semicolon()
    {
        Assert.Equal("Run: a, b", CommandRun.Title("a; b\nsecond"));
        Assert.Equal(5 + 60, CommandRun.Title(new string('x', 200)).Length);
    }

    [Fact]
    public void A_bash_run_writes_an_lf_script_and_a_wrapper_that_copies_the_output_as_it_comes_and_keeps_the_exit_code()
    {
        var files = CommandRun.Files(new CommandToRun("echo 'hi'\r\nls", CommandShell.GitBash), @"E:\repo", @"C:\t\run1", WithBash);
        var script = Assert.Single(files, f => f.Name == "command.sh");
        Assert.Equal("exec 2>&1\necho 'hi'\nls\n", script.Text);
        var wrapper = Assert.Single(files, f => f.Name == CommandRun.WrapperFile).Text;
        // bash.exe is started directly (its script joins stderr), and the wrapper copies the pipe as characters arrive
        // (Deskbar task 0debea79): a prompt with no newline shows before its key is pressed, which a line pipeline held back.
        Assert.Contains("ProcessStartInfo]::new('C:\\Program Files\\Git\\bin\\bash.exe', '\"C:/t/run1/command.sh\"')", wrapper);
        // Ctrl+C stops the command, not the copy, and is given back once the command has ended.
        Assert.Contains("SetConsoleCtrlHandler([IntPtr]::Zero, $true)", wrapper);
        Assert.Contains("SetConsoleCtrlHandler([IntPtr]::Zero, $false)", wrapper);
        Assert.Contains("$process.StandardOutput.Read($buffer, 0, $buffer.Length)", wrapper);
        Assert.Contains("[Console]::Write($piece)", wrapper);
        Assert.Contains("[System.IO.StreamWriter]::new('C:\\t\\run1\\output.txt'", wrapper);
        Assert.DoesNotContain("Tee-Object", wrapper);
        Assert.Contains("Set-Location -LiteralPath 'E:\\repo'", wrapper);
        Assert.Contains("$info.WorkingDirectory = 'E:\\repo'", wrapper);
        // Written in a finally, so a run stopped with Ctrl+C still ends on Deskbar's side.
        Assert.Contains("} finally {", wrapper);
        Assert.Contains("Set-Content -LiteralPath 'C:\\t\\run1\\exit.txt' -Value $code", wrapper);
        // The command is echoed as written, a quote doubled so PowerShell prints it and expands nothing.
        Assert.Contains("Write-Host '$ echo ''hi''' -ForegroundColor Green", wrapper);
    }

    [Fact]
    public void A_powershell_and_a_cmd_run_get_their_own_scripts()
    {
        var pwsh = CommandRun.Files(new CommandToRun("Get-Date", CommandShell.PowerShell), @"E:\repo", @"C:\t\r", WithBash);
        Assert.Contains(pwsh, f => f.Name == "command.ps1" && f.ByteOrderMark && f.Text == "Get-Date\r\n");
        Assert.Contains("-File \"C:\\t\\r\\command.ps1\"", pwsh.Single(f => f.Name == CommandRun.WrapperFile).Text);
        var cmd = CommandRun.Files(new CommandToRun("dir", CommandShell.Cmd), @"E:\repo", @"C:\t\r", WithBash);
        Assert.Contains(cmd, f => f.Name == "command.cmd" && f.Text == "@chcp 65001 >nul\r\n@echo off\r\ndir\r\n");
        // The wrapper's own cmd.exe runs the batch file, so its exit code is the batch file's.
        Assert.Contains("'/d /s /c \"\"C:\\t\\r\\command.cmd\" 2>&1\"'", cmd.Single(f => f.Name == CommandRun.WrapperFile).Text);
    }

    // A RUN WITH NO WINDOW (Deskbar-reports #129): its PowerShell is -NonInteractive, so a prompt fails at once instead of
    // waiting for good on a console nobody can type into. A run in a terminal keeps its prompts.
    [Fact]
    public void A_headless_powershell_run_is_non_interactive_and_a_terminal_run_is_not()
    {
        var headless = CommandRun.Files(new CommandToRun("Read-Host -AsSecureString", CommandShell.PowerShell), @"E:\repo", @"C:\t\r", WithBash, headless: true)
            .Single(f => f.Name == CommandRun.WrapperFile).Text;
        Assert.Contains("-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File", headless);
        var terminal = CommandRun.Files(new CommandToRun("Read-Host -AsSecureString", CommandShell.PowerShell), @"E:\repo", @"C:\t\r", WithBash)
            .Single(f => f.Name == CommandRun.WrapperFile).Text;
        Assert.DoesNotContain("-NonInteractive", terminal);
    }

    [Fact]
    public void A_powershell_run_in_a_folder_on_a_share_is_told_the_folder_since_cmd_cannot_start_there()
    {
        var pwsh = new RunTools(@"C:\Program Files\PowerShell\7\pwsh.exe", Maybe<string>.None);
        var onShare = CommandRun.Files(new CommandToRun("Get-Date", CommandShell.PowerShell), @"\\server\x\", @"C:\t\r", pwsh)
            .Single(f => f.Name == CommandRun.WrapperFile).Text;
        Assert.Contains("-WorkingDirectory \"\\\\server\\x\\.\" -File", onShare);
        var local = CommandRun.Files(new CommandToRun("Get-Date", CommandShell.PowerShell), @"E:\repo", @"C:\t\r", pwsh)
            .Single(f => f.Name == CommandRun.WrapperFile).Text;
        Assert.DoesNotContain("-WorkingDirectory", local);
        // Windows PowerShell has no -WorkingDirectory.
        var windowsPowerShell = CommandRun.Files(new CommandToRun("Get-Date", CommandShell.PowerShell), @"\\server\x", @"C:\t\r",
                new RunTools("powershell.exe", Maybe<string>.None))
            .Single(f => f.Name == CommandRun.WrapperFile).Text;
        Assert.DoesNotContain("-WorkingDirectory", windowsPowerShell);
    }

    [Fact]
    public void The_window_is_a_new_terminal_in_the_folder_kept_open_on_the_wrapper()
    {
        var window = CommandRun.Window(@"E:\repo", @"C:\t\r", "gh run list", WithBash);
        Assert.Equal("wt.exe", window.Program);
        Assert.Equal(["-w", "new", "--title", "Run: gh run list", "-d", @"E:\repo", WithBash.PowerShell,
            "-NoLogo", "-NoProfile", "-NoExit", "-ExecutionPolicy", "Bypass", "-File", @"C:\t\r\run.ps1"], window.Arguments);
        var console = CommandRun.Console(@"E:\repo", @"C:\t\r", "gh run list", NoBash);
        Assert.Equal("powershell.exe", console.Program);
        Assert.Equal(@"E:\repo", console.WorkingDirectory);
    }

    // The mirror of a run on a paired server (Deskbar task 3cd9ec44): a read-only window here that prints the output as it
    // comes over the link, then the exit code or why the run did not finish.
    [Fact]
    public void The_mirror_window_runs_its_script_with_no_prompt_left_after_it()
    {
        var title = CommandRun.MirrorTitle("dotnet ef database update; echo done", "IT-PC094");
        Assert.Equal("Run on IT-PC094: dotnet ef database update, echo done", title);
        var window = CommandRun.MirrorWindow(@"C:\Users\me", @"C:\t\m", title, WithBash);
        Assert.Equal(["-w", "new", "--title", title, "-d", @"C:\Users\me", WithBash.PowerShell,
            "-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", @"C:\t\m\mirror.ps1"], window.Arguments);
        Assert.Equal(title, CommandRun.MirrorConsole(@"C:\Users\me", @"C:\t\m", title, NoBash).Title.GetValueOrDefault());
    }

    [Fact]
    public void A_private_run_s_mirror_says_its_output_stays_on_the_server()
    {
        var text = CommandRun.MirrorScript(new CommandToRun("make-key", CommandShell.PowerShell, Private: true), "IT-PC094", @"C:\t\m", 1).Text;
        Assert.Contains("Private: its output stays on IT-PC094", text);
        Assert.Contains("only the exit code", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_mirror_script_prints_the_output_and_its_end(bool failed)
    {
        var folder = Path.Combine(Path.GetTempPath(), "deskbar-mirror-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            // A server name with a quote and a $ in it must come out as written, expanding nothing.
            var script = CommandRun.MirrorScript(new CommandToRun("gh run list", CommandShell.GitBash), "PC \"$x\" o'k", folder, Environment.ProcessId);
            File.WriteAllBytes(Path.Combine(folder, script.Name), CommandRun.BytesOf(script));
            File.WriteAllText(Path.Combine(folder, CommandRun.OutputFile), "first line\nსერვერი\n");
            File.WriteAllText(Path.Combine(folder, failed ? CommandRun.FailedFile : CommandRun.ExitFile), failed ? "the link dropped" : "3");
            var info = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                $"-NoLogo -NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(folder, script.Name)}\"")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
            };
            using var process = System.Diagnostics.Process.Start(info)!;
            process.StandardInput.WriteLine();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(30_000));
            Assert.Contains("$ gh run list", output);
            Assert.Contains("first line", output);
            Assert.Contains("სერვერი", output);
            Assert.Contains(failed ? "[did not finish on PC \"$x\" o'k: the link dropped]" : "[exit 3 on PC \"$x\" o'k;", output);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_mirror_stops_watching_once_its_Deskbar_is_gone()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deskbar-mirror-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            // A process id that has exited: a short-lived process of our own, waited for.
            using var gone = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c exit") { UseShellExecute = false, CreateNoWindow = true })!;
            gone.WaitForExit();
            var script = CommandRun.MirrorScript(new CommandToRun("gh run list", CommandShell.GitBash), "IT-PC094", folder, gone.Id);
            File.WriteAllBytes(Path.Combine(folder, script.Name), CommandRun.BytesOf(script));
            var info = new System.Diagnostics.ProcessStartInfo("powershell.exe",
                $"-NoLogo -NoProfile -ExecutionPolicy Bypass -File \"{Path.Combine(folder, script.Name)}\"")
            {
                RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false,
            };
            using var process = System.Diagnostics.Process.Start(info)!;
            process.StandardInput.WriteLine();
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(30_000));
            Assert.Contains("[Deskbar stopped watching this run on IT-PC094", output);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // Run over SSH (Deskbar task 3cd9ec44): the line the server's SSH shell runs holds no quote and no space inside a
    // word, and starts the wrapper even from a folder whose path has a space and a quote in it.
    [Fact]
    public void The_over_ssh_command_starts_the_wrapper_from_any_folder()
    {
        var folder = Path.Combine(Path.GetTempPath(), "deskbar ssh o'k " + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllText(Path.Combine(folder, CommandRun.WrapperFile), "Write-Output ('ran ' + $PID)");
            var line = CommandRun.OverSshCommand(folder).Replace(" -NoExit", "");
            Assert.DoesNotContain("\"", line);
            Assert.DoesNotContain("'", line);
            var words = line.Split(' ');
            var info = new System.Diagnostics.ProcessStartInfo(words[0]) { RedirectStandardOutput = true, UseShellExecute = false };
            words.Skip(1).ToList().ForEach(info.ArgumentList.Add);
            using var process = System.Diagnostics.Process.Start(info)!;
            var output = process.StandardOutput.ReadToEnd();
            Assert.True(process.WaitForExit(30_000));
            Assert.StartsWith("ran ", output.Trim());
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void The_wrapper_says_it_started_and_by_which_process() =>
        Assert.Contains("started.txt' -Value $PID",
            CommandRun.Files(new CommandToRun("gh run list", CommandShell.GitBash), @"E:\repo", @"C:\t\r", WithBash).Single(f => f.Name == CommandRun.WrapperFile).Text);

    [Fact]
    public void The_reply_is_the_output_alone_in_a_code_block()
    {
        Assert.Equal("```text\nAdmin 4\nViewer 52\n```", CommandRun.Reply("\r\nAdmin 4\r\nViewer 52\r\n\r\n", 0));
        Assert.Equal("```text\nnot found\n[exit 2]\n```", CommandRun.Reply("not found\n", 2));
        Assert.Equal("```text\n(no output)\n```", CommandRun.Reply("", 0));
    }

    [Fact]
    public void Backticks_in_the_output_get_a_longer_fence() =>
        Assert.Equal("````text\nsee ```code```\n````", CommandRun.Reply("see ```code```", 0));

    [Fact]
    public void Escape_codes_and_rewritten_progress_lines_are_cleaned()
    {
        Assert.Equal("green done", CommandRun.Clean("\u001b[32mgreen\u001b[0m done"));
        Assert.Equal("100%", CommandRun.Clean("10%\r50%\r100%\r\n"));
        Assert.Equal("title gone", CommandRun.Clean("\u001b]0;a title\u0007title gone"));
    }

    [Fact]
    public void Long_output_keeps_its_end_and_says_how_much_was_left_out()
    {
        var lines = Enumerable.Range(1, CommandRun.MostLines + 5).Select(i => $"line {i}");
        var clean = CommandRun.Clean(string.Join("\n", lines)).Split('\n');
        Assert.Equal("… 5 earlier lines left out", clean[0]);
        Assert.Equal($"line {CommandRun.MostLines + 5}", clean[^1]);
        Assert.Equal(CommandRun.MostLines + 1, clean.Length);
    }

    [Fact]
    public void An_exit_file_without_a_number_reads_as_a_failure()
    {
        Assert.Equal(0, CommandRun.ExitCodeOf("0\r\n"));
        Assert.Equal(1, CommandRun.ExitCodeOf(""));
    }

    [Fact]
    public void The_reply_is_no_command_itself()
    {
        var reply = CommandRun.Reply("rm -rf build", 0).Split('\n');
        Assert.True(CommandRun.OfFence(reply[0], reply[1..^1]).HasNoValue);
    }

    [Fact]
    public void Curly_quotes_in_the_command_or_the_folder_are_doubled_in_the_wrapper()
    {
        var wrapper = CommandRun.Files(new CommandToRun("git commit -m \"Don\u2019t\"", CommandShell.GitBash), "E:\\Petre\u2019s", @"C:\t\r", WithBash)
            .Single(f => f.Name == CommandRun.WrapperFile).Text;
        Assert.Contains("Write-Host '$ git commit -m \"Don\u2019\u2019t\"'", wrapper);
        Assert.Contains("Set-Location -LiteralPath 'E:\\Petre\u2019\u2019s'", wrapper);
    }

    // Deskbar-reports #82: a fence that says `private` after its shell word runs as any other, but sends back only the
    // exit code, so a command that makes a secret does not put it into the task's comments and GitHub issue.
    [Theory]
    [InlineData("```pwsh private", CommandShell.PowerShell)]
    [InlineData("```bash PRIVATE", CommandShell.GitBash)]
    [InlineData("  ```cmd   private  ", CommandShell.Cmd)]
    [InlineData("```pwsh title=x private", CommandShell.PowerShell)]
    public void A_fence_that_says_private_is_a_private_run(string opening, CommandShell shell) =>
        Assert.Equal(new CommandToRun("New-Key", shell, Private: true), CommandRun.OfFence(opening, ["New-Key"]).Value);

    [Theory]
    [InlineData("```pwsh")]
    [InlineData("```pwsh privately")]
    public void A_fence_without_the_word_is_not_private(string opening) =>
        Assert.False(CommandRun.OfFence(opening, ["Get-Date"]).Value.Private);

    [Fact]
    public void The_word_private_alone_is_no_shell() =>
        Assert.True(CommandRun.OfFence("```private", ["New-Key"]).HasNoValue);

    [Fact]
    public void A_private_run_writes_no_output_file_but_still_shows_the_output_and_keeps_the_exit_code()
    {
        var wrapper = CommandRun.Files(new CommandToRun("New-Key", CommandShell.PowerShell, Private: true), @"E:\repo", @"C:\t\r", WithBash)
            .Single(f => f.Name == CommandRun.WrapperFile).Text;
        Assert.DoesNotContain("output.txt", wrapper);
        Assert.Contains("$file = $null", wrapper);
        Assert.Contains("[Console]::Write($piece)", wrapper);
        Assert.Contains("Set-Content -LiteralPath 'C:\\t\\r\\exit.txt' -Value $code", wrapper);
        Assert.Contains("only the exit code", wrapper);
    }

    [Fact]
    public void A_private_run_replies_with_its_exit_code_and_nothing_of_its_output()
    {
        var run = new CommandToRun("New-Key", CommandShell.PowerShell, Private: true);
        Assert.DoesNotContain("s3cret", CommandRun.ReplyOf(run, "key: s3cret", 0));
        Assert.Contains("exit 0", CommandRun.ReplyOf(run, "key: s3cret", 0));
        Assert.Contains("exit 3", CommandRun.ReplyOf(run, "key: s3cret", 3));
        // No fence: the reply can never get a Run button of its own.
        Assert.DoesNotContain("```", CommandRun.ReplyOf(run, "", 0));
        Assert.Equal(CommandRun.Reply("Admin 4", 0), CommandRun.ReplyOf(run with { Private = false }, "Admin 4", 0));
    }

    // The flag crosses the link to a hosted session's server, and a RunCommand from an older client, which has no
    // "private" in it, still reads (as not private) instead of dropping the link as an unreadable message.
    [Fact]
    public void A_run_command_carries_private_and_an_older_one_without_it_still_reads()
    {
        var sent = new Deskbar.Core.Remote.RunCommand(Guid.NewGuid(), Guid.NewGuid(), "s", "PowerShell", "New-Key", Private: true);
        Assert.Equal(sent, Deskbar.Core.Remote.LinkJson.Read(Deskbar.Core.Remote.LinkJson.Write(sent)).Value);
        var older = Deskbar.Core.Remote.LinkJson.Write(sent with { Private = false }).Replace(",\"private\":false", "");
        Assert.DoesNotContain("private", older);
        Assert.False(((Deskbar.Core.Remote.RunCommand)Deskbar.Core.Remote.LinkJson.Read(older).Value).Private);
    }
}
