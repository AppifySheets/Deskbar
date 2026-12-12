using System.Reflection;
using System.Text;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting.Control;

// The console half of the remote control: what the Store package's `deskbar` alias runs.
//
// Deskbar.exe is a GUI exe, and PowerShell does not wait for one, so a caller loses its output and exit
// code (see ControlCommandLine and its deskbar.cmd shim). A package cannot ship a .cmd behind an app
// execution alias, so the alias points at a small CONSOLE exe (Deskbar.Cli) whose whole job is this
// method. The asking itself is ControlClient's; the sender is a parameter so a test needs no pipe.
//
// Contract, the same as the shim's: print nothing but the reply (stdout on success, stderr otherwise)
// and return the reply's exit code. The arguments are forwarded as they are, with no `ctl` verb, because
// the alias already means "ctl". The one addition is the shim's too: `open` and `attention` are told the
// caller's folder (ControlArguments.WithCallerFolder), because in the Store build the deskbar.cmd shim
// points at this exe, so a Claude Code session's `open` and its hook's `attention` arrive here.
// `callerFolder` is a parameter so a test can name one; left null it is this process's current folder.
//
// Two commands read stdin (ControlArguments.WithInput): `claude-hook` (Claude Code's hooks, plan Task 7), whose stdin is
// the hook's JSON, sent on as --json, and a `task` form that takes free text, given `-` in the text's place (review of
// PR B, I-1: free text never goes through cmd's command line). A hook's reply is shaped by ControlArguments.HookReply
// (Deskbar not running is exit 0 and silence), and an empty answer prints nothing at all, not an empty line, because
// what it prints is context the session reads. `stdin` is a parameter so a test can hand the text in; left null it is
// this process's own stdin, read as UTF-8 (ReadStandardInput).
public static class ControlConsole
{
    public static int Run(
        IReadOnlyList<string> args,
        string pipeName,
        Func<string, IReadOnlyList<string>, Task<ControlReply>> send,
        TextWriter stdout,
        TextWriter stderr,
        // The machine's processes, for a comment waiter's hold (WaiterHold.Run); ProcessTree in Deskbar.Windows on Windows. The
        // caller's `send` usually closes over the same tree for claude-wait's --claude (Deskbar.Cli's Program.cs).
        IProcessTree tree,
        string? callerFolder = null,
        TextReader? stdin = null)
    {
        // A comment waiter's `claude-hold` (task 10b92dfd): registered through this same road, then held here, and
        // only what its script reads is written, as raw bytes on the real streams (WaiterHold): a TextWriter would encode
        // the user's comment in the console's code page.
        if (WaiterHold.Wants(args) is { HasValue: true } hold)
            return WaiterHold.Run(hold.Value, rest => Asked(rest, pipeName, send, callerFolder, stdin).Reply,
                Console.OpenStandardOutput, Console.OpenStandardError, tree);
        var (forwarded, reply) = Asked(args, pipeName, send, callerFolder, stdin);
        if (!Silent(forwarded, reply))
            (reply.ExitCode == ControlReply.Ok ? stdout : stderr).WriteLine(reply.Output);
        return reply.ExitCode;
    }

    // The command with the caller's folder and its stdin added, sent, and its reply shaped as a hook's when it is one.
    // Waited for synchronously on a pool thread: a console Main has no sync context to deadlock,
    // but the Task.Run keeps that true if a caller ever has one. A `task deploy-check` reads its pages first and is
    // refused, never sent, when one holds no commit (SendChecked).
    static (IReadOnlyList<string> Forwarded, ControlReply Reply) Asked(IReadOnlyList<string> args, string pipeName,
        Func<string, IReadOnlyList<string>, Task<ControlReply>> send, string? callerFolder, TextReader? stdin)
    {
        // Last, the session id for a PC that runs sessions for another (ControlArguments.WithCallerSession, remote sessions step 4).
        var forwarded = ControlArguments.WithCallerSession(ControlArguments.WithInput(
            ControlArguments.WithCallerFolder(ControlArguments.WithCaller(args, Environment.GetEnvironmentVariable("CLAUDECODE")), callerFolder ?? Environment.CurrentDirectory),
            () => stdin?.ReadToEnd() ?? ReadStandardInput()), Environment.GetEnvironmentVariable("CLAUDE_CODE_SESSION_ID"));
        return (forwarded, ControlArguments.HookReply(forwarded, SendChecked(forwarded, () => send(pipeName, forwarded))));
    }

    // A DEPLOY RECIPE'S PAGES ARE READ BY THE CLIENT (Deskbar task 30a1e404, spec
    // docs/superpowers/specs/2026-11-29-deploy-recipes-design.md, "Handing it over"). `task deploy-check` names pages whose
    // body holds the deployed app's commit; each is read HERE, before the command is sent, because the running Deskbar
    // answers the pipe on its UI thread and a slow page must not freeze the bar. A page that does not answer 2xx, or holds
    // no commit, refuses the command with the reason per URL, and nothing reaches Deskbar; otherwise the reply says which
    // commit was read from each page (DeployPages.Checked). Every other command is sent as before, and no HttpClient is
    // made for it. Used by this console client and by the GUI exe's `ctl` (ControlCommandLine) alike, since the
    // deskbar.cmd shim points at either. Waited for synchronously on a pool thread, as the send always was.
    public static ControlReply SendChecked(IReadOnlyList<string> forwarded, Func<Task<ControlReply>> send) =>
        Task.Run(async () =>
        {
            var http = new Lazy<HttpClient>(() => DeployPages.NewClient(RunningVersion));
            try
            {
                return await DeployPages.Checked(forwarded, url => DeployPages.ReadAsync(http.Value, url), send);
            }
            finally
            {
                if (http.IsValueCreated) http.Value.Dispose();
            }
        }).GetAwaiter().GetResult();

    // This build's version for the pages' User-Agent ("Deskbar/<version>", as UpdateService sends it).
    static string RunningVersion =>
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    // A hook's empty answer (Notification, Stop, SessionEnd, or Deskbar not running): nothing at all is printed, so the
    // session's context gains no blank line. Every other command prints its reply even when it is empty, as before.
    public static bool Silent(IReadOnlyList<string> forwarded, ControlReply reply) =>
        ControlArguments.IsClaudeHook(forwarded) && reply.Output.Length == 0;

    // This process's stdin as UTF-8, the way Claude Code writes a hook's JSON. Not Console.In: that decodes with the
    // console's input code page (the OEM one, 437 or 850), which would garble any non-ASCII prompt or folder name.
    // Used by the GUI exe's `ctl` too (ControlCommandLine), whose stdin is the pipe the hook script inherited.
    public static string ReadStandardInput()
    {
        using var reader = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return reader.ReadToEnd();
    }
}
