using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Remote;

// WHICH MACHINE A TASK'S NEW SESSION STARTS ON (server-first placement PR 3, the design
// docs/superpowers/specs/2026-12-12-server-first-placement-design.md, "Placement (PR 3)"). Petre, 2026-12-12: "let's start
// all work on the remote and use this after it's exhausted on the remote", so that "this machine is mostly not busy and
// handles my work, not claude's".
//
// A PURE DECISION. Everything it reads comes in (the wanted place, every paired server's link and last load report, this
// PC's load, the overflow settings, whether the user clicked, the servers that refused this start a moment ago, the time),
// and one of three answers comes out:
//   Server(id)  send the start to that server;
//   Here        start it on this PC, through this PC's own cap and busy hold as before;
//   Wait(line)  keep it waiting, with a status line that names every machine and why it cannot take the start now.
// HostedStarts (in the app) asks again every 15 s and on every change of a link or a load report, so a waiting start goes
// to whichever machine frees up first.
//
// THE WANTED PLACE, first match wins: the task's own StartOn (`task start <id> --on <machine|label|here>`), then the repo's
// `remote run-on` word (SessionHosting), then auto. With no server paired at all, auto is plain Here, today's behaviour.
//
// A SERVER IS A CANDIDATE when it is connected, offers hosted starts, has a load report younger than
// ServerLoadViews.Stale with no busy verdict and fewer sessions in a turn than its cap, did not refuse this start in the
// last two minutes, suits the repo's OS (OsNeededBy, a hook for the Linux host), and matches the wanted machine or label
// if one is named. The busy verdict is the server's own (HostLoad.Busy), never recomputed here: the server samples every
// second on the same thresholds and a 15 s report would only give a coarser, later answer.
//
// THE ORDER: most free memory first (memory is what ran out on 2026-12-06), lower CPU on a tie, then the machine name so
// the answer never depends on the order the servers were paired in.
//
// NO CANDIDATE: under auto the start runs here when overflow is on and this PC is under every overflow line (CPU and memory
// averaged over the busy hold's window, and its sessions in a turn under the overflow cap); otherwise it waits. By default
// those lines are this PC's ordinary gates (OverflowSettings), so a start no server can take now runs here whenever this PC
// would run it anyway. Under
// server, a machine or a task's StartOn it always waits: this PC was ruled out by whoever set that.
//
// THIS PC BY NAME OR LABEL (Deskbar-reports #101 and #102, Deskbar task ebc77e7a). A task filed by a session that knows it
// must run on the PC that keeps the task list (it needs the infisical CLI, production access) said so only in its
// description, and placement sent it to a server anyway. The filer now pins it with `task later|subtask|add ... --on
// <where>`, and two words name this PC as well as a server: its own machine name, which means this PC alone (as "here"),
// and a label this PC carries (`remote labels`, the same setting a server sends its client), which means any machine with
// that label, servers first and this PC as the overflow under the same line as auto. Before, both meant "a server by that
// name", and the start waited for a server that does not exist. ThisPc carries the two; ThisPc.Unknown matches neither.
//
// HIS CLICK on Start skips the wait, as it passes the busy hold today: the best candidate if there is one, else this PC at
// once. Except when a specific machine (a repo's machine word) or the task's own StartOn is wanted: he asked for that
// machine, so the start still waits for it.
public enum WantedKind
{
    // Servers first, this PC as the overflow.
    Auto,
    // This PC only.
    Here,
    // Any server, never this PC.
    AnyServer,
    // The server with this machine name or label, never this PC.
    Named,
}

/// <summary>
/// The place a start asks for. <paramref name="Name"/> is the machine name or label of a Named place. <paramref name="FromTask"/>
/// says it came from the task's own StartOn, which a click does not override. <paramref name="HereToo"/> marks a Named
/// label this PC carries too (see the header): this PC may take the start as auto's overflow, and a click starts it here.
/// </summary>
public sealed record WantedPlace(WantedKind Kind, string Name = "", bool FromTask = false, bool HereToo = false)
{
    public static WantedPlace Auto { get; } = new(WantedKind.Auto);
}

