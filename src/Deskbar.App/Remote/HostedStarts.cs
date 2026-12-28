using System.Collections.Immutable;
using System.IO;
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
// ClaudeSessions.Start asks Take first, for every start that passed its one-per-task checks. When placement (below) does not
// say this PC, the start leaves the local path: the folder is checked (SessionHosting.StartFolder: a linked worktree must
// be pushed and clean, a main checkout goes on origin's default branch, task 12bb31f2), and a
// StartHosted waits here, keyed by task, outside the local queue and its cap. A folder that cannot go is started on this PC
// after all, with the reason in the task's status line.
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
// A waiting start is dropped when it no longer applies: the task closed or got a session of its own here, or the server it
// was sent to is no longer paired. One not sent yet that placement now puts on this PC is started here.
//
// Several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, PR 1): each entry remembers the
// server it was sent to and keeps going to that one, since the start is idempotent only on the server that has it;
// sending it to a second server could start the task twice. The rows are kept per server, and each server's rows end only
// the sessions that server runs.
//
// PLACEMENT (the same design, PR 3; SessionPlacement in Core decides, this class acts). Every start through
// ClaudeSessions.Start is placed, not only those of a repo set to the server: the default is now auto, servers first and
// this PC as the overflow. Take places it at once:
//   Here      nothing is kept here: the start goes down this PC's own road (StartHere, its cap and busy hold);
//   Server    the folder is checked and the start sent, as before;
//   Wait      the folder is checked and the start waits here with the placement's line as the task's status line.
// A start not sent yet is placed again on every pass (every 15 s, and on every change of a link or a load report), so it
// goes to whichever machine has room first, this PC included once it is under its overflow line. A refusal from a server
// (busy since its last report, a clone that failed) skips that server for this start for two minutes and places it again
// at once, instead of asking the same server again. A start already SENT stays with its server until it is refused. A
// refusal that is not "not now" (StartRefusals.NotNow: a clone that failed, no access, the server role off) is filed as a
// Deskbar task, and the start goes to another server with room or else to this PC, past any pin or overflow line, rather
// than waiting (Deskbar task b98773f1).
//
// Threads: every method runs on the UI thread (the tasks belong to it; ClaudeSessions.Start is only called there). Rows and
// link changes arrive on pool threads and are moved to `ui` at once; git's awaits come back through the UI's context.
public sealed class HostedStarts : IDisposable
{
    /// <summary>What Start answers for a start that went to the server: no local session id to attach to.</summary>
    public const string Sent = "sent-to-server";

    // A refused row whose Since is this much older than this PC's send cannot be the send's answer (see Rows), however far
    // the two clocks are apart within reason.
    static readonly TimeSpan ClockSlack = TimeSpan.FromMinutes(2);

    static readonly TimeSpan Resend = TimeSpan.FromSeconds(30);
    // How often a waiting line whose reasons stay the same is rewritten for new readings (review finding 8).
    static readonly TimeSpan LineRefresh = TimeSpan.FromMinutes(1);
    static readonly TimeSpan Tick = TimeSpan.FromSeconds(15);

    readonly WorkspaceManager manager;
    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly IGit git;
    // This PC's load against the overflow line (ClaudeSessions.PlacementLoad).
    readonly Func<ThisPcLoad> thisPc;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();
    // The placement check (see the constructor) and the tasks it answered "anywhere" for in this run (UI thread). "This PC"
    // needs no memory: it pins the task.
    readonly Func<TaskItem, Task<Maybe<PlacementNeed>>>? checkPlace;
    readonly Func<IReadOnlyList<string>>? logins;
    // The servers' Claude logins (HostedRows.Logins, Deskbar task ca4f20b4): handed to keep and approve here, and the last
    // set seen from each server (UI thread), so they go only when a server's set changes, not after every poll.
    readonly Action<IReadOnlyCollection<string>>? serverLogins;
    ImmutableDictionary<Guid, ValueList<string>> loginsSeen = ImmutableDictionary<Guid, ValueList<string>>.Empty;
    ImmutableHashSet<Guid> placeChecked = [];
    // The tasks started on this PC by another road while their check ran (Take's "this PC by the setting" branch).
    ImmutableHashSet<Guid> superseded = [];
    // Where the waiting starts and the unanswered sends are kept across a restart (HostedStartsSaved); none keeps them in
    // memory only. `restart` asks for a saved start again (ClaudeSessions.Start), and `lastSaved` is what was last written.
    readonly string? savedFile;
    readonly Action<TaskItem, string, bool> restart;
    // This PC's road for a restored pinned start that placement later puts here (ClaudeSessions.StartSavedHere): the Here
    // delegate of an entry cannot be saved, so it is made again from the task, its folder and whether it was a click.
    readonly Func<TaskItem, string, bool, Task<Result<string>>> hereAgain;
    // Whether ClaudeSessions' first good list read has settled (ClaudeSessions.SettledForStarts): before it, this PC's load
    // and running count are not known, and every restored start would place here at once (second review, finding 1).
    readonly Func<bool> settled;
    // Where an earlier session of a task keeps its transcript on this PC (ClaudeSessions.TranscriptOf), for the work folders
    // a fresh start checks (StartFolder). None reads no transcript, and only the sessions' own folders are checked.
    readonly Func<TaskSession, Maybe<string>> transcriptOf;
    readonly Func<string, bool> waitsHere;
    // When this run began, for the fallbacks that stop a silent server holding starts for good (ServerLoadViews.Stale).
    readonly DateTimeOffset began;
    // The starts that waited for a server when the app closed and were not asked for again yet (see Restore). Waits answers
    // for them, so pickup and a capped start leave their tasks alone meanwhile; they are saved again as waiting.
    ImmutableDictionary<Guid, SavedHostedStart> restoring = ImmutableDictionary<Guid, SavedHostedStart>.Empty;
    string? lastSaved;
    // His click on a task whose start is still in its git checks (review finding 3): the start that comes out of them is his.
    ImmutableDictionary<Guid, Func<Task<Result<string>>>> clickedWhileChecking = ImmutableDictionary<Guid, Func<Task<Result<string>>>>.Empty;
    // Every server seen paired since this run began: a hosted session of one of them that is no longer paired has ended
    // (review finding 4). Only servers once seen count, so a list not read yet at startup ends nothing.
    ImmutableHashSet<Guid> seenPaired = [];
    ImmutableDictionary<Guid, Entry> entries = ImmutableDictionary<Guid, Entry>.Empty;
    // Starts in their git checks, before they have an entry (review finding 7): a second start of the task in that window
    // gets the first one's answer instead of running the checks, and maybe a start here, again.
    ImmutableDictionary<Guid, Task<Result<string>>> checking = ImmutableDictionary<Guid, Task<Result<string>>>.Empty;

    // Where a waiting start is: not sent or sent and not answered yet, or being started there. A refusal puts it back to
    // Waiting and places it again (Rows); Entry.RefusedSince keeps each server's refusal time, so each refusal counts once.
    enum Phase { Waiting, Starting }

    // One start waiting for the server: what is sent, the local folder (the session joins with it), when to send next, its
    // phase, the last status line written (so a line is written once per change), and the server it was sent to (null
    // until it is sent, and again after that server refused it). The init properties are placement's (PR 3):
    //   Clicked        his own Start, which goes here at once when no server has room;
    //   Here           the start on this PC (ClaudeSessions.StartHere), for when placement turns to this PC later;
    //   Skipped        servers that refused this start, each until when it is skipped;
    //   SentAt         when it was sent to Server;
    //   RefusedBefore  the Since of the refused record Server already listed for the task when it was sent, so that old
    //                  record, still listed until the server reads the send, is not taken for this send's answer;
    //   SawRows        whether Server's rows have come since the send; the first that do fill RefusedBefore in when it
    //                  could not be known at the send (review finding 10);
    //   LastRefusal    the last refusal's words, for the line when the start ends up here;
    //   RefusedSince   by server, the Since of the last refusal counted, so a refusal still listed is not counted again;
    //   Delivered      whether a send to Server went through; a first send that failed unpins it and skips that server
    //                  for a resend's interval (review finding 9);
    //   LineAt         when the line was last written, for LineRefresh.
    sealed record Entry(StartHosted Start, string Folder, DateTimeOffset NextSend, Phase Phase, string Line, Guid? Server = null)
    {
        public ImmutableDictionary<Guid, DateTimeOffset> RefusedSince { get; init; } = ImmutableDictionary<Guid, DateTimeOffset>.Empty;
        public bool Delivered { get; init; }
        public DateTimeOffset? LineAt { get; init; }
        public bool Clicked { get; init; }
        public Func<Task<Result<string>>>? Here { get; init; }
        public ImmutableDictionary<Guid, DateTimeOffset> Skipped { get; init; } = ImmutableDictionary<Guid, DateTimeOffset>.Empty;
        public DateTimeOffset? SentAt { get; init; }
        public DateTimeOffset? RefusedBefore { get; init; }
        public bool SawRows { get; init; }
        public string LastRefusal { get; init; } = "";
        // A RESTART ON ANOTHER MACHINE (PR 3b, Resume): the one server it resumes on. Only that server's rows answer it (the
        // server it left may still list the session running for a moment), it is never placed here or on another server
        // (it waits for its target instead), and dropping it always says why (review of PR 3b, finding 7).
        public Guid? Target { get; init; }
        // Where the session ran before (second review of PR 3b): the server it left, or none for this PC. A restart its
        // target never takes up puts the session's entries back there (Revert), so it is reachable again.
        public Guid? From { get; init; }
        // How many times the target refused it; at RefusalsToGiveUp the restart is given up (a refusal such as "no access
        // to the repo" does not pass on its own; since Deskbar task b98773f1 such a one gives it up at once).
        public int Refusals { get; init; }
        // A server refused it for a reason other than "not now" (StartRefusals.NotNow): it cannot go there, so with no
        // other server to take it, it starts on this PC instead of waiting (Deskbar task b98773f1, PlaceWaiting).
        public bool Cannot { get; init; }
    }

    // A restart on another machine its target refused this many times "not now" (busy, at its cap) is given up and put back
    // (second review of PR 3b). Any other refusal gives it up at once (Deskbar task b98773f1, Petre 2026-12-14: "if a task
    // can't be started on a remote computer, file a deskbar task and start on the local pc"): such a refusal held task
    // 1ad6d8b4, and the comment that woke it, for four minutes of retries before it carried on where it ran. The session is
    // put back and the refusal filed (FileRefusal) for its cause to be fixed.
    const int RefusalsToGiveUp = 3;

    public HostedStarts(WorkspaceManager manager, TaskService tasks, IRemoteLink link, IGit git, Func<ThisPcLoad> thisPc,
        IScheduler ui, Action<string> trace, string? savedFile = null, Action<TaskItem, string, bool>? restart = null,
        Func<TaskItem, string, bool, Task<Result<string>>>? hereAgain = null, Func<bool>? settled = null,
        Func<TaskSession, Maybe<string>>? transcriptOf = null, Func<string, bool>? waitsHere = null,
        Func<TaskItem, Task<Maybe<PlacementNeed>>>? checkPlace = null, Func<IReadOnlyList<string>>? logins = null,
        Action<IReadOnlyCollection<string>>? serverLogins = null)
    {
        // The logins each server reports with its rows (Deskbar task ca4f20b4), kept and approved on this PC
        // (ClaudeAccountSwitch.ApproveCarried) on the pool, so a session started on a server and moved here or on to another
        // server carries on as the account signed in there. None by default: the rows' logins are ignored, as before.
        this.serverLogins = serverLogins;
        // This PC's Claude logins (ClaudeAccountSwitch.Logins), read on the pool at every send and carried on the start
        // (StartHosted.Logins, Deskbar task db1f200c). None by default: a start carries none and its send stays synchronous,
        // as before (the tests' rig reads its sends right after Take).
        this.logins = logins;
        // Whether an unpinned task needs this PC (PlacementCheck, Deskbar task baf4e710): asked once per task before its
        // first auto start that would leave this PC. None by default: no check, every start placed as before.
        this.checkPlace = checkPlace;
        // Whether words wait in a session's inbox or mid-turn file on THIS PC (CommentInbox.Waiting), so ReadOnServer never
        // marks read a comment still waiting for a session of this PC (Deskbar task e27d08ab, review). None by default: no
        // session of this PC holds anything.
        this.waitsHere = waitsHere ?? (_ => false);
        this.transcriptOf = transcriptOf ?? (_ => Maybe<string>.None);
        this.savedFile = savedFile;
        this.restart = restart ?? ((_, _, _) => { });
        this.hereAgain = hereAgain ?? ((_, _, _) => Task.FromResult(Result.Failure<string>("this PC's road is not wired")));
        this.settled = settled ?? (() => true);
        began = ui.Now;
        this.manager = manager;
        this.tasks = tasks;
        this.link = link;
        this.git = git;
        this.thisPc = thisPc;
        this.ui = ui;
        this.trace = trace;
        subscriptions.Add(link.FromServer.Of<HostedRows>().ObserveOn(ui).Subscribe(m => Rows(m.Server, m.Message)));
        subscriptions.Add(link.Changed.Select(_ => System.Reactive.Unit.Default)
            .Merge(Observable.Interval(Tick, ui).Select(_ => System.Reactive.Unit.Default))
            .ObserveOn(ui).Subscribe(_ => SendDue()));
        Restore();
    }

