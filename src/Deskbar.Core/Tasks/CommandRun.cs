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
// own under %TEMP%\Deskbar\runs. It echoes the folder and the command, runs the command's own script in its shell with
// the output piped through Tee-Object, so it shows in the window AND lands in output.txt, then writes the exit code to
// exit.txt. The window is started with -NoExit, so it stays open on the output at a prompt. Deskbar sees exit.txt appear,
// reads output.txt, and posts it as the user's comment on the task, which reaches the session as any reply does.
//   Why one PowerShell wrapper for all three shells: cmd has no tee, and bash's tee would give three ways of catching the
//   exit code. A pipe means the command sees no terminal (no colours, no pager, no progress bars), which is what a capture
//   wants anyway; the escape codes that come through regardless are taken out of the reply (Clean).
public enum CommandShell
{
    /// <summary>Git for Windows' bash: what Claude Code runs its own "!" commands in.</summary>
    GitBash,

    /// <summary>PowerShell 7 (pwsh.exe), or Windows PowerShell where 7 is not installed.</summary>
    PowerShell,

    /// <summary>cmd.exe.</summary>
    Cmd,
}

/// <summary>A command to run and the shell to run it in, as the text it was written in says.</summary>
public sealed record CommandToRun(string Command, CommandShell Shell);

/// <summary>
/// The programs a run needs on this machine: the PowerShell that drives every run (pwsh.exe or powershell.exe), and Git
/// Bash's bash.exe when it is installed. Whether Windows Terminal is installed is ClaudeTaskActions' own question.
/// </summary>
public sealed record RunTools(string PowerShell, Maybe<string> GitBash);

/// <summary>The files one run writes into its own folder before the window opens: name and text.</summary>
public sealed record RunFile(string Name, string Text, bool ByteOrderMark);

public static class CommandRun
{
    /// <summary>The file the wrapper writes the command's output to (as the window shows it).</summary>
    public const string OutputFile = "output.txt";

    /// <summary>The file the wrapper writes the exit code to once the command has ended: the run's end, to Deskbar.</summary>
    public const string ExitFile = "exit.txt";

    /// <summary>The PowerShell script that drives the run (Wrapper).</summary>
    public const string WrapperFile = "run.ps1";

    /// <summary>The most of the output a reply carries: the end of it, where the result and the errors are.</summary>
    public const int MostLines = 300;

    /// <summary>The most characters a reply carries, for output of a few very long lines.</summary>
    public const int MostCharacters = 30_000;

