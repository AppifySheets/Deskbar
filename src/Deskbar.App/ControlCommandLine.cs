using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Deskbar.Core.Control;
using Deskbar.Windows.Control;
using Deskbar.Hosting.Control;

namespace Deskbar.App;

// `Deskbar.exe ctl <command>`: the same exe acting as a client of the copy that is already running.
//
// Petre: "i want you to add ability to create workspaces and move windows into them programatically, so
// that when i have a claude session start working in a new worktree, i can tell it to move the windows
// to a new workspace which it creates."
//
// The same exe rather than a separate command-line tool, because the release is ONE self-contained file
// (release.yml publishes PublishSingleFile). A second exe would be a second download of the whole
// runtime, and a second thing to keep at the same version as the first. Whoever wants to drive the app
// finds the exe the way anything finds a running program:
//
//   & (Get-Process Deskbar* | Select-Object -First 1).Path ctl windows
//
// Exit codes and output are RemoteControl's; see ControlReply for what each code means.
static class ControlCommandLine
{
    const string Verb = "ctl";

    public static bool Wants(IReadOnlyList<string> args) =>
        args.Count > 0 && args[0].Equals(Verb, StringComparison.OrdinalIgnoreCase);

    // The pipe this login session's Deskbar listens on. One definition shared by both ends.
    public static string PipeName => ControlWire.PipeName(Process.GetCurrentProcess().SessionId);

    // The pipe the CLIENT asks: PipeName, unless DESKBAR_CONTROL_PIPE names another. For tests and probes only, which
    // must see what a client does when Deskbar is down without stopping the Deskbar Petre is running (his copy owns
    // PipeName in this session). Read by the client alone: the running app always listens on PipeName, so the variable
    // can point a caller at nothing, never make a second app answer.
    static string ClientPipeName =>
        Environment.GetEnvironmentVariable("DESKBAR_CONTROL_PIPE") is { Length: > 0 } other ? other : PipeName;

    // Runs the command and returns the process exit code. Called first thing in Program.Main, before the WPF
    // Application exists: before the single-instance guard, which this process would otherwise trip (it IS a second
    // instance, by definition), and before any window, tray icon, hook or resource dictionary is loaded.
    // A comment waiter's `claude-hold` registers through the same road, then waits in this process and prints only
    // what its script reads (WaiterHold, task 10b92dfd); every other command is asked and printed as before.
    public static int Run(IReadOnlyList<string> args) =>
        WaiterHold.Wants(args.Skip(1).ToList()) is { HasValue: true } hold
            // ClickTrace.Write: the client's end goes into the trace log while tracing is on (Deskbar task 9beb03dc).
            ? WaiterHold.Run(hold.Value, rest => Asked(rest).Reply, Console.OpenStandardOutput, Console.OpenStandardError,
                new Deskbar.Windows.Monitoring.ProcessTree(), trace: ClickTrace.Write)
            : Printed(Asked(args.Skip(1).ToList()));

