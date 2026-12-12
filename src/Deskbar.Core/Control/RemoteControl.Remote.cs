using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Control;

// THE `remote` COMMANDS (remote sessions link, docs/superpowers/specs/2026-12-07-remote-sessions-design.md, plan
// docs/superpowers/plans/2026-12-07-remote-sessions-link.md task 6): the remote twin of Manage's remote link section.
//
//   remote [status]               both sides' status as JSON, the client side as one entry per paired server
//   remote server on|off          the role switch, "Run Claude sessions for another PC"
//   remote code                   a one-use pairing code for the other PC, and where it dials
//   remote pair <endpoint> <code> start pairing with a server, beside any already paired (the same server again replaces
//                                 its pairing); the outcome shows in `remote status`
//   remote unpair [<server>]      client: drop the pairing with that server (machine name or id), or with the only one
//   remote forget                 server: forget the paired client
//   remote hosted                 server: the sessions it runs for the paired client, as its bar and panel show them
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
        ["unpair"] => WithLink(link => Done(link.Unpair(""))),
        ["unpair", var server] => WithLink(link => Done(link.Unpair(server))),
        ["forget"] => WithLink(link => Done(link.Forget())),
        // What this PC runs for the paired client (Deskbar task ee0bf0c4): the remote twin of the bar's summary line and
        // the tasks panel's section. Read-only, as they are.
        ["hosted"] => Success(DescribeHosted(taskSessions?.HostedSessions() ?? HostedView.Empty)),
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

    // One paired server: its id and the machine name it gave at pairing, then the same fields as a side.
    static object DescribeServer(ServerLink link, DateTimeOffset now) => new
    {
        id = link.Id,
        machine = link.Machine,
        state = char.ToLowerInvariant(link.Status.State.ToString()[0]) + link.Status.State.ToString()[1..],
        endpoint = link.Status.Endpoint,
        peer = link.Status.PeerMachine,
        peerVersion = link.Status.PeerVersion,
        lastSeen = link.Status.LastSeen,
        text = LinkStatusText.Describe(link.Status, now),
        // What the server said about its machine in its last Welcome, or null before one carried it (an older server,
        // read as Windows). Server-first placement PR 2.
        host = link.Host.TryGetValue(out var host)
            ? (object?)new { os = host.Os, machine = host.Machine, appVersion = host.AppVersion, labels = host.Labels }
            : null,
        // Its last load report (HostLoad), kept while the link is down, or null before the first. Memory in bytes, cpu and
        // disk in percent, busy the server's own verdict (null when not busy), at the server's time of measuring.
        load = link.Load.TryGetValue(out var load)
            ? (object?)new
            {
                cpu = load.Cpu,
                memoryUsed = load.MemoryUsed,
                memoryTotal = load.MemoryTotal,
                disk = load.Disk,
                steal = load.Steal,
                claudeSessions = load.ClaudeSessions,
                // The sessions in a turn, which the cap is compared with.
                claudeWorking = load.ClaudeWorking,
                claudeMemory = load.ClaudeMemory,
                cap = load.Cap,
                busy = load.Busy,
                at = load.At,
                // When it arrived here, on this PC's clock; null when none has come since the server last connected.
                received = link.LoadAt,
            }
            : null,
    };

    static object DescribeHosted(HostedView view) => new
    {
        client = view.Client,
        summary = view.Summary().GetValueOrDefault(),
        sessions = view.Lines.Select(l => new
        {
            taskId = l.TaskId,
            title = l.Title,
            statusLine = l.StatusLine,
            state = l.State,
            working = l.Busy,
            shortId = l.ShortId,
            sessionId = l.SessionId,
            folder = l.Folder,
            repo = l.Repo,
            memory = l.MemoryBytes.HasValue ? HostedViews.Gb(l.MemoryBytes.Value) : null,
            memoryBytes = l.MemoryBytes,
            problem = l.Problem,
            since = l.Since,
        }).ToList(),
    };

    static object DescribeRemote(IRemoteLink link) => new
    {
        server = DescribeSide(link.Server, DateTimeOffset.Now),
        // Every paired server (several servers, docs/superpowers/specs/2026-12-12-server-first-placement-design.md), in the
        // order they were paired; empty when none is. `pairingsProblem` says why the list could not be read, else null.
        servers = link.Servers.Select(s => DescribeServer(s, DateTimeOffset.Now)).ToList(),
        pairingsProblem = link.PairingsProblem.GetValueOrDefault(),
        // How the last pairing attempt ended, or null before one has finished. Apart from `servers`, because a failed
        // pairing leaves every server's status as it was.
        lastPair = link.LastPair.TryGetValue(out var p)
            ? (object?)new { endpoint = p.Endpoint, succeeded = p.Succeeded, text = p.Text, at = p.At }
            : null,
    };
}
