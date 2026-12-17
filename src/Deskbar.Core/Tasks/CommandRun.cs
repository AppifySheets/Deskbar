using System.Text;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;

namespace Deskbar.Core.Tasks;

// THE RUN BUTTON BESIDE A COMMAND A SESSION ASKS YOU TO RUN (Deskbar task 5b367f87). Petre, a screenshot of a question card
// that said "In the Claude terminal, type: ! cd ... && dotnet script roles.csx ...": "with commands proposed to be executed,
// add the execute right next to them, which should open it in a new pwsh or cmd or bash, or whatever, and let me see the
// output too". He then picked, from a mockup: the button on fenced blocks and "! " lines (backticked text gets it on its
// right-click only, since most backticks are file names); "! " lines in Git Bash, a fenced block by its language word; and
// the output goes back to the session by itself when the run ends ("run it and return the output"), as it is, with nothing
// to edit or press ("i don't want to edit the output", "let the output stand on its own").
//
// This file is the pure half: which commands get the button, which shell runs each, the scripts a run writes, the terminal
// it opens, and the reply the output becomes. The App's ClaudeTaskActions.RunCommand writes the files, opens the window on
// the task's workspace and watches for the end; MarkdownBlocks draws the button.
//
// HOW ONE RUN GOES. Every run, whatever its shell, is driven by one small PowerShell script (Wrapper) in a folder of its
// own under %TEMP%\Deskbar\runs. It echoes the folder and the command, starts the command's own script in its shell with
// its output on a pipe, and copies whatever comes down the pipe, as it comes, to the window AND to output.txt, then writes
// the exit code to exit.txt. The window is started with -NoExit, so it stays open on the output at a prompt. Deskbar sees
// exit.txt appear, reads output.txt, and posts it as the user's comment on the task, which reaches the session as any
// reply does.
//   Why one PowerShell wrapper for all three shells: cmd has no tee, and bash's tee would give three ways of catching the
//   exit code. A pipe means the command sees no terminal (no colours, no pager, no progress bars), which is what a capture
//   wants anyway; the escape codes that come through regardless are taken out of the reply (Clean).
//   Why characters and not lines (Deskbar task 0debea79): the run is also how a session hands the user a command only
//   they may run, iam.ge's update-database.cmd above all, which asks "Apply the pending migrations to this database
//   [Y,N]?" with choice.exe and waits for a key. That prompt ends in no newline. The first wrapper piped the output
//   through PowerShell's pipeline (`| Tee-Object`), which hands on whole lines only, so the prompt sat unseen until the
//   key was pressed and the window looked hung (measured: a prompt printed before a 3 second wait showed only after it).
//   The wrapper now reads the pipe with Process.StandardOutput.Read, which returns as soon as any characters arrive, and
//   writes them out at once. The command's stdin stays the console, so the key reaches it. stdout and stderr share one
//   pipe, joined by the `2>&1` of the cmd.exe that starts the script, so an error keeps its place among the results.
//
// A PRIVATE RUN (Deskbar-reports #82). A command that makes a secret (an encryption key, a password) printed it, and the
// reply put it into the task's comments and from there into the task's GitHub issue: an ID papers key had to be rotated
// after a Run on 2026-12-13. So a fence may carry the word `private` after its shell word (```pwsh private). Such a run
// shows its output in the window as any run does, but writes no output.txt (the secret never touches the disk), and its
// reply is the exit code alone (PrivateReply). A session that needs a value from it has to ask for it some other way, or
// have the command put the value where it belongs (a secret store, a file the session never reads back).
public enum CommandShell
{
    /// <summary>Git for Windows' bash: what Claude Code runs its own "!" commands in.</summary>
    GitBash,

    /// <summary>PowerShell 7 (pwsh.exe), or Windows PowerShell where 7 is not installed.</summary>
    PowerShell,

    /// <summary>cmd.exe.</summary>
    Cmd,
}

/// <summary>
/// A command to run and the shell to run it in, as the text it was written in says. <paramref name="Private"/>: the fence
/// said `private` (Deskbar-reports #82), so only the exit code goes back to the session, never the output.
/// <paramref name="OverSsh"/>: asked from the Run button's right-click on a hosted session's command (Deskbar task
/// 3cd9ec44): the command runs on the server in a terminal here that logs in over SSH, so it can be typed into.
/// <paramref name="InPage"/>: asked from the "Run here" button beside Run (Deskbar task 385a564c): the command runs with no
/// window, headless as a hosted session's run does, and its output shows as it comes on the task's own page
/// (PageRuns in the App), above the comment box, instead of in a terminal.
/// </summary>
public sealed record CommandToRun(string Command, CommandShell Shell, bool Private = false, bool OverSsh = false, bool InPage = false);

