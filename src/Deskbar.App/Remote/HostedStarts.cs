using System.Collections.Immutable;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;

namespace Deskbar.App.Remote;

// THE CLIENT SENDS A TASK'S START TO THE PAIRED SERVER (remote sessions step 3, plan
// docs/superpowers/plans/2026-12-10-remote-sessions-step3.md, PR C; the server's half is RemoteHosting).
//
// ClaudeSessions.Start asks Take first, for every start that passed its one-per-task checks. When the task's repo is set to
// run on the server (`remote run-on`, AppState.SessionHosts), or on the server while this PC is busy and it is, the start
// leaves the local path: the folder is checked (pushed and clean, SessionHosting.Folder), and a StartHosted waits here,
// keyed by task, outside the local queue and its cap. A folder that cannot go is started on this PC after all, with the
// reason in the task's status line.
//
// The start is idempotent on the server (RemoteHosting, plan R2), so it is simply sent again, every half minute while the
// link is up, until a row for the task comes back:
// - running with its session id: the session joins the task, marked with the server's id (TaskSession.Host), which every
//   local sweep then leaves alone;
// - refused: the reason goes in the status line and the next send waits two minutes;
// - ended, after a starting row was seen (so it is this start's record, not an older one): the session joins as ended if
//   it was ever listed, and the start is over either way. Sending again would start the task once more on every pass.
// Only the server's rows end a hosted session: one the server lists as ended, or one missing from the rows altogether,
// since the rows carry every record the server keeps (plan R12). Never its absence from this PC's own list.
//
// A waiting start is dropped when it no longer applies: the setting now says this PC, the task closed or got a session
// of its own here, or this PC is no longer paired (with any server, or with the one the start was sent to).
//
// Several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, PR 1): each entry remembers the
// server it was first sent to and keeps going to that one, since the start is idempotent only on the server that has it;
// sending it to a second server could start the task twice. Until placement (PR 3) picks a server, a start not sent yet
// goes to the first paired server that is connected and offers hosted starts, which with one server is that server. The
// rows are kept per server, and each server's rows end only the sessions that server runs.
//
// Threads: every method runs on the UI thread (the tasks belong to it; ClaudeSessions.Start is only called there). Rows and
// link changes arrive on pool threads and are moved to `ui` at once; git's awaits come back through the UI's context.
public sealed class HostedStarts : IDisposable
{
    /// <summary>What Start answers for a start that went to the server: no local session id to attach to.</summary>
    public const string Sent = "sent-to-server";

    static readonly TimeSpan Resend = TimeSpan.FromSeconds(30);
    static readonly TimeSpan AfterRefusal = TimeSpan.FromMinutes(2);
    static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    readonly WorkspaceManager manager;
    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly IGit git;
    readonly Func<Maybe<string>> busyHold;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();
    ImmutableDictionary<Guid, Entry> entries = ImmutableDictionary<Guid, Entry>.Empty;
    // Starts in their git checks, before they have an entry (review finding 7): a second start of the task in that window
    // gets the first one's answer instead of running the checks, and maybe a start here, again.
    ImmutableDictionary<Guid, Task<Result<string>>> checking = ImmutableDictionary<Guid, Task<Result<string>>>.Empty;

    // Where a waiting start is: sent and not answered yet, being started there, or refused (with the refusal's time on the
    // server, so each refusal is said once).
    enum Phase { Waiting, Starting, Refused }

    // One start waiting for the server: what is sent, the local folder (the session joins with it), when to send next, its
    // phase, the last status line written (so a line is written once per change), and the server it was sent to (null
    // until the first send).
    sealed record Entry(StartHosted Start, string Folder, DateTimeOffset NextSend, Phase Phase, DateTimeOffset? Refused, string Line,
        Guid? Server = null);