    // Off the UI thread and waited for synchronously. Nothing in the client needs the dispatcher,
    // and blocking the UI thread on async work that captured it would deadlock.
    // `open` and its kind are told which folder the caller is in (ControlArguments.WithCallerFolder), and
    // `claude-hook` gets its stdin as --json, and a task text form its stdin in place of `-` (WithInput); nothing
    // else changes.
    // A `task deploy-check` reads its pages here first and is refused, never sent, when one holds no commit
    // (ControlConsole.SendChecked; Deskbar task 30a1e404): the server answers on the UI thread and must not wait on a page.
    static (IReadOnlyList<string> Forwarded, ControlReply Reply) Asked(IReadOnlyList<string> command)
    {
        // Last, the session id for a PC that runs sessions for another (ControlArguments.WithCallerSession, remote sessions step 4).
        var forwarded = ControlArguments.WithCallerSession(ControlArguments.WithInput(
            ControlArguments.WithCallerFolder(ControlArguments.WithCaller(command, Environment.GetEnvironmentVariable("CLAUDECODE")), Environment.CurrentDirectory),
            ControlConsole.ReadStandardInput), Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID"));
        return (forwarded, ControlArguments.HookReply(forwarded,
            ControlConsole.SendChecked(forwarded, () => ControlClient.RunAsync(ClientPipeName, forwarded, new Deskbar.Windows.Monitoring.ProcessTree()))));
    }

    static int Printed((IReadOnlyList<string> Forwarded, ControlReply Reply) asked)
    {
        if (!ControlConsole.Silent(asked.Forwarded, asked.Reply)) Print(asked.Reply);
        return asked.Reply.ExitCode;
    }

    // This is a WinExe, so Windows gives it no console of its own. Two cases matter:
    //
    //   * The caller REDIRECTED our output, which is what an agent's shell tool does to capture it. The
    //     pipe handles are inherited even by a GUI process, so the standard streams already lead
    //     somewhere and are used as they are.
    //   * A person typed the command in a terminal. Nothing is redirected, so the standard handles are
    //     empty and the text would vanish. Attaching to the parent's console makes it appear there.
    //
    // UTF-8 without a BOM either way. The JSON itself is ASCII (System.Text.Json escapes the rest), but
    // a failure message can carry a workspace name in any script.
    static void Print(ControlReply reply)
    {
        const int stdOutput = -11, stdError = -12;
        var handle = reply.ExitCode == ControlReply.Ok ? stdOutput : stdError;
        if (GetStdHandle(handle) == IntPtr.Zero)
            AttachConsole(AttachParentProcess);

        using var stream = reply.ExitCode == ControlReply.Ok ? Console.OpenStandardOutput() : Console.OpenStandardError();
        using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        writer.WriteLine(reply.Output);
    }

    // %APPDATA%\Deskbar\deskbar.cmd: ONE fixed path that reaches whichever exe is running. (Under
    // DESKBAR_APPDATA it is written to that root's Deskbar folder instead; see AppPaths.)
    //
    // Two problems, one file. The release exe is named after its version and can live anywhere, so a
    // caller has no stable name to type. And PowerShell does not wait for a GUI exe it calls directly:
    // measured, `$out = & TaskSpaces.App.exe ctl workspaces` captured nothing and left $LASTEXITCODE
    // empty, while the reply turned up on screen a moment later. cmd running a batch file DOES wait for a
    // GUI program, and the same command through this file came back with its output and exit code from
    // PowerShell, Git Bash and cmd alike, quoted multi-word arguments included.
    //
    // Rewritten at every start (only when it would change), so after an update it points at the new
    // exe, and a copy run from somewhere else takes it over while it is the one running.
    public const string ShimName = "deskbar.cmd";

    public static string ShimContent(string exePath) => ShimContent(exePath, aliasTarget: false);

    // aliasTarget: the shim points at the Store package's execution alias rather than at Deskbar.exe.
    // Store packaging design, "The command line under the package"
    // (docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md): the alias runs deskbar-cli.exe,
    // a console client that takes the command directly, so `ctl` is left out. The alias path is stable
    // across Store updates, so the shim written by the Store copy never goes stale.
    public static string ShimContent(string exePath, bool aliasTarget) =>
        string.Join("\r\n",
            "@rem Written by Deskbar at startup; points at the copy that last started. Do not edit.",
            "@rem Usage: deskbar help",
            // %* forwards the arguments exactly as typed, quotes and all. Percent signs in the path are
            // doubled because cmd expands %NAME% even inside quotes.
            $"@\"{exePath.Replace("%", "%%")}\"{(aliasTarget ? "" : " ctl")} %*",
            "@exit /b %ERRORLEVEL%",
            "");

    public static void WriteShim(string folder, string exePath) => WriteShim(folder, exePath, aliasTarget: false);

    public static void WriteShim(string folder, string exePath, bool aliasTarget)
    {
        var path = Path.Combine(folder, ShimName);
        var content = ShimContent(exePath, aliasTarget);
        if (File.Exists(path) && File.ReadAllText(path) == content) return;
        Directory.CreateDirectory(folder);
        // In the system's OEM code page, because that is what cmd reads a batch file in (the console's
        // default, whatever the user's culture says). ASCII would turn any non-ASCII letter in the path
        // into a question mark and the shim would point nowhere.
        File.WriteAllText(path, content, ShimEncoding((int)GetOEMCP()));
    }

    // Not the culture's TextInfo.OEMCodePage: a Unicode-only culture such as Georgian (ka-GE) has none and
    // reports 1, GetEncoding(1) throws, and the shim was never written. Measured with a ka-GE user on a
    // 437 system. Falls back to UTF-8 where the number is no encoding (or is one with a byte order mark,
    // as 65001 is when the system uses UTF-8): a BOM ahead of the first `@rem` would break that line.
    public static Encoding ShimEncoding(int codePage)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        try
        {
            var encoding = Encoding.GetEncoding(codePage);
            if (encoding.GetPreamble().Length == 0) return encoding;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { }
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    }

    const int AttachParentProcess = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetStdHandle(int standardHandle);

    [DllImport("kernel32.dll")]
    static extern uint GetOEMCP();
}
