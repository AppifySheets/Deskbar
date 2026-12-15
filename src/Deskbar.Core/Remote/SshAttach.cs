using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// OPEN CLAUDE ON A HOSTED SESSION (remote sessions step 7, docs/superpowers/specs/2026-12-07-remote-sessions-design.md,
// "Opening a session"; Deskbar task 44c1afef). A session the paired server runs has no process on this PC, so Open Claude
// cannot attach to it here. Instead it opens a terminal on this PC that logs in to the server over SSH and runs
// `claude attach <short id>` there. The spike (docs/superpowers/notes/2026-12-10-remote-sessions-ssh-spike.md, item 3)
// measured that this works from an SSH logon against a session the server's desktop logon started, and that Ctrl+Z
// leaves the session running. Nothing here streams the session over Deskbar's own link: SSH carries it, with the key
// the person set up for the server, and Deskbar only builds the command line.
//
// What each part comes from:
//   Host    the address the client dials the link on (the pairing's endpoint, LinkStatus.Endpoint), without the link's
//           port: SSH listens on its own port, 22 unless the person's ~/.ssh/config says otherwise for that host.
//   Login   what the server's Deskbar said its Windows account is (HostInfo.Login). The spike's server is in a domain and
//           its sshd logs the login as "corp\name", while the client's own account has another name, so SSH's
//           default (this PC's user name) would not do. Sent as -l, which wins over a User line in this PC's
//           ~/.ssh/config for that host. A server that predates the field says nothing, and then no -l is passed, which
//           leaves the login to ~/.ssh/config or SSH's default, as a person typing `ssh <host>` would get.
//   Claude  the full path of claude.exe on the server (HostInfo.Claude). The spike's item 6: an SSH logon does not get
//           the user's PATH with Win32-OpenSSH, so a bare `claude` is "not recognized". The bare name is the fallback for
//           a server that did not say (an older one, or one that has no claude.exe it can find).
public sealed record SshAttachTarget(string Host, Maybe<string> Login, string Claude, string ShortId, string Os);

public static class SshAttach
{
    /// <summary>
    /// The SSH target for a session on <paramref name="server"/>: its host from the link's endpoint, and the login and the
    /// claude.exe path its Welcome gave (kept while the link is down, ServerLink.Host). A failure says why it cannot be
    /// built, for the task's thread.
    /// </summary>
    public static Result<SshAttachTarget> Target(ServerLink server, string shortId) =>
        (server.Status.Endpoint is { Length: > 0 } endpoint ? LinkEndpoint.Parse(endpoint) : Result.Failure<LinkEndpoint>("no address"))
            .MapError(_ => $"Deskbar does not know {server.Machine}'s address, so it cannot open an SSH terminal on it. Pair with it again in Settings.")
            .Map(link => new SshAttachTarget(
                link.Host,
                server.Host.Bind(h => Maybe.From(h.Login)).Where(l => !string.IsNullOrWhiteSpace(l)).Map(l => l!),
                server.Host.Bind(h => Maybe.From(h.Claude)).Where(c => !string.IsNullOrWhiteSpace(c)).Map(c => c!).GetValueOrDefault("claude"),
                shortId,
                server.Host.Map(h => h.Os).GetValueOrDefault(HostOs.Windows)));

    /// <summary>
    /// ssh's own arguments: a terminal for the remote side (-t, which `claude attach` needs to draw), the login when the
    /// server named one, the host, then the command the server's shell runs.
    /// </summary>
    // -t, not -tt: both launches below give ssh a console of its own, so one -t is enough to ask for a remote terminal.
    // The login goes as -l, not as login@host, because a domain login such as "corp\name" may itself hold an '@' in its
    // other form (name@corp), and -l takes it whole.
    public static IReadOnlyList<string> Arguments(SshAttachTarget target) =>
        ["-t", .. target.Login.Map(l => (IReadOnlyList<string>)["-l", l]).GetValueOrDefault([]), target.Host, RemoteProgram(target), "attach", target.ShortId];