/// <summary>
/// The programs a run needs on this machine: the PowerShell that drives every run (pwsh.exe or powershell.exe), and Git
/// Bash's bash.exe when it is installed. Whether Windows Terminal is installed is ClaudeTaskActions' own question.
/// </summary>
public sealed record RunTools(string PowerShell, Maybe<string> GitBash);

/// <summary>
/// Where a run on a paired server shows as it goes (Deskbar task 3cd9ec44): each piece of output as it arrives, then the
/// exit code or why it did not finish, exactly one of the two. RemoteRunSender calls it; ClaudeTaskActions' mirror writes
/// the files the mirror window reads (CommandRun.MirrorScript). <see cref="None"/> shows nothing.
/// </summary>
/// <paramref name="Attend"/>, for a run over SSH: the command line the server's SSH shell runs to start it, once the
/// server has written its scripts; the caller opens the terminal that logs in and runs it.
/// <paramref name="Stoppable"/> (Deskbar-reports #129): called once, as the run is sent, with what stops it, when the
/// server can stop a run (LinkFeatures.RunStop). The stop answers whether it stopped the run: false when the run had
/// ended already, whose end then shows as it comes. The task's page (ClaudeTaskActions.RunInPage) hands it to the run's Stop
/// button; never called for a server that cannot, so no Stop shows that would leave the command running there.
public sealed record RunMirror(Action<string> Output, Action<int> Ended, Action<string> Failed, Action<string>? Attend = null,
    Action<Func<bool>>? Stoppable = null)
{
    public static readonly RunMirror None = new(_ => { }, _ => { }, _ => { });
}

/// <summary>The files one run writes into its own folder before the window opens: name and text.</summary>
public sealed record RunFile(string Name, string Text, bool ByteOrderMark);

public static class CommandRun
{
    /// <summary>The file the wrapper writes the command's output to (as the window shows it).</summary>
    public const string OutputFile = "output.txt";

    /// <summary>The file the wrapper writes the exit code to once the command has ended: the run's end, to Deskbar.</summary>
    public const string ExitFile = "exit.txt";

    /// <summary>
    /// The file the wrapper writes as it starts: how the server knows a run over SSH was started at all (Deskbar task
    /// 3cd9ec44), since nothing else would tell it the terminal never logged in.
    /// </summary>
    public const string StartedFile = "started.txt";

    /// <summary>The PowerShell script that drives the run (Wrapper).</summary>
    public const string WrapperFile = "run.ps1";

    /// <summary>The most of the output a reply carries: the end of it, where the result and the errors are.</summary>
    public const int MostLines = 300;

    /// <summary>The most characters a reply carries, for output of a few very long lines.</summary>
    public const int MostCharacters = 30_000;

    // A fence's language word names the shell (choice 2, A). Any other word (json, csharp, xml, text...) is not a command:
    // no button. Nor is a fence with NO word (Deskbar-reports #57 and #73). It used to be read as bash, the shell a
    // session's commands are written for, with a guess at prose by its first word (commit 62f1cdac) to keep letters and
    // drafts out. The guess kept missing: a drafted support message ran as bash ("Thank: command not found"), and a text
    // sketch of a page layout ran and failed on its Georgian. A bare fence is how a session hands over anything to read or
    // paste, so the button is now only where the session named a shell. Sessions are told to write the word for a command
    // they mean the user to run (ClaudeSkill, SessionBriefing), and a bare block still copies on a click.
    static readonly IReadOnlyDictionary<string, CommandShell> FenceShells = new Dictionary<string, CommandShell>(StringComparer.OrdinalIgnoreCase)
    {
        ["bash"] = CommandShell.GitBash,
        ["sh"] = CommandShell.GitBash,
        ["shell"] = CommandShell.GitBash,
        ["console"] = CommandShell.GitBash,
        ["zsh"] = CommandShell.GitBash,
        ["pwsh"] = CommandShell.PowerShell,
        ["powershell"] = CommandShell.PowerShell,
        ["ps1"] = CommandShell.PowerShell,
        ["ps"] = CommandShell.PowerShell,
        ["cmd"] = CommandShell.Cmd,
        ["bat"] = CommandShell.Cmd,
        ["batch"] = CommandShell.Cmd,
    };

    /// <summary>The word after a fence's shell word that makes its run private: ```pwsh private (Deskbar-reports #82).</summary>
    public const string PrivateWord = "private";