    // WHAT THE LAST RUN KEPT (HostedStartsSaved). The sends' notes hold their tasks again at once. The pinned starts come
    // back pinned to their server (second review, finding 2): sent again once that server's rows of this run have come,
    // joined or placed again by its rows as before the restart, and with this PC's road made again for when placement
    // later puts one here. The waiting starts are held (`restoring`), and asked for again by SendDue only once this PC's
    // first list read has settled and every paired server has reported (finding 1): asked at once, with no load and no
    // running count known yet and no server heard, every one of them placed here and launched up to the cap.
    void Restore()
    {
        if (savedFile is null) return;
        var saved = HostedStartsSaved.Read(savedFile);
        sent = saved.Sent.Aggregate(sent, (notes, note) => notes.SetItem(note.TaskId, (note.Server, note.At)));
        entries = saved.Pinned.Aggregate(entries, (kept, pinned) => kept.SetItem(pinned.TaskId,
            new Entry(new StartHosted(pinned.TaskId, pinned.Title, new HostedFolder(pinned.Relative, pinned.Origin, pinned.Branch) { Fresh = pinned.Fresh },
                    pinned.Arguments.ToValueList(), pinned.Briefing, pinned.TaskRecord) { Resume = pinned.Resume, CarriesWork = pinned.CarriesWork },
                pinned.Folder, ui.Now, pinned.Starting ? Phase.Starting : Phase.Waiting, "", pinned.Server)
            {
                Target = pinned.Resume is null ? null : pinned.Server,
                From = pinned.From,
                Clicked = pinned.Clicked,
                SentAt = pinned.SentAt,
                Delivered = pinned.Delivered,
                SawRows = pinned.SawRows,
                RefusedBefore = pinned.RefusedBefore,
                Here = HereAgain(pinned.TaskId, pinned.Folder, pinned.Clicked),
            }));
        // The restarts on another machine not sent yet (PR 3b) come back as they were: placed by the task's StartOn, which
        // names their target, so they go to it once it has room.
        entries = saved.Moves.Where(move => !entries.ContainsKey(move.TaskId)).Aggregate(entries, (kept, move) => kept.SetItem(move.TaskId,
            new Entry(new StartHosted(move.TaskId, move.Title, new HostedFolder(move.Relative, move.Origin, move.Branch) { Fresh = move.Fresh },
                    move.Arguments.ToValueList(), "", "") { Resume = move.Resume, CarriesWork = move.CarriesWork },
                move.Folder, ui.Now, Phase.Waiting, "") { Clicked = true, Target = move.Target, From = move.From }));
        restoring = saved.Waiting.Where(start => !entries.ContainsKey(start.TaskId))
            .Aggregate(restoring, (held, start) => held.SetItem(start.TaskId, start));
        if (saved.Pinned.Count + saved.Waiting.Count > 0)
            trace($"hosted starts: kept from before the restart: {saved.Pinned.Count} sent to a server, {restoring.Count} waiting");
    }

    // This PC's road for a restored start, the task read from the board when it is taken.
    Func<Task<Result<string>>> HereAgain(Guid taskId, string folder, bool clicked) => () =>
        tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { IsOpen: true } task
            ? hereAgain(task, folder, clicked)
            : Task.FromResult(Result.Failure<string>("the task is closed or gone"));

    // Whether the restored waiting starts may be asked for again: this PC's first list read has settled, and every paired
    // server has reported once, or a report's lifetime has passed since this run began (a server down stays down).
    bool RestoredMayGo() =>
        settled() && (link.Servers.All(s => s.LoadAt is not null) || ui.Now - began >= ServerLoadViews.Stale);

