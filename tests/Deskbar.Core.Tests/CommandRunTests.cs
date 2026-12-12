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
    [InlineData("```", CommandShell.GitBash)]
    [InlineData("```bash", CommandShell.GitBash)]
    [InlineData("```sh", CommandShell.GitBash)]
    [InlineData("```pwsh", CommandShell.PowerShell)]
    [InlineData("```PowerShell", CommandShell.PowerShell)]
    [InlineData("```cmd", CommandShell.Cmd)]
    [InlineData("  ```bat", CommandShell.Cmd)]
    public void A_fence_in_a_shell_s_language_or_none_is_a_command(string opening, CommandShell shell)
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

    // Deskbar task 27797551: a bare fence holding a message to paste elsewhere got a Run button. Its first word tells.
    [Theory]
    [InlineData("Thank you, that helps. A few follow-ups:")]
    [InlineData("Thanks,")]
    [InlineData("Hi team")]
    [InlineData("1. Please confirm the address")]
    [InlineData("2) Second point")]
    [InlineData("1.\tPlease confirm")]
    [InlineData("გამარჯობა, რამდენიმე კითხვა")]
    [InlineData("I confirm the address")]
    [InlineData("A few follow-ups:")]
    [InlineData("Here's the reply")]
    [InlineData("Don’t forget")]
    [InlineData("OK, done")]
    [InlineData("Hello... again")]
    [InlineData("- Please confirm")]
    [InlineData("**Update** below")]
    public void A_bare_fence_that_opens_as_prose_is_not_a_command(string first) =>
        Assert.True(CommandRun.OfFence("```", ["", first, "", "git status"]).HasNoValue);

    [Theory]
    [InlineData("git status")]
    [InlineData("Get-ChildItem -Recurse")]
    [InlineData("# Build first")]
    [InlineData("C:\\tools\\x.exe --help")]
    [InlineData("$env:X = 1")]
    [InlineData("./build.sh")]
    [InlineData("MSBuild Deskbar.sln")]
    [InlineData("FOO=1 npm test")]
    [InlineData("~/bin/x")]
    [InlineData("\"C:\\Program Files\\x.exe\" /q")]
    public void A_bare_fence_that_opens_as_a_command_still_is(string first) =>
        Assert.True(CommandRun.OfFence("```", [first]).HasValue);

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
}