    public HostedStarts(WorkspaceManager manager, TaskService tasks, IRemoteLink link, IGit git, Func<Maybe<string>> busyHold,
        IScheduler ui, Action<string> trace)
    {
        this.manager = manager;
        this.tasks = tasks;
        this.link = link;
        this.git = git;
        this.busyHold = busyHold;
        this.ui = ui;
        this.trace = trace;
        subscriptions.Add(link.FromServer.Of<HostedRows>().ObserveOn(ui).Subscribe(m => Rows(m.Server, m.Message)));
        subscriptions.Add(link.Changed.Select(_ => System.Reactive.Unit.Default)
            .Merge(Observable.Interval(Tick, ui).Select(_ => System.Reactive.Unit.Default))
            .ObserveOn(ui).Subscribe(_ => SendDue()));
    }

    /// <summary>
    /// The start, when it goes to the server; none when it starts here. <paramref name="here"/> starts it on this PC, for a
    /// folder the server cannot have (SessionHosting.Folder).
    /// </summary>
    public Maybe<Task<Result<string>>> Take(TaskItem task, string folder, Maybe<string> model, Func<Task<Result<string>>> here)
    {
        // A start already SENT is coming, whatever the setting says now: the server got it and starts it (its start is
        // idempotent, nothing takes it back), so a start here would be the task's second session (report
        // Deskbar-reports#78, fault 1).
        if (InFlight(task.Id))
        {
            trace($"hosted starts: {task.Id} was sent to the server already; no second start here");
            return Task.FromResult(Result.Success(Sent));
        }
        var busy = busyHold().HasValue;
        if (!SessionHosting.ToServer(SessionHosting.Of(manager.State.SessionHosts, folder), busy))
        {
            // Said in the trace whenever any repo is set to run elsewhere (report Deskbar-reports#78, fault 3): a start that
            // was meant for the server and stays here would otherwise leave no sign at all. Quiet with no setting at all,
            // which is every start on a PC that never paired.
            if (manager.State.SessionHosts is { Count: > 0 } hosts)
                trace($"hosted starts: {task.Id} starts here, {SessionHosting.WhyHere(hosts, folder, busy)}");
            // Starting here now: a start still waiting for the server would otherwise put a second session on the task
            // once the link came up (review finding 3).
            Drop(task.Id, "the setting now starts it on this PC");
            return Maybe<Task<Result<string>>>.None;
        }
        if (checking.TryGetValue(task.Id, out var already)) return already;
        // One start per task, as on this PC: one already waiting, or a live session on the server, is the answer.
        if (entries.ContainsKey(task.Id) || task.Sessions.Any(s => s is { Hosted: true, IsLive: true }))
            return Task.FromResult(Result.Success(Sent));
        var queued = Queue(task, folder, model, here);
        if (!queued.IsCompleted) checking = checking.SetItem(task.Id, queued);
        return queued;
    }

    async Task<Result<string>> Queue(TaskItem task, string folder, Maybe<string> model, Func<Task<Result<string>>> here)
    {
        Result<HostedFolder> hosted;
        try
        {
            hosted = SessionHosting.Folder(folder, manager.State.ReposFolder, await Facts(folder));
        }
        finally
        {
            checking = checking.Remove(task.Id);
        }
        if (hosted.IsFailure)
        {
            trace($"hosted starts: {task.Id} starts here: {hosted.Error}");
            tasks.SetStatusLine(task.Id, $"Started on this PC: {hosted.Error}").TapError(e => trace($"hosted starts: no status line on {task.Id}: {e}"));
            return await here();
        }
        var start = new StartHosted(task.Id, task.Title, hosted.Value,
            ClaudeStart.Arguments(task, model.GetValueOrDefault(manager.State.ClaudeTaskModelInEffect)).ToValueList(),
            // The briefing and the task record are carried from step 4, which gives the session its task on the server.
            "", "");
        entries = entries.SetItem(task.Id, new Entry(start, folder, ui.Now, Phase.Waiting, null, ""));
        // A new start: an older send's note (lapsed, or Take would have answered Sent) goes, so this start's first send is
        // stamped afresh (see `sent`).
        sent = sent.Remove(task.Id);
        trace($"hosted starts: {task.Id} waits for the server ({hosted.Value.Origin}, {hosted.Value.Relative ?? "outside the repos folder"}, {hosted.Value.Branch})");
        SendDue();
        return Result.Success(Sent);
    }