/// <summary>
/// The overflow line (AppState.Overflow*): whether a start under auto may run here when no server has room, and the CPU
/// and memory averages (percent) and the count of sessions in a turn it must stay under. Unset, each line is this PC's
/// ordinary gate (the machine-busy thresholds, the session cap; AppState.Overflow fills them in): Petre, 2026-12-13, "start
/// sessions that are held when there's availability and don't wait for the remote server to be available". The settings
/// stay so this PC can be made stricter later.
/// </summary>
public sealed record OverflowSettings(bool On, int Cpu, int Memory, int Sessions)
{
    /// <summary>The settings' ranges, which the pipe checks (anything outside is refused), as MachineLoad's are.</summary>
    public const int MinCpu = 10, MaxCpu = 100, MinMemory = 30, MaxMemory = 99, MinSessions = 1, MaxSessions = 50;
}

/// <summary>
/// This PC's load as the overflow line reads it: the CPU and memory averages over the busy hold's window (none before the
/// first reading, or in a copy that reads no load, and then they count as under the line), and the sessions in a turn as
/// this PC's own cap counts them (ClaudeSessions.SessionsInTurn).
/// </summary>
public sealed record ThisPcLoad(Maybe<double> Cpu, Maybe<double> Memory, int SessionsInTurn)
{
    /// <summary>
    /// Why a start nobody clicked for would wait on this PC right now, past the overflow line: starts already queued, no
    /// free slot under the pace, the usage reserve or a dead Claude login (ClaudeSessions.StartHere's own gates). None when
    /// it would launch at once. Placement waits on it (second review, finding 4): placed here, such a start would only sit
    /// in "Waits to start" while a server might free up.
    /// </summary>
    public Maybe<string> WouldWait { get; init; }

    public static ThisPcLoad Unknown { get; } = new(Maybe<double>.None, Maybe<double>.None, 0);
}

/// <summary>
/// What names this PC in a pin or a repo's word (see the header): its machine name, and the labels its person gave it
/// (AppState.RemoteLabels). Both matched case-insensitively.
/// </summary>
public sealed record ThisPc(string Machine, IReadOnlyList<string> Labels)
{
    /// <summary>A placement that knows nothing of this PC: no word names it but "here".</summary>
    public static ThisPc Unknown { get; } = new("", []);

    /// <summary>This PC as the running app knows it: its machine name and the labels in AppState.RemoteLabels.</summary>
    public static ThisPc Running(IReadOnlyList<string>? labels) => new(Environment.MachineName, labels ?? []);

    /// <summary>Whether the word is this PC's machine name.</summary>
    public bool IsNamed(string word) => Machine.Length > 0 && string.Equals(Machine, word.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether the word is one of this PC's labels.</summary>
    public bool Carries(string word) => Labels.Contains(word.Trim(), StringComparer.OrdinalIgnoreCase);
}

/// <summary>Where a start goes: a server, this PC, or nowhere yet with the reason.</summary>
public abstract record Placed
{
    public sealed record Server(Guid Id, string Machine) : Placed;

    public sealed record Here : Placed;

    public sealed record Wait(string Line) : Placed;
}

/// <summary>Everything one placement reads (see the header).</summary>
/// <param name="SkippedUntil">The servers that refused this start, or that a send to failed, each until when it is skipped.</param>
/// <param name="NeedsOs">The OS the repo needs (HostOs), none for any (OsNeededBy).</param>
public sealed record PlacementAsk(
    WantedPlace Wanted,
    IReadOnlyList<ServerLink> Servers,
    ThisPcLoad ThisPc,
    OverflowSettings Overflow,
    bool Clicked,
    IReadOnlyDictionary<Guid, DateTimeOffset> SkippedUntil,
    Maybe<string> NeedsOs,
    DateTimeOffset Now);

/// <summary>
/// One server against one start: none when it is a candidate, otherwise why not, in the words the waiting line uses.
/// <paramref name="Listed"/> is false for a server that is simply not the machine asked for: the line leaves it out.
/// </summary>
public sealed record ServerVerdict(ServerLink Server, Maybe<string> WhyNot, bool Listed = true)
{
    public bool Candidate => WhyNot.HasNoValue;
}

public static class SessionPlacement
{
    /// <summary>How long a server that refused a start is skipped for that start.</summary>
    public static readonly TimeSpan SkipAfterRefusal = TimeSpan.FromMinutes(2);