    /// <summary>
    /// The new Windows Terminal window on the hosted session, as <see cref="ClaudeStart.AttachWindow"/> opens one on a
    /// local session: the same "Deskbar Claude" profile, whose suppressApplicationTitle keeps <paramref name="title"/>
    /// although Claude Code on the server sets the title through the SSH stream. The title is how Deskbar finds the
    /// window again (ClaudeTaskActions.OnTask), so a second click brings this one forward instead of attaching twice.
    /// </summary>
    // No -d: the folder is the server's, not this PC's, so the window starts in the user's profile folder here.
    public static ProgramLaunch Window(SshAttachTarget target, string title, string home) =>
        new("wt.exe", ["-w", "new", "--title", title, "-p", "Deskbar Claude", "ssh", .. Arguments(target)], home);

    /// <summary>
    /// The same in a classic console window, for a PC without Windows Terminal (ClaudeStart.AttachConsole has why). Such a
    /// window shows as process "ssh". The console has no suppressApplicationTitle, so Claude Code on the server may retitle
    /// it; the window is then not recognised by its title and a second click opens a second one.
    /// </summary>
    public static ConsoleLaunch Console(SshAttachTarget target, string title, string home) =>
        new("ssh", Arguments(target), home, Maybe.From(title));

    /// <summary>
    /// A terminal here that logs in to the server and runs <paramref name="remoteCommand"/> there (Deskbar task 3cd9ec44:
    /// Run over SSH, which starts the run's wrapper the server wrote). The same ssh arguments as an attach, with the
    /// command in place of claude's; no "Deskbar Claude" profile, as no session is in it.
    /// </summary>
    public static ProgramLaunch RunWindow(SshAttachTarget target, string remoteCommand, string title, string home) =>
        new("wt.exe", ["-w", "new", "--title", title, "ssh", .. RunArguments(target, remoteCommand)], home);

    /// <summary>The same in a classic console window, for a PC without Windows Terminal.</summary>
    public static ConsoleLaunch RunConsole(SshAttachTarget target, string remoteCommand, string title, string home) =>
        new("ssh", RunArguments(target, remoteCommand), home, Maybe.From(title));

    // The command one word per argument (CommandRun.OverSshCommand holds no quote and no space inside a word), since ssh
    // joins them with spaces anyway, and wt.exe would quote one long argument in its own way.
    static IReadOnlyList<string> RunArguments(SshAttachTarget target, string remoteCommand) =>
        ["-t", .. target.Login.Map(l => (IReadOnlyList<string>)["-l", l]).GetValueOrDefault([]), target.Host,
            .. remoteCommand.Split(' ', StringSplitOptions.RemoveEmptyEntries)];

    /// <summary>The process name of the console window <see cref="Console"/> opens.</summary>
    public const string ConsoleProcess = "ssh";

    // The program the server's shell runs. Measured on the spike's server: its sshd's DefaultShell is Windows PowerShell,
    // and claude.exe sits in %USERPROFILE%\.local\bin, a path with no spaces, which every shell takes bare. A path WITH
    // spaces needs the shell's own quoting: PowerShell reads a quoted string as a value, not a command, so it needs the
    // call operator (& 'path'), and a Linux shell takes 'path'. cmd as a Windows server's DefaultShell would not run the
    // PowerShell form; no server here has one, and the bare path covers the usual install.
    static string RemoteProgram(SshAttachTarget target) =>
        !target.Claude.Any(char.IsWhiteSpace) ? target.Claude
        : target.Os == HostOs.Linux ? $"'{target.Claude.Replace("'", "'\\''")}'"
        : $"& '{target.Claude.Replace("'", "''")}'";

    /// <summary>
    /// The login an SSH client gives for the account this process runs as: DOMAIN\user for a domain account (the form the
    /// spike's sshd logged, "corp\name"), the bare user name for a local account and on Linux. Sent in the
    /// server's HostInfo.
    /// </summary>
    public static string ThisLogin() =>
        OperatingSystem.IsWindows()
        && !string.IsNullOrEmpty(Environment.UserDomainName)
        && !string.Equals(Environment.UserDomainName, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            ? $"{Environment.UserDomainName}\\{Environment.UserName}"
            : Environment.UserName;
}