    /// <summary>
    /// The command a fenced block holds, from its opening line (```bash, or ```bash private for a run whose output must not
    /// go back) and its lines: None when the language word is not a shell's (```json) or missing (```), or when the block
    /// holds nothing but blank lines.
    /// </summary>
    public static Maybe<CommandToRun> OfFence(string openingLine, IReadOnlyList<string> lines)
    {
        var words = openingLine.Trim().TrimStart('`').Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var word = words.FirstOrDefault() ?? "";
        // Any later word may say private (```pwsh title=x private would still be private): a missed `private` leaks a
        // secret, a stray one only holds output back, so the reading leans towards private.
        var isPrivate = words.Skip(1).Any(w => w.Equals(PrivateWord, StringComparison.OrdinalIgnoreCase));
        var command = string.Join("\n", lines).Trim('\n');
        return FenceShells.TryGetValue(word, out var shell) && command.Trim().Length > 0
            ? new CommandToRun(command, shell, isPrivate)
            : Maybe<CommandToRun>.None;
    }

    /// <summary>
    /// The command of a line written for Claude Code's prompt, "! cd x &amp;&amp; dotnet test": what follows the "! ",
    /// run in Git Bash as Claude Code would. None for any other line, and for a "!" alone or followed by nothing.
    /// </summary>
    public static Maybe<CommandToRun> OfBangLine(string line)
    {
        var trimmed = line.Trim();
        return trimmed.StartsWith("! ", StringComparison.Ordinal) && trimmed[2..].Trim() is { Length: > 0 } command
            ? new CommandToRun(command, CommandShell.GitBash)
            : Maybe<CommandToRun>.None;
    }

    /// <summary>
    /// What backticked text runs as from its right-click (choice 1, A): a "! " span as its "! " line would, anything else
    /// in Git Bash, the shell a session's commands are written for.
    /// </summary>
    public static CommandToRun OfCode(string code) =>
        OfBangLine(code).GetValueOrDefault(new CommandToRun(code.Trim(), CommandShell.GitBash));

    /// <summary>The shell a run gets on this machine: Git Bash's work goes to PowerShell where Git Bash is not installed.</summary>
    public static CommandShell ShellOn(CommandShell wanted, RunTools tools) =>
        wanted == CommandShell.GitBash && tools.GitBash.HasNoValue ? CommandShell.PowerShell : wanted;

    /// <summary>The shell's name, as the button's hover text says it.</summary>
    public static string NameOf(CommandShell shell) => shell switch
    {
        CommandShell.GitBash => "Git Bash",
        CommandShell.PowerShell => "PowerShell",
        _ => "cmd",
    };

    /// <summary>
    /// The window's title: "Run: " and the command's first line, cut at 60 characters. No semicolon: Windows Terminal
    /// reads one in any argument as the start of a second command.
    /// </summary>
    public static string Title(string command)
    {
        var first = command.Split('\n')[0].Trim().Replace(';', ',');
        return "Run: " + (first.Length > 60 ? first[..59] + "…" : first);
    }