    // The folder's git facts, each read on its own; a failure reads as "none" and SessionHosting.Folder says what is missing.
    async Task<SessionHosting.FolderFacts> Facts(string folder)
    {
        var origin = await git.Run(folder, "remote", "get-url", "origin");
        var upstream = await git.Run(folder, "rev-parse", "--abbrev-ref", "--symbolic-full-name", "@{u}");
        // Tracked files only (server-first placement PR 3): untracked scratch files in a main checkout kept every task of its
        // repo on this PC, and the server's clone has no use for them anyway.
        var status = await git.Run(folder, "status", "--porcelain", "--untracked-files=no");
        var ahead = upstream.IsSuccess ? await git.Run(folder, "rev-list", "--count", "@{u}..HEAD") : Result.Success("0");
        return new SessionHosting.FolderFacts(
            origin.IsSuccess && origin.Value.Trim().Length > 0 ? origin.Value.Trim() : Maybe<string>.None,
            upstream.IsSuccess && upstream.Value.Trim().Length > 0 ? upstream.Value.Trim() : Maybe<string>.None,
            status.IsFailure || status.Value.Trim().Length > 0,
            ahead.IsSuccess && int.TryParse(ahead.Value.Trim(), out var n) ? n : 0);
    }

    // Starts that no longer apply go; every start whose time has come is sent while the link to its server is up.
    void SendDue()
    {
        var servers = link.Servers;
        // No server paired at all. While the stored pairings cannot be read the list is empty too, but nothing was
        // unpaired, so the starts wait for the read to succeed (as they waited while the one client had a problem).
        if (servers.Count == 0 && link.PairingsProblem.HasNoValue)
            entries.Keys.ToList().ForEach(id => Drop(id, "this PC is no longer paired with a server", say: true));
        foreach (var entry in entries.Values.ToList())
        {
            var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == entry.Start.TaskId);
            if (task is null || !task.IsOpen || task.Sessions.Any(s => s is { IsLive: true, Hosted: false }))
            {
                Drop(entry.Start.TaskId, task is null ? "the task is gone" : !task.IsOpen ? "the task is closed" : "it got a session on this PC");
                continue;
            }
            var target = Target(entry, servers);
            if (target.HasNoValue)
            {
                // Sent to a server since unpaired (an empty list is handled above). Its rows can no longer come.
                if (entry.Server is not null && servers.Count > 0)
                    Drop(entry.Start.TaskId, "this PC is no longer paired with the server it was sent to", say: true);
                continue;
            }
            var server = target.Value;
            var status = server.Status;
            var up = server.Offers(LinkFeatures.HostedStart);
            // The waiting line is the waiting phase's only: once the server said starting or refused, its line stands.
            if (entry.Phase == Phase.Waiting)
                Line(entry.Start.TaskId, !up
                    ? status.State == LinkState.Connected
                        ? $"Waits for the server: {status.PeerMachine ?? "the other PC"} runs a Deskbar that cannot start sessions yet."
                        : "Waits for the server: not connected."
                    : $"Waits for {status.PeerMachine ?? "the other PC"} to start it.");
            if (!up || entry.NextSend > ui.Now) continue;
            entries = entries.SetItem(entry.Start.TaskId, Current(entry.Start.TaskId) with { NextSend = ui.Now + Resend, Server = server.Id });
            // Noted before the first send goes, on the UI thread: from here the server may start it at any moment (see
            // `sent`). The FIRST send only (review of this fix): resends every 30 s, or two minutes after a refusal, would
            // keep the note fresh for good, and a repo turned back to this PC could then never start here again.
            if (!sent.ContainsKey(entry.Start.TaskId)) sent = sent.SetItem(entry.Start.TaskId, (server.Id, ui.Now));
            _ = Send(server.Id, entry.Start);
        }
    }

    // The server a start goes to: the one it was sent to before, while it is still paired; otherwise the first connected
    // server that offers hosted starts, else the first paired one (whose state the waiting line then describes). None
    // when the start's server is no longer paired, or no server is.
    static Maybe<ServerLink> Target(Entry entry, IReadOnlyList<ServerLink> servers) =>
        entry.Server is { } sent
            ? servers.Find(sent)
            : Maybe.From(servers.FirstOrDefault(s => s.Offers(LinkFeatures.HostedStart)) ?? servers.FirstOrDefault());

    async Task Send(Guid server, StartHosted start)
    {
        var sent = await link.ToServer(server, start);
        if (sent.IsFailure) trace($"hosted starts: {start.TaskId} not sent: {sent.Error}");
    }

    // The words for a server in a status line, as before several servers: its machine as its Welcome gave it, or the
    // fallback while it is not connected (or not paired).
    string MachineOf(Guid server, string fallback) =>
        link.Servers.Find(server).Match(s => s.Status.PeerMachine ?? fallback, () => fallback);

    // ---- for the hosted calls (remote sessions step 4, HostedCallRunner) ----

    // The last rows each paired server sent, by server id (UI thread). A client restart loses `entries`, which live in
    // memory only, so a session the server runs for a task can only be told from the rows then (review V11).
    ImmutableDictionary<Guid, HostedRows> latest = ImmutableDictionary<Guid, HostedRows>.Empty;

    /// <summary>
    /// Whether a start of this task is still waiting here (it has an entry) for this server: the one it was sent to, or
    /// any server while it has not been sent yet; or was sent to this server and its session has not joined yet (InFlight,
    /// report Deskbar-reports#78, fault 4: the session's first calls come before the row that names it).
    /// </summary>
    public bool WaitsFor(Guid taskId, Guid server) =>
        (entries.TryGetValue(taskId, out var entry) && (entry.Server is null || entry.Server == server)) || InFlightTo(taskId, server);

    /// <summary>
    /// Whether a start of this task is on its way to the server: in its git checks, waiting here (an entry), or sent and not
    /// answered yet even if its entry has gone since (InFlight). Pickup starts no such task here (report
    /// Deskbar-reports#78, fault 1), and HostedCallRunner takes the first calls of its session (fault 4).
    /// </summary>
    public bool Waits(Guid taskId) => entries.ContainsKey(taskId) || checking.ContainsKey(taskId) || InFlight(taskId);

    // SENT AND NOT ANSWERED (report Deskbar-reports#78, faults 1 and 4). The server starts a start it got whatever this PC
    // does next, and its session's first hook calls can come before the row that names it: on the first real try the calls
    // came at 21:56:04 and the answer at 21:56:15. The entry alone could not cover that: it goes when the task gets a
    // session here or the setting turns to this PC, and the calls were then refused as from a session this PC never sent.
    // So each send is noted here, by task, and the note holds until its session joins (Join) or SentHolds passes, long
    // enough for a clone and a `claude --bg` on the server. A refused or ended row does not clear it: the rows carry every
    // record the server keeps, an older run's included (review finding 1), so such a row may not be this send's answer.
    static readonly TimeSpan SentHolds = TimeSpan.FromMinutes(5);
    // By task: the server it went to and when it first went.
    ImmutableDictionary<Guid, (Guid Server, DateTimeOffset At)> sent = ImmutableDictionary<Guid, (Guid Server, DateTimeOffset At)>.Empty;

    bool InFlight(Guid taskId) => sent.TryGetValue(taskId, out var note) && ui.Now - note.At < SentHolds;

    // In flight to this server in particular: only its rows and its session's calls answer it.
    bool InFlightTo(Guid taskId, Guid server) => InFlight(taskId) && sent[taskId].Server == server;

    /// <summary>Whether this server's latest rows say it runs this session for this task.</summary>
    public bool Runs(Guid taskId, string sessionId, Guid server) =>
        latest.TryGetValue(server, out var rows)
        && rows.Rows.Any(r => r.TaskId == taskId && r.SessionId == sessionId && r.State is HostedState.Running or HostedState.Starting);

    /// <summary>
    /// Whether this server keeps a record of this session in any state (remote sessions step 5, part A: HostedActSender
    /// sends a comment, stop or end only for a session its server still knows), or none while no rows have come from that
    /// server since this PC's Deskbar started, when nothing can be told yet.
    /// </summary>
    public Maybe<bool> Knows(Guid server, string sessionId) =>
        latest.TryGetValue(server, out var rows) ? rows.Rows.Any(r => r.SessionId == sessionId) : Maybe<bool>.None;

    // The load each server last reported, by server (UI thread).
    ImmutableDictionary<Guid, (Maybe<DateTimeOffset> Spell, string Why, bool Measuring)> loads =
        ImmutableDictionary<Guid, (Maybe<DateTimeOffset> Spell, string Why, bool Measuring)>.Empty;

    /// <summary>
    /// The server's machine-busy state as it last reported it (part B): its spell's start in this PC's time (none while it is
    /// calm), why, and whether it is still measuring. None for a server that sent no load (an older one, or none yet).
    /// </summary>
    // Only while the server is connected (review of the branch): a server that went away says nothing about its load now,
    // and its last busy spell would go on pausing its sessions.
    public Maybe<(Maybe<DateTimeOffset> Spell, string Why, bool Measuring)> LoadOf(Guid server) =>
        loads.TryGetValue(server, out var load)
            && link.Servers.FirstOrDefault(s => s.Id == server) is { Status.State: LinkState.Connected }
            ? load
            : Maybe<(Maybe<DateTimeOffset>, string, bool)>.None;

    /// <summary>
    /// The keep-warm facts the server sent for this session on its latest rows (remote sessions step 5, part B), none until
    /// a row with them comes.
    /// </summary>
    public Maybe<HostedWarmth> WarmthOf(Guid server, string sessionId) =>
        latest.TryGetValue(server, out var rows) && rows.Rows.FirstOrDefault(r => r.SessionId == sessionId)?.Warmth is { } facts
            ? facts
            : Maybe<HostedWarmth>.None;

    /// <summary>
    /// Whether the server's latest rows say this session is running and busy (Deskbar task 5602b339): the task page's
    /// Working for a session that this PC's own list never shows (TaskViews.SessionList).
    /// </summary>
    public bool Busy(string sessionId) =>
        latest.Values.SelectMany(rows => rows.Rows).Any(r => r.SessionId == sessionId && r.Busy && r.State is HostedState.Running);

    /// <summary>
    /// The session joined to its task now, on its first call, before the rows name it (they do only after the server's
    /// next poll, up to 15 s later, and the session's SessionStart comes first). With the waiting start's folder when there
    /// is one, otherwise (a restart lost it) the folder of the task's last session. A session already on the task is left.
    /// </summary>
    public void JoinEarly(Guid taskId, string sessionId, Guid server)
    {
        if (tasks.Board.Tasks.Any(t => t.Id == taskId && t.Sessions.Any(s => s.Id == sessionId))) return;
        var machine = MachineOf(server, "the other PC");
        var folder = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId)?.Sessions.MaxBy(s => s.Joined)?.Folder ?? "";
        var entry = entries.TryGetValue(taskId, out var waiting)
            ? waiting
            : new Entry(new StartHosted(taskId, "", new HostedFolder(null, "", null), [], "", ""), folder, ui.Now, Phase.Starting, null, "");
        Join(entry, sessionId, server, machine, running: true);
    }

    // One server's records: joins, refusals, ends. A waiting start is touched only by the rows of the server it was sent
    // to (or of any server before it was sent, as with one server), and a session only by the rows of the server that runs
    // it, so one server's records never end another's sessions.
    void Rows(Guid server, HostedRows rows)
    {
        // The last call's moment rebuilt in this PC's time from its age (HostedWarmth.LastAgoMs): keep-warm judges it against
        // this PC's clock, and a server a few minutes off would otherwise make every round late or early.
        rows = rows with
        {
            Rows = rows.Rows.Select(row => row.Warmth is { Last: { } last, LastAgoMs: { } ago } facts
                ? row with { Warmth = facts with { Last = last with { At = ui.Now - TimeSpan.FromMilliseconds(ago) } } }
                : row).ToValueList(),
        };
        latest = latest.SetItem(server, rows);
        // The server's load (part B): its spell's start in this PC's time, kept while the spell lasts so it does not drift
        // with each set of rows (the pause is once per spell, judged against this start).
        loads = loads.SetItem(server, rows.Load is { BusyForMs: { } busyFor } load
            ? (Spell: loads.TryGetValue(server, out var before) && before.Spell.HasValue ? before.Spell : Maybe.From(ui.Now - TimeSpan.FromMilliseconds(busyFor)),
                load.Why, load.Measuring)
            : (Spell: Maybe<DateTimeOffset>.None, rows.Load?.Why ?? "", rows.Load?.Measuring ?? false));
        if (rows.Load is null) loads = loads.Remove(server);
        var machine = MachineOf(server, "the other PC");
        foreach (var row in rows.Rows)
        {
            if (!entries.TryGetValue(row.TaskId, out var entry) || entry.Server is { } sentTo && sentTo != server)
            {
                // A sent start whose entry went before the answer (the task got a session here meanwhile, or the setting
                // turned to this PC): its session runs on the server all the same, so it joins the task as the server's
                // rather than running there unseen, every call of it refused (report Deskbar-reports#78, fault 4).
                // Not onto a closed task (review of this fix): its entry went because it closed, and a closed task holds
                // no live session.
                if (row is { State: HostedState.Running, SessionId: { Length: > 0 } running } && InFlightTo(row.TaskId, server)
                    && tasks.Board.Tasks.Any(t => t.Id == row.TaskId && t.IsOpen))
                {
                    JoinEarly(row.TaskId, running, server);
                    continue;
                }
                // A hosted session that had ended runs again: a comment from this PC resumed it there (step 5, part A,
                // HostedActSender). It joins its task again as the server's, so the task shows it working and the next
                // comment takes the live road. Not one the user ended (nothing brings that back on its own), nor onto a
                // closed task.
                if (row is { State: HostedState.Running, SessionId: { Length: > 0 } back } && EndedHosted(row.TaskId, back, server))
                {
                    trace($"hosted starts: {row.TaskId}'s session {back} runs again on {machine}");
                    var folder = tasks.Board.Tasks.First(t => t.Id == row.TaskId).Sessions.Last(s => s.Id == back).Folder;
                    tasks.Join(row.TaskId, tasks.NewSession(back, folder) with { Host = server })
                        .TapError(e => trace($"hosted starts: {row.TaskId} could not take {back} back: {e}"));
                    continue;
                }
                if (row is { State: HostedState.Ended, SessionId: { Length: > 0 } ended } && LiveHosted(row.TaskId, ended))
                {
                    trace($"hosted starts: {row.TaskId}'s session {ended} ended on {machine}");
                    tasks.SessionEnded(ended);
                }
                continue;
            }
            switch (row.State)
            {
                case HostedState.Running when row.SessionId is { Length: > 0 } sessionId:
                    Join(entry, sessionId, server, machine, running: true);
                    break;
                case HostedState.Starting when entry.Phase != Phase.Starting:
                    entries = entries.SetItem(row.TaskId, entry with { Phase = Phase.Starting });
                    Line(row.TaskId, $"Starting on {machine}…");
                    break;
                case HostedState.Refused when row.Since != entry.Refused:
                    entries = entries.SetItem(row.TaskId, entry with { Phase = Phase.Refused, Refused = row.Since, NextSend = ui.Now + AfterRefusal });
                    Line(row.TaskId, $"{machine} did not start it: {row.Problem} Tried again in two minutes.");
                    break;
                // An ended record counts only once this start was seen starting: before that it is an older run's (review
                // finding 1). Sending again would start the task anew on every pass.
                case HostedState.Ended when entry.Phase == Phase.Starting:
                    if (row.SessionId is { Length: > 0 } endedId && !tasks.Board.Tasks.Any(t => t.Id == row.TaskId && t.Sessions.Any(s => s.Id == endedId)))
                        Join(entry, endedId, server, machine, running: false);
                    else
                        Drop(row.TaskId, $"its session on {machine} ended before it was seen running", say: true);
                    break;
            }
        }
        // The rows carry every record the server keeps (plan R12), so a live hosted session none of them names is over: its
        // record was dropped a day after it ended, or the server lost its file, or this PC paired another server (review
        // finding 2). Without this the task would hold a live session nothing could ever end. With several servers that
        // means this server's sessions, and those of a server no longer paired (finding 2 again: nobody else's rows can
        // end them); a session of another paired server is that server's rows' business.
        var paired = link.Servers.Select(s => s.Id).ToHashSet();
        bool Answers(Guid host) => host == server || !paired.Contains(host);
        var named = rows.Rows.Where(r => r.SessionId is not null).Select(r => r.SessionId!).ToHashSet();
        // A session its first call joined early (JoinEarly) is named by no row until the server's next poll learns its id;
        // a starting or running row of its task without a session id stands for it meanwhile (step 4, plan PR A item 5).
        var unnamed = rows.Rows.Where(r => r.SessionId is null && r.State is HostedState.Starting or HostedState.Running)
            .Select(r => r.TaskId).ToHashSet();
        tasks.Board.Tasks
            .Where(t => !unnamed.Contains(t.Id))
            .SelectMany(t => t.Sessions.Where(s => s is { Hosted: true, IsLive: true } && Answers(s.Host.Value) && !named.Contains(s.Id))
                .Select(s => (Task: t.Id, s.Id)))
            .ToList()
            .ForEach(gone =>
            {
                trace($"hosted starts: {gone.Task}'s session {gone.Id} is not among {machine}'s records any more; ended");
                tasks.SessionEnded(gone.Id);
            });
    }

    bool EndedHosted(Guid taskId, string sessionId, Guid server) =>
        tasks.Board.Tasks.Any(t => t.Id == taskId && t.IsOpen
            && t.Sessions.Any(s => s.Id == sessionId && s.Host == server && !s.IsLive && !s.EndedByUser)
            && !t.Sessions.Any(s => s.Id == sessionId && s.IsLive));

    bool LiveHosted(Guid taskId, string sessionId) =>
        tasks.Board.Tasks.Any(t => t.Id == taskId && t.Sessions.Any(s => s is { Hosted: true, IsLive: true } && s.Id == sessionId));

    // The session joins its task marked with the server that runs it (TaskSession.Host), which every local sweep then leaves
    // alone. The id comes from the pairing, so it is known even before the server's Welcome.
    void Join(Entry entry, string sessionId, Guid server, string machine, bool running)
    {
        entries = entries.Remove(entry.Start.TaskId);
        sent = sent.Remove(entry.Start.TaskId);
        var session = tasks.NewSession(sessionId, entry.Folder) with { Host = server };
        tasks.Join(entry.Start.TaskId, session)
            .Tap(() =>
            {
                if (!running) tasks.SessionEnded(sessionId);
                tasks.SetStatusLine(entry.Start.TaskId, running ? $"Running on {machine}." : $"Ran on {machine} and ended.");
            })
            .TapError(e => trace($"hosted starts: {entry.Start.TaskId} could not join {sessionId}: {e}"));
        trace($"hosted starts: {entry.Start.TaskId} {(running ? "runs" : "ran")} on {machine} as {sessionId}");
    }

    // A waiting start that no longer applies. `say` puts why in the status line, for the ends the person should know about;
    // the others are replaced by what made them go (a start here, a closed task).
    void Drop(Guid taskId, string why, bool say = false)
    {
        if (!entries.ContainsKey(taskId)) return;
        entries = entries.Remove(taskId);
        trace($"hosted starts: {taskId} no longer waits for the server: {why}");
        if (say) tasks.SetStatusLine(taskId, $"Not started on the other PC: {why}.").TapError(e => trace($"hosted starts: no status line on {taskId}: {e}"));
    }

    Entry Current(Guid taskId) => entries[taskId];

    // The task's status line, written once per change.
    void Line(Guid taskId, string line)
    {
        if (!entries.TryGetValue(taskId, out var entry) || entry.Line == line) return;
        entries = entries.SetItem(taskId, entry with { Line = line });
        tasks.SetStatusLine(taskId, line).TapError(e => trace($"hosted starts: no status line on {taskId}: {e}"));
    }

    public void Dispose() => subscriptions.Dispose();
}
