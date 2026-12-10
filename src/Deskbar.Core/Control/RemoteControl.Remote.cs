using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Control;

// THE `remote` COMMANDS (remote sessions link, docs/superpowers/specs/2026-12-07-remote-sessions-design.md, plan
// docs/superpowers/plans/2026-12-07-remote-sessions-link.md task 6): the remote twin of Manage's remote link section.
//
//   remote [status]               both sides' status as JSON
//   remote server on|off          the role switch, "Run Claude sessions for another PC"
//   remote code                   a one-use pairing code for the other PC, and where it dials
//   remote pair <endpoint> <code> start pairing with a server; the outcome shows in `remote status`
//   remote unpair                 client: drop the pairing
//   remote forget                 server: forget the paired client
//   remote root <path>|clear      server: "Root folder for remote work"
//   remote repos <path>|clear     client: "Root folder for my repos" (AppState.ReposFolder)
//   remote run-on <folder> here|server|busy
//                                 client, preview: where that repo's task sessions start (step 3, AppState.SessionHosts)
//
// Only the commands that talk to the running link need an IRemoteLink; the four that change a setting work without one,
// because the setting is persisted and the link reads it when it starts.
public sealed partial class RemoteControl
{
    const string NoLink = "The remote link is not running in this process.";

    ControlReply RemoteCommand(string[] rest) => rest switch
    {
        [] or ["status"] => WithLink(link => Success(DescribeRemote(link))),
        ["server", var word] => RemoteServerCommand(word),
        ["code"] => WithLink(link => link.NewPairingCode().Match(
            made => Success(new { code = made.Code, endpoint = made.Endpoint, until = made.Until }),
            ControlReply.Fail)),
        ["pair", var endpoint, var code] => WithLink(link => link.BeginPair(endpoint, code).Match(
            () => new ControlReply(ControlReply.Ok, $"Pairing with {endpoint}…"),
            ControlReply.Fail)),
        ["unpair"] => WithLink(link => Done(link.Unpair())),
        ["forget"] => WithLink(link => Done(link.Forget())),
        ["root", var path] => Done(manager.SetRemoteWorkRoot(ClearOrPath(path))),
        ["repos", var path] => Done(manager.SetReposFolder(ClearOrPath(path))),
        // Where a repo's task sessions run (remote sessions step 3, SessionHosting); a preview until step 5's Manage control.
        ["run-on", var folder, var where] => Done(manager.SetSessionHost(folder, where)),
        _ => ControlReply.Fail(ControlUsage.LineFor("remote")),
    };

    // The link is the app's object; a process without one (a test, a headless run) says so rather than pretending.
    ControlReply WithLink(Func<IRemoteLink, ControlReply> run) =>
        remote is null ? ControlReply.Fail(NoLink) : run(remote);

    ControlReply RemoteServerCommand(string word) =>
        word.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Done(manager.SetRemoteServer(true)),
            "off" or "false" or "no" => Done(manager.SetRemoteServer(false)),
            _ => ControlReply.Fail(ControlUsage.LineFor("remote")),
        };

    // `clear` is the word for no path, so a folder literally named "clear" has to be given in full.
    static string? ClearOrPath(string path) => path.Equals("clear", StringComparison.OrdinalIgnoreCase) ? null : path;

    static ControlReply Done(Result result) =>
        result.IsSuccess ? new ControlReply(ControlReply.Ok, "ok") : ControlReply.Fail(result.Error);

    // One side as JSON: the state as a lowercase-camel name, the fields a script wants, and the text Manage shows.
    static object DescribeSide(LinkStatus status, DateTimeOffset now) => new
    {
        state = char.ToLowerInvariant(status.State.ToString()[0]) + status.State.ToString()[1..],
        endpoint = status.Endpoint,
        peer = status.PeerMachine,
        peerVersion = status.PeerVersion,
        lastSeen = status.LastSeen,
        text = LinkStatusText.Describe(status, now),
    };

    static object DescribeRemote(IRemoteLink link) => new
    {
        server = DescribeSide(link.Server, DateTimeOffset.Now),
        client = DescribeSide(link.Client, DateTimeOffset.Now),
        // How the last pairing attempt ended, or null before one has finished. Apart from `client`, because a failed
        // pairing leaves the client's own status as it was.
        lastPair = link.LastPair.TryGetValue(out var p)
            ? (object?)new { endpoint = p.Endpoint, succeeded = p.Succeeded, text = p.Text, at = p.At }
            : null,
    };
}