    // A fence's language word names the shell (choice 2, A). No word at all is a command too, read as bash, the shell a
    // session's commands are written for, unless its first word reads as prose (OpensAsProse). Any other word (json,
    // csharp, xml, text...) is not a command: no button.
    static readonly IReadOnlyDictionary<string, CommandShell> FenceShells = new Dictionary<string, CommandShell>(StringComparer.OrdinalIgnoreCase)
    {
        [""] = CommandShell.GitBash,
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

    /// <summary>
    /// The command a fenced block holds, from its opening line (```bash) and its lines: None when the language word is
    /// not a shell's (```json), or when the block holds nothing but blank lines.
    /// </summary>
    public static Maybe<CommandToRun> OfFence(string openingLine, IReadOnlyList<string> lines)
    {
        var word = openingLine.Trim().TrimStart('`').Trim().Split(' ', 2)[0];
        var command = string.Join("\n", lines).Trim('\n');
        return FenceShells.TryGetValue(word, out var shell) && command.Trim().Length > 0 && !(word.Length == 0 && OpensAsProse(lines))
            ? new CommandToRun(command, shell)
            : Maybe<CommandToRun>.None;
    }

    // A fence with no language word is ALSO how a session hands over text to paste somewhere else: a message to send, an
    // email, a reply for another chat (Deskbar task 27797551, Petre's screenshot: a "Thank you, that helps. A few
    // follow-ups: 1. Please confirm ..." block with a Run button on its last line, which would have run the letter as
    // bash). Such a block is told apart by its first word, the one a shell would take for the program to start:
    //   - a list number ("1.", "2)"), a bullet ("-", "*", "•") or bold markdown ("**Update**");
    //   - a word that starts with a letter outside ASCII: Georgian, which has no capitals (Mkhedruli letters are all
    //     lowercase to Unicode), Cyrillic, CJK and the rest. A program's name in a command is ASCII;
    //   - a capitalised word ("Thank", "Hi", "I", "A") or an all-capitals one ("OK", "FYI"), perhaps with a contraction
    //     ("Here's", "I'm", "Don’t") and any punctuation after it ("Thanks,", "Hello...", "PS:").
    // A command almost never opens so: programs are lowercase (git, dotnet, cd), PowerShell's cmdlets carry a hyphen
    // between two capitals (Get-ChildItem), mixed-case names keep the button (MSBuild), and paths, variables and comments
    // start with a slash, dot, letter-colon, $ or #. What it costs: a program typed with one capital (Rscript, Notepad)
    // loses the button; sessions rarely write one so. The other way of telling, reading the whole block for sentences, was
    // weighed and left: a command's echo or commit message reads as a sentence too. A miss costs little either way: the
    // block still copies on a click; only the button is left out.
    static readonly Regex ProseOpening = new(
        @"^(?:\d+[.)]|[-*•]|\*\*\S*|[\p{L}-[\x00-\x7F]]\S*|\p{Lu}(?:\p{Ll}*|\p{Lu}+)(?:['’]\p{L}+)?\p{P}*)$",
        RegexOptions.Compiled);

    // The first word of the first line that is not blank, split on any white space (a tab after "1." included).
    static bool OpensAsProse(IEnumerable<string> lines) =>
        lines.Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) is { } first
        && ProseOpening.IsMatch(first.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries)[0]);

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
    public static IReadOnlyList<RunFile> Files(CommandToRun run, string folder, string runFolder, RunTools tools)
    {
        var shell = ShellOn(run.Shell, tools);
        var (script, invoke) = shell switch
        {
            // Git Bash reads its script by a forward-slash path; LF line ends, or bash reads each \r as part of a word.
            // stderr joins stdout inside bash (exec 2>&1), so the two keep their order: joined later, in PowerShell, an
            // error printed after a result came out ahead of it (the probe).
            CommandShell.GitBash => (new RunFile("command.sh", "exec 2>&1\n" + run.Command.Replace("\r\n", "\n") + "\n", ByteOrderMark: false),
                $"& {Quoted(tools.GitBash.GetValueOrDefault("bash.exe"))} {Quoted(Path.Combine(runFolder, "command.sh").Replace('\\', '/'))}"),
            // Its own PowerShell, not the wrapper's scope: an `exit` in the command ends the command, not the window, and
            // its exit code is the process's, as $LASTEXITCODE reads it for every shell alike.
            CommandShell.PowerShell => (new RunFile("command.ps1", WindowsLines(run.Command), ByteOrderMark: true),
                $"& {Quoted(tools.PowerShell)} -NoLogo -NoProfile -ExecutionPolicy Bypass -File {Quoted(Path.Combine(runFolder, "command.ps1"))}"),
            // A batch file, not a prompt: a `for %f in ...` written for the prompt needs %%f here. Doubling every % would
            // break %PATH% and the like, which are far more common, so a cmd block runs as written.
            // UTF-8 from the first line on, so a non-Latin path or message comes through as written; echo off, since the
            // wrapper has shown the command already and cmd would print each line again after its prompt.
            _ => (new RunFile("command.cmd", "@chcp 65001 >nul\r\n@echo off\r\n" + WindowsLines(run.Command), ByteOrderMark: false),
                $"& cmd.exe /d /c {Quoted(Path.Combine(runFolder, "command.cmd"))}"),
        };
        return [script, new RunFile(WrapperFile, Wrapper(run.Command, shell, folder, runFolder, invoke), ByteOrderMark: true)];
    }

    // The wrapper (see the header). The command is shown as it was written, each line after a "$ ", so the window says
    // what ran. Write-Host, not output: only the command's own output goes into output.txt. "$_" turns each line, an
    // error record for a stderr line included, into its text, so the file holds what the window shows.
    static string Wrapper(string command, CommandShell shell, string folder, string runFolder, string invoke)
    {
        var echo = command.Replace("\r\n", "\n").Split('\n').Select(line => $"Write-Host {Literal("$ " + line)} -ForegroundColor Green");
        return string.Join("\r\n", new[]
        {
            "# Written by Deskbar for the Run button beside a command in a task (Deskbar task 5b367f87).",
            "[Console]::OutputEncoding = [System.Text.Encoding]::UTF8",
            "$OutputEncoding = [System.Text.Encoding]::UTF8",
            $"$Host.UI.RawUI.WindowTitle = {Literal(Title(command))}",
            $"Set-Location -LiteralPath {Literal(folder)}",
            $"Write-Host {Literal($"{folder}  ({NameOf(shell)})")} -ForegroundColor DarkGray",
        }.Concat(echo).Concat(new[]
        {
            $"$out = {Literal(Path.Combine(runFolder, OutputFile))}",
            "$global:LASTEXITCODE = 0",
            $"{invoke} 2>&1 | ForEach-Object {{ \"$_\" }} | Tee-Object -FilePath $out",
            "$code = $global:LASTEXITCODE",
            "if ($null -eq $code) { $code = 0 }",
            $"Set-Content -LiteralPath {Literal(Path.Combine(runFolder, ExitFile))} -Value $code",
            "Write-Host ''",
            "Write-Host \"[exit $code; Deskbar sends this output to the session]\" -ForegroundColor DarkGray",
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
        // "text", not no word: a block with no language word is a command (OfFence), and the reply, shown on the task,
        // would get a Run button of its own that ran the output as bash (code review).
        return $"{fence}text\n{body}\n{fence}";
    }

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

    // A path for PowerShell's call operator: single-quoted, as Literal.
    static string Quoted(string path) => Literal(path);

    static string WindowsLines(string text) => text.Replace("\r\n", "\n").Replace("\n", "\r\n") + "\r\n";

    /// <summary>The bytes a run file is written as: UTF-8, with the mark Windows PowerShell needs to read it as UTF-8.</summary>
    public static byte[] BytesOf(RunFile file) =>
        (file.ByteOrderMark ? Encoding.UTF8.GetPreamble() : []).Concat(new UTF8Encoding(false).GetBytes(file.Text)).ToArray();
}