    /// <summary>
    /// THE HOOK FOR THE LINUX HOST (Deskbar #1135): the OS a repo's sessions need, so a repo that needs Windows never goes to
    /// a Linux server. Detecting it is that task's; until then every repo runs on any OS.
    /// </summary>
    public static Maybe<string> OsNeededBy(string folder) => Maybe<string>.None;

    /// <summary>
    /// The wanted place, first match wins: the task's StartOn, then the repo's word, then auto (see the header).
    /// A task's word that is no keyword is always a machine or label: he named it, so it waits for it even while no such
    /// server is paired. A repo's word that is no keyword is a machine or label only while some paired server has that
    /// name or label; otherwise it is an unknown word and reads as this PC, as an unknown word always has (the safe side:
    /// nothing leaves this PC by a setting nobody can explain). Either word that is this PC's machine name means this PC, as
    /// "here"; one that is a label this PC carries means any machine with it, this PC included (<paramref name="thisPc"/>,
    /// see the header). A machine name wins over a label, this PC's name over a server's.
    /// </summary>
    public static WantedPlace WantedFor(Maybe<string> startOn, string repoWord, IReadOnlyList<ServerLink> servers, ThisPc? thisPc = null)
    {
        var me = thisPc ?? ThisPc.Unknown;
        return startOn.Where(word => word.Trim().Length > 0).Match(
            word => FromWord(word.Trim(), fromTask: true, known: true, me),
            () => FromWord(repoWord.Trim(), fromTask: false, known: servers.Any(s => Matches(s, repoWord.Trim())) || me.Carries(repoWord), me));
    }

    static WantedPlace FromWord(string word, bool fromTask, bool known, ThisPc me) => word.ToLowerInvariant() switch
    {
        SessionHosting.Auto or SessionHosting.Busy => WantedPlace.Auto with { FromTask = fromTask },
        SessionHosting.Here => new WantedPlace(WantedKind.Here, FromTask: fromTask),
        SessionHosting.ServerWord => new WantedPlace(WantedKind.AnyServer, FromTask: fromTask),
        "" => WantedPlace.Auto,
        _ when me.IsNamed(word) => new WantedPlace(WantedKind.Here, FromTask: fromTask),
        _ when known && SessionHosting.IsName(word) => new WantedPlace(WantedKind.Named, word, fromTask, HereToo: me.Carries(word)),
        _ => new WantedPlace(WantedKind.Here, FromTask: fromTask),
    };

    /// <summary>The decision (see the header).</summary>
    public static Placed Place(PlacementAsk ask)
    {
        var wanted = ask.Wanted;
        if (wanted.Kind == WantedKind.Here) return new Placed.Here();
        // Today's behaviour on a PC that never paired: every start is this PC's.
        // So is a label only this PC can carry when no server is paired: there is no other machine to wait for.
        var mayRunHere = wanted.Kind == WantedKind.Auto || wanted.HereToo;
        if (mayRunHere && ask.Servers.Count == 0) return new Placed.Here();
        var verdicts = Verdicts(wanted, ask.Servers, ask.SkippedUntil, ask.NeedsOs, ask.Now);
        var best = Ordered(verdicts.Where(v => v.Candidate).Select(v => v.Server)).TryFirst();
        if (best.HasValue) return new Placed.Server(best.Value.Id, NameOf(best.Value));
        // His click goes here at once, unless he (or the repo) named the machine it must run on, or a label this PC lacks.
        if (ask.Clicked && (wanted.HereToo || !wanted.FromTask && wanted.Kind != WantedKind.Named)) return new Placed.Here();
        var here = mayRunHere ? WhyNotHere(ask.ThisPc, ask.Overflow) : Maybe<string>.None;
        if (mayRunHere && here.HasNoValue) return new Placed.Here();
        return new Placed.Wait(WaitLine(wanted, verdicts, here));
    }

