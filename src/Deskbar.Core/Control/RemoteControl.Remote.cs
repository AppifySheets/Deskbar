using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.Core.Control;

// THE `remote` COMMANDS (remote sessions link, docs/superpowers/specs/2026-12-07-remote-sessions-design.md, plan
// docs/superpowers/plans/2026-12-07-remote-sessions-link.md task 6): the remote twin of Manage's Servers tab.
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
//   remote run-on <folder> auto|here|server|<machine>
//                                 client: where that repo's task sessions start (step 3, AppState.SessionHosts; the
//                                 words are server-first placement PR 3's, SessionPlacement in Core)
//   remote overflow [on|off|status], remote overflow cpu|memory|sessions <n>
//                                 client: the overflow line, when a start under auto may run on this PC (AppState.Overflow*)
//   remote labels [<a,b,...>|clear]
//                                 server: its labels, sent in the Welcome's HostInfo (AppState.RemoteLabels)
//
// Only the commands that talk to the running link need an IRemoteLink; the ones that change a setting work without one,
// because the setting is persisted and the link reads it when it starts.
public sealed partial class RemoteControl
{
    const string NoLink = "The remote link is not running in this process.";

    ControlReply RemoteCommand(string[] rest) => rest switch
    {
        [] or ["status"] => WithLink(link => Success(DescribeRemote(link, DateTimeOffset.Now))),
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
        // Where a repo's task sessions run (remote sessions step 3, SessionHosting; server-first placement PR 3's words).
        ["run-on", var folder, var where] => RunOn(folder, where),
        // The overflow line (server-first placement PR 3, SessionPlacement.WhyNotHere): status first, so it is not read as a switch.
        ["overflow"] or ["overflow", "status"] => Success(DescribeOverflow()),
        ["overflow", var word] => OverflowSwitch(word),
        ["overflow", var line, var value] => OverflowNumber(line, value),
        // This server's labels (server-first placement PR 3): shown, set (commas or spaces between), or cleared.
        ["labels"] => Success(new { labels = manager.State.RemoteLabels ?? [] }),
        ["labels", var only] when only.Equals("clear", StringComparison.OrdinalIgnoreCase) => Labels([]),
        ["labels", .. var words] => Labels(words.SelectMany(w => w.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))),
        // What each machine is for, in his words, for the placement check (Deskbar task baf4e710): shown, set, cleared.
        ["hints"] => Success(new { hints = manager.State.PlacementHints ?? "" }),
        ["hints", var only] when only.Equals("clear", StringComparison.OrdinalIgnoreCase) => Hints(""),
        ["hints", .. var words] => Hints(string.Join(' ', words)),
        _ => ControlReply.Fail(ControlUsage.LineFor("remote")),
    };

    ControlReply Hints(string text) =>
        manager.SetPlacementHints(text).Match(
            () => new ControlReply(ControlReply.Ok, manager.State.PlacementHints is { } set
                ? $"Placement hints set; the check before each new task's first start reads them: {set}"
                : "No placement hints."),
            ControlReply.Fail);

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

    // A machine name or label is checked against the paired servers while the link runs: a word no server answers to would
    // read as this PC at every start (SessionPlacement.WantedFor), the safe side, but silently. Without a link it is stored as given.
    ControlReply RunOn(string folder, string where) =>
        SessionHosting.Parse(where)
            .Ensure(word => SessionHosting.IsKeyword(word) || remote is null || remote.Servers.Any(s => SessionPlacement.Matches(s, word)),
                word => $"No paired server is called {word} or has the label {word}"
                    + (remote is { Servers.Count: > 0 } link ? $"; paired: {string.Join(", ", link.Servers.Select(SessionPlacement.NameOf))}." : "; no server is paired."))
            .Match(_ => Done(manager.SetSessionHost(folder, where)), ControlReply.Fail);

    ControlReply OverflowSwitch(string word) =>
        word.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(Result.Success().Tap(() => manager.SetOverflow(true)), DescribeOverflow),
            "off" or "false" or "no" => Reply(Result.Success().Tap(() => manager.SetOverflow(false)), DescribeOverflow),
            _ => ControlReply.Fail(ControlUsage.LineFor("remote")),
        };

    // A number, or "default" for this PC's ordinary gate (the machine-busy threshold, the session cap).
    ControlReply OverflowNumber(string line, string value)
    {
        var parsed = value.Equals("default", StringComparison.OrdinalIgnoreCase)
            ? Result.Success<int?>(null)
            : int.TryParse(value.TrimEnd('%'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                ? Result.Success<int?>(n)
                : Result.Failure<int?>(ControlUsage.LineFor("remote"));
        return parsed.IsFailure
            ? ControlReply.Fail(parsed.Error)
            : line.ToLowerInvariant() switch
            {
                "cpu" => Reply(manager.SetOverflowCpu(parsed.Value), DescribeOverflow),
                "memory" => Reply(manager.SetOverflowMemory(parsed.Value), DescribeOverflow),
                "sessions" => Reply(manager.SetOverflowSessions(parsed.Value), DescribeOverflow),
                _ => ControlReply.Fail(ControlUsage.LineFor("remote")),
            };
    }

    // The labels go out in the server's Welcome, which a client reads when it connects, so the server restarts its listener
    // on a change (RemoteLinkHost) and the client reconnects within seconds. The reply says so.
    ControlReply Labels(IEnumerable<string> labels) =>
        manager.SetRemoteLabels(labels).Match(
            () => new ControlReply(ControlReply.Ok, (manager.State.RemoteLabels is { Count: > 0 } set ? $"Labels: {string.Join(", ", set)}." : "No labels.")
                + (manager.State.RemoteServer
                    ? " The listener restarts to send them, so the paired client sees them once it reconnects, in a few seconds."
                    : " This PC's own starts honour them now (a task pinned to one may run here); a client sees them once this PC runs sessions for it (remote server on) and the link connects.")),
            ControlReply.Fail);

    // The overflow line and this PC's load against it (SessionPlacement.WhyNotHere): the settings, the readings now, and whether a
    // start under auto could overflow here now, with why not.
    object DescribeOverflow()
    {
        var overflow = manager.State.Overflow;
        var load = taskSessions?.PlacementLoad() ?? ThisPcLoad.Unknown;
        var why = SessionPlacement.WhyNotHere(load, overflow);
        return new
        {
            overflow = overflow.On ? "on" : "off",
            cpu = overflow.Cpu,
            memory = overflow.Memory,
            sessions = overflow.Sessions,
            // Where each line comes from: set here, or this PC's ordinary gate while unset (Petre, 2026-12-13).
            cpuFrom = manager.State.OverflowCpu is null ? "same as the busy hold" : "set",
            memoryFrom = manager.State.OverflowMemory is null ? "same as the busy hold" : "set",
            sessionsFrom = manager.State.OverflowSessions is null ? "same as the cap" : "set",
            now = new
            {
                cpu = load.Cpu.HasValue ? Math.Round(load.Cpu.Value) : (double?)null,
                memory = load.Memory.HasValue ? Math.Round(load.Memory.Value) : (double?)null,
                sessionsInTurn = load.SessionsInTurn,
            },
            takesOverflow = why.HasNoValue,
            why = why.GetValueOrDefault(),
        };
    }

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
    static object DescribeServer(ServerLink link, ServerVerdict verdict, DateTimeOffset now) => new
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
        // Whether a start under auto could go to it now, and why not in the words a waiting start's line uses
        // (SessionPlacement.Verdicts). A refusal's two-minute skip belongs to one start, so it never shows here.
        placement = new { candidate = verdict.Candidate, why = verdict.WhyNot.GetValueOrDefault() },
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

    object DescribeRemote(IRemoteLink link, DateTimeOffset now) => new
    {
        server = DescribeSide(link.Server, now),
        // Every paired server (several servers, docs/superpowers/specs/2026-12-12-server-first-placement-design.md), in the
        // order they were paired; empty when none is. `pairingsProblem` says why the list could not be read, else null.
        servers = SessionPlacement.Verdicts(WantedPlace.Auto, link.Servers, new Dictionary<Guid, DateTimeOffset>(), Maybe<string>.None, now)
            .Select(v => DescribeServer(v.Server, v, now)).ToList(),
        // The overflow line and this PC against it (server-first placement PR 3), as `remote overflow status` gives it.
        overflow = DescribeOverflow(),
        pairingsProblem = link.PairingsProblem.GetValueOrDefault(),
        // How the last pairing attempt ended, or null before one has finished. Apart from `servers`, because a failed
        // pairing leaves every server's status as it was.
        lastPair = link.LastPair.TryGetValue(out var p)
            ? (object?)new { endpoint = p.Endpoint, succeeded = p.Succeeded, text = p.Text, at = p.At }
            : null,
    };
}