    /// <summary>
    /// The files a run writes into <paramref name="runFolder"/>: the command's own script in its shell's form, and the
    /// PowerShell wrapper that runs it in <paramref name="folder"/>, shows and saves its output, and writes its exit code.
    /// </summary>
    /// <param name="headless">
    /// The run has no window anyone can type into (Run here, a hosted session's run; Deskbar-reports #129): its PowerShell
    /// is started -NonInteractive, so a prompt fails at once with "NonInteractive mode" instead of waiting for good.
    /// </param>
    public static IReadOnlyList<RunFile> Files(CommandToRun run, string folder, string runFolder, RunTools tools, bool headless = false)
    {
        var shell = ShellOn(run.Shell, tools);
        // `start` is the program the wrapper starts and its arguments: bash.exe itself, or a cmd.exe (Started) that runs
        // PowerShell or the batch file with stderr joined to stdout.
        var (script, start) = shell switch
        {
            // Git Bash reads its script by a forward-slash path; LF line ends, or bash reads each \r as part of a word.
            // stderr joins stdout inside bash (exec 2>&1), so the two keep their order: joined later, in PowerShell, an
            // error printed after a result came out ahead of it (the probe).
            CommandShell.GitBash => (new RunFile("command.sh", "exec 2>&1\n" + run.Command.Replace("\r\n", "\n") + "\n", ByteOrderMark: false),
                // bash.exe is started directly, with no cmd.exe between (review of task 0debea79): the script joins
                // stderr itself, and cmd.exe cannot start in a folder on a share (\\server\x), where it falls back to
                // C:\Windows and bash would run there. Nor does a %NAME% in a path get expanded on the way.
                (tools.GitBash.GetValueOrDefault("bash.exe"), CmdQuoted(Path.Combine(runFolder, "command.sh").Replace('\\', '/')))),
            // Its own PowerShell, not the wrapper's scope: an `exit` in the command ends the command, not the window, and
            // its exit code is the process's, as the wrapper reads it for every shell alike.
            CommandShell.PowerShell => (new RunFile("command.ps1", WindowsLines(run.Command), ByteOrderMark: true),
                // In a folder on a share, cmd.exe starts in C:\Windows (it cannot sit in a \\server\x folder), so
                // PowerShell 7 is told the folder itself (-WorkingDirectory; Windows PowerShell has no such switch, and a
                // batch file on a share was never run in its folder either). A trailing \ would escape the closing quote.
                // HEADLESS, -NonInteractive (Deskbar-reports #129, measured on Windows PowerShell 5.1 started as
                // HostedCommandRuns starts a run): a plain Read-Host read the closed stdin and went on with "", but
                // Read-Host -AsSecureString reads the hidden console itself and waited for good, so the run never ended.
                // -NonInteractive makes it throw at once, and the error is in the output the session reads. A cmd
                // block's `set /p` and `pause`, and bash's `read`, read the closed stdin and go on, so they need nothing.
                // Get-Credential in Windows PowerShell opens a dialog nobody sees even so: that is what Stop is for.
                ("cmd.exe", Started($"{CmdQuoted(tools.PowerShell)} -NoLogo -NoProfile{(headless ? " -NonInteractive" : "")} -ExecutionPolicy Bypass"
                    + (IsShare(folder) && Path.GetFileName(tools.PowerShell).Equals("pwsh.exe", StringComparison.OrdinalIgnoreCase)
                        ? $" -WorkingDirectory {CmdQuoted(folder.EndsWith('\\') ? folder + "." : folder)}"
                        : "")
                    + $" -File {CmdQuoted(Path.Combine(runFolder, "command.ps1"))}"))),
            // A batch file, not a prompt: a `for %f in ...` written for the prompt needs %%f here. Doubling every % would
            // break %PATH% and the like, which are far more common, so a cmd block runs as written. The wrapper's own
            // cmd.exe runs it, so its exit code is the batch file's.
            // UTF-8 from the first line on, so a non-Latin path or message comes through as written; echo off, since the
            // wrapper has shown the command already and cmd would print each line again after its prompt.
            _ => (new RunFile("command.cmd", "@chcp 65001 >nul\r\n@echo off\r\n" + WindowsLines(run.Command), ByteOrderMark: false),
                ("cmd.exe", Started(CmdQuoted(Path.Combine(runFolder, "command.cmd"))))),
        };
        var (program, arguments) = start;
        return [script, new RunFile(WrapperFile, Wrapper(run.Command, shell, folder, runFolder, program, arguments, run.Private), ByteOrderMark: true)];
    }

    // The arguments of the cmd.exe the wrapper starts for a command line `start`: /d leaves out cmd's AutoRun, /s takes
    // the outer quotes off as they are, so the quoted paths inside stay quoted, and `2>&1` puts stderr on the one pipe.
    // cmd.exe's exit code is the command line's, so it is the script's.
    internal static string Started(string start) => $"/d /s /c \"{start} 2>&1\"";

    // A path on a command line: in double quotes, which a Windows path cannot hold. On cmd.exe's line a %NAME% in it would
    // still be expanded; only the run folder (under %TEMP%) and the tools' paths go there, which hold none.
    static string CmdQuoted(string path) => $"\"{path}\"";

    // A folder on a share (\\server\x, \\wsl.localhost\...), where cmd.exe cannot start.
    static bool IsShare(string folder) => folder.StartsWith(@"\\", StringComparison.Ordinal);