    /// <summary>
    /// Every paired server against the wanted place, in the order they were paired: a candidate, or why not. Also what
    /// `remote status` prints per server (with auto, nothing skipped).
    /// </summary>
    public static IReadOnlyList<ServerVerdict> Verdicts(WantedPlace wanted, IReadOnlyList<ServerLink> servers,
        IReadOnlyDictionary<Guid, DateTimeOffset> skippedUntil, Maybe<string> needsOs, DateTimeOffset now)
    {
        // A named place that is some paired server's machine name means that machine: the others are left out of the line.
        // Otherwise it is a label, and every server without it is named in the line as lacking it.
        var namesMachine = wanted.Kind == WantedKind.Named && servers.Any(s => Names(s, wanted.Name));
        return servers.Select(server => Verdict(server, wanted, namesMachine, skippedUntil, needsOs, now)).ToList();
    }

    static ServerVerdict Verdict(ServerLink server, WantedPlace wanted, bool namesMachine,
        IReadOnlyDictionary<Guid, DateTimeOffset> skippedUntil, Maybe<string> needsOs, DateTimeOffset now)
    {
        var name = NameOf(server);
        if (wanted.Kind == WantedKind.Named && !Matches(server, wanted.Name))
            return namesMachine
                ? new ServerVerdict(server, $"{name} is not {wanted.Name}", Listed: false)
                : new ServerVerdict(server, $"{name} does not have label {wanted.Name}");
        return new ServerVerdict(server, WhyNot(server, name, skippedUntil, needsOs, now));
    }

    // Why a server that matches the wanted place cannot take a start now, or none when it can. In the order a person would
    // look: is it there at all, can it start sessions, does it suit the repo, did it just say no, is its report current, is
    // it busy, is it full.
    static Maybe<string> WhyNot(ServerLink server, string name, IReadOnlyDictionary<Guid, DateTimeOffset> skippedUntil,
        Maybe<string> needsOs, DateTimeOffset now)
    {
        if (server.Status.State != LinkState.Connected) return $"{name} is unreachable";
        if (!server.Offers(LinkFeatures.HostedStart)) return $"{name} does not take starts (its server role is off or its Deskbar is too old)";
        if (needsOs.TryGetValue(out var os) && !string.Equals(OsOf(server), os, StringComparison.OrdinalIgnoreCase))
            return $"{name} runs {OsOf(server)} and this repo needs {os}";
        if (skippedUntil.TryGetValue(server.Id, out var until) && until > now) return $"{name} could not take this start just now";
        if (server.Load.HasNoValue || server.LoadAt is null) return $"{name} has sent no load report yet";
        if (now - server.LoadAt.Value > ServerLoadViews.Stale) return $"{name} has sent no load report lately";
        var load = server.Load.Value;
        if (load.Busy is not null) return Inv($"{name} is busy (CPU {load.Cpu:0}%, memory {MemoryPercent(load):0}%)");
        if (load.ClaudeWorking >= load.Cap)
            return Inv($"{name} has {load.ClaudeWorking} session{(load.ClaudeWorking == 1 ? "" : "s")} working, its cap");
        return Maybe<string>.None;
    }