    void AskRestored()
    {
        if (restoring.IsEmpty || !RestoredMayGo()) return;
        var held = restoring.Values.ToList();
        restoring = restoring.Clear();
        held.ForEach(start =>
        {
            if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == start.TaskId) is not { IsOpen: true } task
                || task.Sessions.Any(s => s.IsLive) || entries.ContainsKey(task.Id)) return;
            trace($"hosted starts: {task.Id} waited for a server before the restart; asked for again");
            restart(task, start.Folder, start.Clicked);
        });
    }

    // The waiting starts, the pinned ones and the unanswered sends, written when they changed (HostedStartsSaved).
    void Save()
    {
        if (savedFile is null) return;
        var saved = new HostedStartsSaved(
            entries.Values.Where(e => e.Server is null && e.Start.Resume is null)
                .Select(e => new SavedHostedStart(e.Start.TaskId, e.Folder, e.Clicked))
                .Concat(restoring.Values)
                .OrderBy(e => e.TaskId).ToList(),
            sent.Where(note => InFlight(note.Key) && !entries.ContainsKey(note.Key)).OrderBy(note => note.Key)
                .Select(note => new SavedHostedSend(note.Key, note.Value.Server, note.Value.At)).ToList())
        {
            Pinned = entries.Values.Where(e => e.Server is not null && e.SentAt is not null).OrderBy(e => e.Start.TaskId)
                .Select(e => new SavedHostedPinned(e.Start.TaskId, e.Folder, e.Clicked, e.Server!.Value, e.SentAt!.Value, e.Delivered,
                    e.Phase == Phase.Starting, e.SawRows, e.RefusedBefore, e.Start.Title, e.Start.Folder.Relative, e.Start.Folder.Origin,
                    e.Start.Folder.Branch, e.Start.Arguments.ToList(), e.Start.Briefing, e.Start.TaskRecord) { Resume = e.Start.Resume, From = e.From, Fresh = e.Start.Folder.Fresh, CarriesWork = e.Start.CarriesWork })
                .ToList(),
            Moves = entries.Values.Where(e => e.Server is null && e.Start.Resume is not null).OrderBy(e => e.Start.TaskId)
                .Select(e => new SavedHostedMove(e.Start.TaskId, e.Folder, e.Start.Resume!, e.Start.Title, e.Start.Folder.Relative,
                    e.Start.Folder.Origin, e.Start.Folder.Branch, e.Start.Arguments.ToList()) { Target = e.Target, From = e.From, Fresh = e.Start.Folder.Fresh, CarriesWork = e.Start.CarriesWork })
                .ToList(),
        };
        var json = saved.ToJson();
        if (json == lastSaved) return;
        saved.Write(savedFile).Tap(() => lastSaved = json).TapError(e => trace($"hosted starts: {e}"));
    }

    /// <summary>
    /// The start, when it goes to a server or waits for one; none when it starts here (placement said this PC).
    /// <paramref name="clicked"/> is his own Start. <paramref name="here"/> starts it on this PC: for a folder no server can
    /// have (SessionHosting.StartFolder), and for a waiting start that placement later puts on this PC.
    /// </summary>
    public Maybe<Task<Result<string>>> Take(TaskItem task, string folder, Maybe<string> model, bool clicked, Func<Task<Result<string>>> here)
    {
        // A start already SENT is coming, whatever the setting says now: the server got it and starts it (its start is
        // idempotent, nothing takes it back), so a start here would be the task's second session (report
        // Deskbar-reports#78, fault 1).
        if (InFlight(task.Id))
        {
            trace($"hosted starts: {task.Id} was sent to the server already; no second start here");
            return Task.FromResult(Result.Success(Sent));
        }
        // A start of the task by any other road (his Start click, a comment's new session) answers the start-again question
        // asked after its last session's silent end (Deskbar task 6841a606), so the task does not wait on it any more.
        SettleStartAgain(task.Id);
        // THIS PC BY THE SETTING, decided first and answered as before placement (review finding 4): the task's pin or the
        // repo's word says here, or auto has no server to go to. A start still waiting for a server goes, since this one
        // replaces it; no entry or hosted-session check stands in the way, as none did then.
        var wanted = Wanted(task, folder);
        if (wanted.Kind == WantedKind.Here || (wanted.Kind == WantedKind.Auto && link.Servers.Count == 0))
        {
            // Said in the trace whenever a server is paired or any repo has a setting (report Deskbar-reports#78, fault 3):
            // a start that stays here would otherwise leave no sign at all. Quiet on a PC that never paired.
            if (link.Servers.Count > 0 || manager.State.SessionHosts is { Count: > 0 } || task.StartOn.HasValue)
                trace($"hosted starts: {task.Id} starts here ({wanted.Kind}; {SessionHosting.Describe(manager.State.SessionHosts, folder)}"
                      + $"{task.StartOn.Map(on => $"; the task is pinned to {on}").GetValueOrDefault("")})");
            Drop(task.Id, "it now starts on this PC");
            restoring = restoring.Remove(task.Id);
            // A placement check still running for this task (review of Deskbar task baf4e710, finding 1): this start here
            // replaces the one being checked, which must not start the task a second time when its answer comes.
            if (checking.ContainsKey(task.Id)) superseded = superseded.Add(task.Id);
            return Maybe<Task<Result<string>>>.None;
        }
        // A start restored from before the restart and not asked for again yet: a start nobody clicked for gets it (it
        // waits); his click takes its place and is placed now.
        if (restoring.ContainsKey(task.Id))
        {
            if (!clicked) return Task.FromResult(Result.Success(Sent));
            restoring = restoring.Remove(task.Id);
        }
        if (checking.TryGetValue(task.Id, out var already))
        {
            // His click while the git checks run: the start that comes out of them is his (review finding 3).
            if (clicked) clickedWhileChecking = clickedWhileChecking.SetItem(task.Id, here);
            return already;
        }
        // One start per task, as on this PC: one already waiting, or a live session on the server, is the answer. His click
        // on a start that waits and was not sent yet makes it his (review finding 3): it then goes to the best server or here
        // at once, as a click does, instead of waiting on.
        if (entries.TryGetValue(task.Id, out var waiting))
        {
            if (clicked && waiting.Server is null)
            {
                entries = entries.SetItem(task.Id, waiting with { Clicked = true, Here = here });
                trace($"hosted starts: {task.Id} clicked while it waited for a server; placed again as a click");
                SendDue();
            }
            return Task.FromResult(Result.Success(Sent));
        }
        if (task.Sessions.Any(s => s is { Hosted: true, IsLive: true })) return Task.FromResult(Result.Success(Sent));
        if (Place(task, folder, clicked, ImmutableDictionary<Guid, DateTimeOffset>.Empty, View()) is Placed.Here)
        {
            trace($"hosted starts: {task.Id} starts here: no server can take it now and this PC is under its overflow line");
            return Maybe<Task<Result<string>>>.None;
        }
        // THE PLACEMENT CHECK (PlacementCheck, Deskbar task baf4e710): a start under auto that would leave this PC asks
        // first, once per task and run, whether the task needs this PC. It sits in `checking` like the git checks, so a
        // second start waits on it and his click meanwhile is kept as his (clickedWhileChecking).
        // Only before the task's first session (review, finding 3): what a task needs is known from its words by then, and
        // a task that has had a session has had its check. So a pin he took off ("Start on", Automatic) stays off, after a
        // restart too, when `placeChecked` is empty again.
        if (wanted.Kind == WantedKind.Auto && checkPlace is not null && !placeChecked.Contains(task.Id) && task.Sessions.Count == 0)
        {
            var checkedFirst = CheckThenTake(task, folder, model, clicked, here, checkPlace);
            if (!checkedFirst.IsCompleted) checking = checking.SetItem(task.Id, checkedFirst);
            return checkedFirst;
        }
        var queued = Queue(task, folder, model, clicked, here);
        if (!queued.IsCompleted) checking = checking.SetItem(task.Id, queued);
        return queued;
    }

    /// <summary>
    /// A RESTART ON ANOTHER MACHINE (server-first placement PR 3b, SessionMover): the task's session resumed on the server the
    /// task's StartOn now names, its transcript already staged there. Kept as a waiting start of its own, his click (so his
    /// hold does not drop it), and placed, sent, re-sent, refused and joined as every hosted start is; it waits while that
    /// server has no room. Replaces any start of the task still waiting here. UI thread.
    /// </summary>
    /// <param name="from">The server the session ran on before, none for this PC: where a restart that never runs puts it back.</param>
    /// <param name="carriesWork">The session's work was sent ahead (Deskbar task 203b7362, StartHosted.CarriesWork).</param>
    public void Resume(TaskItem task, string folder, HostedFolder hosted, string sessionId, IReadOnlyList<string> arguments, Guid target, Maybe<Guid> from,
        bool carriesWork = false)
    {
        var start = new StartHosted(task.Id, task.Title, hosted, arguments.ToValueList(), "", "") { Resume = sessionId, CarriesWork = carriesWork };
        entries = entries.SetItem(task.Id, new Entry(start, folder, ui.Now, Phase.Waiting, "")
        {
            Clicked = true,
            Target = target,
            From = from.HasValue ? from.Value : null,
        });
        // A send note of an older start would answer this one as "sent already" (Take) and hold nothing it should.
        sent = sent.Remove(task.Id);
        restoring = restoring.Remove(task.Id);
        trace($"hosted starts: {task.Id} resumes {sessionId} on a server ({hosted.Origin}, {hosted.Branch})");
        SendDue();
    }

    /// <summary>
    /// Where a start of this task in this folder would go now (ClaudeSessions.PlaceFor, for pickup): a server, this PC, or
    /// nowhere yet. Pickup's starts go now or not at all, and only one placed here is held by this PC's own gates.
    /// </summary>
    public Placed PlaceFor(TaskItem task, string folder) =>
        Place(task, folder, clicked: false, ImmutableDictionary<Guid, DateTimeOffset>.Empty, View());

    // THE SERVERS AS PLACEMENT SEES THEM (review finding 7): each server's last report, plus the starts sent to it since that
    // report was measured, which it will be running by its next one. Without them a pass with several waiting starts, or
    // passes between two reports, would send them all to a server with one free slot.
    IReadOnlyList<ServerLink> View() =>
        link.Servers.Select(server => server.Load.TryGetValue(out var load)
            ? server with
            {
                Load = load with
                {
                    ClaudeWorking = load.ClaudeWorking + entries.Values.Count(e =>
                        e.Server == server.Id && e.SentAt is { } at && (server.LoadAt is not { } measured || at > measured)),
                },
            }
            : server).ToList();

    // The wanted place for a start: the task's pin, the repo's word, auto (SessionPlacement.WantedFor).
    WantedPlace Wanted(TaskItem task, string folder) =>
        SessionPlacement.WantedFor(task.StartOn, SessionHosting.Of(manager.State.SessionHosts, folder), link.Servers, Me());

    // What names this PC in a pin (Deskbar-reports #101 and #102): its machine name, the one a server and a filing session
    // know it by, and its own labels (`remote labels`), so `--on <this PC>` or `--on <a label it carries>` can run here.
    ThisPc Me() => ThisPc.Running(manager.State.RemoteLabels);

    // One placement against these servers (the link's, or a pass's view of them, see PlaceWaiting), with the rest read now:
    // this PC's load and the overflow settings.
    Placed Place(TaskItem task, string folder, bool clicked, IReadOnlyDictionary<Guid, DateTimeOffset> skipped, IReadOnlyList<ServerLink> servers) =>
        Place(SessionPlacement.WantedFor(task.StartOn, SessionHosting.Of(manager.State.SessionHosts, folder), servers, Me()),
            folder, clicked, skipped, servers);

    Placed Place(WantedPlace wanted, string folder, bool clicked, IReadOnlyDictionary<Guid, DateTimeOffset> skipped, IReadOnlyList<ServerLink> servers) =>
        SessionPlacement.Place(new PlacementAsk(wanted, servers, thisPc(), manager.State.Overflow, clicked, skipped,
            SessionPlacement.OsNeededBy(folder), ui.Now));

    /// <summary>
    /// WHERE A SESSION WAITING OUT A BUSY MACHINE WOULD MOVE NOW (Deskbar task 06a12c6c, Core's BusyMove): placement's answer
    /// for an auto start of its task, not clicked, with the server it runs on skipped (that one is busy), as a move target.
    /// None when the task or its repo names a machine (someone put it there on purpose), when no server is paired, or when
    /// nowhere has room (placement says wait). This PC counts only under its overflow line and when a start would launch at
    /// once (ThisPcLoad.WouldWait), as for any auto start.
    /// </summary>
    /// <param name="cannotBuild">The servers found unable to build the task's repository (SessionMover.CannotBuild), left out.</param>
    public Maybe<MoveTarget> RoomFor(TaskItem task, TaskSession session, IEnumerable<Guid>? cannotBuild = null)
    {
        var servers = View();
        if (servers.Count == 0 || Wanted(task, session.Folder).Kind != WantedKind.Auto) return Maybe<MoveTarget>.None;
        var placed = Place(WantedPlace.Auto, session.Folder, clicked: false, BusyMove.Skipping(session.Host, cannotBuild), servers);
        return BusyMove.TargetOf(placed, session.Host, servers);
    }

    // The check, then the start as Take would place it with the answer in: "this PC" pins the task here (StartOn, so later
    // starts and his "Start on" menu see it) and starts it on this PC's own road; "anywhere", or a check that decided
    // nothing, places it as before. Every road out of here takes the task out of `checking` first, or Take would answer
    // the next start with this finished check (Queue puts a start that goes on to the git checks back in, as Take does).
    async Task<Result<string>> CheckThenTake(TaskItem task, string folder, Maybe<string> model, bool clicked, Func<Task<Result<string>>> here,
        Func<TaskItem, Task<Maybe<PlacementNeed>>> check)
    {
        Maybe<PlacementNeed> need;
        try
        {
            need = await check(task);
        }
        catch (Exception e)
        {
            // The check never stops a start: a fault decides nothing, as a failed call does.
            trace($"hosted starts: placement check of {task.Id} failed: {e.Message}");
            need = Maybe<PlacementNeed>.None;
        }
        finally
        {
            checking = checking.Remove(task.Id);
        }
        placeChecked = placeChecked.Add(task.Id);
        // Started on this PC by another road while the check ran (see Take): that start is the task's, this one goes.
        if (superseded.Contains(task.Id))
        {
            superseded = superseded.Remove(task.Id);
            clickedWhileChecking = clickedWhileChecking.Remove(task.Id);
            trace($"hosted starts: {task.Id} started on this PC while its placement check ran; the checked start goes");
            return Result.Success(Sent);
        }
        // His click while the check ran makes the start his.
        if (clickedWhileChecking.TryGetValue(task.Id, out var clickedInstead))
        {
            (clicked, here) = (true, clickedInstead);
            clickedWhileChecking = clickedWhileChecking.Remove(task.Id);
        }
        var now = tasks.Board.Tasks.FirstOrDefault(t => t.Id == task.Id);
        if (now is null || !now.IsOpen) return Result.Failure<string>("the task closed while Deskbar checked where it should run");
        if (need.TryGetValue(out var answer) && answer.Pins && now.StartOn.HasNoValue)
        {
            var place = answer.ThisPc ? "this PC" : answer.Where;
            trace($"hosted starts: {task.Id} needs {place}: {answer.Reason}".ReplaceLineEndings(" "));
            // Pinned and said in the thread, so he sees why it went where it did and can take the pin off ("Start on",
            // Automatic) if the check was wrong. A server's pin is the same word `--on` takes: the start waits for it.
            tasks.SetStartOn(task.Id, answer.Where).TapError(e => trace($"hosted starts: no pin on {task.Id}: {e}"));
            tasks.Note(task.Id, $"Starts on {place}: {answer.Reason} (Deskbar's placement check pinned it there; Start on, Automatic takes the pin off.)")
                .TapError(e => trace($"hosted starts: no note on {task.Id}: {e}"));
            if (answer.ThisPc) return await here();
        }
        else need.Tap(a => trace($"hosted starts: {task.Id} can run anywhere: {a.Reason}".ReplaceLineEndings(" ")));
        // Placed again with the answer in: Take now skips the check and goes on as it always did; None means this PC.
        var taken = Take(tasks.Board.Tasks.First(t => t.Id == task.Id), folder, model, clicked, here);
        return await (taken.HasValue ? taken.Value : here());
    }

    async Task<Result<string>> Queue(TaskItem task, string folder, Maybe<string> model, bool clicked, Func<Task<Result<string>>> here)
    {
        Result<HostedFolder> hosted;
        try
        {
            // StartFolder, not Folder (task 12bb31f2): a main checkout goes on origin's default branch whatever its own
            // branch and changes; a linked worktree keeps the pushed-and-clean checks.
            hosted = await StartFolder(task, folder);
        }
        finally
        {
            checking = checking.Remove(task.Id);
        }
        if (hosted.IsFailure)
        {
            // His click during the checks starts it here as his (uncapped), not as the start that began them.
            if (clickedWhileChecking.TryGetValue(task.Id, out var clickedInstead))
            {
                here = clickedInstead;
                clickedWhileChecking = clickedWhileChecking.Remove(task.Id);
            }
            trace($"hosted starts: {task.Id} starts here: {hosted.Error}");
            tasks.SetStatusLine(task.Id, $"Started on this PC: {hosted.Error}").TapError(e => trace($"hosted starts: no status line on {task.Id}: {e}"));
            return await here();
        }
        var start = new StartHosted(task.Id, task.Title, hosted.Value,
            // With the line that tells a session on a server how to move itself back here (Deskbar task baf4e710).
            // Pickup's own lines are not part of the brief (Deskbar task 33dbf200), as ClaudeSessions.LaunchOnce strips them.
            ClaudeStart.OnServer(ClaudeStart.Arguments(TaskPickup.IsPickupLine(task.StatusLine) ? task with { StatusLine = "" } : task, model.GetValueOrDefault(manager.State.ClaudeTaskModelInEffect), shortenTitles: manager.State.ClaudeShortensTitlesInEffect), task.Id, Environment.MachineName).ToValueList(),
            // The briefing and the task record are carried from step 4, which gives the session its task on the server.
            "", "");
        // His click while the checks ran makes the start his (review finding 3).
        if (clickedWhileChecking.TryGetValue(task.Id, out var clickedHere))
        {
            (clicked, here) = (true, clickedHere);
            clickedWhileChecking = clickedWhileChecking.Remove(task.Id);
        }
        entries = entries.SetItem(task.Id, new Entry(start, folder, ui.Now, Phase.Waiting, "") { Clicked = clicked, Here = here });
        // A new start: an older send's note (lapsed, or Take would have answered Sent) goes, so this start's first send is
        // stamped afresh (see `sent`).
        sent = sent.Remove(task.Id);
        trace($"hosted starts: {task.Id} is placed ({hosted.Value.Origin}, {hosted.Value.Relative ?? "outside the repos folder"}, {hosted.Value.Branch}"
              + $"{(hosted.Value.Fresh ? ", fresh from the main checkout" : "")})");
        SendDue();
        return Result.Success(Sent);
    }

    // THE FOLDER THE START SENDS (SessionHosting.StartFolder), awaited on the UI thread's context, as before. Origin's default
    // branch is read only for a main checkout (review of PR 1209, finding 4; task fbaadca1). And a fresh start does not leave the
    // task's own earlier work behind (finding 5): every folder an earlier session of the task worked in on this PC, that
    // is still there, must hold nothing origin lacks (SessionMove.LeftBehind, as a restart checks), or the start stays here
    // with that reason. A session on the server would begin from the default branch without that work.
    async Task<Result<HostedFolder>> StartFolder(TaskItem task, string folder)
    {
        // A task worktree on a branch never pushed, with nothing of its own, has its branch pushed first (Deskbar-reports #88,
        // SessionHosting.Published) instead of starting here with "push it first".
        var published = await SessionHosting.Published(git, folder, await SessionHosting.ReadFacts(git, folder), trace);
        if (published.IsFailure) return Result.Failure<HostedFolder>(published.Error);
        var facts = published.Value;
        var repos = manager.State.ReposFolder;
        // Every main checkout reads origin's default branch now (task fbaadca1: a clean one on that branch goes fresh too);
        // WithDefaultBranch leaves a linked worktree's facts alone, so a worktree start reads nothing more than before.
        var hosted = SessionHosting.StartFolder(folder, repos, await SessionHosting.WithDefaultBranch(git, folder, facts));
        if (hosted.IsFailure || !hosted.Value.Fresh) return hosted;
        var left = await EarlierWorkLeft(task);
        return left.HasValue ? Result.Failure<HostedFolder>($"an earlier session of this task left work here: {left.Value}") : hosted;
    }

    // The first work the task's earlier sessions on this PC left that origin lacks, none when they left nothing. Each
    // session is judged on its own (SessionMove.LeftBehind, Deskbar task 0e6b8b68): the folder it joined from and what its
    // transcript names (its last cwd and the worktrees it entered, SessionMove.WorkFolders), less the repo's main checkout
    // when it last worked in a worktree, whose stray changes are not its work, as a move rules (Deskbar-reports #170).
    // Pooling every session's folders, as this did before, refused a start over uncommitted changes in the main checkout
    // that a session had only joined from. A session that worked in the main checkout itself, as a recurring task's runs do,
    // answers only for the changes there it made (SessionEdits, Deskbar-reports #176). Transcripts are read off the UI thread.
    async Task<Maybe<string>> EarlierWorkLeft(TaskItem task)
    {
        var local = task.Sessions.Where(s => !s.Hosted && s.Folder.Length > 0).ToList();
        foreach (var session in local)
        {
            var transcript = transcriptOf(session);
            var lines = await Task.Run(() => transcript.Match(SessionMove.LinesOf, () => []));
            var left = await Task.Run(() => SessionMove.LeftBehind(git, session.Folder, lines, Directory.Exists,
                (folder, changed) => lines.Count > 0
                    ? SessionEdits.Of(lines.Concat(transcript.Match(path => SubagentLines(path, session.Id), () => [])), folder, changed, WrittenAt)
                    : SessionEdits.Within(session.FirstJoined.GetValueOrDefault(session.Joined), session.Ended.GetValueOrDefault(DateTimeOffset.UtcNow), folder, changed, WrittenAt)));
            if (left.HasValue) return left;
        }
        return Maybe<string>.None;
    }

    // The lines of the session's subagents' transcripts, which Claude Code keeps beside the session's own, in
    // <session id>\subagents: a subagent's edits are the session's work and are written only there.
    static IEnumerable<string> SubagentLines(string transcript, string sessionId) =>
        Path.Combine(Path.GetDirectoryName(transcript) ?? "", sessionId, "subagents") is var folder && Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*.jsonl", SearchOption.AllDirectories).SelectMany(SessionMove.LinesOf)
            : [];

    // When a file or folder was last written; none when it is not there.
    static Maybe<DateTimeOffset> WrittenAt(string path) =>
        Path.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path)) : Maybe<DateTimeOffset>.None;

    // Starts that no longer apply go; every start not sent yet is placed again (see the header); every sent start whose
    // time has come is sent again while the link to its server is up.
    void SendDue()
    {
        EndUnpaired();
        AskRestored();
        // Tasks whose hosted session stopped on the usage limit start again once it lifts (HostedLimitResume, task 9c6fceac).
        ResumeAfterLimits();
        var servers = link.Servers;
        foreach (var entry in entries.Values.ToList())
        {
            // Read again: an earlier entry's start here may have changed the board, or Rows dropped this one meanwhile.
            if (!entries.ContainsKey(entry.Start.TaskId)) continue;
            var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == entry.Start.TaskId);
            if (task is null || !task.IsOpen || task.Sessions.Any(s => s is { IsLive: true, Hosted: false }))
            {
                // A restart on another machine says so (review of PR 3b, finding 7): it carries a conversation, and its
                // going quietly would leave the task with no session and no word why.
                Drop(entry.Start.TaskId, task is null ? "the task is gone" : !task.IsOpen ? "the task is closed" : "it got a session on this PC",
                    say: entry.Target is not null);
                continue;
            }
            if (entry.Server is { } sentTo)
                SendAgain(entry, sentTo, servers);
            // A start not sent yet that he held meanwhile goes (task baf83d68's hold says "not now" to every start Deskbar
            // makes): placing it later would start it here or there past his hold. Sent ones are the server's already.
            // Not his own click (second review, finding 3): his start on a held task is his act, as on this PC, and
            // ClaudeSessions.Start ended the hold when it went to a server.
            else if (!entry.Clicked && ReserveStop.HeldByHand(task.StatusLine))
                Drop(entry.Start.TaskId, "you held the task");
            else
                PlaceWaiting(Current(entry.Start.TaskId), task);
        }
        Save();
    }

    // A live hosted session of a server that was paired in this run and is not now has ended (review finding 4): nothing
    // else can end it, since only its own server's rows could, and Rows ends such sessions only when another server's rows
    // happen to arrive. While the pairings cannot be read the empty list says nothing.
    void EndUnpaired()
    {
        var paired = link.Servers.Select(s => s.Id).ToImmutableHashSet();
        seenPaired = seenPaired.Union(paired);
        if (link.PairingsProblem.HasValue) return;
        tasks.Board.Tasks
            .SelectMany(t => t.Sessions.Where(s => s is { Hosted: true, IsLive: true } && seenPaired.Contains(s.Host.Value) && !paired.Contains(s.Host.Value)))
            .Select(s => s.Id)
            .ToList()
            .ForEach(gone =>
            {
                trace($"hosted starts: session {gone} ran on a server this PC is no longer paired with; ended");
                tasks.SessionEnded(gone);
            });
    }

    // A start not sent yet: placed again, then sent, started here, or left waiting with the placement's line. The servers
    // are read afresh for each start (View), so one sent a start a moment ago counts it as working already.
    void PlaceWaiting(Entry entry, TaskItem task)
    {
        var taskId = entry.Start.TaskId;
        var servers = View();
        // While the stored pairings cannot be read the server list is empty, but nothing was unpaired: placement would read
        // that as "no server paired" and start it here. It waits for the read to succeed instead.
        if (servers.Count == 0 && link.PairingsProblem.TryGetValue(out var problem))
        {
            Line(taskId, $"Waits for a server: the pairings cannot be read now ({problem}).");
            return;
        }
        // Skips that have run out are dropped, so the entry does not carry them for good.
        var skipped = entry.Skipped.RemoveRange(entry.Skipped.Where(kv => kv.Value <= ui.Now).Select(kv => kv.Key));
        // A restart on another machine is placed as wanted ON ITS TARGET, whatever the task's pin says (Deskbar task
        // 06a12c6c): an automatic move off a busy machine leaves the task unpinned, and placed as auto the resume would wait
        // for good whenever placement preferred another server. A move by hand pins the task to the target anyway, so for
        // it this changes nothing.
        var placed = entry.Target is { } resumeOn
            ? Place(new WantedPlace(WantedKind.Named, resumeOn.ToString(), FromTask: true), entry.Folder, entry.Clicked, skipped, servers)
            : Place(task, entry.Folder, entry.Clicked, skipped, servers);
        // A restart on another machine goes to its target and nowhere else (review of PR 3b, finding 7): placed here, it would
        // be started anew here without its conversation; placed on another server, its staged transcript is not there.
        if (entry.Target is { } target && (placed is Placed.Here || placed is Placed.Server(var elsewhere, _) && elsewhere != target))
            placed = new Placed.Wait($"Waits for {MachineOf(target, "the other PC")} to resume it.");
        // A START A SERVER REFUSED DOES NOT WAIT (Deskbar task b98773f1). Petre, 2026-12-14: "if a task can't be started on a
        // remote computer, file a deskbar task and start on the local pc". Another server with room still takes it (that
        // is placement's Server answer above, the refusing one skipped); with none, it starts on this PC whatever would
        // have held it for a server: the task's or the repo's pin to that server, overflow off, this PC over its overflow
        // line. This PC's own gates still apply on its road (StartHere), as for any start here. Before, it waited, sent to
        // the refusing server again every two minutes, and could be refused for good. The refusal was filed already
        // (FileRefusal), and the line names it (the Here case's LastRefusal).
        // Only a start with this PC's road and no session to resume (review finding 4: a restart saved before Target existed
        // has neither, and "started here" would start nothing and put nothing back).
        else if (entry is { Target: null, Cannot: true, Here: not null, Start.Resume: null } && placed is Placed.Wait)
        {
            trace($"hosted starts: {taskId} was refused and no other server can take it; it starts on this PC instead of waiting");
            placed = new Placed.Here();
        }
        switch (placed)
        {
            // Not before the server's first rows of this run (second review, finding 5): only they tell which refused
            // record it already lists for the task, so RefusedBefore is exact. Rows follow every poll on a server, so this
            // waits seconds; a server that sends none is trusted after a report's lifetime, with the ClockSlack rule.
            case Placed.Server(var unheard, var unheardMachine) when !RowsKnown(unheard):
                Line(taskId, $"Waits for {unheardMachine} to start it.");
                break;
            case Placed.Server(var id, var machine):
                var latestRows = latest.TryGetValue(id, out var rows) ? rows : null;
                entries = entries.SetItem(taskId, entry with
                {
                    Server = id,
                    NextSend = ui.Now + Resend,
                    Phase = Phase.Waiting,
                    Skipped = skipped,
                    SentAt = ui.Now,
                    Delivered = false,
                    SawRows = latestRows is not null,
                    RefusedBefore = latestRows?.Rows.Where(r => r.TaskId == taskId && r.State == HostedState.Refused)
                        .Select(r => (DateTimeOffset?)r.Since).FirstOrDefault(),
                });
                // The note that holds the task for this server is written once the send went through (SendWent, second
                // review finding 2); until then the entry itself holds it.
                trace($"hosted starts: {taskId} goes to {machine}");
                Line(taskId, $"Waits for {machine} to start it.");
                _ = Send(id, entry.Start);
                break;
            case Placed.Here:
                entries = entries.Remove(taskId);
                trace($"hosted starts: {taskId} no longer waits for a server; placement puts it on this PC");
                tasks.SetStatusLine(taskId, entry.LastRefusal.Length > 0 ? $"Started on this PC: {entry.LastRefusal}"
                        : Wanted(task, entry.Folder).Kind == WantedKind.Here ? "Started on this PC, where it is now set to run."
                        : "Started on this PC: no server had room.")
                    .TapError(e => trace($"hosted starts: no status line on {taskId}: {e}"));
                _ = StartHere(taskId, entry.Here);
                break;
            case Placed.Wait(var line):
                if (skipped.Count != entry.Skipped.Count) entries = entries.SetItem(taskId, Current(taskId) with { Skipped = skipped });
                // In the trace once per change of reasons, so why a start waited can be read back afterwards.
                if (SessionPlacement.ReasonsOf(Current(taskId).Line) != SessionPlacement.ReasonsOf(line)) trace($"hosted starts: {taskId} {line}");
                Line(taskId, line);
                break;
        }
    }

    // The start placed on this PC after it waited: down this PC's own road, whose answer only the trace needs (Take's caller
    // was answered Sent long ago).
    async Task StartHere(Guid taskId, Func<Task<Result<string>>>? here)
    {
        if (here is null) return;
        var went = await here();
        if (went.IsFailure) trace($"hosted starts: {taskId} did not start on this PC: {went.Error}");
    }

    // A start sent to a server: sent again every 30 s while the link to it is up, until a row answers it.
    void SendAgain(Entry entry, Guid sentTo, IReadOnlyList<ServerLink> servers)
    {
        var target = servers.Find(sentTo);
        if (target.HasNoValue)
        {
            // Unpaired since (an empty list while the pairings cannot be read is not that). Its rows can no longer come.
            if (link.PairingsProblem.HasNoValue)
                Drop(entry.Start.TaskId, "this PC is no longer paired with the server it was sent to", say: true);
            return;
        }
        var server = target.Value;
        var up = server.Offers(LinkFeatures.HostedStart);
        var machine = SessionPlacement.NameOf(server);
        // The waiting line is the waiting phase's only: once the server said starting or refused, its line stands.
        if (entry.Phase == Phase.Waiting)
            Line(entry.Start.TaskId, !up
                ? server.Status.State == LinkState.Connected
                    ? $"Waits for {machine}: it runs a Deskbar that cannot start sessions yet."
                    : $"Waits for {machine}: not connected. The start was sent there, so it stays with it."
                : $"Waits for {machine} to start it.");
        if (!up || entry.NextSend > ui.Now || !RowsKnown(server.Id)) return;
        entries = entries.SetItem(entry.Start.TaskId, Current(entry.Start.TaskId) with { NextSend = ui.Now + Resend });
        _ = Send(server.Id, entry.Start);
    }

    // The send's outcome is read back on the UI thread, where the entries live.
    async Task Send(Guid server, StartHosted start)
    {
        // FRESH ONLY TO A SERVER THAT READS IT (review of PR 1209, finding 6; LinkFeatures.FreshStart): an older server gets
        // the start without the flag, said so here, and starts it in the shared remote-<branch> worktree as it always did.
        // The entry keeps the flag, so a later send to a newer server still carries it.
        if (start.Folder.Fresh && !link.Servers.Find(server).Map(s => s.Offers(LinkFeatures.FreshStart)).GetValueOrDefault(false))
        {
            trace($"hosted starts: {start.TaskId} goes without its fresh worktree: the server runs an older Deskbar");
            start = start with { Folder = start.Folder with { Fresh = false } };
        }
        // THIS PC'S CLAUDE LOGINS (Deskbar task db1f200c): read at each send, on the pool (.claude.json can be large and the
        // stored accounts are decrypted), so a restored or resumed start carries them too and an account signed in since the
        // first send is included. The entry keeps the start without them; the server reads them off the message.
        // Only with a source wired: the hop to the pool would otherwise make every send asynchronous for nothing.
        if (logins is { } read) start = start with { Logins = (await Task.Run(read)).ToValueList() };
        var went = await link.ToServer(server, start);
        ui.Schedule(() => SendWent(server, start.TaskId, went));
    }

    // A send that went through marks the start delivered. A FIRST send that failed (the link dropped between placing and
    // sending) unpins it (review finding 9): the server never had it, so it is placed again at once, perhaps elsewhere,
    // instead of waiting for a server that may not come back. A failed resend changes nothing: an earlier one went.
    void SendWent(Guid server, Guid taskId, Result went)
    {
        if (!entries.TryGetValue(taskId, out var entry) || entry.Server != server) return;
        if (went.IsSuccess)
        {
            if (!entry.Delivered) entries = entries.SetItem(taskId, entry with { Delivered = true });
            // From here the server may start it at any moment (see `sent`). Once per server: resends to the same server
            // every 30 s would keep the note fresh for good, and a repo turned back to this PC could then never start here
            // again (review of the #78 fix). Only after the send went (second review, finding 2): a send that never left
            // held the task for five minutes, his click on it answered "sent".
            if (!(sent.TryGetValue(taskId, out var note) && note.Server == server)) sent = sent.SetItem(taskId, (server, ui.Now));
            Save();
            return;
        }
        trace($"hosted starts: {taskId} not sent: {went.Error}");
        if (entry.Delivered) return;
        // That server is skipped for a resend's interval, so the start goes elsewhere or waits with a line, rather than
        // being sent to the same unreachable server on every pass.
        entries = entries.SetItem(taskId, entry with
        {
            Server = null,
            SentAt = null,
            Phase = Phase.Waiting,
            Skipped = entry.Skipped.SetItem(server, ui.Now + Resend),
        });
        if (sent.TryGetValue(taskId, out var noted) && noted.Server == server) sent = sent.Remove(taskId);
        SendDue();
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
        (entries.TryGetValue(taskId, out var entry) && (entry.Server is null || entry.Server == server) && (entry.Target is null || entry.Target == server))
        || InFlightTo(taskId, server);

    /// <summary>
    /// Whether a start of this task is on its way to the server: in its git checks, waiting here (an entry), or sent and not
    /// answered yet even if its entry has gone since (InFlight). Pickup starts no such task here (report
    /// Deskbar-reports#78, fault 1), and HostedCallRunner takes the first calls of its session (fault 4).
    /// </summary>
    public bool Waits(Guid taskId) =>
        entries.ContainsKey(taskId) || checking.ContainsKey(taskId) || restoring.ContainsKey(taskId) || InFlight(taskId);

    // Whether the server's rows of this run have come, or a report's lifetime has passed without them (see PlaceWaiting).
    bool RowsKnown(Guid server) => latest.ContainsKey(server) || ui.Now - began >= ServerLoadViews.Stale;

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

    // Whether a start is being checked before it goes to a server (`checking`, a Task held in memory only): work a restart
    // would cut off half done. An update installing by itself waits while this is true (App.RestartIfAway). The notes of
    // starts already sent (`sent`) and the starts waiting to be restored (`restoring`) are not counted: both are saved
    // (Restore reads them back), so a restart loses neither.
    internal bool StartsUnderWay => !checking.IsEmpty;

    /// <summary>
    /// Whether a start of this task is under way to a server right now, for the Inbox's "Starting" section and the task
    /// window's Start button (ClaudeSessions.Starting, Deskbar task 0ea9c4b1): in its placement or git checks, placed on a
    /// server (sent, or about to be), seen starting there, or sent and its session not joined yet (InFlight).
    /// </summary>
    // WHY (Deskbar task 0ea9c4b1, Petre with a screenshot of the Inbox's "Working now": "the top item appeared after 10
    // seconds or after i added it; it should immediately be added at the top of the stack"). A start on this PC is
    // "starting" from the click (ClaudeSessions.launching), so the Inbox draws the task on top at once (task 03b603f9). A start
    // that goes to a server left this PC's path before `launching` (ClaudeSessions.Start, toServer), so nothing called it
    // starting: the task sat in its quadrant's place until the server's rows joined its session, seconds later, and only
    // then jumped to Working now. Unlike Waits, a start that only waits for any server to have room (no Server yet, a
    // restored start not asked for again) is left out: that is a wait with its own status line, not a start, and "Starting"
    // outranks every other section.
    // The entry has the last word while there is one: a refusal puts it back to no Server and waiting, but leaves the sent
    // note (InFlight) for up to SentHolds, so reading the note first would keep a refused start "Starting" for minutes.
    public bool Starts(Guid taskId) =>
        checking.ContainsKey(taskId)
        || (entries.TryGetValue(taskId, out var entry)
            ? entry.Server is not null || entry.Phase == Phase.Starting
            : InFlight(taskId));

    bool InFlight(Guid taskId) => sent.TryGetValue(taskId, out var note) && ui.Now - note.At < SentHolds;

    // In flight to this server in particular: only its rows and its session's calls answer it.
    bool InFlightTo(Guid taskId, Guid server) => InFlight(taskId) && sent[taskId].Server == server;

    /// <summary>Whether this server's latest rows say it runs this session for this task.</summary>
    public bool Runs(Guid taskId, string sessionId, Guid server) =>
        latest.TryGetValue(server, out var rows)
        && rows.Rows.Any(r => r.TaskId == taskId && r.SessionId == sessionId && r.State is HostedState.Running or HostedState.Starting);

    /// <summary>
    /// The short id this server's latest rows give the session while they list it as running or starting (remote sessions
    /// step 7: Open Claude attaches to it over SSH by this id). None when the rows do not list it so, or carry no short id.
    /// </summary>
    public Maybe<string> ShortIdOf(Guid server, string sessionId) =>
        latest.TryGetValue(server, out var rows)
        && rows.Rows.FirstOrDefault(r => r.SessionId == sessionId && r.State is HostedState.Running or HostedState.Starting) is { ShortId: { Length: > 0 } shortId }
            ? shortId
            : Maybe<string>.None;

    /// <summary>Whether this server's latest rows list this session as ended (SessionMover, after a leave act went unanswered).</summary>
    public bool EndedOn(Guid server, string sessionId) =>
        latest.TryGetValue(server, out var rows) && rows.Rows.Any(r => r.SessionId == sessionId && r.State == HostedState.Ended);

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
    /// Whether this session's server is connected but has sent no rows yet, so <see cref="Busy"/> knows nothing of it
    /// (Deskbar task 91dbb922: a recurring task's next run waits for them before it judges the last one).
    /// </summary>
    public bool Unheard(TaskSession session) =>
        session.Host is { HasValue: true, Value: var host } && !latest.ContainsKey(host)
        && link.Servers.FirstOrDefault(s => s.Id == host) is { Status.State: LinkState.Connected };

    /// <summary>
    /// Whether the server's latest rows show this session stuck for a message that started no turn (Deskbar task 02a17107,
    /// ResumeLanding.HostedStuck): running, not busy, not waiting at its start (that has its own line, WaitingLine). False
    /// while its server is not connected: rows from a server that went away say nothing about the session now.
    /// </summary>
    public bool Stuck(TaskSession session) =>
        session.Host.HasValue
        && link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is { Status.State: LinkState.Connected }
        && latest.TryGetValue(session.Host.Value, out var rows)
        && rows.Rows.FirstOrDefault(r => r.SessionId == session.Id) is { } row
        && ResumeLanding.HostedStuck(row.State == HostedState.Running, row.Busy, HostedBook.Waits(row.Problem));

    /// <summary>
    /// Whether the server's latest rows say this session is running and waits on a dialog or a permission prompt mid-turn
    /// (HostedRow.Waiting, Deskbar task a1580e20): what the waiting watch reads a hosted session's screen for
    /// (ClaudeSessions.CheckWaiting). False while its server is not connected, and from an older server, whose rows say
    /// nothing about it.
    /// </summary>
    public bool WaitsOnDialog(TaskSession session) =>
        session.Host.HasValue
        && link.Servers.FirstOrDefault(s => s.Id == session.Host.Value) is { Status.State: LinkState.Connected }
        && latest.TryGetValue(session.Host.Value, out var rows)
        && rows.Rows.FirstOrDefault(r => r.SessionId == session.Id) is { State: HostedState.Running, Waiting: true };

    /// <summary>What this PC knows of a hosted session, for `task health` (Deskbar-reports #37); none for a session of this PC.</summary>
    public Maybe<HostedHealth> HealthOf(TaskSession session) =>
        session.Host.Map(host => new HostedHealth(
            MachineOf(session),
            link.Servers.FirstOrDefault(s => s.Id == host) is { Status.State: LinkState.Connected },
            latest.ContainsKey(host),
            latest.TryGetValue(host, out var rows) ? Maybe.From(rows.Rows.FirstOrDefault(r => r.SessionId == session.Id)!) : Maybe<HostedRow>.None));

    /// <summary>The starts of this task the servers' latest rows say they refused, the latest first (`task health`).</summary>
    public IReadOnlyList<RefusedStartOn> RefusedOf(Guid taskId) =>
        latest.SelectMany(server => server.Value.Rows
                .Where(r => r.TaskId == taskId && r.State == HostedState.Refused)
                .Select(r => new RefusedStartOn(MachineOf(server.Key, "the other PC"), r.Problem ?? "it gave no reason", r.Since)))
            .OrderByDescending(r => r.At)
            .ToArray();

    /// <summary>The machine name of the server a hosted session runs on, "the other PC" when it is not known.</summary>
    public string MachineOf(TaskSession session) =>
        session.Host.HasValue ? MachineOf(session.Host.Value, "the other PC") : "the other PC";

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
            : new Entry(new StartHosted(taskId, "", new HostedFolder(null, "", null), [], "", ""), folder, ui.Now, Phase.Starting, "");
        Join(entry, sessionId, server, machine, running: true);
    }

    // One server's records: joins, refusals, ends. A waiting start is touched only by the rows of the server it was sent
    // to (or of any server before it was sent, as with one server), and a session only by the rows of the server that runs
    // it, so one server's records never end another's sessions.
    void Rows(Guid server, HostedRows rows)
    {
        // A session whose task was deleted and made anew here is still filed under the old id there (TaskItem.FormerIds):
        // its row is read as the new task's, or its end and its resumes would name no task. Not when the server has a row
        // for the new task already (it was started again there): that one is the newer.
        rows = rows with
        {
            Rows = rows.Rows.Select(row => tasks.Board.NowCalled(row.TaskId, row.SessionId) is var called
                    && called != row.TaskId && !rows.Rows.Any(r => r.TaskId == called)
                ? row with { TaskId = called }
                : row).ToValueList(),
        };
        // The last call's moment rebuilt in this PC's time from its age (HostedWarmth.LastAgoMs): keep-warm judges it against
        // this PC's clock, and a server a few minutes off would otherwise make every round late or early.
        rows = rows with
        {
            Rows = rows.Rows.Select(row => row.Warmth is { Last: { } last, LastAgoMs: { } ago } facts
                ? row with { Warmth = facts with { Last = last with { At = ui.Now - TimeSpan.FromMilliseconds(ago) } } }
                : row).ToValueList(),
        };
        // The server's first rows of this run: starts that waited for them (RowsKnown) go now, not at the next tick.
        var firstRows = !latest.ContainsKey(server);
        // The server's Claude logins (Deskbar task ca4f20b4), when they differ from the last set it sent: kept and approved
        // here on the pool (a read and maybe a write of .claude.json). An older server sends none, and nothing happens.
        if (serverLogins is { } keep && rows.Logins.Count > 0
            && !(loginsSeen.TryGetValue(server, out var seen) && seen.SequenceEqual(rows.Logins)))
        {
            loginsSeen = loginsSeen.SetItem(server, rows.Logins);
            var logins = rows.Logins;
            _ = Task.Run(() => keep(logins));
        }
        latest = latest.SetItem(server, rows);
        // The server's load (part B): its spell's start in this PC's time, kept while the spell lasts so it does not drift
        // with each set of rows (the pause is once per spell, judged against this start).
        loads = loads.SetItem(server, rows.Load is { BusyForMs: { } busyFor } load
            ? (Spell: loads.TryGetValue(server, out var before) && before.Spell.HasValue ? before.Spell : Maybe.From(ui.Now - TimeSpan.FromMilliseconds(busyFor)),
                load.Why, load.Measuring)
            : (Spell: Maybe<DateTimeOffset>.None, rows.Load?.Why ?? "", rows.Load?.Measuring ?? false));
        if (rows.Load is null) loads = loads.Remove(server);
        var machine = MachineOf(server, "the other PC");
        // The first rows from a server since a start was sent to it, when none had come before the send (review finding
        // 10): a refused record that predates the send by more than ClockSlack is that older record, and becomes the one
        // to look past (RefusedBefore). From then on only a refusal with another Since counts, so a server whose clock lags
        // cannot have every fresh refusal ignored: each resend makes it record a new one.
        entries.Values.Where(e => e.Server == server && !e.SawRows).ToList().ForEach(e =>
            entries = entries.SetItem(e.Start.TaskId, e with
            {
                SawRows = true,
                RefusedBefore = rows.Rows
                    .Where(r => r.TaskId == e.Start.TaskId && r.State == HostedState.Refused && e.SentAt is { } at && r.Since < at - ClockSlack)
                    .Select(r => (DateTimeOffset?)r.Since)
                    .FirstOrDefault(),
            }));
        // Deskbar task e0324eb0: the MCP servers' question asked for a session whose row is no longer running (it ended or
        // was refused) is settled first, so the start-again question below, which never replaces a question, can be asked.
        rows.Rows.Where(r => r.State != HostedState.Running && r.SessionId is { Length: > 0 }).ToList()
            .ForEach(r => StartGoes?.Invoke(r.TaskId, r.SessionId!));
        // Whether a start was refused by these rows: placed again once they are read.
        var refused = false;
        foreach (var row in rows.Rows)
        {
            // A restart on another machine is answered only by its target's rows (review of PR 3b, finding 7): the server the
            // session left may still list it running until its next poll, and must not join it there.
            if (!entries.TryGetValue(row.TaskId, out var entry) || entry.Server is { } sentTo && sentTo != server
                || entry.Target is { } resumesOn && resumesOn != server)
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
                        // Running again answers the start-again question, if one was asked on its silent end (task 6841a606).
                        .Tap(() => SettleStartAgain(row.TaskId))
                        .TapError(e => trace($"hosted starts: {row.TaskId} could not take {back} back: {e}"));
                    continue;
                }
                if (row is { State: HostedState.Ended, SessionId: { Length: > 0 } ended } && LiveHosted(row.TaskId, ended, server))
                {
                    trace($"hosted starts: {row.TaskId}'s session {ended} ended on {machine}{TracedReason(row.Outcome)}");
                    tasks.SessionEnded(ended);
                    Ended(row, machine);
                }
                // An ended session's reason that came after its end was first seen: Claude Code writes the job's last state
                // a moment after the process goes, so the row that ended it may have had none. Ended changes the line only
                // while it is still one this class wrote, so this writes once and then finds nothing to do.
                else if (row is { State: HostedState.Ended, Outcome: not null, SessionId: { Length: > 0 } over })
                    Ended(row, machine, over);
                continue;
            }
            switch (row.State)
            {
                // A restart on another machine (second review of PR 3b, finding 2) is answered only by its own record: the
                // resumed session's id, or (a resume that forked a new id) a record the server made after this start was
                // sent and seen starting. Another session's record of this task on the target is not it.
                case HostedState.Running when entry.Target is not null && !AnswersResume(entry, row):
                    break;
                // A session the person ended (Deskbar task e88e67d0, bug 2) is not joined again from a row that still says
                // running: an older server kept its record running for two minutes after the end, and the join made the
                // ended session live again, so the next start was refused. The start keeps waiting for a row of its own.
                case HostedState.Running when entry.Target is null && row.SessionId is { Length: > 0 } stale && EndedByYou(row.TaskId, stale):
                    break;
                case HostedState.Running when row.SessionId is { Length: > 0 } sessionId:
                    Join(entry, sessionId, server, machine, running: true, row.Outcome);
                    break;
                case HostedState.Starting when entry.Phase != Phase.Starting:
                    entries = entries.SetItem(row.TaskId, entry with { Phase = Phase.Starting });
                    Line(row.TaskId, Starting(machine));
                    break;
                // A refusal (server-first placement PR 3): this server is skipped for the start for two minutes and the start is
                // placed again at once, so it goes to another server with room, or here, or waits with a line that says
                // this server refused it. Only from the server the start is sent to now (review finding 1): another
                // server's refused record is an older send's, and counting it would renew that server's skip for ever.
                // Not on the refused record the server already listed when the start was sent (RefusedBefore): the server
                // reads the send a moment later, and rows sent meanwhile still show it. Nor on one already counted.
                case HostedState.Refused when entry.Server == server && entry.SentAt is not null && entry.RefusedBefore != row.Since
                                              && !(entry.RefusedSince.TryGetValue(server, out var counted) && counted == row.Since):
                    // "Not now" (busy, at its cap, its Deskbar restarted mid-start) is retried as before; any other refusal
                    // is a start that cannot go there (Deskbar task b98773f1), and starts here instead (PlaceWaiting).
                    var notNow = StartRefusals.NotNow(row.Problem);
                    trace($"hosted starts: {row.TaskId} refused by {machine}: {row.Problem}; placed again, {machine} skipped for two minutes"
                          + (notNow ? "" : ", and it starts here if no other server takes it"));
                    entries = entries.SetItem(row.TaskId, entry with
                    {
                        Server = null,
                        Phase = Phase.Waiting,
                        SentAt = null,
                        RefusedSince = entry.RefusedSince.SetItem(server, row.Since),
                        Skipped = entry.Skipped.SetItem(server, ui.Now + SessionPlacement.SkipAfterRefusal),
                        LastRefusal = $"{machine} did not start it: {row.Problem}",
                        Cannot = !notNow,
                    });
                    // Its refusal answers the send: nothing of this start runs there, so the note that holds the task for
                    // that server goes, and a later send (to it or another) notes itself afresh.
                    if (InFlightTo(row.TaskId, server)) sent = sent.Remove(row.TaskId);
                    // Filed as a Deskbar task for its cause to be fixed (Deskbar task b98773f1), before the start falls back
                    // (PlaceWaiting, via SendDue below) or the restart is given up (just below). "Not now" files nothing.
                    if (!notNow) FileRefusal(row.TaskId, machine, row.Problem ?? "", entry.Target is not null ? RefusedAct.Resume : RefusedAct.Start);
                    // A restart on another machine waits only for its target, so a refusal that does not pass (no access to
                    // the repo) would hold it, and the task's messages, for good: given up after a few (second review).
                    if (entry.Target is not null)
                    {
                        var refusals = entry.Refusals + 1;
                        entries = entries.SetItem(row.TaskId, Current(row.TaskId) with { Refusals = refusals });
                        if (!notNow || refusals >= RefusalsToGiveUp)
                            Drop(row.TaskId, refusals == 1 ? $"{machine} refused it: {row.Problem}" : $"{machine} refused it {refusals} times, last: {row.Problem}");
                    }
                    refused = true;
                    break;
                // An ended record counts only once this start was seen starting: before that it is an older run's (review
                // finding 1). Sending again would start the task anew on every pass.
                // A moved session's resume coming up (Deskbar task e88e67d0, report #93): Claude Code lists the resumed
                // session with no process until its new one shows, and an older server reads that as an end. Within
                // ResumeGrace of the send it is not taken for one: the next rows say running, or still ended after it.
                case HostedState.Ended when entry is { Phase: Phase.Starting, Target: not null, SentAt: { } resumeSent }
                                            && row.SessionId == entry.Start.Resume && ui.Now - resumeSent < HostedBook.ResumeGrace:
                    // And no re-send meanwhile (review finding 1): an older server's record really is ended in that window,
                    // so a re-send would run the resume a second time there, which forks the session under a new id.
                    if (entry.NextSend < resumeSent + HostedBook.ResumeGrace)
                        entries = entries.SetItem(row.TaskId, entry with { NextSend = resumeSent + HostedBook.ResumeGrace });
                    break;
                case HostedState.Ended when entry.Phase == Phase.Starting:
                    if (row.SessionId is { Length: > 0 } endedId && !tasks.Board.Tasks.Any(t => t.Id == row.TaskId && t.Sessions.Any(s => s.Id == endedId)))
                        Join(entry, endedId, server, machine, running: false, row.Outcome);
                    else
                        Drop(row.TaskId, $"its session on {machine} ended before it was seen running", say: true);
                    break;
            }
        }
        // The rows carry every record the server keeps (plan R12), so a live hosted session none of them names is over: its
        // record was dropped a week after it ended (HostedBook.KeepEndedRecord), or the server lost its file, or this PC paired another server (review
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
                StartGoes?.Invoke(gone.Task, gone.Id);
                tasks.SessionEnded(gone.Id);
            });
        // Whether each running session of this server waits on a question at its start, on its task's line (Deskbar task
        // d077ef48): after the loop, so a session that joined or came back in it is on its task already.
        rows.Rows.Where(r => r.State == HostedState.Running).ToList().ForEach(r => WaitingLine(r, server, machine));
        // And whether the comments put into a hosted session's inbox there have been taken (Deskbar task e27d08ab).
        rows.Rows.Where(r => r is { State: HostedState.Running, Unread: false }).Select(r => r.TaskId).Distinct().ToList().ForEach(ReadOnServer);
        if (refused || firstRows) SendDue();
        else Save();
    }

    // ---- a hosted session waiting on a question at its start (Deskbar task d077ef48) ----

    // The server keeps such a session running, with HostedBook.WaitingProblem on its row: its process runs, but it has not
    // begun, and only the person at the server can answer (that panel's Open Claude). The task says so while its line is
    // one this class wrote, and goes back to "Running on …" once the row no longer carries the problem (answered). A line
    // the session set itself is never touched: a session that wrote one has begun.
    static string Waits(string machine) => $"Waits on a question at its start on {machine}: answer it on the task, or open it there.";

    /// <summary>
    /// A session of the task on a server waits at its start: the task, the session's id, the server, its machine name and
    /// the MCP servers its row says wait there (McpQuestions.AskOn, Deskbar tasks e0324eb0 and 8495fd3e; none from an
    /// older server).
    /// </summary>
    public Action<Guid, string, Guid, string, IReadOnlyList<string>>? StartWaits { get; set; }

    /// <summary>
    /// A session of the task on a server does not wait at its start (it runs, ended, or is gone): the task and the
    /// session's id (McpQuestions.NoLongerWaits, which settles only a question asked for that session).
    /// </summary>
    public Action<Guid, string>? StartGoes { get; set; }

    void WaitingLine(HostedRow row, Guid server, string machine)
    {
        if (row.SessionId is not { Length: > 0 } id || !LiveHosted(row.TaskId, id, server)) return;
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == row.TaskId && t.IsOpen);
        if (task is null) return;
        var line = task.StatusLine ?? "";
        var waits = HostedBook.Waits(row.Problem);
        // Deskbar task e0324eb0: the question itself goes on the task, with buttons that answer it from here
        // (McpQuestions), and goes once the row no longer waits (answered at the server's terminal, or from the buttons).
        if (waits) StartWaits?.Invoke(row.TaskId, id, server, machine, [.. row.McpPending]);
        else StartGoes?.Invoke(row.TaskId, id);
        var next = waits ? Waits(machine) : Running(machine);
        // "Starting on …" on a session its rows call running is over too (Deskbar-reports #172): when the session's own first
        // call put it on the task, or its start's entry went before the rows named it, no Join of this class wrote "Running
        // on …" after it, and the task read as a start that hung while its session was already asking for a merge. Not while
        // an entry is there: then another start of this task is on its way, and the line is that one's.
        var startOver = !waits && line == Starting(machine) && !entries.ContainsKey(row.TaskId);
        var ours = startOver || (waits
            // Also over a line an earlier run left (Deskbar-reports #203): this session has not begun, and the line comes back
            // once it does.
            ? task.ShowsCarriedLine || line.Length == 0 || line == Running(machine) || line == Starting(machine) || line.StartsWith($"Ran on {machine} and ended", StringComparison.Ordinal)
            : line == Waits(machine));
        if (line == next || !ours) return;
        // Running, a line a session wrote comes back instead of "Running on …" (Deskbar-reports #203, TaskItem.SessionLine).
        (waits ? tasks.SetStatusLine(row.TaskId, next) : tasks.SetHostedLine(row.TaskId, next))
            .TapError(e => trace($"hosted starts: no status line on {row.TaskId}: {e}"));
    }

    // ---- a comment the server's waiter took is read (Deskbar task e27d08ab) ----

    // Petre: "why still not read - it is working on the remote, doesn't show locally". A comment for a hosted session that
    // the server put into the session's inbox comes back marked Sent (HostedActSender.Answered), and on this PC that mark
    // turns Read only when the inbox is seen empty (CommentWaker.Unread), which this PC cannot see for a session on another
    // machine. So the comment read "sent, not read yet" for good while the session was already working on it there. Now the
    // server says on each running row whether words still wait in that inbox or mid-turn file (HostedRow.Unread), and once
    // none do, the task's Sent comments are Read, as CommentWaker marks them for a session of this PC.
    //
    // Only when every live session that reads the task's comments runs on a server whose latest rows name it running with
    // nothing waiting (a live session of this PC, or one whose server has said nothing, may still hold the words), and no
    // session of this PC, live or ended, still has words waiting in its inbox here (one the task left when it moved to the
    // server). The readers are CommentWaker.ReadersOf's: the task's own sessions and its batch's, since a comment on a
    // batch's subtask goes to the batch's session (review). So a row for a batch looks at the batch and its subtasks. An
    // ended session on a server is not asked about: its row says nothing, and a task restarted there often would never
    // turn read. And only a comment marked Sent at
    // least ReadGrace ago: the rows are put together on the server's pool and the act's answer travels on its own, so a row
    // read just before the comment went into the inbox can arrive just after its Sent mark. The next rows, a poll later,
    // settle it.
    static readonly TimeSpan ReadGrace = TimeSpan.FromSeconds(15);

    void ReadOnServer(Guid taskId) =>
        tasks.Board.Tasks
            .Where(t => t.IsOpen && (t.Id == taskId || tasks.Board.BatchOf(t.Id).Map(batch => batch.Id == taskId).GetValueOrDefault(false)))
            .ToList()
            .ForEach(ReadOnServer);

    void ReadOnServer(TaskItem task)
    {
        var readers = task.Sessions.Concat(tasks.Board.BatchOf(task.Id).Map(batch => batch.Sessions).GetValueOrDefault([])).ToList();
        var live = readers.Where(s => s.IsLive).ToList();
        if (live.Count == 0 || !live.All(s => s is { Hosted: true } && NothingWaits(s.Host.Value, s.Id))) return;
        if (readers.Any(s => !s.Hosted && waitsHere(s.Id))) return;
        var taskId = task.Id;
        var read = task.Comments
            .Where(c => c.Delivery is { HasValue: true } d && d.Value.Mark == CommentMark.Sent && ui.Now - d.Value.At >= ReadGrace)
            .Select(c => c.Id)
            .ToList();
        if (read.Count == 0) return;
        trace($"hosted starts: {read.Count} comment(s) on {taskId} were taken from the session's inbox on its server; read");
        tasks.MarkComments(read, CommentMark.Read);
    }

    // The server's latest rows name this session running, and say nothing waits in its inbox there.
    bool NothingWaits(Guid server, string sessionId) =>
        latest.TryGetValue(server, out var rows)
        && rows.Rows.Any(r => r is { State: HostedState.Running, Unread: false } && r.SessionId == sessionId);

    bool EndedHosted(Guid taskId, string sessionId, Guid server) =>
        tasks.Board.Tasks.Any(t => t.Id == taskId && t.IsOpen
            && t.Sessions.Any(s => s.Id == sessionId && s.Host == server && !s.IsLive && !s.EndedByUser)
            && !t.Sessions.Any(s => s.Id == sessionId && s.IsLive));

    // Only a session THIS server runs (server-first placement PR 3b): a session restarted on another server keeps its id, and
    // the ended record the server it left still lists must not end it there.
    // Whether the person ended this session of the task with End (TaskSession.EndedByUser, Deskbar task e88e67d0).
    bool EndedByYou(Guid taskId, string sessionId) =>
        tasks.Board.Tasks.Any(t => t.Id == taskId && t.Sessions.Any(s => s.Id == sessionId && s.EndedByUser));

    bool LiveHosted(Guid taskId, string sessionId, Guid server) =>
        tasks.Board.Tasks.Any(t => t.Id == taskId && t.Sessions.Any(s => s is { Hosted: true, IsLive: true } && s.Id == sessionId && s.Host == server));

    // The session joins its task marked with the server that runs it (TaskSession.Host), which every local sweep then leaves
    // alone. The id comes from the pairing, so it is known even before the server's Welcome.
    //
    // A session already over when first seen (Deskbar task 16e20e78) gets why it ended on its line, as its job recorded it
    // (HostedOutcome.Reason): the line was "Ran on <server> and ended." and nothing else, and the session had left no
    // transcript to read either.
    void Join(Entry entry, string sessionId, Guid server, string machine, bool running, HostedOutcome? outcome = null)
    {
        entries = entries.Remove(entry.Start.TaskId);
        sent = sent.Remove(entry.Start.TaskId);
        var session = tasks.NewSession(sessionId, entry.Folder) with { Host = server };
        tasks.Join(entry.Start.TaskId, session)
            .Tap(() =>
            {
                if (!running) tasks.SessionEnded(sessionId);
                // Or the line a session of the task wrote, which the start's lines had covered (Deskbar-reports #203): a
                // repeating task's run reads where the last one stopped from it.
                tasks.SetHostedLine(entry.Start.TaskId, running ? Running(machine) : EndedLine(machine, outcome))
                    .TapError(e => trace($"hosted starts: no status line on {entry.Start.TaskId}: {e}"));
                // Over before it was ever seen running: it had no time to say anything, so the task asks where to start
                // it again (Deskbar task 6841a606). Running, the start-again question (if one was open) is answered.
                // A resume that came up under a new id (Deskbar task e88e67d0, bug 4: Claude Code forks a flagged resume of a
                // job it already has; the server now resumes such a one bare, but an older server does not). The thread said
                // the session restarts "with its conversation"; it says here that the id changed, so its old id is not looked for.
                if (running && entry.Start.Resume is { Length: > 0 } resumed && resumed != sessionId)
                    tasks.Note(entry.Start.TaskId, $"Session {resumed[..Math.Min(8, resumed.Length)]} came up on {machine} as a new session, " +
                            $"{sessionId[..Math.Min(8, sessionId.Length)]}, with the same conversation: Claude Code gave the resume a new id.")
                        .TapError(e => trace($"hosted starts: no note on {entry.Start.TaskId}: {e}"));
                if (running) SettleStartAgain(entry.Start.TaskId);
                // Not when it stopped on the usage limit: it starts again by itself once that lifts (Deskbar task 9c6fceac).
                else if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == entry.Start.TaskId) is not { } joined || !NoteLimit(joined, machine))
                    AskStartAgain(entry.Start.TaskId, sessionId, machine, outcome);
            })
            .TapError(e => trace($"hosted starts: {entry.Start.TaskId} could not join {sessionId}: {e}"));
        trace($"hosted starts: {entry.Start.TaskId} {(running ? "runs" : "ran")} on {machine} as {sessionId}"
              + (running ? "" : TracedReason(outcome)));
    }

    // ---- why a hosted session ended (Deskbar task 16e20e78) ----

    // The lines this class writes on a task while its session runs on a server. A task whose line is still one of them when
    // its session ends heard nothing from the session, so the line is ours to replace with why it ended; a line the session
    // set itself (its status, what it waits on) is the session's last word and stays.
    static string Running(string machine) => $"Running on {machine}.";
    static string Starting(string machine) => $"Starting on {machine}…";

    // "Ran on <server> and ended: <reason>." when the server sent one (an older server sends none), else the line as before.
    static string EndedLine(string machine, HostedOutcome? outcome) =>
        outcome is { IsFinal: true } && outcome.Reason() is { HasValue: true } reason
            ? $"Ran on {machine} and ended: {reason.Value.TrimEnd('.')}."
            : $"Ran on {machine} and ended.";

    // A hosted session that was running on its task ended: when the task's line is still the one this class wrote (the
    // session never set its own), the line says why it ended, so the task does not keep reading "Running on <server>." with
    // nothing running. Only on an open task: a closed one's line is its last word.
    //
    // With `last`, the late reason of a session already ended (Rows): only while that hosted session is still the task's
    // last one and nothing is live on it, so a task started again since (here or on a server) keeps its own line.
    void Ended(HostedRow row, string machine, string? last = null)
    {
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == row.TaskId && t.IsOpen);
        if (task is null) return;
        // Another session still works on the task (review finding 3): its line is not this ended one's to change.
        if (task.Sessions.Any(s => s.IsLive)) return;
        // The late reason: only onto the bare line this class wrote for that very session (review finding 2), and not while
        // a new start of the task is on its way somewhere (an entry), since the old run's reason no longer applies then.
        if (last is not null && (entries.ContainsKey(row.TaskId) || task.Sessions.LastOrDefault() is not { Hosted: true } final || final.Id != last))
            return;
        var line = task.StatusLine ?? "";
        var next = EndedLine(machine, row.Outcome);
        // A line an earlier run wrote, which this session neither replaced nor confirmed (Deskbar-reports #203): the session
        // said nothing, so the task asks as below, but the line stays, since the next run may read it. Only while the task is
        // under way: a run that ended with `task done` finished, whatever it left on the line.
        var carried = task.ShowsCarriedLine && (last is not null || task.Status == TaskStatus.InProgress);
        var ours = carried || (last is not null
            ? line == EndedLine(machine, null)
            : line.Length == 0 || line == Running(machine) || line == Starting(machine)
                // A session that waited at its start (Deskbar task d077ef48, WaitingLine) and ended without beginning.
                || line == Waits(machine));
        if (!ours) return;
        if (line != next && !carried)
            tasks.SetHostedLine(row.TaskId, next).TapError(e => trace($"hosted starts: no status line on {row.TaskId}: {e}"));
        // The session said nothing of its own, so the task asks the person where to start it again (Deskbar task 6841a606).
        // The late reason only rewords that question, which was asked when the end was first seen.
        // A session that stopped on the usage limit said nothing because it could not: the task starts again by itself once
        // the limit lifts, so there is nothing to ask (HostedLimitResume, Deskbar task 9c6fceac). The transcript's mirror can
        // lag the end; ResumeAfterLimits settles a question asked meanwhile on its next round.
        if (last is null && !NoteLimit(task, machine)) AskStartAgain(row.TaskId, row.SessionId ?? "", machine, row.Outcome);
        else RewordStartAgain(row.TaskId, machine, row.Outcome);
    }

    // ---- start again here or on the server, after a silent end (Deskbar task 6841a606, StartAgainQuestion in Core) ----

    // The task's session on `machine` ended without a status line, a question or a comment of its own: the task asks, as
    // Deskbar, whether to start it again on this PC or on that server. Asking makes the task wait on the person, so it no
    // longer reads In progress with nothing running on it. Not on a closed task, not while a session is live on it, not
    // over a question it already waits on, and not when the ended session wrote a comment in the thread (it said something).
    void AskStartAgain(Guid taskId, string sessionId, string machine, HostedOutcome? outcome)
    {
        var task = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId);
        if (task is not { IsOpen: true } || task.Question.HasValue || task.Sessions.Any(s => s.IsLive)
            || task.Comments.Any(c => c.SessionId.HasValue && c.SessionId.Value == sessionId)
            // The person ended it (End, Stop Claude and close): nothing to ask, the thread already says so (task e88e67d0).
            || task.Sessions.Any(s => s.Id == sessionId && s.EndedByUser))
            return;
        tasks.Ask(taskId, StartAgainQuestion.Text(machine, ReasonOf(outcome)), TaskComment.DeskbarAuthor, StartAgainQuestion.Options(machine))
            .Tap(() => trace($"hosted starts: {taskId} asks where to start again after its silent end on {machine}"))
            .TapError(e => trace($"hosted starts: {taskId} could not ask where to start again: {e}"));
    }

    // The reason that came a row after the end: the question asked without one says it too, reworded in place (no new ask).
    void RewordStartAgain(Guid taskId, string machine, HostedOutcome? outcome)
    {
        if (ReasonOf(outcome).HasNoValue) return;
        tasks.RewordQuestion(taskId, StartAgainQuestion.Text(machine, Maybe<string>.None), StartAgainQuestion.Text(machine, ReasonOf(outcome)))
            .TapError(e => trace($"hosted starts: {taskId}'s question not reworded: {e}"));
    }

    // Only a final record's reason, as the status line takes it (EndedLine).
    static Maybe<string> ReasonOf(HostedOutcome? outcome) =>
        outcome is { IsFinal: true } ? outcome.Reason() : Maybe<string>.None;

    // The question no longer applies once the task got a session again some other way (a Start click, a comment that
    // resumed the session on its server): it is settled with Deskbar's line, so the task does not keep waiting on a choice
    // that was made otherwise.
    void SettleStartAgain(Guid taskId)
    {
        if (tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } task && StartAgainQuestion.Asks(task))
            tasks.SettleQuestion(new Settlement(taskId, task.Question.Value, StartAgainQuestion.StartedOtherwise, []));
    }

    // ---- start again by itself after the usage limit (Deskbar task 9c6fceac, HostedLimitResume in Core) ----

    /// <summary>
    /// The usage-limit error a hosted session's last turn died on, read from the mirrored transcript
    /// (ClaudeSessions.HostedLimitOf); none when it did not die on one or there is no mirror. Set by the App; none until then,
    /// and no task is then taken for one stopped on the limit (the start-again question is asked as before).
    /// </summary>
    public Func<TaskSession, Maybe<TurnError>>? LimitOf { get; set; }

    /// <summary>
    /// Whether a live session on the server has been answered by the API after the moment given: the account there works
    /// again (ClaudeSessions.HostedAnsweredSince over the server's live sessions). Set by the App; none never sees a lift.
    /// </summary>
    public Func<Guid, DateTimeOffset, bool>? AnsweredOn { get; set; }

    /// <summary>
    /// The start of a task stopped on the limit, once it lifts: ClaudeTaskActions.StartForReply, a fresh capped start in
    /// the task's one folder (not Petre's click), placed as any start is. Set by the App once the task actions exist. The
    /// callback hears a failure that comes after the start was accepted (StartForReply's failedLater), on any thread.
    /// </summary>
    public Func<TaskItem, Action<string>, Result>? StartAfterLimit { get; set; }

    // The sessions whose task was started again after their limit, so a start that is still on its way (queued, placed,
    // not joined yet) is not asked for twice. In memory: after a restart, a start still waiting is held by Waits/Starts.
    ImmutableHashSet<string> limitStarted = [];
    // The proofs that the limit lifted already acted on, by server and reset time: one each, so a proof that was wrong (the
    // new sessions hit the same limit again) waits for the reset itself next time instead of looping.
    ImmutableHashSet<(Guid Server, DateTimeOffset ResetsAt)> earlyStarts = [];
    // The next round of ResumeAfterLimits: once a minute is enough for a limit that lasts hours, and each round reads
    // transcript tails.
    DateTimeOffset nextLimitRound = DateTimeOffset.MinValue;
    static readonly TimeSpan LimitRound = TimeSpan.FromMinutes(1);

    // The limit the task's last session stopped on, when the task is one HostedLimitResume.Stopped takes and its transcript
    // ends on a usage-limit error: the session, its server and the error.
    Maybe<(TaskSession Session, Guid Server, TurnError Error, DateTimeOffset ResetsAt)> LimitStop(TaskItem task) =>
        LimitOf is { } limitOf
        && HostedLimitResume.Stopped(task).GetValueOrDefault() is { Host.HasValue: true } session
        && limitOf(session).GetValueOrDefault() is { ResetsAt.HasValue: true } error
            ? (session, session.Host.Value, error, error.ResetsAt.Value)
            : Maybe<(TaskSession, Guid, TurnError, DateTimeOffset)>.None;

    // At the end itself (Ended, Join): the task's line says it stopped on the limit and when it starts again, when the line
    // is one this class may write over (HostedLimitResume.MayWriteOver), and true tells the caller to ask nothing. False
    // when the session did not stop on the limit, or its mirror has not caught the error yet.
    bool NoteLimit(TaskItem task, string machine) =>
        LimitStop(tasks.Board.Tasks.FirstOrDefault(t => t.Id == task.Id) ?? task)
            .Tap(stop => LimitLine(task.Id, machine, stop.ResetsAt))
            .Tap(stop => trace($"hosted starts: {task.Id}'s session {stop.Session.Id} stopped on the usage limit on {machine}, resets {stop.ResetsAt:O}"))
            .HasValue;

    void LimitLine(Guid taskId, string machine, DateTimeOffset resetsAt)
    {
        var line = HostedLimitResume.Line(machine, resetsAt);
        var now = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId);
        // Also over a line an earlier run left, which this session never touched (Deskbar-reports #203): without this nothing
        // on the task would say it stopped. The next session's join gives that line back (WorkingLine.OnJoin).
        if (now?.StatusLine != line && (HostedLimitResume.MayWriteOver(now?.StatusLine) || now?.ShowsCarriedLine == true))
            tasks.SetStatusLine(taskId, line).TapError(e => trace($"hosted starts: no limit line on {taskId}: {e}"));
    }

    // Every task stopped on the limit (HostedLimitResume): a start-again question asked about it is settled, since there is
    // nothing to choose; then it starts again once due, or its line says when it will. A task already starting (an entry,
    // a send on its way, a start in its git checks) or started for this very session is left alone.
    //
    // Not before this PC's first list read has settled and every paired server has reported (review finding 4, the gate
    // AskRestored uses): before that this PC's running count reads 0 and its load is unknown, so after a restart past a
    // reset every due task would be placed here at once, beside sessions the list has not shown yet.
    //
    // The proof that a server's account works again is decided once per server per round (review finding 2): every task
    // stopped there with the same reset starts in the round the proof is first seen, not only the first of them, and the
    // proof is then spent for that server and reset.
    void ResumeAfterLimits()
    {
        var now = ui.Now;
        if (now < nextLimitRound || LimitOf is null || !RestoredMayGo()) return;
        nextLimitRound = now + LimitRound;
        var stops = tasks.Board.Tasks
            .Where(task => !entries.ContainsKey(task.Id) && !checking.ContainsKey(task.Id) && !InFlight(task.Id))
            .Select(task => (Task: task, Stop: LimitStop(task)))
            .Where(pair => pair.Stop.HasValue && !limitStarted.Contains(pair.Stop.Value.Session.Id))
            .Select(pair => (pair.Task, pair.Stop.Value.Session, pair.Stop.Value.Server, pair.Stop.Value.Error, pair.Stop.Value.ResetsAt))
            .ToList();
        // One proof per server and reset, read only for those not yet due and not spent, from the earliest moment any of
        // its tasks allows (HostedLimitResume.ProofSince), so a server's live sessions are read once a round, not per task.
        var lifted = stops
            .Where(stop => now < stop.ResetsAt + HostedLimitResume.AfterReset && !earlyStarts.Contains((stop.Server, stop.ResetsAt)))
            .GroupBy(stop => (stop.Server, stop.ResetsAt))
            .Where(group => AnsweredOn?.Invoke(group.Key.Server,
                group.Max(stop => HostedLimitResume.ProofSince(stop.Error.At.GetValueOrDefault(stop.Session.Joined), stop.Session.Ended))) == true)
            .Select(group => group.Key)
            .ToImmutableHashSet();
        stops.ForEach(stop => ResumeAfterLimit(stop.Task, stop.Session, stop.ResetsAt, lifted.Contains((stop.Server, stop.ResetsAt)), now));
        earlyStarts = earlyStarts.Union(lifted);
    }

    void ResumeAfterLimit(TaskItem task, TaskSession session, DateTimeOffset resetsAt, bool early, DateTimeOffset now)
    {
        var machine = MachineOf(session);
        if (StartAgainQuestion.Asks(task))
            tasks.SettleQuestion(new Settlement(task.Id, task.Question.Value, HostedLimitResume.Settled, []));
        if (!HostedLimitResume.Due(resetsAt, now, early))
        {
            LimitLine(task.Id, machine, resetsAt);
            return;
        }
        if (StartAfterLimit is not { } start)
            return;
        limitStarted = limitStarted.Add(session.Id);
        trace($"hosted starts: {task.Id} starts again after the usage limit on {machine} ({(early ? "the account answers again" : "the limit reset")})");
        // The task as it is now (the question settled above), so the start reads its current state. A start refused at
        // once, or one that fails later (review finding 6: the claude --bg run, a running holder), says so on the line and
        // asks again where to start it: the question was settled with a promise that did not hold, and retrying by itself
        // every minute could loop on a cause that does not pass.
        start(tasks.Board.Tasks.FirstOrDefault(t => t.Id == task.Id) ?? task, error => ui.Schedule(() => NotStartedAfterLimit(task.Id, session.Id, machine, error)))
            .TapError(error => NotStartedAfterLimit(task.Id, session.Id, machine, error));
    }

    void NotStartedAfterLimit(Guid taskId, string sessionId, string machine, string error)
    {
        trace($"hosted starts: {taskId} not started again after the usage limit: {error}");
        tasks.SetStatusLine(taskId, HostedLimitResume.NotStartedOpening + error)
            .TapError(e => trace($"hosted starts: no line on {taskId}: {e}"));
        AskStartAgain(taskId, sessionId, machine, null);
    }

    /// <summary>
    /// A click on an answer button (TasksBoard.AnswerWithOption) that is one of the start-again question's two buttons:
    /// the task's StartOn is pinned to the choice (here, or the server's word as Move to sets it), the question is settled
    /// with Deskbar's line saying what was chosen, and <paramref name="start"/> starts the task (the App's
    /// ClaudeTaskActions.StartForComment, the person's own start in the task's folder), which placement now sends where the
    /// pin says. None for any other question or option: that answer goes on as the person's comment.
    /// </summary>
    public Maybe<Result> AnswerStartAgain(Guid taskId, string option, Func<TaskItem, Result> start) =>
        tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId) is { } task
            ? StartAgainQuestion.Chosen(task, option).Map(where => StartAgain(task, where, start))
            : Maybe<Result>.None;

    Result StartAgain(TaskItem task, StartAgainWhere where, Func<TaskItem, Result> start)
    {
        // The server the session ran on: the task's newest hosted session's, while it is still paired.
        var pin = where == StartAgainWhere.Here
            ? Result.Success((Word: SessionHosting.Here, Machine: "this PC"))
            : task.Sessions.Where(s => s.Hosted).MaxBy(s => s.Joined) is { } last
              && link.Servers.FirstOrDefault(s => s.Id == last.Host.Value) is { } server
                ? Result.Success((Word: SessionMove.PinFor(server, link.Servers), Machine: SessionPlacement.NameOf(server)))
                : Result.Failure<(string Word, string Machine)>(
                    "The server it ran on is no longer paired with this PC. Start it again on this PC, or pair that server again first.");
        return pin
            .Bind(p => tasks.SetStartOn(task.Id, p.Word).Map(() => p))
            .Tap(p => tasks.SettleQuestion(new Settlement(task.Id, task.Question.Value, StartAgainQuestion.Settled(where, p.Machine), [])))
            .Tap(p => trace($"hosted starts: {task.Id} starts again on {p.Machine}, pinned to {p.Word}, by the person's choice"))
            // The task as it is now, settled and pinned, so the start reads the pin.
            .Bind(_ => start(tasks.Board.Tasks.First(t => t.Id == task.Id))
                // A start that failed says so on the line: the question is settled, and the line is where the person looks.
                .TapError(e => tasks.SetStatusLine(task.Id, $"Not started again: {e}")));
    }

    // The reason, for the trace line of an end: the job's state, its last line and its last words as they came, so a later
    // look at the trace has the whole of what the server said.
    static string TracedReason(HostedOutcome? outcome) =>
        outcome is { } o ? $" (job {o.State}; detail: {o.Detail ?? "none"}; result: {(o.Result is { } r ? r.Length > 120 ? r[..120] + "…" : r : "none")})" : "";

    // A REFUSAL FILED AS A DESKBAR TASK (Deskbar task b98773f1, StartRefusals): a new task in the Deskbar workspace, on
    // Claude, for the cause to be found and fixed, or a comment on the open one already filed for the same cause; either way
    // a note on the refused task names it. Not related (review finding 3): pickup reads a task's Related as the tasks it
    // was filed from, and would hold the refused task back while the filed one runs, and start it in the Deskbar repo.
    // A failure only goes to the trace: the fallback goes on anyway.
    // Public for SessionMover too (Deskbar-reports #104): a server that will not let a session go to this PC.
    public void FileRefusal(Guid taskId, string machine, string problem, RefusedAct act)
    {
        var refusedTitle = tasks.Board.Tasks.FirstOrDefault(t => t.Id == taskId)?.Title ?? "";
        var key = StartRefusals.KeyOf(machine, problem);
        var filed = StartRefusals.OpenFor(tasks.Board, key).Match(
            open => tasks.Note(open.Id, StartRefusals.Again(machine, problem, taskId, refusedTitle, act)).Map(() => (Task: open, New: false)),
            () => tasks.AddNote(StartRefusals.Title(machine, act), DeskbarWorkspace(), description: StartRefusals.Description(machine, problem, taskId, refusedTitle, act, key))
                .Check(made => tasks.Assign(made.Id, Assignee.Claude))
                .Map(made => (Task: made, New: true)));
        filed
            // A refused task that is itself the filed one (its own start was refused for the same cause) has its comment.
            .Check(f => f.Task.Id == taskId ? Result.Success() : tasks.Note(taskId, StartRefusals.Filed(machine, f.Task.Id, act)))
            .Tap(f => trace($"hosted starts: {taskId}'s refusal by {machine} {(f.New ? "filed as" : "added to")} task {f.Task.Id}"))
            .TapError(e => trace($"hosted starts: {taskId}'s refusal by {machine} not filed: {e}"));
    }

    // The Deskbar workspace the investigators file into (UsageInvestigationActions.WorkspaceName), none when there is none.
    Maybe<Guid> DeskbarWorkspace() =>
        manager.State.Workspaces
            .TryFirst(w => string.Equals(w.Name, UsageInvestigationActions.WorkspaceName, StringComparison.OrdinalIgnoreCase))
            .Map(w => w.Id);

    // A waiting start that no longer applies. `say` puts why in the status line, for the ends the person should know about;
    // the others are replaced by what made them go (a start here, a closed task).
    void Drop(Guid taskId, string why, bool say = false)
    {
        if (!entries.TryGetValue(taskId, out var dropped)) return;
        entries = entries.Remove(taskId);
        // A restart on another machine its target never took up (second review of PR 3b, finding 1): the session's entries
        // name the machine it ran on again, so it can be opened there, restarted again, or woken by a comment; and no send
        // note keeps holding the task for the target.
        var putBack = dropped is { Target: not null, Start.Resume: not null } && dropped.Phase != Phase.Starting;
        if (dropped is { Target: not null, Start.Resume: { } resumed } && dropped.Phase != Phase.Starting)
        {
            sent = sent.Remove(taskId);
            tasks.MovedTo(taskId, resumed, dropped.From is { } back ? back : Maybe<Guid>.None)
                .TapError(e => trace($"hosted starts: {taskId}'s session {resumed} not put back: {e}"));
        }
        trace($"hosted starts: {taskId} no longer waits for the server: {why}");
        if (say || dropped.Target is not null)
            tasks.SetStatusLine(taskId, $"Not started on the other PC: {why}.").TapError(e => trace($"hosted starts: no status line on {taskId}: {e}"));
        // A restart on another machine (PR 3b) says it in the thread too, with what is left: the conversation is staged there.
        if (dropped is { Target: { } target, Start.Resume: { } session })
            tasks.Note(taskId, $"The restart of session {session[..Math.Min(8, session.Length)]} on {MachineOf(target, "the other PC")} was given up: {why}. " +
                    // Only a restart that never started there was put back (above). One the server had begun may still come
                    // up there, and Deskbar joins it if it does (report #93: it said "back on this PC" while it ran there).
                    (putBack
                        ? $"The session is back on {(dropped.From is { } back ? MachineOf(back, "the other PC") : "this PC")}, with its conversation: open it there, or use Restart on again. "
                        : $"{MachineOf(target, "The other PC")} had begun to resume it, so it may still come up there; Deskbar joins it to the task if it does. ") +
                    $"The task is still set to start on {MachineOf(target, "the other PC")}; task start {taskId} --on auto undoes that.")
                .TapError(e => trace($"hosted starts: no note on {taskId}: {e}"));
        Save();
    }

    /// <summary>
    /// Whether a restart on another machine (PR 3b, Resume) waits here or is on its way to its server and has not joined
    /// yet. Comments wait meanwhile (CommentWaker.Moving), and no second restart begins (SessionMover).
    /// </summary>
    public bool Resuming(Guid taskId) => entries.TryGetValue(taskId, out var entry) && entry.Target is not null;

    /// <summary>
    /// The server a restart on another machine (Resuming) goes to, while it waits or is on its way and has not joined there.
    /// The task page says the session is moving there while the session names it (ChatSource.Moving, Deskbar task
    /// 2c5aea16). None when no restart waits, or the restart goes to this PC.
    /// </summary>
    public Maybe<Guid> ResumeTarget(Guid taskId) =>
        entries.TryGetValue(taskId, out var entry) && entry.Target is { } target ? target : Maybe<Guid>.None;

    /// <summary>
    /// The last refusal's words ("IT-PC094 did not start it: ...") of a restart on another machine that still waits
    /// (Resuming), for the task page's last line (ChatSource.MoveRefusal, Deskbar task 2c5aea16). None before any refusal.
    /// </summary>
    public Maybe<string> ResumeRefusal(Guid taskId) =>
        entries.TryGetValue(taskId, out var entry) && entry is { Target: not null, LastRefusal.Length: > 0 } ? entry.LastRefusal : Maybe<string>.None;

    /// <summary>
    /// A restart on another machine not sent yet, withdrawn so another can replace it (second review of PR 3b, finding 1):
    /// the session's entries name the machine it ran on again. False when there is none, or it was sent already (the server
    /// may be starting it).
    /// </summary>
    public bool Withdraw(Guid taskId)
    {
        if (!entries.TryGetValue(taskId, out var entry) || entry is not { Target: not null, Server: null, SentAt: null } || InFlight(taskId)) return false;
        entries = entries.Remove(taskId);
        trace($"hosted starts: {taskId}'s restart on another machine withdrawn for a new one");
        if (entry.Start.Resume is { } resumed)
            tasks.MovedTo(taskId, resumed, entry.From is { } back ? back : Maybe<Guid>.None)
                .TapError(e => trace($"hosted starts: {taskId}'s session {resumed} not put back: {e}"));
        Save();
        return true;
    }

    /// <summary>
    /// Whether a restart on another machine waits here unsent (Withdraw would take it back), and the machine its session
    /// ran on before (none for this PC). SessionMover lets a new restart replace it.
    /// </summary>
    public bool UnsentResume(Guid taskId, out Maybe<Guid> from)
    {
        var unsent = entries.TryGetValue(taskId, out var entry) && entry is { Target: not null, Server: null, SentAt: null } && !InFlight(taskId);
        from = unsent && entry!.From is { } back ? back : Maybe<Guid>.None;
        return unsent;
    }

    // Whether this Running row is the restart's own (see the Running case in Rows).
    bool AnswersResume(Entry entry, HostedRow row) =>
        row.SessionId == entry.Start.Resume
            ? entry.Phase == Phase.Starting || entry.Delivered && entry.SentAt is { } sentAt && row.Since >= sentAt - ClockSlack
            : entry.Phase == Phase.Starting && entry.SentAt is { } at && row.Since >= at - ClockSlack;

    Entry Current(Guid taskId) => entries[taskId];

    // The task's status line, written once per change.
    void Line(Guid taskId, string line)
    {
        if (!entries.TryGetValue(taskId, out var entry) || entry.Line == line) return;
        // The same reasons with new readings (review finding 8): rewritten at most once a minute, since each write saves
        // tasks.json and rebuilds the bar, and the readings change with every report.
        if (SessionPlacement.ReasonsOf(entry.Line) == SessionPlacement.ReasonsOf(line) && entry.LineAt is { } at && ui.Now - at < LineRefresh) return;
        entries = entries.SetItem(taskId, entry with { Line = line, LineAt = ui.Now });
        tasks.SetStatusLine(taskId, line).TapError(e => trace($"hosted starts: no status line on {taskId}: {e}"));
    }

    public void Dispose() => subscriptions.Dispose();
}