    // The wrapper (see the header). The command is shown as it was written, each line after a "$ ", so the window says
    // what ran. Write-Host, not output: only the command's own output goes into output.txt.
    //   The copy loop: the program is started with only its stdout redirected (stdin and the console stay the window's,
    //   so a prompt's key reaches the command and a Ctrl+C reaches it too). Read returns what has arrived, a prompt with
    //   no newline included, and 0 once the pipe closes; each piece goes to the window and to output.txt, flushed at once.
    //   output.txt is UTF-8 with no mark (TextOf in ClaudeTaskActions reads either).
    //   Ctrl+C: once the command has started, the wrapper ignores Ctrl+C (SetConsoleCtrlHandler(NULL, TRUE), which the
    //   command does not inherit, since it was started before), so the key stops the command and NOT the copy. Without
    //   it, the wrapper stopped at once and wrote "exit 1" while cmd.exe still sat on "Terminate batch job (Y/N)?",
    //   unseen, on a pipe nobody read; an N would then carry on with no one watching (review, measured). Now that
    //   question shows, the answer reaches cmd.exe, and the run ends when the command does, with its own exit code.
    //   Ctrl+C is given back in the finally, so the window's prompt after the run (-NoExit) can stop what is typed there.
    //   The exit code is written in the finally too: the command's own when it has exited, else 1, as ExitCodeOf reads
    //   a run that could not say.
    //   A private run (Deskbar-reports #82) opens no output.txt: $file stays $null and each piece goes to the window only.
    static string Wrapper(string command, CommandShell shell, string folder, string runFolder, string program, string arguments, bool isPrivate)
    {
        var echo = command.Replace("\r\n", "\n").Split('\n').Select(line => $"Write-Host {Literal("$ " + line)} -ForegroundColor Green");
        return string.Join("\r\n", new[]
        {
            "# Written by Deskbar for the Run button beside a command in a task (Deskbar task 5b367f87).",
            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8",
            "$OutputEncoding = [System.Text.Encoding]::UTF8",
            $"$Host.UI.RawUI.WindowTitle = {Literal(Title(command))}",
            $"Set-Location -LiteralPath {Literal(folder)}",
            // That the run started, and by which process (StartedFile): a run over SSH on a server is given up when this
            // never comes, and ended when that process has gone with no exit.txt (its terminal closed mid-run).
            $"Set-Content -LiteralPath {Literal(Path.Combine(runFolder, StartedFile))} -Value $PID",
            $"Write-Host {Literal($"{folder}  ({NameOf(shell)})")} -ForegroundColor DarkGray",
        }.Concat(echo).Concat(new[]
        {
            "$code = 1",
            "$process = $null",
            $"$info = [System.Diagnostics.ProcessStartInfo]::new({Literal(program)}, {Literal(arguments)})",
            "$info.UseShellExecute = $false",
            "$info.RedirectStandardOutput = $true",
            "$info.StandardOutputEncoding = [System.Text.UTF8Encoding]::new($false)",
            $"$info.WorkingDirectory = {Literal(folder)}",
            isPrivate
                ? "$file = $null"
                : $"$file = [System.IO.StreamWriter]::new({Literal(Path.Combine(runFolder, OutputFile))}, $false, [System.Text.UTF8Encoding]::new($false))",
            "Add-Type -Namespace DeskbarRun -Name Console -MemberDefinition '[DllImport(\"kernel32.dll\")] public static extern bool SetConsoleCtrlHandler(System.IntPtr handler, bool add);'",
            "try {",
            "    $process = [System.Diagnostics.Process]::Start($info)",
            "    [void][DeskbarRun.Console]::SetConsoleCtrlHandler([IntPtr]::Zero, $true)",
            "    $buffer = [char[]]::new(4096)",
            "    while (($count = $process.StandardOutput.Read($buffer, 0, $buffer.Length)) -gt 0) {",
            "        $piece = [string]::new($buffer, 0, $count)",
            "        [Console]::Write($piece)",
            "        if ($null -ne $file) { $file.Write($piece); $file.Flush() }",
            "    }",
            "    $process.WaitForExit()",
            "} finally {",
            "    [void][DeskbarRun.Console]::SetConsoleCtrlHandler([IntPtr]::Zero, $false)",
            "    if ($null -ne $file) { $file.Dispose() }",
            "    if ($null -ne $process -and $process.HasExited) { $code = $process.ExitCode }",
            $"    Set-Content -LiteralPath {Literal(Path.Combine(runFolder, ExitFile))} -Value $code",
            "}",
            "Write-Host ''",
            isPrivate
                ? "Write-Host \"[exit $code; private: Deskbar sends the session only the exit code, not this output]\" -ForegroundColor DarkGray"
                : "Write-Host \"[exit $code; Deskbar sends this output to the session]\" -ForegroundColor DarkGray",
        })) + "\r\n";
    }

    /// <summary>
    /// The terminal the run opens in when Windows Terminal is installed: a new window, in the folder, on the wrapper, kept
    /// open on the output (-NoExit). What ClaudeTaskActions places on the task's workspace as it places a session's window.
    /// </summary>
    public static ProgramLaunch Window(string folder, string runFolder, string command, RunTools tools) =>
        new("wt.exe", ["-w", "new", "--title", Title(command), "-d", folder, tools.PowerShell, .. WrapperArguments(runFolder)], folder);