    /// <summary>The candidates, best first: most free memory, then lower CPU, then the machine name.</summary>
    public static IReadOnlyList<ServerLink> Ordered(IEnumerable<ServerLink> candidates) =>
        candidates
            .OrderByDescending(s => s.Load.Map(load => load.MemoryTotal - load.MemoryUsed).GetValueOrDefault(0))
            .ThenBy(s => s.Load.Map(load => load.Cpu).GetValueOrDefault(100))
            .ThenBy(NameOf, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// Why this PC may not take an overflow start now, or none when it may: overflow off, an average at or over its line
    /// (an unknown average counts as under), or its sessions in a turn at the overflow cap.
    /// </summary>
    public static Maybe<string> WhyNotHere(ThisPcLoad load, OverflowSettings overflow)
    {
        if (!overflow.On) return "overflow to this PC is off";
        var over = new[]
        {
            load.Cpu.Where(cpu => cpu >= overflow.Cpu).Map(cpu => Inv($"CPU {cpu:0}%")),
            load.Memory.Where(memory => memory >= overflow.Memory).Map(memory => Inv($"memory {memory:0}%")),
        }.Where(m => m.HasValue).Select(m => m.Value).ToList();
        if (over.Count > 0) return $"this PC is over its overflow line ({string.Join(", ", over)})";
        if (load.SessionsInTurn >= overflow.Sessions)
            return Inv($"this PC has {load.SessionsInTurn} session{(load.SessionsInTurn == 1 ? "" : "s")} working, its overflow cap");
        return load.WouldWait.Map(why => $"this PC would hold it ({why})");
    }

    // "Waits for a server: IT-PC094 is busy (CPU 92%, memory 40%), VPS-1 is unreachable, this PC is over its overflow line
    // (memory 74%)." A named place waits for that name instead of "a server".
    static string WaitLine(WantedPlace wanted, IReadOnlyList<ServerVerdict> verdicts, Maybe<string> here)
    {
        var reasons = verdicts.Where(v => v.Listed).Select(v => v.WhyNot.GetValueOrDefault("")).Where(r => r.Length > 0)
            .Concat(here.HasValue ? [here.Value] : Array.Empty<string>())
            .ToList();
        // A machine is named as it calls itself ("it-pc094" typed, "IT-PC094" shown); a label as it was typed.
        // A label this PC carries waits for any machine with it, this PC included, so the line names the label, not a server.
        var what = wanted.HereToo ? $"a machine with label {wanted.Name}"
            : wanted.Kind == WantedKind.Named
                ? verdicts.Where(v => Names(v.Server, wanted.Name)).Select(v => NameOf(v.Server)).FirstOrDefault() ?? wanted.Name
                : "a server";
        var none = verdicts.Count == 0
            ? wanted.Kind == WantedKind.Named ? $"no paired server is called {wanted.Name} or has that label" : "no server is paired"
            : "";
        return $"Waits for {what}: {string.Join(", ", (none.Length > 0 ? [none] : Array.Empty<string>()).Concat(reasons))}.";
    }

    /// <summary>
    /// A waiting line with its numbers taken out (review finding 8): two lines with the same reasons and other readings
    /// give the same text here, so a line is rewritten (a tasks.json save, a bar rebuild, a trace line) when a reason
    /// changes, and for new numbers only now and then.
    /// </summary>
    // Only readings go: percents and counts of sessions working. Digits in a machine name stay, so a line that moves from
    // IT-PC094 to IT-PC095 is a new line.
    public static string ReasonsOf(string line) =>
        System.Text.RegularExpressions.Regex.Replace(line, @"\d+(\.\d+)?(?=%)|\b\d+(?= sessions? working)", "#");

    /// <summary>The name a server goes by in a line: the machine its Welcome gave, else the one it gave at pairing.</summary>
    public static string NameOf(ServerLink server) => server.Status.PeerMachine ?? server.Machine;

    /// <summary>
    /// A server's labels for matching: the ones its person gave it (HostInfo.Labels, `remote labels`) and its OS, so
    /// "windows" and "linux" work as labels with no setting. A server whose Welcome carried no HostInfo is Windows.
    /// </summary>
    public static IReadOnlyList<string> LabelsOf(ServerLink server) =>
        server.Host.Map(host => host.Labels.AsEnumerable()).GetValueOrDefault([]).Append(OsOf(server)).ToList();

    /// <summary>Whether a machine name or label names this server, case ignored.</summary>
    public static bool Matches(ServerLink server, string nameOrLabel) =>
        Names(server, nameOrLabel) || LabelsOf(server).Contains(nameOrLabel.Trim(), StringComparer.OrdinalIgnoreCase);

    // Whether the word names this one server: one of its machine names, or its id (the pin "Restart on" writes when the
    // machine name could mean another server or a keyword, SessionMove.PinFor).
    static bool Names(ServerLink server, string word) =>
        NamesOf(server).Contains(word.Trim(), StringComparer.OrdinalIgnoreCase)
        || Guid.TryParse(word.Trim(), out var id) && id == server.Id;

    /// <summary>Every name a server is known by: at pairing, in its Welcome, in its HostInfo (SessionMove matches on these).</summary>
    public static IEnumerable<string> NamesOf(ServerLink server) =>
        new[] { server.Machine, server.Status.PeerMachine, server.Host.Map(h => h.Machine).GetValueOrDefault() }
            .OfType<string>()
            .Where(n => n.Length > 0);

    static string OsOf(ServerLink server) => server.Host.Map(h => h.Os).GetValueOrDefault(HostOs.Windows);

    static double MemoryPercent(HostLoad load) => load.MemoryTotal <= 0 ? 0 : 100.0 * load.MemoryUsed / load.MemoryTotal;

    static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