    /// <summary>The same in a console window of its own, for a machine without Windows Terminal (task abfe1db8).</summary>
    public static ConsoleLaunch Console(string folder, string runFolder, string command, RunTools tools) =>
        new(tools.PowerShell, WrapperArguments(runFolder), folder, Title(command));

    static IReadOnlyList<string> WrapperArguments(string runFolder) =>
        ["-NoLogo", "-NoProfile", "-NoExit", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(runFolder, WrapperFile)];

    // --- the mirror of a run on a paired server ----------------------------------------------------------------------

    // A RUN ON THE SERVER, SHOWN LIVE HERE (Deskbar task 3cd9ec44). Petre, on a question whose Run went to the server a
    // hosted session runs on: "can i see this in a terminal window when running on a remote pc?", then picked "Both:
    // mirror, SSH on right-click". This is the mirror half. The command still runs headless on the server
    // (Remote.RemoteRuns' HostedCommandRuns), and its output already comes over the link in pieces as it is written. The
    // client (RemoteRunSender) hands each piece to a RunMirror as it arrives; ClaudeTaskActions' mirror appends it to
    // output.txt in a folder of its own here and opens a terminal on the task's workspace running MirrorScript, which
    // prints output.txt as it grows. The end is exit.txt (the exit code) or failed.txt (why the run did not finish), each
    // written only after the last piece, so the script reads the file once more after seeing either and has it all.
    //   Read-only on purpose: the window cannot type into the command, which reads end of input on the server (a prompt
    //   for a key gets none, as before). Typing into it is the SSH half's job (Run over SSH, on the button's right-click).
    //   A private run's output never leaves the server, so its window shows the command and the exit code alone.

    /// <summary>The file a mirror's end goes in when the run did not finish: why, as the task's note says it.</summary>
    public const string FailedFile = "failed.txt";

    /// <summary>The PowerShell script a mirror window runs (MirrorScript).</summary>
    public const string MirrorFile = "mirror.ps1";

    /// <summary>The mirror window's title: "Run on SERVER: " and the command's first line, as <see cref="Title"/> cuts it.</summary>
    public static string MirrorTitle(string command, string server) =>
        $"Run on {server.Replace(';', ',')}: " + Title(command)["Run: ".Length..];

    /// <summary>
    /// The script a mirror window runs: says where the command runs, shows it as the wrapper would, then prints
    /// <see cref="OutputFile"/> in <paramref name="mirrorFolder"/> as it grows until <see cref="ExitFile"/> or
    /// <see cref="FailedFile"/> appears, and ends on the exit code or the reason, waiting for Enter to close. It stops
    /// watching, and says so, once the Deskbar with process id <paramref name="watcher"/> is gone or the folder is: then no
    /// end will ever be written (review of task 3cd9ec44: Deskbar restarted mid-run left the window polling for good).
    /// </summary>
    public static RunFile MirrorScript(CommandToRun run, string server, string mirrorFolder, int watcher)
    {
        var echo = run.Command.Replace("\r\n", "\n").Split('\n').Select(line => $"Write-Host {Literal("$ " + line)} -ForegroundColor Green");
        var where = $"On {server}, in the session's folder there ({NameOf(run.Shell)}). This window shows its output as it comes; it cannot type into it.";
        return new RunFile(MirrorFile, string.Join("\r\n", new[]
        {
            "# Written by Deskbar: shows a command that runs on a paired server, live, as its output comes over the link (Deskbar task 3cd9ec44).",
            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8",
            $"$Host.UI.RawUI.WindowTitle = {Literal(MirrorTitle(run.Command, server))}",
            $"Write-Host {Literal(where)} -ForegroundColor DarkGray",
        }.Concat(run.Private
            ? [$"Write-Host {Literal($"Private: its output stays on {server} and is shown nowhere; only the exit code comes here.")} -ForegroundColor DarkGray"]
            : Array.Empty<string>()).Concat(echo).Concat(new[]
        {
            $"$out = {Literal(Path.Combine(mirrorFolder, OutputFile))}",
            $"$exit = {Literal(Path.Combine(mirrorFolder, ExitFile))}",
            $"$failed = {Literal(Path.Combine(mirrorFolder, FailedFile))}",
            // Bytes read so far and a decoder that keeps a character split between two reads; the file is opened afresh
            // each time, shared, since Deskbar keeps appending to it.
            "$read = 0L",
            "$decoder = [System.Text.UTF8Encoding]::new($false).GetDecoder()",
            "$bytes = [byte[]]::new(65536)",
            "$chars = [char[]]::new(65537)",
            "function Show-New {",
            "    if (-not (Test-Path -LiteralPath $out)) { return }",
            "    $stream = [System.IO.FileStream]::new($out, 'Open', 'Read', 'ReadWrite, Delete')",
            "    try {",
            "        [void]$stream.Seek($script:read, 'Begin')",
            "        while (($count = $stream.Read($bytes, 0, $bytes.Length)) -gt 0) {",
            "            $script:read += $count",
            "            $made = $decoder.GetChars($bytes, 0, $count, $chars, 0)",
            "            [Console]::Write([string]::new($chars, 0, $made))",
            "        }",
            "    } finally { $stream.Dispose() }",
            "}",
            // The end is looked for BEFORE the read: Deskbar writes it after the last piece, so the read that follows
            // seeing it gets everything.
            $"$folder = {Literal(mirrorFolder)}",
            "while ($true) {",
            "    $done = (Test-Path -LiteralPath $exit) -or (Test-Path -LiteralPath $failed)",
            "    Show-New",
            "    if ($done) { break }",
            $"    if (-not (Test-Path -LiteralPath $folder) -or -not (Get-Process -Id {watcher} -ErrorAction SilentlyContinue)) {{ break }}",
            "    Start-Sleep -Milliseconds 250",
            "}",
            "Write-Host ''",
            // UTF-8 named: Windows PowerShell reads a file with no mark as the ANSI code page, and a reason holds the
            // server's name and localised messages (review of task 3cd9ec44).
            "if (Test-Path -LiteralPath $exit) {",
            "    $code = \"$(Get-Content -LiteralPath $exit -Raw -Encoding UTF8)\".Trim()",
            run.Private
                ? $"    Write-Host \"[exit $code on {Escaped(server)}; private: Deskbar sends the session only the exit code]\" -ForegroundColor DarkGray"
                : $"    Write-Host \"[exit $code on {Escaped(server)}; Deskbar sends this output to the session]\" -ForegroundColor DarkGray",
            "} elseif (Test-Path -LiteralPath $failed) {",
            $"    Write-Host ({Literal($"[did not finish on {server}: ")} + \"$(Get-Content -LiteralPath $failed -Raw -Encoding UTF8)\".Trim() + ']') -ForegroundColor Red",
            "} else {",
            $"    Write-Host {Literal($"[Deskbar stopped watching this run on {server}, so the rest of its output does not show here]")} -ForegroundColor Yellow",
            "}",
            "[void](Read-Host 'Press Enter to close')",
        })) + "\r\n", ByteOrderMark: true);
    }

    /// <summary>The mirror's terminal when Windows Terminal is installed: a new window in <paramref name="folder"/> on the mirror script.</summary>
    public static ProgramLaunch MirrorWindow(string folder, string mirrorFolder, string title, RunTools tools) =>
        new("wt.exe", ["-w", "new", "--title", title, "-d", folder, tools.PowerShell, .. MirrorArguments(mirrorFolder)], folder);

    /// <summary>The same in a console window of its own, for a machine without Windows Terminal.</summary>
    public static ConsoleLaunch MirrorConsole(string folder, string mirrorFolder, string title, RunTools tools) =>
        new(tools.PowerShell, MirrorArguments(mirrorFolder), folder, title);

    /// <summary>
    /// The command line a server's SSH shell runs to start a run over SSH (Deskbar task 3cd9ec44): Windows PowerShell by its
    /// bare name, which System32 puts on every logon's PATH, on the wrapper, kept open at a prompt there afterwards
    /// (-NoExit) as a run here is. The wrapper is written for Windows PowerShell too, since a PC without PowerShell 7 runs
    /// it there anyway.
    /// </summary>
    // No quotes and no space inside any word, so it comes through every hand unchanged: wt.exe re-joins its arguments,
    // ssh joins its own with spaces into one line, and the server's shell (Windows PowerShell as measured, SshAttach, or
    // cmd) splits that again. A run folder under a profile with a space in its name would need quoting each of those reads
    // differently, so the wrapper's path goes inside -EncodedCommand (UTF-16LE in Base64), whose alphabet has neither.
    public static string OverSshCommand(string runFolder) =>
        "powershell.exe -NoLogo -NoProfile -NoExit -ExecutionPolicy Bypass -EncodedCommand "
        + Convert.ToBase64String(Encoding.Unicode.GetBytes($"& {Literal(Path.Combine(runFolder, WrapperFile))}"));

    // No -NoExit: the script waits for Enter itself, and a prompt left here would look like one on the server.
    static IReadOnlyList<string> MirrorArguments(string mirrorFolder) =>
        ["-NoLogo", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(mirrorFolder, MirrorFile)];

    // Text inside a PowerShell double-quoted string: ` " $ escaped with a backtick, so a server name expands nothing.
    static string Escaped(string text) => Regex.Replace(text, "[`\"$\u201C\u201D\u201E]", c => "`" + c.Value);

    /// <summary>
    /// The reply a run's output becomes, standing on its own (Petre: no words around it): the output in a code block, so
    /// its columns line up in the chat, with the exit code on its last line only when the command failed. Nothing printed
    /// is said so in the block, as the window says it.
    /// </summary>
    public static string Reply(string output, int exitCode)
    {
        var text = Clean(output);
        var body = (text.Length == 0 ? "(no output)" : text) + (exitCode == 0 ? "" : $"\n[exit {exitCode}]");
        // A fence longer than any run of backticks in the output, so no line of it can close the block.
        var longest = Regex.Matches(body, "`+").Select(m => m.Length).DefaultIfEmpty(0).Max();
        var fence = new string('`', Math.Max(3, longest + 1));
        // "text", so the block can never be read as a command: once a block with no word was one (OfFence), and the
        // reply, shown on the task, got a Run button of its own that ran the output as bash (code review).
        return $"{fence}text\n{body}\n{fence}";
    }

    /// <summary>
    /// The reply a private run becomes (Deskbar-reports #82): its exit code and that the output stayed in the window, with
    /// nothing of the output at all. Plain text, never a fenced block, so it cannot be taken for a command either.
    /// </summary>
    public static string PrivateReply(int exitCode) =>
        $"Ran privately, exit {exitCode}{(exitCode == 0 ? "" : " (failed)")}. The output stayed on the user's screen and was not sent.";

    /// <summary>The reply a run makes: <see cref="PrivateReply"/> for a private one, else <see cref="Reply"/> of its output.</summary>
    public static string ReplyOf(CommandToRun run, string output, int exitCode) =>
        run.Private ? PrivateReply(exitCode) : Reply(output, exitCode);

    // The escape sequences a program writes for colour, cursor moves and titles even into a pipe (gh, dotnet, npm do):
    // CSI (ESC [ ... letter) and OSC (ESC ] ... BEL or ESC \).
    static readonly Regex Escapes = new(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B[@-Z\\-_]", RegexOptions.Compiled);

    /// <summary>
    /// The output as text to read: escape sequences out, a line a progress bar rewrote with \r kept as it ended, blank
    /// lines at both ends trimmed, and only its end kept past <see cref="MostLines"/> or <see cref="MostCharacters"/>,
    /// with the number of lines left out said on the first line.
    /// </summary>
    public static string Clean(string output)
    {
        var lines = Escapes.Replace(output, "").Replace("\r\n", "\n").Split('\n')
            .Select(line => line.TrimEnd('\r').Split('\r')[^1].TrimEnd())
            .SkipWhile(line => line.Length == 0)
            .Reverse().SkipWhile(line => line.Length == 0).Reverse()
            .ToList();
        var kept = lines.Skip(Math.Max(0, lines.Count - MostLines)).ToList();
        while (kept.Count > 1 && kept.Sum(line => line.Length + 1) > MostCharacters) kept.RemoveAt(0);
        var left = lines.Count - kept.Count;
        return string.Join("\n", left > 0 ? kept.Prepend($"… {left} earlier line{(left == 1 ? "" : "s")} left out") : kept);
    }

    /// <summary>The exit code exit.txt holds; 1 when it holds no number (a run that could not even say).</summary>
    public static int ExitCodeOf(string text) => int.TryParse(text.Trim(), out var code) ? code : 1;

    // A PowerShell single-quoted string: nothing in it is expanded, and a quote is written twice. PowerShell takes the
    // curly single quotes (U+2018 to U+201B) for ' as well, so they are doubled too: a "Don’t" in a commit message would
    // otherwise end the string and break the wrapper, or let text after it run as PowerShell (code review).
    static string Literal(string text) =>
        "'" + Regex.Replace(text, "['\u2018\u2019\u201A\u201B]", quote => quote.Value + quote.Value) + "'";

    static string WindowsLines(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";

    /// <summary>The bytes a run file is written as: UTF-8, with the mark Windows PowerShell needs to read it as UTF-8.</summary>
    public static byte[] BytesOf(RunFile file) =>
        (file.ByteOrderMark ? Encoding.UTF8.GetPreamble() : []).Concat(new UTF8Encoding(false).GetBytes(file.Text)).ToArray();
}
