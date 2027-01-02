using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.IO;
using System.Reactive;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting;

// THE SERVER RUNS SESSIONS FOR THE PAIRED CLIENT (remote sessions step 3, plan
// docs/superpowers/plans/2026-12-10-remote-sessions-step3.md, PR B; design docs/superpowers/specs/2026-12-07-remote-sessions-design.md).
//
// The client sends StartHosted for a task; this PC finds or makes its own clone of the task's repo under its work root,
// a worktree on the task's branch when the client's folder was one, trusts the folder, and runs `claude` there with the
// arguments the client built. After every poll of `claude agents` it sends HostedRows, every record it keeps, so the
// client sees starting, running, ended and refused.
//
// The start is idempotent by task id (plan, R2): the record is written as starting before any work, so the client's
// re-sends find it and change nothing; an ended or refused record is replaced by a new start. Nothing here answers a
// StartHosted directly: the rows are the answer, sent after every start's record and outcome and after every poll.
//
// A hosted session has no task on this PC. It is known by its ids (R4). IsHosted keeps the keeper from adopting it, and
// Hosted (step 4, plan docs/superpowers/plans/2026-12-10-remote-sessions-step4.md) carries its hooks and task commands to
// the client, which runs them against the task (ProxyCall, ProxyReply, HostedCalls). The one place a folder counts is the
// few seconds of `claude --bg` itself, before the short id is known: a hook from that folder is HELD until the launch
// names its session, and sent only if the ids match (HostedCalls.Confirm).
//
// Threads: StartHosted arrives on the link's pool thread and is handed to the pool at once (IRemoteLink.FromClient).
// The book is guarded by gate; git and claude run outside it. Git work is serialised per repo, and the plan of where the
// clone is is made inside that lock, so two starts of a repo with no clone yet do not both try to clone it.
// One act the client asked for on a hosted session (remote sessions step 5, part A), as RemoteHosting hands it to the app
// that carries it out: Kind is one of HostedActKind, SessionId the session's full id, ShortId the one `claude --bg` printed
// (none when the record never learned it), Folder the server's own folder it runs in, Text the message of a comment.
// WaitsAtStart: the last poll judged the session waiting on a question at its start (HostedBook.WaitsAtStart, Deskbar task
// deeb36dd), so a comment for it is kept in its inbox for its first turn rather than refused.
// TaskId and Wake: the client's task and the comment's wake by its ledger name (HostedAct.Wake), for the ledger entry of a
// compaction that runs before the comment's resume (Deskbar task 1a65ab5d, HostedSessionActs.CompactedFirst).
public sealed record HostedActRequest(string Kind, string SessionId, Maybe<string> ShortId, string Folder, string Text, long? TurnAgeMs = null,
    bool IntoTurnOnly = false, bool StopsTurn = false, bool WaitsAtStart = false,
    Guid? TaskId = null, string? Wake = null);

// What carrying an act out came to: the road (HostedActRoad), and for a keep-warm round's end the reply's call (part B).
// WithUnread: a stop and send that carried messages the session had not read yet (HostedActDone.WithUnread).
// A leave act that carried its work (Deskbar task 203b7362): what was packed, for the client to fetch (WorkWant).
// StoppedTurn: for a Stop, the id of the turn it ended (HostedActDone.StoppedTurn, task 1d876eae); null when unknown.
// Screen: the session's screen, for a Screen act or after a ScreenPress (HostedActDone.Screen, Deskbar task a1580e20).
// Link: the session's claude.ai page once Remote Control is on in it (HostedActDone.Link, Deskbar task c1c2d155).
// Unread: for an End sent with HostedActKind.TakeUnread (a leave), the words that still waited for the session here
// (HostedActDone.Unread, Deskbar-reports #140).
// TurnBegun: for a message put into the session's inbox while an act of the same session that may resume it was under way
// here, the moment the session's last resume launched once those acts have ended, or none when none did or a resume took
// the message into its own prompt (Deskbar task 9edfdc92, the resume burst; HostedSessionActs.Beginning).
// RemoteHosting.RecordWake waits for it before it stamps the message's wake. Also set for a message whose resume followed a
// compaction (Deskbar task 1a65ab5d): the moment that resume went. Null otherwise, and never sent to the client.
public sealed record HostedActOutcome(string Road, UsageCall? Reply = null, bool WithUnread = false, CarriedWork? Carried = null, string? StoppedTurn = null,
    string? Screen = null, string? Link = null, string? Unread = null, Task<Maybe<DateTimeOffset>>? TurnBegun = null);

// A question's Run button for a hosted session (server-first placement PR 3b), as RemoteHosting hands it to the app that
// runs it: the shell's name (a CommandShell), the command as written, and the session's folder on this PC.
// Private: RunCommand.Private, a run whose output must not leave the server (Deskbar-reports #82).
// Attended: RunCommand.Attended, a run the client starts over SSH (Deskbar task 3cd9ec44).
public sealed record HostedRunRequest(string Shell, string Command, string Folder, bool Private = false, bool Attended = false);

// One piece of a run's output as it came; the last one carries the exit code (and may carry no text).
// Attend: for an attended run, the command line that starts it over SSH (RunOutput.Attend).
public sealed record HostedRunPiece(string Text, int? ExitCode, string? Attend = null);

public sealed class RemoteHosting : IDisposable
{
    // A first clone of a big repo over a slow link honestly takes minutes; fetch and the rest are quicker.
    static readonly TimeSpan CloneTimeout = TimeSpan.FromMinutes(10);
    static readonly TimeSpan FetchTimeout = TimeSpan.FromMinutes(3);
    // `claude --bg` returns once the job is spawned; ClaudeSessions allows 30 s for the same call, this a little more.
    static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(60);
    // How long after a leave its fresh worktree waits before it is removed: the ended session's process lets go of its files.
    static readonly TimeSpan LeaveSettle = TimeSpan.FromSeconds(15);
    // How deep under the work root clones are looked for: <root>\<owner>\<repo> is two, a client path may add one.
    const int ScanDepth = 3;

    readonly IHostSettings settings;
    readonly HostPaths paths;
    readonly IRemoteLink link;
    readonly IClaudeCli claude;
    readonly IGit git;
    readonly Func<Maybe<string>> busyHold;
    // How many Claude sessions on this machine are in a turn now (ClaudeRunning.Count, the local cap's own count), for the
    // cap's refusal. Zero when the host gave no counter, which leaves the cap to the client's own pace as before.
    readonly Func<int> sessionsInTurn;
    // This PC's wake ledger (WakeLog in the app): a hosted session's Stop nudge is recorded here when the client's answer
    // names it (ProxyReply.Wake, report Deskbar-reports #166). Nothing is recorded when the host gave none.
    readonly Action<WakeEntry> recordWake;
    readonly Action<string> trace;
    readonly string path;
    readonly object gate = new();
    // Keyed by the repo's GitHub name (owner/repo), which ignores case on every OS, so this stays OrdinalIgnoreCase on a
    // Linux host too: it is not a path (HostPaths does not apply).
    readonly ConcurrentDictionary<string, SemaphoreSlim> repoLocks = new(StringComparer.OrdinalIgnoreCase);
    readonly CompositeDisposable subscriptions = new();
    HostedBook book;
    // The calls of hosted sessions waiting for the client's answer (step 4). Has its own lock.
    readonly HostedCalls calls = new(() => DateTimeOffset.Now);
    // What hosted sessions reported while the client was away (part B), and where the client's tasks are mirrored.
    readonly HostedOutbox outbox;
    readonly string mirrorPath;
    // The folders a `claude --bg` is running in now, by task (under gate). See Hosted.
    System.Collections.Immutable.ImmutableDictionary<Guid, string> launching = System.Collections.Immutable.ImmutableDictionary<Guid, string>.Empty;

    /// <param name="settings">The host's settings this reads at each start (the role switch, the work root, Claude tasks).</param>
    /// <param name="paths">This host's path rules (HostPaths): how its own folders are compared.</param>
    /// <param name="stateFolder">The remote state folder (…\Deskbar\remote); the records are kept in hosted.json there.</param>
    /// <param name="live">Each successful poll of `claude agents` on this PC, with when it was asked for
    /// (ClaudeSessions.LiveRead, Deskbar task 38c80a1e).</param>
    /// <param name="busyHold">The machine-busy hold's reason while it holds (ClaudeSessions.BusyHold).</param>
    /// <param name="relaysCards">Whether this PC's permission card is in effect (its setting on and its Claude Code able to
    /// run the hook), so a hosted session's questions register here and are relayed (HostedRows.RelaysCards).</param>
    /// <param name="sessionMemory">The private bytes under each Claude session on this machine, keyed by SessionMemory.Key
    /// (Deskbar task ee0bf0c4): read on the pool every MemoryEvery while a hosted session runs. None (the Linux host, the
    /// tests) shows no memory.</param>
    /// <param name="sessionsInTurn">How many Claude sessions on this machine are in a turn now, its own and hosted ones, as
    /// the local cap counts them (ClaudeRunning.Count: busy, turn not over, the hooks' turn marks heeded); a start is refused
    /// once that reaches the cap (IHostSettings.ClaudeMaxSessions). Idle sessions waiting for an answer take no slot.</param>
    public RemoteHosting(IHostSettings settings, HostPaths paths, IRemoteLink link, IClaudeCli claude, IGit git, string stateFolder,
        IObservable<AgentsRead> live, Func<Maybe<string>> busyHold, Action<string> trace, Func<bool>? relaysCards = null,
        Func<HostedActRequest, Task<Result<HostedActOutcome>>>? act = null,
        Func<IReadOnlyDictionary<string, long>>? sessionMemory = null,
        Func<int>? sessionsInTurn = null, Func<string, string, Maybe<HostedWarmth>>? warmth = null,
        Func<HostedLoad>? load = null, Func<string, string, Maybe<string>>? transcriptOf = null,
        Func<string, string, string>? transcriptPathFor = null, Func<HostedRunRequest, IObservable<HostedRunPiece>>? run = null,
        Func<string, Maybe<HostedOutcome>>? outcomeOf = null, Func<string, Maybe<DateTimeOffset>>? jobBegan = null,
        Func<string, bool>? unread = null, string? picturesFolder = null,
        Action<IReadOnlyCollection<string>>? approveMoves = null, Func<IReadOnlyList<string>>? logins = null,
        Action<WakeEntry>? recordWake = null, string? trustFile = null,
        Func<Guid, string, string, Task<Result<bool>>>? compactMoved = null)
    {
        // Deskbar task 7fa337d4: compacts a big session that arrived cold, by its task, session id and folder here, before
        // its resume (Run). Answers whether a compaction ran, or a failure when Deskbar closed during it. None by default (a rig, the Linux host): it resumes as it came.
        this.compactMoved = compactMoved;
        // Claude Code's own .claude.json, where a folder's trust is written; a test names a file of its own.
        this.trustFile = trustFile ?? ClaudeTrustFile.DefaultPath;
        // Report Deskbar-reports #166: the wake a hosted session's Stop nudge starts, recorded in this PC's ledger, where the
        // session's transcript is (see the ProxyReply subscription below). None by default (a rig, the Linux host).
        this.recordWake = recordWake ?? (_ => { });
        // Deskbar task ca4f20b4: this PC's Claude logins (ClaudeAccountSwitch.Logins, uuids only), sent with the rows
        // (HostedRows.Logins) so the client can approve this PC's account before a session started here resumes there or on
        // another server. None by default (a rig, the Linux host): the rows carry none, as before.
        this.logins = logins;
        // Deskbar task db1f200c: approves, in this PC's .claude.json, the moves between the client's Claude logins carried on
        // a start (StartHosted.Logins) and this PC's own, before the session runs (Run). None by default (a rig, the Linux
        // host until it has one): nothing is approved, and a session started as an account this PC never saw may stop on
        // Claude Code's "This session belongs to another account", as before.
        this.approveMoves = approveMoves;
        // Deskbar task e27d08ab: whether words wait in a session's inbox or mid-turn file here, by its session id
        // (CommentInbox.Waiting), sent on each running row (HostedRow.Unread). None by default: the rows say nothing, and the
        // client's comments to that session stay Sent, as before.
        this.unread = unread;
        // Task pictures (remote sessions design, "Pictures"; HostedPictures): this PC's state folder, the parent of its
        // task-images, where the client's pictures are written and where its sessions' Read rule already reaches. None (a
        // rig): every TaskPicturePut is refused with the reason, and the client's paths reach the sessions as they were.
        this.picturesFolder = picturesFolder;
        // Task 3c74b7be: staging files of transfers a dropped link or a restart cut off are swept once at start, on the pool
        // (thousands of files after a bad day). An hour old: a transfer under way writes its file every few seconds.
        if (picturesFolder is { } sweep)
            _ = Task.Run(() =>
            {
                try
                {
                    var swept = HostedPictures.SweepStaging(sweep, DateTime.UtcNow.AddHours(-1));
                    if (swept > 0) trace($"remote hosting: {swept} unfinished picture transfers swept");
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    trace($"remote hosting: unfinished picture transfers not swept: {e.Message}");
                }
            });
        // Deskbar task d077ef48: when a background job began, by its short id (the job folder's creation time), for the
        // waiting-at-start test (WaitsAtStart). None by default: no session is ever taken for waiting, and a session
        // listed with no process ends as before.
        this.jobBegan = jobBegan ?? (_ => Maybe<DateTimeOffset>.None);
        // Server-first placement PR 3b: where Claude Code reads a session's transcript in a folder of this PC (ClaudeTranscript.
        // PathOf under its claude home), so a moved session's staged transcript is put there before its resume. Without one
        // (a rig) a resume start is refused with the reason.
        this.transcriptPathFor = transcriptPathFor;
        movesFolder = Path.Combine(stateFolder, "moves");
        // And how a question's Run button runs here for a hosted session (HostedCommandRuns in the app): headless, its
        // output as it comes. Without one every RunCommand is answered with the reason.
        this.run = run;
        // Deskbar task 16e20e78: why an ended hosted session ended, read from its background job's record by its short id
        // (HostedOutcome.Of). None by default (a rig, the Linux host until it has one): its rows carry no reason.
        this.outcomeOf = outcomeOf ?? (_ => Maybe<HostedOutcome>.None);
        this.sessionsInTurn = sessionsInTurn ?? (() => 0);
        // Part B: this PC's machine-busy state, sent on every set of rows so the client pauses hosted sessions while this PC
        // is busy. None by default: the rows carry none, and no hosted session is paused.
        this.load = load;
        // Step 5, part B: what keep-warm on the client judges a hosted session by, read from its transcript here (by its
        // session id and this PC's folder). None by default: the rows carry no facts, and the client keeps it no warmer.
        this.warmth = warmth ?? ((_, _) => Maybe<HostedWarmth>.None);
        // Step 6: where a hosted session's transcript is on this PC, by its session id and the folder it was started in.
        // Without one (a rig, a host that has none yet) every ask is answered with the reason, and the client stops asking.
        this.transcriptOf = transcriptOf;
        sharedPath = Path.Combine(stateFolder, "shared-transcripts.json");
        shared = LoadShared(sharedPath, trace);
        this.relaysCards = relaysCards ?? (() => false);
        // Step 5, part A: without a way to carry an act out (a rig, a host that has none yet), every act is refused with
        // the reason, so the client says it on the task instead of waiting.
        this.act = act ?? (_ => Task.FromResult(Result.Failure<HostedActOutcome>("this server's Deskbar cannot act on its sessions")));
        this.settings = settings;
        this.paths = paths;
        this.link = link;
        this.claude = claude;
        this.git = git;
        this.busyHold = busyHold;
        this.trace = trace;
        path = Path.Combine(stateFolder, "hosted.json");
        // A start that was in flight when Deskbar last stopped died with it (review finding 6).
        book = Load(path, trace).Restarted(DateTimeOffset.Now);

        // The client's pictures arrive before the message that names them (PictureCarryingLink on the client), and every
        // message whose text can name one is read through Pictured, which points those paths at this PC's copies. Pure text
        // work and a File.Exists per path, so it runs on the receive loop as it is.
        var fromClient = link.FromClient.Select(Pictured);
        subscriptions.Add(link.FromClient.OfType<TaskPicturePut>()
            .Subscribe(put => _ = Task.Run(() => StagePicture(put))));
        // Deskbar task 3c74b7be: the client asks whether this PC holds a picture before it sends its bytes. Hashing the copy
        // reads the file (once per run: HostedPictures.Sha256Of), so it runs on the pool, never on the receive loop.
        subscriptions.Add(link.FromClient.OfType<TaskPictureHeld>()
            .Subscribe(held => _ = Task.Run(() => CheckPicture(held))));
        subscriptions.Add(fromClient.OfType<StartHosted>()
            .Subscribe(start => _ = Task.Run(() => Start(start))));
        // The client's answers to hosted calls, on the receive loop as they come: Resolve only takes a lock, and a wake it
        // records is one line appended to wakes.log and the usage log, as small as the trace line beside it.
        //
        // A STOP NUDGE'S WAKE (report Deskbar-reports #166). A hosted session's Stop hook runs on the client, which records
        // the nudge it answers with (set-aside, closing question, parked) in the client's ledger. The session's transcript
        // is written here, though, and this PC's usage digest, audit and alarm read this PC's transcripts against this PC's
        // ledger (WakeLedger.Attribute): one server's transcripts held 278 nudged turns and its ledger 2 entries, so the rest
        // read as typed. The answer names the wake (ProxyReply.Wake), and it is recorded here for the call's session and task,
        // stamped as the answer arrives, on this PC's clock and before the ticket resolves: the session is handed the answer
        // only after that (its proxy-wait polls the resolved ticket), so the entry falls before the turn the nudge begins,
        // whatever the two clocks say. Only for the answer that resolves the call: a late or repeated one is dropped, and
        // with it its wake.
        subscriptions.Add(fromClient.OfType<ProxyReply>()
            .Subscribe(reply =>
            {
                var arrived = DateTimeOffset.UtcNow;
                calls.Resolve(reply).Match(
                    call =>
                    {
                        if (reply.Wake is { } name)
                            WakeLedger.ReasonNamed(name).Match(
                                reason => this.recordWake(new WakeEntry(arrived, call.SessionId, Maybe.From(call.TaskId), reason)),
                                () => trace($"remote hosting: the answer to {reply.Id:N} names a wake this build does not know, {name}; not recorded"));
                    },
                    () => trace($"remote hosting: a late or unknown answer {reply.Id:N} dropped"));
            }));
        subscriptions.Add(live.Subscribe(Polled));
        // The client's comments, stops and ends for hosted sessions (step 5, part A). Carried out on the pool: the app's
        // own work (a resume, a stop) takes seconds and must not hold the link's receive loop.
        subscriptions.Add(fromClient.OfType<HostedAct>()
            .Subscribe(request => _ = Task.Run(() => Act(request))));
        // The client's asks for a hosted session's transcript (step 6, TranscriptMirror): read and answered on the pool, since
        // a catching-up answer reads up to TranscriptMirror.Budget from disk.
        subscriptions.Add(link.FromClient.OfType<TranscriptWant>()
            .Subscribe(want => _ = Task.Run(() => Share(want))));
        // PR 3b: the chunks of a moved session's transcript, staged until its start (on the pool: a file write), and the
        // Run button's commands for hosted sessions, run headless with their output streamed back.
        subscriptions.Add(link.FromClient.OfType<TranscriptPut>()
            .Subscribe(put => _ = Task.Run(() => Staged(put))));
        // Deskbar task 203b7362: the client's asks for the work a session packed when it left (on the pool: a file read).
        subscriptions.Add(link.FromClient.OfType<WorkWant>()
            .Subscribe(want => _ = Task.Run(() => ServeWork(want))));
        subscriptions.Add(link.FromClient.OfType<RunCommand>()
            .Subscribe(command =>
            {
                // The run's stop is registered here, on the link's thread, before RunFor starts on the pool (review of
                // Deskbar-reports #129): the link hands messages on in order, so a RunStop right behind its RunCommand
                // always finds it, even while RunFor still waits on the hosted records' lock.
                var stop = new CancellationTokenSource();
                runsGoing[command.Id] = stop;
                _ = Task.Run(() => RunFor(command, stop));
            }));
        // Deskbar-reports #129: the client's Stop on a run's page ends that run here (StopRun). On the pool, as the other
        // handlers: the cancel runs the run's finally inline (the process tree's kill, the folder's delete), which must not
        // hold up the link's other messages.
        subscriptions.Add(link.FromClient.OfType<RunStop>()
            .Subscribe(stop => _ = Task.Run(() => StopRun(stop))));

        // Part B: the outbox and the mirror, kept beside hosted.json.
        outbox = new HostedOutbox(stateFolder, () => DateTimeOffset.Now, trace);
        mirrorPath = Path.Combine(stateFolder, "mirror.json");
        mirror = LoadMirror(mirrorPath, trace);
        subscriptions.Add(fromClient.OfType<HostedTask>().Subscribe(Mirror));
        // The client applied the entries up to AfterSeq (or, after a Welcome, says where it stands): those go, and the next
        // batch follows. Acknowledged takes the outbox's lock and writes the file; on the receive loop that is brief.
        subscriptions.Add(link.FromClient.OfType<OutboxFrom>().Subscribe(from =>
        {
            outbox.Acknowledged(from.AfterSeq);
            SendOutbox(from.AfterSeq);
        }));
        // Whether the client keeps the outbox, remembered across its absence (review of PR B, finding 4): while the link is
        // down there are no peer features to read, and a client known not to keep one gets PR A's answers, not "queued".
        // Read at each connection; until the first, assumed (both ends update together, from the same releases).
        subscriptions.Add(link.Changed.StartWith(Unit.Default)
            .Where(_ => link.Server.State == LinkState.Connected)
            .Subscribe(_ =>
            {
                clientKeepsOutbox = link.Server.PeerFeatures.Contains(LinkFeatures.HostedOutbox);
                clientTakesQuestions = link.Server.PeerFeatures.Contains(LinkFeatures.HostedPermission);
                // Whatever waits goes at once on a new connection (finding 2): the client's own ask may have come before
                // this subscription, or been lost.
                SendOutbox(0);
            }));
        // And again every half minute while entries wait (findings 1 and 2, and a send that failed with the link up): the
        // outbox must never wait on one message getting through. The client skips what it has already applied, by seq.
        subscriptions.Add(Observable.Interval(OutboxResend).Subscribe(_ =>
        {
            if (outbox.Any) SendOutbox(0);
        }));

        // WHAT THIS PC'S OWN DESKBAR SHOWS OF THE SESSIONS IT RUNS (Deskbar task ee0bf0c4, HostedView). Every change that can
        // alter the view pulses `changed`: a record saved (Save), a task mirrored (Mirror), a memory sample, and the link
        // (the client's machine name). The pulses are throttled so a poll that saves and mirrors at once builds one view,
        // and the build runs on the throttle's own thread, inside the throttle's lock and never under `gate` (Build reads the
        // book without it; its comment has the deadlock that taking it caused, task cfb38586). Initial view at once.
        subscriptions.Add(changed
            .Throttle(ViewSettle)
            .Merge(Observable.Return(Unit.Default))
            .Subscribe(_ => shown.OnNext(Build())));
        subscriptions.Add(link.Changed.Subscribe(_ => changed.OnNext(Unit.Default)));
        // Memory: sampled only while something runs, since a sample reads every process on the machine.
        if (sessionMemory is not null)
            subscriptions.Add(Observable.Interval(MemoryEvery).Subscribe(_ =>
            {
                bool any;
                lock (gate) any = book.Sessions.Any(s => s.State == HostedState.Running);
                if (!any)
                {
                    if (memory.Count == 0) return;
                    memory = EmptyMemory;
                    Pulse();
                    return;
                }
                try
                {
                    memory = sessionMemory();
                    Pulse();
                }
                catch (Exception e)
                {
                    // Reading processes can fail in odd ways (access, a process gone mid-read); the last sample stays.
                    trace($"remote hosting: session memory not read: {e.Message}");
                }
            }));
    }

    static readonly TimeSpan ViewSettle = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan MemoryEvery = TimeSpan.FromSeconds(30);
    static readonly IReadOnlyDictionary<string, long> EmptyMemory = new Dictionary<string, long>();
    readonly System.Reactive.Subjects.Subject<Unit> changed = new();
    readonly System.Reactive.Subjects.BehaviorSubject<HostedView> shown = new(HostedView.Empty);
    // The last memory sample, swapped whole (read by Build on the throttle's thread).
    volatile IReadOnlyDictionary<string, long> memory = EmptyMemory;
    // The repo of each worktree, read once per folder from its .git (GitOrigin.OfFolder reads files, no git process).
    readonly ConcurrentDictionary<string, string> repos = new(StringComparer.OrdinalIgnoreCase);

    void Pulse() => changed.OnNext(Unit.Default);

    // A worktree's repo, kept once found. A miss is not kept (CLAUDE.md, "never cache a lookup failure that can succeed
    // later"): a folder being prepared has no .git yet.
    Maybe<string> RepoOf(string folder)
    {
        if (repos.TryGetValue(folder, out var known)) return known;
        var found = Directory.Exists(folder) ? GitOrigin.OfFolder(folder) : Maybe<string>.None;
        if (found.HasValue) repos[folder] = found.Value;
        return found;
    }

    /// <summary>
    /// The sessions this PC runs for the paired client, as its own Deskbar shows them (Deskbar task ee0bf0c4): current at
    /// once on subscribe, then after every change. Raised on a pool thread; the UI observes it on its dispatcher.
    /// </summary>
    public IObservable<HostedView> Shown => shown.AsObservable();

    /// <summary>The view as it stands now (`remote hosted`).</summary>
    public HostedView View => shown.Value;

    // NEVER TAKE `gate` (OR ANY LOCK) IN HERE (Deskbar task cfb38586). Build runs inside Throttle's timer callback, and Rx
    // forwards a throttled value while holding the throttle's own lock. Save pulses `changed` while holding `gate`, and
    // Pulse enters that same throttle lock. With `lock (gate)` here the two orders crossed: the timer thread held the
    // throttle's lock and waited for `gate`, the UI thread (Polled, then Save, then Pulse) held `gate` and waited for the
    // throttle's lock. That deadlocked IT-PC094's Deskbar on 2.6.222 (dotnet-stack, 2026-12-13): the UI thread froze, the
    // control pipe answered "busy" to every hook, and the link's receive loop (LinkServer.Heard -> RemoteLinkHost.Publish
    // -> the same throttle) stopped, so the client's task chat showed no step of a hosted session for twelve minutes while
    // it worked. The book is an immutable record replaced whole under `gate`, so one volatile read is a consistent snapshot.
    HostedView Build()
    {
        var snapshot = Volatile.Read(ref book);
        var mirrored = mirror;
        // The paired client's name: the connected one's, else the name it paired with (LinkServer keeps both in the status).
        return HostedViews.Of(link.Server.PeerMachine, snapshot,
            id => mirrored.TryGetValue(id, out var m) ? Maybe.From(m.Record) : Maybe<string>.None,
            RepoOf,
            memory);
    }

    static readonly TimeSpan OutboxResend = TimeSpan.FromSeconds(30);
    // Whether the client takes a hosted session's permission questions, as it said at its last connection; assumed until
    // the first, as clientKeepsOutbox is (hosted cards plan, R9): a question asked while the client sleeps waits for it.
    volatile bool clientTakesQuestions = true;
    readonly Func<bool> relaysCards;

    /// <summary>
    /// Whether a hosted session's permission questions are registered here and relayed to the client (TaskSessionCommands.
    /// RelaysQuestions, plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md): the session is on a hosted
    /// record, by id or short id, and the client takes questions. A session still launching is not yet: its first
    /// permission prompt comes after its first turn began, long after the launch printed its id.
    /// </summary>
    public bool RelaysQuestions(string sessionId) => clientTakesQuestions && TaskOfSession(sessionId).HasValue;

    /// <summary>The client's task a hosted session works for, by its id or short id; none for a session this PC does not host.</summary>
    public Maybe<Guid> TaskOfSession(string sessionId)
    {
        lock (gate) return book.TaskOf(sessionId);
    }
    // Whether the client keeps the outbox, as it said at its last connection (finding 4).
    volatile bool clientKeepsOutbox = true;

    /// <summary>
    /// A call that may be a hosted session's (TaskSessionCommands.Hosted, remote sessions step 4). None when this PC does
    /// not host that session, so the call runs here. For a hosted one: Pending with a ticket while the call goes to the
    /// client, or at once what the session is told when it cannot go (HostedCallFallback). Called on the UI thread for
    /// every hook and task command, so it never waits: the send runs on the pool, and its failure resolves the ticket.
    ///
    /// Hosted by id (the record's session id, or its short id as a prefix of the session id). A call from a folder a
    /// launch is running in, before that launch has printed its short id, is held, never sent on the folder alone: the
    /// person may run a session of their own in that clone (review V3). Two tasks of one repo can launch in the same
    /// folder at once (both in the clone's main checkout), so the task a held call names is only a guess: the launch whose
    /// short id the session's id starts with is the one that releases it, and it is sent with THAT launch's task
    /// (HostedCalls.Confirm).
    /// </summary>
    public Maybe<ControlReply> Hosted(HostedCaller caller)
    {
        Guid taskId;
        string? held = null;
        lock (gate)
        {
            // A /clear gave the session a new id inside its job: the record follows it before anything looks the id up, and
            // the client is sent the rows at once, since it takes calls only of sessions it knows (Deskbar task 5d29f42c).
            if (caller.ClearedJob is { HasValue: true } job && book.Cleared(job.Value, caller.SessionId, DateTimeOffset.Now) is var cleared && cleared != book)
            {
                book = cleared;
                Save();
                trace($"remote hosting: job {job.Value} was cleared; its conversation is {caller.SessionId} now");
                _ = Task.Run(SendRows);
            }
            if (book.TaskOf(caller.SessionId) is { HasValue: true } byId)
            {
                taskId = byId.Value;
                // A SessionStart of a session the book has as ended: it runs again (a comment or the keeper resumed it), so
                // its record does too, before the next poll can send the client an "ended" row for the session this very
                // hook puts back on its task (HostedBook.StartedAgain, Deskbar-reports #121). Whether the client is there
                // or away: the record is this PC's own view of the session.
                // The book is asked first, which is cheap; the hook's JSON is parsed only when an ended record of this
                // session is at stake, not for every hook (a PostToolUse payload can be large; review of the fix).
                if (caller.Hook && book.StartedAgain(caller.SessionId, DateTimeOffset.Now) is var next && next != book
                    && HostedAway.IsSessionStart(caller.Args))
                    StartedAgain(next, caller.SessionId);
            }
            // Only a hook is held on its folder (PR B): a task command comes after the session's first turn began, when the
            // launch has long printed its id, so one from a launching folder is the person's own session's and runs here.
            else if (caller.Hook && caller.Folder is { } folder
                     && launching.FirstOrDefault(l => paths.Same(l.Value, folder)) is { Value: not null } launch)
                (taskId, held) = (launch.Key, launch.Value);
            else
                return Maybe<ControlReply>.None;
        }

        var machine = link.Server.PeerMachine ?? "the paired PC";
        var notSent = HostedCallFallback.NotSent(caller.Hook, machine);
        var budget = caller.Hook ? HostedCalls.HookBudget : HostedCalls.CommandBudget;
        var call = new ProxyCall(Guid.NewGuid(), taskId, caller.SessionId, caller.Args.ToValueList(), (long)budget.TotalMilliseconds);
        if (HostedCallFallback.Sized(call) is not { HasValue: true } sized)
        {
            trace($"remote hosting: a call of {caller.SessionId} is too big for the link; answered here");
            return notSent;
        }

        // LIVE OR AWAY (part B). Live: the call goes over and its caller polls. Away: answered here from the outbox and the
        // mirror (Away). The client is away when the link is down, and also while the outbox still holds entries it has not
        // acknowledged (review V4): a live `task answered` must not run before a queued `task ask` from the outage. A client
        // without the outbox (an older build) gets part A's answers: no live call queues behind entries it will never take.
        var connected = link.Server.State == LinkState.Connected;
        var keepsOutbox = connected ? link.Server.PeerFeatures.Contains(LinkFeatures.HostedOutbox) : clientKeepsOutbox;
        var live = connected && link.Server.PeerFeatures.Contains(LinkFeatures.HostedProxy) && !(keepsOutbox && outbox.Any);
        if (!live)
            return held is not null ? notSent : keepsOutbox ? Away(sized.Value, caller.Hook, machine) : notSent;

        var timedOut = HostedCallFallback.TimedOut(caller.Hook, machine);
        // What the session gets when the client does not answer in time, or the send fails: the outbox's answer when the
        // client keeps one (the call is queued with its own id, so if the client did run it late, it skips the replay).
        Func<ProxyCall, bool, ControlReply> expired = (c, sent) =>
            keepsOutbox ? Away(c, caller.Hook, machine) : sent ? timedOut : notSent;
        if (held is null)
        {
            var pending = calls.Open(sized.Value, expired, notSent);
            Send([sized.Value]);
            return pending;
        }
        // A held call is opened under the gate, and Run confirms and closes the launch under it too (review of PR A, finding
        // 3): otherwise the launch could print its id and close between the lookup above and the Open, and the call would
        // wait out its hold for a Confirm that already ran. If the launch has closed meanwhile, the book has the short id.
        Guid recorded;
        lock (gate)
        {
            if (launching.Values.Any(f => f == held)) return calls.Open(sized.Value, expired, notSent, held);
            if (book.TaskOf(caller.SessionId) is not { HasValue: true } byIdNow) return notSent;
            recorded = byIdNow.Value;
        }
        var direct = sized.Value with { TaskId = recorded };
        var released = calls.Open(direct, expired, notSent);
        Send([direct]);
        return released;
    }

    // THE ANSWER WHILE THE CLIENT IS AWAY (HostedAway, part B): queue a change, a pull request or a Stop's check in the
    // outbox; answer a read and SessionStart from the mirror; anything else quietly. Never takes `gate` (it is called under
    // HostedCalls' lock when a ticket expires, and Hosted takes `gate` before that lock), only the outbox's and the
    // mirror's own.
    ControlReply Away(ProxyCall call, bool hook, string machine)
    {
        var road = HostedAway.RoadOf(call.Args);
        // The mirror is the client's `task show`, which names the session's folder on the client; a session that reads it
        // here gets its own folder on this PC instead, as the client's live answer does (HostedCallArgs.ReplyForServer,
        // Deskbar task 54972e42), so a Run block it writes while the client is away does not cd to a drive this PC lacks.
        var record = (mirror.TryGetValue(call.TaskId, out var m) ? Maybe.From(m.Record) : Maybe<string>.None)
            .Map(r => HostedCallArgs.ReplyForServer(r, call.SessionId, HostedCallArgs.ServerFolder(call.Args)));
        switch (road)
        {
            case HostedAway.Road.Read:
                return HostedAway.Read(call.Args, call.TaskId, record, machine);
            case HostedAway.Road.Briefing:
                return HostedAway.Briefing(record, machine);
            case HostedAway.Road.Queue:
                var queued = outbox.Append(OutboxKind.Call, call);
                if (queued.IsFailure)
                {
                    trace($"remote hosting: {call.Id:N} of {call.SessionId} not queued: {queued.Error}");
                    return HostedCallFallback.NotSent(hook, machine);
                }
                trace($"remote hosting: {call.Id:N} of {call.SessionId} queued as {queued.Value.Seq}");
                // The first entry (an outage that is not one: a call that timed out with the link up) goes at once; later
                // ones follow the client's acknowledgement of the batch before (OutboxFrom), or the half-minute resend.
                if (queued.Value.First) SendOutbox(0);
                return HostedAway.Queued(hook, machine);
            default:
                return HostedCallFallback.Quiet;
        }
    }

    // The outbox entries after `seq` to the client, when it is there and keeps the outbox. On the pool; a failure is traced,
    // and the client asks again after its next Welcome.
    void SendOutbox(long seq)
    {
        if (link.Server.State != LinkState.Connected || !link.Server.PeerFeatures.Contains(LinkFeatures.HostedOutbox)) return;
        var batch = outbox.After(seq);
        if (batch.Count == 0) return;
        _ = Task.Run(async () =>
        {
            var sent = await link.ToClient(new OutboxEntries(batch.ToValueList())).ConfigureAwait(false);
            if (sent.IsFailure) trace($"remote hosting: outbox entries from {batch[0].Seq} not sent: {sent.Error}");
        });
    }

    // THE MIRROR (part B): the client's task, as `task show` prints it there, for each task a hosted session works for, kept
    // in mirror.json so a server restart while the client sleeps still has it. Immutable and swapped whole, so it needs no
    // lock (Away reads it under HostedCalls' lock).
    sealed record Mirrored(string Record, DateTimeOffset At);
    static readonly TimeSpan KeepMirrored = TimeSpan.FromDays(7);
    System.Collections.Immutable.ImmutableDictionary<Guid, Mirrored> mirror = System.Collections.Immutable.ImmutableDictionary<Guid, Mirrored>.Empty;

    void Mirror(HostedTask task)
    {
        var cut = DateTimeOffset.Now - KeepMirrored;
        System.Collections.Immutable.ImmutableInterlocked.Update(ref mirror, m =>
            m.RemoveRange(m.Where(e => e.Value.At < cut).Select(e => e.Key)).SetItem(task.TaskId, new Mirrored(task.Record, DateTimeOffset.Now)));
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(mirrorPath)!);
            DurableFile.Write(mirrorPath, JsonSerializer.Serialize(mirror, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"remote hosting: {mirrorPath} not written: {e.Message}");
        }
        finally
        {
            // A new status line or question shows on this PC's list (Deskbar task ee0bf0c4).
            Pulse();
        }
    }

    static System.Collections.Immutable.ImmutableDictionary<Guid, Mirrored> LoadMirror(string path, Action<string> trace)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<Guid, Mirrored>>(File.ReadAllText(path), Json)?.ToImmutableDictionary()
                  ?? System.Collections.Immutable.ImmutableDictionary<Guid, Mirrored>.Empty
                : System.Collections.Immutable.ImmutableDictionary<Guid, Mirrored>.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            trace($"remote hosting: {path} not read, starting empty: {e.Message}");
            return System.Collections.Immutable.ImmutableDictionary<Guid, Mirrored>.Empty;
        }
    }

    /// <summary>
    /// `proxy-wait <ticket>` (TaskSessionCommands.ProxyWait): answered from the tickets, without the UI thread, a final
    /// answer wrapped so the caller can tell it from a poll that broke (HostedCalls.ForPoll).
    /// </summary>
    public ControlReply ProxyWait(string ticket) => HostedCalls.ForPoll(calls.Poll(ticket));

    // Calls to the client, in order, on the pool; a failed send gives the session its not-sent answer at once rather than
    // at the deadline. Several at once are the held calls a launch released, which go in the order they came.
    void Send(IReadOnlyList<ProxyCall> outgoing) =>
        _ = Task.Run(async () =>
        {
            foreach (var call in outgoing)
            {
                var sent = await link.ToClient(call).ConfigureAwait(false);
                if (sent.IsSuccess) continue;
                trace($"remote hosting: call {call.Id:N} of {call.SessionId} not sent: {sent.Error}");
                calls.Failed(call.Id);
            }
        });

    // ---- the client's acts (step 5, part A) ----

    readonly Func<HostedActRequest, Task<Result<HostedActOutcome>>> act;
    readonly HostedActLedger acts = new();

    // One act from the client: checked against the book (the session must be one this PC hosts FOR THAT TASK, so a client
    // cannot make the server act on the person's own sessions or another task's), carried out once (the ledger answers a
    // repeat), and answered. The answer is sent even when the act was refused, so the client stops resending it.
    async Task Act(HostedAct request)
    {
        switch (acts.Begin(request.Id))
        {
            case ActSeen.Running:
                trace($"remote hosting: act {request.Id:N} is a repeat of one under way, not run again");
                return;
            case ActSeen.Done(var answer):
                trace($"remote hosting: act {request.Id:N} is a repeat, its answer sent again");
                await Answer(answer).ConfigureAwait(false);
                return;
        }
        // Stamped before the act is carried out (see RecordWake): a resume begins the session's turn inside Carry.
        var arrived = DateTimeOffset.UtcNow;
        var known = Known(request.TaskId, request.SessionId);
        var done = known.HasNoValue
            ? Result.Failure<HostedActOutcome>("the server has no record of this session any more")
            // PR 3b: the session moves to another machine. Its work must be on origin first (SessionMove.NotPushed, read in
            // this PC's folder); then it is ended as End ends it, so two copies never run.
            // The End a leave makes takes the session's unread words with it (HostedActKind.TakeUnread, Deskbar-reports #140):
            // the session goes to another machine, and words left in its inbox here would never reach it there.
            : request.Kind == HostedActKind.Leave
                ? await Leave(new HostedActRequest(HostedActKind.End, known.Value.SessionId ?? request.SessionId,
                    known.Value.ShortId.AsMaybe(), known.Value.Folder, HostedActKind.TakeUnread), carry: request.Text == HostedActKind.CarryWork).ConfigureAwait(false)
            // HoldForMove (Deskbar-reports #140): the session's waiter here leaves its inbox for the queued move.
            : request.Kind is HostedActKind.Comment or HostedActKind.Stop or HostedActKind.End or HostedActKind.KeepWarm or HostedActKind.KeepWarmEnd
                    or HostedActKind.AnswerStart or HostedActKind.Screen or HostedActKind.ScreenPress or HostedActKind.RemoteControl
                    or HostedActKind.SwitchModel
                    or HostedActKind.HoldForMove
                // A comment resumes a sleeping session in its folder, so a worktree removed meanwhile is made again first.
                // Not for one meant only for a running turn: it never resumes anything.
                ? await (request.Kind == HostedActKind.Comment && !request.IntoTurnOnly ? WithFolder(known.Value.Folder, request.Text) : Task.FromResult(Result.Success(request.Text)))
                    .Bind(text => Carry(new HostedActRequest(request.Kind, known.Value.SessionId ?? request.SessionId,
                        known.Value.ShortId.AsMaybe(), known.Value.Folder, text, request.TurnAgeMs,
                        request.IntoTurnOnly, request.StopsTurn,
                        WaitsAtStart: lastWaiting.Contains(known.Value.SessionId ?? request.SessionId),
                        TaskId: request.TaskId, Wake: request.Wake))).ConfigureAwait(false)
                : Result.Failure<HostedActOutcome>($"this server does not know the act {request.Kind}");
        trace($"remote hosting: {request.Kind} {request.Id:N} for {request.SessionId} of task {request.TaskId}: {(done.IsSuccess ? done.Value.Road : done.Error)}");
        if (done.IsSuccess && request.Kind == HostedActKind.Comment && !request.IntoTurnOnly && TakesLine(request.Text)) madeAgain.TryRemove(known.Value.Folder, out _);
        if (done.IsSuccess) RecordWake(request, known.Value.SessionId ?? request.SessionId, arrived, done.Value.TurnBegun);
        // An End or a Leave that worked ends the record now (Deskbar task e88e67d0, bug 2). It used to stay Running until
        // the session had been missing from `claude agents` for ListLag (two minutes): meanwhile WantsStart refused every
        // new start of the task, and the client, seeing the row still running, joined the ended session again as live.
        var endedRecord = done.IsSuccess && request.Kind is HostedActKind.End or HostedActKind.Leave && EndRecord(request.TaskId, known.Value);
        // A session that left its fresh worktree (task 12bb31f2) leaves it behind for good: it goes too (RemoveFresh), once
        // the ended session's process has had a moment to let go of its files. A folder still held stays until the record
        // is dropped, when RemoveFresh is asked again.
        if (done.IsSuccess && request.Kind == HostedActKind.Leave && known.Value.Fresh)
            _ = Task.Run(async () =>
            {
                await Task.Delay(LeaveSettle).ConfigureAwait(false);
                await RemoveFresh(request.TaskId, known.Value.Folder, "its session left for another machine").ConfigureAwait(false);
            });
        var reply = done.IsSuccess
            ? new HostedActDone(request.Id, done.Value.Road, null) { Reply = done.Value.Reply, WithUnread = done.Value.WithUnread, Carried = done.Value.Carried, StoppedTurn = done.Value.StoppedTurn, Screen = done.Value.Screen, Link = done.Value.Link, Unread = done.Value.Unread }
            : new HostedActDone(request.Id, HostedActRoad.None, done.Error);
        acts.Finish(reply);
        await Answer(reply).ConfigureAwait(false);
        // The rows that say it ended go AFTER the answer (review finding 2): the answer is what marks the session ended by
        // the person on the client, and rows first would make the client take it for a silent end and ask where to start
        // it again.
        if (endedRecord) await SendRows().ConfigureAwait(false);
    }

    // THE FOLDER A COMMENT'S SESSION RESUMES IN, MADE AGAIN WHEN IT IS GONE (Deskbar task 16693cca; RemovedWorktree has the
    // why). Answers the comment's text, with a last line telling the session its checkout is a new one. A worktree that is
    // there, the usual case, costs one File.Exists. A folder that is no worktree of a clone still on this PC goes on
    // unchanged, and the resume refuses it in its own words. Under the repo's lock, as Prepare is, and looked at again
    // inside it, so two comments sent together make it once.
    //   * Its .git file is the test, not the folder: a removal that failed half way leaves a folder without one, and git
    //     there finds the enclosing clone, so the session would work in the person's main checkout. A leftover with files in
    //     it is refused, as Reuse refuses it.
    //   * The new checkout gets what Run gives a new one: the trust, and the MCP servers' answers the clone already has, or
    //     the session would stop at a question nobody sees.
    //   * The line is owed (`madeAgain`) until a comment that carries it went through, so a resume that fails after the
    //     folder was made does not lose it.
    //   * Nothing may escape: an act that throws here would never be answered (HostedActLedger keeps it Running).
    async Task<Result<string>> WithFolder(string folder, string text)
    {
        if (!RemovedWorktree.CloneOf(folder).TryGetValue(out var clone)) return text;
        try
        {
            if (!IsCheckout(folder) && Directory.Exists(clone)
                && await MakeAgain(clone, folder).ConfigureAwait(false) is { IsFailure: true } notMade)
                return Result.Failure<string>(notMade.Error);
        }
        catch (Exception e)
        {
            return Result.Failure<string>($"its worktree {folder} was removed and could not be made again: {e.Message}");
        }
        return madeAgain.TryGetValue(folder, out var at) && TakesLine(text)
            ? text.TrimEnd() + "\n\n" + SessionBriefing.WorktreeMadeAgain(at)
            : text;
    }

    // A comment that is a typed slash command stays the whole prompt: a line after it would become its arguments.
    static bool TakesLine(string text) => !text.StartsWith('/');

    static bool IsCheckout(string folder) => File.Exists(Path.Combine(folder, ".git"));

    // Worktrees made again whose session has not been told yet, with where each stands (WithFolder).
    readonly ConcurrentDictionary<string, string> madeAgain = new(StringComparer.OrdinalIgnoreCase);

    async Task<Result> MakeAgain(string clone, string folder)
    {
        var origin = await git.Run(clone, "remote", "get-url", "origin").ConfigureAwait(false);
        if (origin.IsFailure) return Result.Failure($"its worktree {folder} was removed, and the origin of {clone} could not be read to make it again: {origin.Error.Trim()}");
        var repoLock = repoLocks.GetOrAdd(GitOrigin.RepoOfUrl(origin.Value.Trim()).GetValueOrDefault(origin.Value.Trim()), _ => new SemaphoreSlim(1, 1));
        await repoLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsCheckout(folder)) return Result.Success();
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
                return Result.Failure($"{folder} is there but is not a git worktree; remove it on this PC first.");
            var made = await RemovedWorktree.MakeAgain(git, clone, folder, FetchTimeout).ConfigureAwait(false);
            trace($"remote hosting: the removed worktree {folder} {(made.IsSuccess ? $"made again at {made.Value} for a comment" : $"not made again: {made.Error}")}");
            if (made.IsFailure)
            {
                // Nothing was in the folder before, so what a checkout stopped at its time limit left there is only its own.
                if (Directory.Exists(folder)) DeleteTree(folder);
                return made;
            }
            madeAgain[folder] = made.Value;
            TrustForStart(folder, clone);
            McpApprovalFile.Inherit(folder).TapError(error => trace($"remote hosting: MCP answers not carried into {folder}: {error}"));
            return Result.Success();
        }
        finally
        {
            repoLock.Release();
        }
    }

    // A DELIVERED COMMENT'S WAKE (after report Deskbar-reports #166, which did the same for the Stop nudge's, ProxyReply.Wake).
    // Every other wake the client sends a hosted session goes as a HostedAct Comment: the user's and the manager's comments,
    // stall asks, watch nudges, deploy checks. The client records each in ITS ledger when HostedActDone comes back, but the
    // session's transcript is written here, and this PC's usage digest, audit and alarm read this PC's transcripts against
    // this PC's ledger (WakeLedger.Attribute), so without this entry they read every such turn as typed.
    //
    // Recorded only once the act was carried out (a refused one woke nothing, and would be blamed for the next typed turn),
    // but stamped as it arrived, before Carry: a resume begins the turn inside Carry, and WakeLedger gives a turn the last
    // entry recorded no later than it began. A comment left in the inbox of a session already in a turn is stamped during
    // that turn and so goes to the next one, as the ledger intends.
    //
    // A RESUME BURST (Deskbar task 9edfdc92). Acts run side by side on the pool, so a burst the client sends on reconnect
    // can resume the session with one comment while the next goes into its inbox as it settles (HostedSessionActs'
    // Settle). Stamped as they arrived, both fell before the resumed turn began: that turn took the later one, the inbox
    // one's, and the turn the inbox one starts, after the resumed turn's Stop hook hands it over, read as typed. So a
    // message put into the inbox while an act that may resume the same session was under way carries TurnBegun
    // (HostedActOutcome, HostedSessionActs.Beginning has the rules): once those acts have ended, the moment the session's
    // last `claude --bg --resume` returned, by when its turn had begun. The entry waits for it and is stamped then, if that
    // is later than the arrival, so it lands after the resumed turn began and before the hand-over's turn begins, and each
    // turn gets its own. The wait is on the pool and holds nothing, the answer has gone already; it lasts as long as those
    // acts do, and a Deskbar that exits meanwhile loses the entry.
    // The same field carries the moment of a resume that followed a compaction (Deskbar task 1a65ab5d): the compaction is a
    // turn with an entry of its own, stamped after the act arrived, so the message's entry must come after that one.
    // STILL OPEN: the client's own ledger stamps every act at its answer (HostedActSender.Answered), and two comments that
    // both go into an idle session's inbox moments apart, the first handed over before the second lands, are both stamped
    // before the first one's turn begins (no act here begins it: the waiter does, in its own process). Stamping an inbox
    // delivery when the waiter hands it over would close that one.
    //
    // A comment into the running turn (TurnAgeMs) is marked IntoTurn, as the client marks its own. A repeat of the act is
    // answered from HostedActLedger before it gets here, so it is never recorded twice. The session id is this PC's (the
    // book's), the one its transcript carries.
    void RecordWake(HostedAct request, string sessionId, DateTimeOffset arrived, Task<Maybe<DateTimeOffset>>? turnBegun)
    {
        if (request.Kind != HostedActKind.Comment || request.Wake is not { } name) return;
        if (!WakeLedger.ReasonNamed(name).TryGetValue(out var reason))
        {
            trace($"remote hosting: act {request.Id:N} names a wake this build does not know, {name}; not recorded");
            return;
        }
        void Record(DateTimeOffset at) =>
            recordWake(new WakeEntry(at, sessionId, Maybe.From(request.TaskId), reason, IntoTurn: request.TurnAgeMs.HasValue));
        if (turnBegun is null)
        {
            Record(arrived);
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                var began = await turnBegun.ConfigureAwait(false);
                var at = began.HasValue && began.Value > arrived ? began.Value : arrived;
                trace($"remote hosting: act {request.Id:N} went into the inbox during a resume of {sessionId}, or was resumed after a compaction; its wake is stamped {(at > arrived ? "at that resume" : "as it arrived")}");
                Record(at);
            }
            catch (Exception e) { trace($"remote hosting: the wake of act {request.Id:N} was not recorded: {e.Message}"); }
        });
    }

    // The record the act ended, marked Ended from now (HostedBook.EndedByAct), saved; only while it is still that running
    // record (a new start of the task since is not touched). Whether it changed: the caller sends the rows after its answer.
    bool EndRecord(Guid taskId, HostedSession ended)
    {
        lock (gate)
        {
            var next = book.EndedByAct(taskId, ended, DateTimeOffset.Now);
            if (next == book) return false;
            book = next;
            Save();
            return true;
        }
    }

    // Under gate (Hosted takes it): the book with the session's ended record running again (HostedBook.StartedAgain),
    // saved and traced. Rows go out at once as well (review of the fix): rows a poll built just before this hook, still
    // on their way, say ended and would end the entry the hook's SessionStart rejoins on the client; the fresh rows follow
    // them and say running, so the client's next pass joins it again at once rather than a poll later.
    void StartedAgain(HostedBook next, string sessionId)
    {
        book = next;
        Save();
        trace($"remote hosting: {sessionId} sent its SessionStart while its record was ended; running again");
        _ = Task.Run(SendRows);
    }

    // THE LEAVE ACT (PR 3b): refused with the reason while the folder holds work origin does not have, else the session ends.
    // A session in a turn is the client's to refuse (it sees the turn by the session's hooks); ending it here would cut the
    // turn off, which End does too and which the client asked for only once it found no turn under way.
    //
    // CARRYING THE WORK INSTEAD (Deskbar task 203b7362, `carry`: the client sent HostedActKind.CarryWork). A folder holding
    // work origin lacks is packed (WorkCarry.Pack, with a backup ref in its repo) where WorkWant serves it, and the session
    // ends; the folder itself is left as it is, so the work is still here if its apply on the target goes wrong. What a move
    // cannot carry still refuses: work in more than one folder, or a folder git could not read (SessionMove.CarryFolder).
    async Task<Result<HostedActOutcome>> Leave(HostedActRequest end, bool carry)
    {
        // Every folder the session worked in (review of PR 3b): the one it was started in, and the ones its transcript
        // names, since a session that entered a worktree commits there. A folder that is gone holds no work to lose.
        var lines = transcriptOf?.Invoke(end.SessionId, end.Folder) is { HasValue: true } transcript
            ? await Task.Run(() => SessionMove.LinesOf(transcript.Value)).ConfigureAwait(false)
            : [];
        // A package an earlier leave of this session left must never be served for this one (review).
        var package = SessionMove.PackedWorkPath(movesFolder, end.SessionId);
        TryDelete(package);
        var held = await SessionMove.Held(git, SessionMove.WorkFolders(end.Folder, lines), Directory.Exists).ConfigureAwait(false);
        if (held.Count == 0) return await Carry(end).ConfigureAwait(false);
        if (!carry) return Result.Failure<HostedActOutcome>(held[0].Why);
        // Any one folder of the session's may be carried from here: every folder on this PC is one the server or the session
        // made for this task, so none holds someone else's work. The apply on the target refuses work of another repo.
        var folder = SessionMove.CarryFolder(held, held[0].Folder);
        if (folder.IsFailure) return Result.Failure<HostedActOutcome>(folder.Error);
        SweepPackages();
        var packed = await WorkCarry.Pack(git, folder.Value.Value, package, end.SessionId).ConfigureAwait(false);
        // The folder's own refusal first (review): a client moving the session to its own PC brings it anyway over a work
        // refusal (SessionMove.IsWorkRefusal, Deskbar-reports #104), and a package too big to carry must not take that away.
        if (packed.IsFailure) return Result.Failure<HostedActOutcome>($"{held[0].Why} It could not be carried either: {packed.Error}");
        trace($"remote hosting: {end.SessionId} leaves with its work from {folder.Value.Value}: " +
              packed.Value.Match(work => work.Summary, () => "nothing to carry after all"));
        var ended = await Carry(end).ConfigureAwait(false);
        if (ended.IsFailure) TryDelete(package);
        return ended.Map(outcome => outcome with { Carried = packed.Value.GetValueOrDefault() });
    }

    // The work packages a day old or more go (a client fetches one within minutes of its leave act, or never).
    void SweepPackages()
    {
        try
        {
            if (!Directory.Exists(movesFolder)) return;
            Directory.EnumerateFiles(movesFolder, "*.work-*.zip")
                .Where(file => File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-1))
                .ToList()
                .ForEach(TryDelete);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"remote hosting: old work packages not swept: {e.Message}");
        }
    }

    void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"remote hosting: {file} not deleted: {e.Message}");
        }
    }

    // One part of the work a session packed when it left (Deskbar task 203b7362), from where the client's copy ends, or why
    // there is none. Read on the pool: a part is up to TranscriptMirror.Budget bytes from disk.
    async Task ServeWork(WorkWant want)
    {
        WorkPart answer;
        try
        {
            var package = SessionMove.PackedWorkPath(movesFolder, want.SessionId);
            answer = !TranscriptMirror.IsSessionId(want.SessionId) ? new WorkPart(want.Ask, want.Offset, "", false, $"refused the session id {want.SessionId}")
                : !File.Exists(package) ? new WorkPart(want.Ask, want.Offset, "", false, "this server packed no work for that session")
                : Part(want, package);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            answer = new WorkPart(want.Ask, want.Offset, "", false, $"the packed work could not be read: {e.Message}");
        }
        var sent = await link.ToClient(answer).ConfigureAwait(false);
        if (sent.IsFailure) trace($"remote hosting: a part of {want.SessionId}'s work not sent: {sent.Error}");
    }

    static WorkPart Part(WorkWant want, string package)
    {
        using var stream = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (want.Offset < 0 || want.Offset > stream.Length) return new WorkPart(want.Ask, want.Offset, "", false, $"no part at {want.Offset}");
        var bytes = new byte[(int)Math.Min(TranscriptMirror.Budget, stream.Length - want.Offset)];
        stream.Seek(want.Offset, SeekOrigin.Begin);
        stream.ReadExactly(bytes);
        return new WorkPart(want.Ask, want.Offset, TranscriptMirror.Encode(bytes), want.Offset + bytes.Length >= stream.Length, null);
    }

    // ---- a moved session's transcript, staged (PR 3b) ----

    readonly Func<string, string, string>? transcriptPathFor;
    readonly string movesFolder;

    // One chunk written into the staged file and answered, the error said when it was not (the client then stops the move).
    async Task Staged(TranscriptPut put)
    {
        var staged = SessionMove.Stage(movesFolder, put);
        var what = put.Work ? "work" : "transcript";
        if (staged.IsFailure) trace($"remote hosting: a moved {what} of {put.SessionId} not staged: {staged.Error}");
        else if (put.Last) trace($"remote hosting: the moved {what} of {put.SessionId} is staged, {staged.Value} bytes");
        var sent = await link.ToClient(new TranscriptPutDone(put.Move, staged.GetValueOrDefault(0), staged.IsFailure ? staged.Error : null))
            .ConfigureAwait(false);
        if (sent.IsFailure) trace($"remote hosting: answer to a moved transcript chunk not sent: {sent.Error}");
    }

    // The staged work of a resume start applied in the folder the start prepared, and let go either way.
    async Task<Result> ApplyCarried(StartHosted start, string folder)
    {
        if (start.Resume is not { } sessionId || !TranscriptMirror.IsSessionId(sessionId))
            return Result.Failure($"refused the session id {start.Resume}");
        var staged = SessionMove.StagedWorkPath(movesFolder, sessionId);
        if (!File.Exists(staged)) return Result.Failure("the session's work did not arrive from the other PC, so it was not resumed without it");
        var applied = await WorkCarry.Apply(git, folder, staged).ConfigureAwait(false);
        TryDelete(staged);
        trace($"remote hosting: {start.TaskId} carried work into {folder}: {(applied.IsSuccess ? applied.Value.Summary : applied.Error)}");
        return applied.IsSuccess
            ? Result.Success()
            : Result.Failure($"the session's work was not applied here, so it was not resumed: {applied.Error}. The work is still on the machine it left.");
    }

    // The staged transcript of a resume start put where Claude Code reads it for the folder the start prepared.
    Result PlaceMoved(string sessionId, string folder) =>
        transcriptPathFor is not { } pathFor
            ? Result.Failure("this server's Deskbar cannot resume a moved session")
            : !TranscriptMirror.IsSessionId(sessionId)
                ? Result.Failure($"refused the session id {sessionId}")
                : SessionMove.Place(SessionMove.StagedPath(movesFolder, sessionId), pathFor(sessionId, folder));

    // ---- task pictures (remote sessions design, "Pictures"; HostedPictures) ----

    readonly string? picturesFolder;
    // The client's state folder, as its latest TaskPicturePut gave it: the prefix of the client's paths Pictured rewrites.
    // Null until the first picture; the client always sends a message's pictures before the message, so a message naming
    // one finds it set.
    volatile string? clientFolder;

    // One chunk of a client's picture written under this PC's task-images and answered, the error said when it was not.
    async Task StagePicture(TaskPicturePut put)
    {
        var staged = picturesFolder is { } folder
            ? HostedPictures.Stage(folder, put)
            : Result.Failure<long>("this server's Deskbar cannot take task pictures");
        if (staged.IsFailure) trace($"remote hosting: the picture {put.Relative} not staged: {staged.Error}");
        else
        {
            clientFolder = put.ClientFolder;
            if (put.Last) trace($"remote hosting: the picture {put.Relative} is in place, {staged.Value} bytes");
        }
        var sent = await link.ToClient(new TaskPicturePutDone(put.Put, staged.GetValueOrDefault(0), staged.IsFailure ? staged.Error : null))
            .ConfigureAwait(false);
        if (sent.IsFailure) trace($"remote hosting: answer to a picture chunk not sent: {sent.Error}");
    }

    // Whether this PC holds the picture the client asks about, answered as a TaskPicturePutDone for the same Put: the
    // length asked for and no error when it does, 0 and the reason when it does not (the client then sends the bytes).
    async Task CheckPicture(TaskPictureHeld held)
    {
        var holds = picturesFolder is { } folder && HostedPictures.Holds(folder, held);
        // A server that holds every picture a message names is never sent a TaskPicturePut after a restart of its own, so
        // the prefix Pictured rewrites comes from the check too.
        if (holds) clientFolder = held.ClientFolder;
        var answer = holds
            ? new TaskPicturePutDone(held.Put, held.Length, null)
            : new TaskPicturePutDone(held.Put, 0, picturesFolder is null ? "this server's Deskbar cannot take task pictures" : "not held");
        var sent = await link.ToClient(answer).ConfigureAwait(false);
        if (sent.IsFailure) trace($"remote hosting: answer to a picture check not sent: {sent.Error}");
    }

    // The message with the client's paths of the pictures this PC holds pointing at its own copies; any other message, or
    // one before the first picture, as it came.
    LinkMessage Pictured(LinkMessage message) =>
        picturesFolder is { } folder && clientFolder is { } client && HostedPictures.CarriedTexts(message).Count > 0
            ? HostedPictures.MapTexts(message, text => HostedPictures.Rewrite(text, client, folder,
                relative => File.Exists(HostedPictures.ServerPath(folder, relative)), Path.DirectorySeparatorChar))
            : message;

    // ---- the Run button for a hosted session (PR 3b) ----

    readonly Func<HostedRunRequest, IObservable<HostedRunPiece>>? run;

    // Runs the command in the hosted session's folder and streams its output back, each piece numbered so the client keeps
    // them in order; the last one carries the exit code. Only for a session this PC hosts FOR THAT TASK, as an act is.
    // `stop` is the run's entry in runsGoing, registered as its RunCommand came; RunFor takes it out however it ends.
    async Task RunFor(RunCommand command, CancellationTokenSource stop)
    {
        var seq = 0L;
        async Task Send(string text, int? exit, string? error, string? attend = null)
        {
            var sent = await link.ToClient(new RunOutput(command.Id, seq++, text, exit, error, attend)).ConfigureAwait(false);
            if (sent.IsFailure) trace($"remote hosting: output of run {command.Id:N} not sent: {sent.Error}");
        }
        try
        {
            var known = Known(command.TaskId, command.SessionId);
            if (known.HasNoValue || run is null || !Directory.Exists(known.Value.Folder))
            {
                await Send("", 1, known.HasNoValue ? "the server has no record of this session"
                    : run is null ? "this server's Deskbar cannot run commands for its sessions"
                    : $"the session's folder {known.Value.Folder} is not there any more").ConfigureAwait(false);
                return;
            }
            trace($"remote hosting: running a {command.Shell} command for task {command.TaskId} in {known.Value.Folder}");
            // Stopped before it started: nothing to start. The ToTask below would see it too, but only after the start.
            stop.Token.ThrowIfCancellationRequested();
            // One piece at a time, in order: Concat over the pieces' sends keeps Seq and the arrival order the same.
            // The token unsubscribes on a stop, and the run's own finally kills its process tree (HostedCommandRuns).
            await run(new HostedRunRequest(command.Shell, command.Command, known.Value.Folder, command.Private, command.Attended))
                .Select(piece => Observable.FromAsync(() => Send(piece.Text, piece.ExitCode, null, piece.Attend)))
                .Concat()
                .DefaultIfEmpty()
                .LastOrDefaultAsync()
                .ToTask(stop.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // The client has stopped listening to it already; the last answer only closes the run's books on both sides.
            await Send("", null, StoppedError).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            await Send("", 1, $"the command could not run: {e.Message}").ConfigureAwait(false);
        }
        finally
        {
            runsGoing.TryRemove(command.Id, out _);
        }
    }

    /// <summary>The Error of the last RunOutput of a run the user stopped (Deskbar-reports #129).</summary>
    public const string StoppedError = "you stopped it";

    // The runs going now, by id, each with its stop (Deskbar-reports #129): a run is added as its RunCommand comes and
    // taken out as it ends, however it ends. A stop is never disposed: it holds no timer, and a RunStop that comes as the
    // run ends would otherwise cancel a disposed one.
    readonly ConcurrentDictionary<Guid, CancellationTokenSource> runsGoing = new();

    // Ends run Id on the client's Stop: its subscription goes, and with it the command and everything it started. A run
    // not going (it ended as the Stop was pressed, or this Deskbar restarted since) has nothing left to stop.
    void StopRun(RunStop stop)
    {
        if (!runsGoing.TryGetValue(stop.Id, out var going))
        {
            trace($"remote hosting: stop of run {stop.Id:N}, which is not running");
            return;
        }
        trace($"remote hosting: stopping run {stop.Id:N} on the client's Stop");
        going.Cancel();
    }

    // The app's work, its faults turned into a refusal: an act must always be answered.
    async Task<Result<HostedActOutcome>> Carry(HostedActRequest request)
    {
        try { return await act(request).ConfigureAwait(false); }
        catch (Exception e) { return Result.Failure<HostedActOutcome>(e.Message); }
    }

    async Task Answer(HostedActDone answer)
    {
        var sent = await link.ToClient(answer).ConfigureAwait(false);
        // Not sent (the link dropped): the client sends the act again, and the ledger answers it then.
        if (sent.IsFailure) trace($"remote hosting: answer to act {answer.Id:N} not sent: {sent.Error}");
    }

    // ---- a hosted session's transcript (remote sessions step 6, TranscriptMirror) ----

    readonly Func<string, string, Maybe<string>>? transcriptOf;

    // EVERY SESSION THIS PC HAS HOSTED, by full session id, with the folder it ran in and when it was first seen (under
    // gate). The book keeps one record per task, so a task's earlier session leaves it when the next one starts, and its
    // transcript would then be refused to the client (review of step 6, finding 3). Kept KeepShared, as long as the client
    // keeps its copies; saved as shared-transcripts.json beside hosted.json.
    static readonly TimeSpan KeepShared = TimeSpan.FromDays(30);
    readonly string sharedPath;
    ImmutableDictionary<string, SharedSession> shared;

    sealed record SharedSession(string Folder, DateTimeOffset First);

    // Adds the book's sessions that have a full id to `shared` and drops the old ones; saved only when it changed. Under gate.
    void Remember()
    {
        var now = DateTimeOffset.Now;
        var next = book.Sessions
            .Where(s => s.SessionId is { Length: > 0 } && !shared.ContainsKey(s.SessionId))
            .Aggregate(shared, (all, s) => all.SetItem(s.SessionId!, new SharedSession(s.Folder, now)));
        next = next.RemoveRange(next.Where(e => now - e.Value.First > KeepShared).Select(e => e.Key));
        if (next == shared) return;
        shared = next;
        try
        {
            DurableFile.Write(sharedPath, JsonSerializer.Serialize(shared, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"remote hosting: {sharedPath} not written: {e.Message}");
        }
    }

    static ImmutableDictionary<string, SharedSession> LoadShared(string path, Action<string> trace)
    {
        try
        {
            return File.Exists(path)
                ? JsonSerializer.Deserialize<ImmutableDictionary<string, SharedSession>>(File.ReadAllText(path), Json)
                    ?? ImmutableDictionary<string, SharedSession>.Empty
                : ImmutableDictionary<string, SharedSession>.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            trace($"remote hosting: {path} not read, starting empty: {e.Message}");
            return ImmutableDictionary<string, SharedSession>.Empty;
        }
    }

    // The folder a session this PC hosted ran in, by its FULL id (the file names carry it, and a short id is a prefix that
    // could match another session's file), from the book or the history, whichever task it was for. None for any session
    // this PC did not host: the client is trusted with its own tasks' sessions, not with every transcript on this PC.
    Maybe<string> HostedFolder(string sessionId)
    {
        lock (gate)
            return book.Sessions.FirstOrDefault(s => s.SessionId == sessionId) is { } live
                ? live.Folder
                : shared.TryGetValue(sessionId, out var old) ? old.Folder : Maybe<string>.None;
    }

    // Answers one TranscriptWant: the bytes the client does not have yet, of a session this PC hosted.
    async Task Share(TranscriptWant want)
    {
        TranscriptParts Refused(string why) => new(want.Ask, want.TaskId, want.SessionId, [], false, why);
        TranscriptParts answer;
        try
        {
            var folder = HostedFolder(want.SessionId);
            answer = folder.HasNoValue
                ? Refused("the server has no record of this session")
                : transcriptOf is not { } find
                    ? Refused("this server's Deskbar cannot share transcripts")
                    // No file yet (a session that has just started writes its first line with its first turn): nothing to
                    // send, and no error, so the client asks again on its next round.
                    : find(want.SessionId, folder.Value).Match(
                        main => TranscriptMirror.Read(want, main),
                        () => new TranscriptParts(want.Ask, want.TaskId, want.SessionId, [], false, null));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            answer = Refused($"the transcript could not be read: {e.Message}");
        }
        var sent = await link.ToClient(answer).ConfigureAwait(false);
        // Not sent (the link dropped): the client asks again once it is back.
        if (sent.IsFailure) trace($"remote hosting: transcript of {want.SessionId} not sent: {sent.Error}");
    }

    // The record of the task's session with this id (or whose short id it starts with), in any state but refused: an
    // ended one is resumed by a comment. None for any other session.
    Maybe<HostedSession> Known(Guid taskId, string sessionId)
    {
        lock (gate) return book.Of(taskId, sessionId);
    }

    /// <summary>Whether a listed session is one this PC hosts (the keeper's adoption exclusion).</summary>
    public bool IsHosted(ClaudeAgent agent)
    {
        lock (gate) return book.IsHosted(agent.SessionId, agent.ShortId.GetValueOrDefault());
    }

    // ---- a start ----

    async Task Start(StartHosted start)
    {
        try
        {
            if (Record(start) is { HasValue: true } attempt)
            {
                await SendRows().ConfigureAwait(false);
                var outcome = await Run(start, attempt.Value).ConfigureAwait(false);
                var applied = Attempt(start.TaskId, attempt.Value, s => outcome.Match(
                    ran => s with { State = HostedState.Running, ShortId = ran.ShortId, Folder = ran.Folder, Problem = null, Since = DateTimeOffset.Now },
                    problem => s with { State = HostedState.Refused, Problem = problem, Since = DateTimeOffset.Now }));
                trace($"remote hosting: {start.TaskId} {(outcome.IsSuccess ? $"running as {outcome.Value.ShortId} in {outcome.Value.Folder}" : $"refused: {outcome.Error}")}"
                      + (applied ? "" : " (too late: the record moved on, so this outcome is not applied)"));
            }
        }
        catch (Exception e)
        {
            // Not expected (every step returns a Result), but a start must never stay "starting" for the client.
            trace($"remote hosting: {start.TaskId} start failed: {e}");
            lock (gate)
            {
                book = book.Change(start.TaskId, s => s.State == HostedState.Starting
                    ? s with { State = HostedState.Refused, Problem = $"The start failed on the server: {e.Message}", Since = DateTimeOffset.Now }
                    : s);
                Save();
            }
        }
        // Also after a repeat or a refusal: the poll that would otherwise carry the rows does not run while Claude tasks
        // are off on this PC (review finding 5), and the client re-sends until it sees the row.
        await SendRows().ConfigureAwait(false);
    }

    // Writes the start's record before any work, or leaves a live record alone. The attempt (its Since) when there is
    // work to do. A start the settings or the machine refuse is recorded as refused with the reason, so the client shows it.
    Maybe<DateTimeOffset> Record(StartHosted start)
    {
        // Counted before the lock, so the count's own reads never run under it (Hosted takes the same lock for every hook).
        var running = sessionsInTurn();
        lock (gate)
        {
            if (!book.WantsStart(start.TaskId)) return Maybe<DateTimeOffset>.None;
            var refusal = Refusal(start, running);
            var now = DateTimeOffset.Now;
            // Kept over a start that was refused before it had a folder, so the next one still knows it.
            var previous = book.Of(start.TaskId).Map(s => s.Folder.Length > 0 ? s.Folder : s.PreviousFolder).GetValueOrDefault();
            book = book.With(new HostedSession(start.TaskId, refusal.HasValue ? HostedState.Refused : HostedState.Starting,
                null, null, "", start.Title, refusal.GetValueOrDefault(), now) { Fresh = start.Folder.Fresh, Resumed = start.Resume is not null, PreviousFolder = previous });
            Save();
            return refusal.HasValue ? Maybe<DateTimeOffset>.None : now;
        }
    }

    // How long a start refused as untrusted waits after trusting again before its one retry: long enough for a session's
    // save that raced the first write to have landed, short against the minute a start may take (task c39f48cc).
    static readonly TimeSpan UntrustedRetryDelay = TimeSpan.FromSeconds(2);

    // Writes the yes for a hosted start's folder and, when it differs (a worktree), for the clone it belongs to (Run says
    // why). Failures are only traced: Claude's own refusal then says more than ours would.
    readonly string trustFile;

    void TrustForStart(string folder, Maybe<string> clone) =>
        (clone.HasValue && !paths.Same(clone.Value, folder) ? new List<string> { folder, clone.Value } : [folder])
            .ForEach(f => ClaudeTrustFile.Accept(trustFile, f).TapError(e => trace($"remote hosting: trust {f}: {e}")));

    Maybe<string> Refusal(StartHosted start, int running) =>
        HostedRefusal.Of(settings, start, busyHold, () => running, Directory.Exists);

    sealed record Ran(string Folder, string ShortId);

    async Task<Result<Ran>> Run(StartHosted start, DateTimeOffset attempt)
    {
        var root = Path.GetFullPath(settings.RemoteWorkRoot!);
        // One lock per repo (plan, R2; review finding 3): whatever relative path two starts name, they share a clone.
        var repoLock = repoLocks.GetOrAdd(GitOrigin.RepoOfUrl(start.Folder.Origin).GetValueOrDefault(start.Folder.Origin), _ => new SemaphoreSlim(1, 1));
        await repoLock.WaitAsync().ConfigureAwait(false);
        Result<string> folder;
        // The clone the start's folder belongs to (the folder itself when it is no worktree), trusted beside it below.
        var clone = Maybe<string>.None;
        try
        {
            // Resolved inside the lock, so a clone the start before this one just made is found as a clone.
            folder = await HostedClones.Resolve(root, start.Folder, Clones(root), p => Directory.Exists(p) || File.Exists(p), paths)
                // A fresh start from the client's main checkout (task 12bb31f2) gets a detached worktree of the task's own.
                .Map(plan => start.Folder.Fresh ? HostedClones.ForFreshStart(plan, start.TaskId) : plan)
                .Tap(plan => clone = plan.CloneFolder)
                .Bind(plan => Prepare(plan, start.TaskId))
                .ConfigureAwait(false);
            // The folder goes on the record before the lock is let go, so the next start's "in use" check sees it
            // (review finding 4).
            // A start that Prepare put in a folder of the task's own, because the branch's shared worktree had moved to another
            // branch, is recorded as fresh too, so that folder is removed with its record (RemoveFresh).
            if (folder.IsSuccess && !Attempt(start.TaskId, attempt, s => s with
                {
                    Folder = folder.Value, Fresh = s.Fresh || HostedClones.IsFreshFolder(folder.Value, start.TaskId),
                }))
                return Result.Failure<Ran>("The start was given up while its folder was being prepared.");
        }
        finally
        {
            repoLock.Release();
        }
        if (folder.IsFailure) return Result.Failure<Ran>(folder.Error);

        // Claude Code refuses `--bg` in a folder it was never told to trust (spike notes, 2026-12-10). A failure here is
        // only traced: the start then fails with Claude's own words, which say more than ours would.
        //
        // The CLONE is trusted too (Deskbar task c39f48cc). A fresh start runs in a new worktree under
        // <clone>\.claude\worktrees, and its yes was written a moment before `claude --bg` read the file, yet IT-PC094
        // refused it as untrusted on 2026-12-13 with 30 sessions running. ClaudeTrustFile names the likely cause: a session
        // that read .claude.json before this write saves its own copy after it and drops the yes. Claude Code counts a
        // folder as trusted when a folder above it is, so the clone's entry, written on an earlier start and long settled,
        // still covers a new worktree whose own entry was lost. It adds no reach: a start without a worktree runs in the
        // clone itself, trusted the same way.
        TrustForStart(folder.Value, clone);

        // A MOVE THAT CARRIES ITS WORK (Deskbar task 203b7362, StartHosted.CarriesWork): the work the client sent ahead goes
        // into the folder first, before the MCP answers below are written (its reset would undo them in a repo that tracks
        // .claude\settings.local.json, and a carried .mcp.json is then seen). A refusal (the folder holds work of its own,
        // the diff does not apply) leaves the folder as it was and refuses the start: the work is still on the machine the
        // session left, and the thread says why.
        if (start.CarriesWork && await ApplyCarried(start, folder.Value).ConfigureAwait(false) is { IsFailure: true } notApplied)
            return Result.Failure<Ran>(notApplied.Error);

        // The MCP servers' answer the repository already has (Deskbar task 534e52bb): a new task worktree takes the main
        // checkout's answers, so a repository answered once does not stop every later task at the question
        // (McpApproval's ONE ANSWER PER REPOSITORY). A failure only means the session asks as before, so it is only traced.
        McpApprovalFile.Inherit(folder.Value)
            .Tap(names => { if (names.Count > 0) trace($"remote hosting: {start.TaskId} MCP answers carried into {folder.Value}: {string.Join(", ", names)}"); })
            .TapError(error => trace($"remote hosting: {start.TaskId} MCP answers not carried into {folder.Value}: {error}"));

        // A RESUME (PR 3b, StartHosted.Resume): the transcript the client sent ahead goes where Claude Code reads it for this
        // folder, or the start is refused with the reason (nothing to resume). Before the launch window opens: the resumed
        // session's first hook may come at once.
        if (start.Resume is { } resumed && PlaceMoved(resumed, folder.Value) is { IsFailure: true } notPlaced)
            return Result.Failure<Ran>(notPlaced.Error);

        // THE CLIENT'S ACCOUNTS (Deskbar task db1f200c): a session resumed here started as the client's account, which this
        // PC may never have signed in to, so its knownAccounts lacks it and Claude Code stopped the session at its next turn
        // on "This session belongs to another account" (a background session cannot answer that picker). The moves between
        // the logins the client carried and this PC's own are approved, the same way the tray's switch approves them
        // (ClaudeAccountSwitch.ApproveCarried). Last before the launch, after the trust and MCP writes above, so the
        // smallest window is left for another write of .claude.json to put an older copy back; the logins are also kept
        // there, so every later list and switch on this PC writes them again (review of this change, finding 2). Never
        // fails the start: a failure is traced inside, and costs only the picker.
        ApproveMoves(start);

        // A BIG SESSION THAT ARRIVED COLD IS COMPACTED BEFORE ITS RESUME (Deskbar task 7fa337d4). On 2026-12-29 session
        // 72d2d77c moved to IT-PC094 17 days after its last call, and its first call there wrote 289K tokens to the cache.
        // Here rather than on the machine it left, so a move from another server is covered too. The rule is the one every
        // other wake follows (ResumeCompaction): THE MOVE ITSELF DOES NOT COOL A SESSION. In 19 moves less than an hour
        // after the last call (transcripts on IT-PC094, 2026-12-30) the first call on the new machine read the whole old
        // prompt from the cache, so a warm session is left alone, whatever its size. (Between two Claude accounts the cache does
        // not carry over; which login the client last used is not known here, so such a session may still resume whole.)
        // After the approval, since the compaction loads the conversation as this PC's account; before the launch window,
        // since the hooks of a `claude -p` run are nobody's (ClaudeHookEvent.Headless). It may take minutes, so the start
        // must still be wanted after it, and the approval is written again: the compaction's own claude, or another
        // session, may have saved an older .claude.json meanwhile. A compaction that failed costs nothing: the resume goes.
        // Cut short by Deskbar closing, its `claude` may still write the transcript, so nothing is resumed: the refusal is the
        // "not now" of a restart mid-start, and the client sends the start again.
        if (start.Resume is { } moved && compactMoved is { } compact)
        {
            var compacted = await compact(start.TaskId, moved, folder.Value).ConfigureAwait(false);
            if (compacted.IsFailure) return Result.Failure<Ran>(compacted.Error);
            if (!StillAttempting(start.TaskId, attempt))
                return Result.Failure<Ran>("The start was given up while its conversation was being compacted.");
            if (compacted.Value) ApproveMoves(start);
        }

        lock (gate) launching = launching.SetItem(start.TaskId, folder.Value);
        try
        {
            // A resume of a session whose background job this PC already has (it ran here before and moved away): flags on
            // it would fork the session under a new id (Deskbar task e88e67d0, SessionMove.KnownJobResume), so it runs bare.
            var arguments = start.Resume is { Length: >= 8 } known && jobBegan(known[..8]).HasValue
                && SessionMove.KnownJobResume(start.Arguments) is { HasValue: true } bare && bare.Value[2] == known
                    ? bare.Value
                    : start.Arguments;
            if (arguments != start.Arguments) trace($"remote hosting: {start.TaskId} resumes {start.Resume} bare: its job is known here");
            var started = await claude.Run(arguments, folder.Value, StartTimeout).ConfigureAwait(false);
            // Refused as untrusted although the yes was just written (task c39f48cc): write it again and try once more,
            // a moment later, so a yes another session's save dropped is put back. The trace says whether the file still
            // held the yes when Claude refused, which tells a dropped write from a lookup that misses it.
            if (started.IsFailure && ClaudeTrust.RefusedAsUntrusted(started.Error))
            {
                trace($"remote hosting: {start.TaskId} refused as untrusted in {folder.Value}; .claude.json "
                    + (ClaudeTrustFile.IsAccepted(ClaudeTrustFile.DefaultPath, folder.Value) ? "still trusts it" : "lost its yes")
                    + "; trusting again and retrying once");
                TrustForStart(folder.Value, clone);
                await Task.Delay(UntrustedRetryDelay).ConfigureAwait(false);
                // Only while this attempt is still the one on the record: a start given up meanwhile launches nothing.
                if (StillAttempting(start.TaskId, attempt))
                    started = await claude.Run(arguments, folder.Value, StartTimeout).ConfigureAwait(false);
            }
            // The same retry a local start makes (ClaudeStart.BypassRefused): this PC may never have accepted the disclaimer.
            if (started.IsFailure && arguments.Contains(ClaudeStart.BypassInCycle) && ClaudeStart.BypassRefused(started.Error))
                started = await claude.Run(ClaudeStart.WithoutBypass(arguments), folder.Value, StartTimeout).ConfigureAwait(false);
            // The short id goes on the record before the launch window closes, so no hook falls between the two.
            return started
                // A resume (PR 3b) may print no "backgrounded" line (what a resume prints was never measured, ClaudeSessions.
                // NoteCopy): it then keeps the resumed session's id, whose first eight characters are its short id.
                .Bind(stdout => ClaudeAgents.ShortIdFromStart(stdout)
                    .Or(() => start.Resume is { Length: >= 8 } resumed ? Maybe.From(resumed[..8]) : Maybe<string>.None)
                    .ToResult($"claude started but printed no session id: {stdout}"))
                .Map(shortId => new Ran(folder.Value, shortId))
                .Tap(ran => Attempt(start.TaskId, attempt, s => s with { ShortId = ran.ShortId }))
                // The hooks the session made while it launched (its SessionStart, most of all) go now, if they are its own.
                // Under the gate, as Hosted opens a held call under it (review of PR A, finding 3).
                .Tap(ran =>
                {
                    IReadOnlyList<ProxyCall> released;
                    lock (gate) released = calls.Confirm(folder.Value, ran.ShortId, start.TaskId);
                    Send(released);
                });
        }
        finally
        {
            // Whatever is still held for this folder was not a launched session's: it gets its not-sent answer now, unless
            // another launch is still running in the folder, whose session it may be.
            lock (gate)
            {
                launching = launching.Remove(start.TaskId);
                if (!launching.Values.Any(f => paths.Same(f, folder.Value))) calls.Unconfirmed(folder.Value);
            }
        }
    }

    void ApproveMoves(StartHosted start)
    {
        if (start.Logins.Count > 0) approveMoves?.Invoke(start.Logins);
    }

    // The clone made or brought up to date, and for a branch its worktree; the folder to start in. Under the repo's lock.
    async Task<Result<string>> Prepare(HostedClones.Plan plan, Guid taskId)
    {
        var clone = plan.CloneFolder;
        if (plan.CloneFirst)
        {
            var parent = Path.GetDirectoryName(clone)!;
            Directory.CreateDirectory(parent);
            var cloned = await git.Run(parent, CloneTimeout, "clone", "--", plan.CloneUrl, clone).ConfigureAwait(false);
            if (cloned.IsFailure)
            {
                // A clone killed at its time limit leaves a .git with the origin in it, which the next start would take
                // for a clone and run in an empty checkout (review finding 8). The folder was not there before: it goes.
                DeleteTree(clone);
                return Result.Failure<string>($"git clone {plan.CloneUrl} failed: {cloned.Error}");
            }
        }
        else
        {
            // Run again when a session or the sweep fetched in this clone at the same moment (GitFetch, task ab9a080b).
            var fetched = await git.Fetch(clone, FetchTimeout, ["--prune", "origin"], trace).ConfigureAwait(false);
            if (fetched.IsFailure) return Result.Failure<string>($"git fetch in {clone} failed: {fetched.Error}");
        }
        // The main checkout is started in as it is: the person may be working in it, so it is fetched, never moved.
        if (!plan.Worktree.TryGetValue(out var worktree)) return clone;
        var (branch, folder) = worktree;
        var remote = $"refs/remotes/origin/{branch}";

        if ((await git.Run(clone, "rev-parse", "--verify", "--quiet", remote).ConfigureAwait(false)).IsFailure)
        {
            // A FRESH START names no branch of its own: the client sent origin's default branch AS IT KNEW IT, and a
            // client clone can know it wrong (Deskbar task 527bea21: a repo whose default was renamed master to main on
            // GitHub, whose clone on the other PC still had origin/HEAD at master, and the start was refused with
            // "origin has no branch master"). Nothing on the client's side is lost by starting where origin's default
            // branch really is, so the server asks origin itself and starts there, in a folder named for that branch.
            if (!plan.Detached || await OriginDefaultBranch(clone).ConfigureAwait(false) is not { HasValue: true } actual)
                return Result.Failure<string>($"origin has no branch {branch}: push it from the other PC first.");
            trace($"remote hosting: {taskId} fresh start sent for origin/{branch}, which origin lacks; starting at its default branch {actual.Value}");
            (branch, folder, remote) = (actual.Value, HostedClones.FreshFolder(clone, actual.Value, taskId), $"refs/remotes/origin/{actual.Value}");
        }

        // THE BRANCH'S SHARED WORKTREE HAS MOVED TO ANOTHER BRANCH (Deskbar task 09fe9147): an earlier session started in
        // remote-<branch> and made a branch of its own there, as sessions do. Every later start on the first branch was then
        // refused ("is not on branch ... any more") until someone removed the folder by hand, although it was clean and its
        // work merged. That folder is left as it is, since the earlier session may still be resumed in it by a comment, and
        // this task gets a folder of its own, detached at origin's copy of the branch, as a fresh start does.
        //
        // Two cases keep a task with the work its own earlier session left (review of this change). Once it has a folder of
        // its own it goes back there, whatever became of the shared one since. And when it was this task's session that moved
        // the shared folder, and no other task's record names that folder, it is the task's own in all but name: it is used
        // again by the same rule (ReuseFresh), which keeps unpushed work as it stands.
        var ownFolder = plan.Detached;
        if (!ownFolder)
        {
            var own = HostedClones.FreshFolder(clone, branch, taskId);
            if (Directory.Exists(own)) (folder, ownFolder) = (own, true);
            else if ((await BranchOf(folder).ConfigureAwait(false)).TryGetValue(out var now) && now != branch)
            {
                var shared = folder;
                (folder, ownFolder) = (LeftByOnly(taskId, shared) ? shared : own, true);
                trace($"remote hosting: {shared} is on branch {now}, not {branch}; {taskId} starts in {folder}");
            }
        }

        if (Directory.Exists(folder))
            return ownFolder
                ? await ReuseFresh(folder, remote, taskId).ConfigureAwait(false)
                : await Reuse(folder, branch, remote, taskId).ConfigureAwait(false);

        // A worktree folder deleted by hand is still registered until pruned, and `worktree add` refuses its path.
        await git.Run(clone, "worktree", "prune").ConfigureAwait(false);

        // A branch already checked out in another worktree of the clone, most often the default branch in its own main
        // checkout, cannot be checked out twice: the worktree then stands detached at origin's copy of it, and the session
        // makes its own branch to push, as task sessions do (remote sessions step 3, review of PR C, finding 4).
        // A fresh start from the client's main checkout (plan.Detached, task 12bb31f2) always stands detached, in its own
        // folder (HostedClones.ForFreshStart): it begins from origin's default branch and never takes the branch itself. So
        // does a start whose shared worktree moved to another branch (ownFolder, above).
        var local = $"refs/heads/{branch}";
        var list = await git.Run(clone, "worktree", "list", "--porcelain").ConfigureAwait(false);
        if (ownFolder || (list.IsSuccess && list.Value.Split('\n').Any(line => line.Trim() == $"branch {local}")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
            var detached = await git.Run(clone, FetchTimeout, "worktree", "add", "--detach", folder, remote).ConfigureAwait(false);
            return detached.IsSuccess ? folder : Result.Failure<string>($"git worktree add at origin/{branch} failed: {detached.Error}");
        }

        // A branch of that name on this PC is reset to origin's only when that loses nothing: it must be behind or equal.
        if ((await git.Run(clone, "rev-parse", "--verify", "--quiet", local).ConfigureAwait(false)).IsSuccess
            && (await git.Run(clone, "merge-base", "--is-ancestor", local, remote).ConfigureAwait(false)).IsFailure)
            return Result.Failure<string>($"This PC's branch {branch} has commits origin lacks; push or drop them on this PC first.");

        Directory.CreateDirectory(Path.GetDirectoryName(folder)!);
        var added = await git.Run(clone, FetchTimeout, "worktree", "add", "--track", "-B", branch, folder, remote).ConfigureAwait(false);
        return added.IsSuccess ? folder : Result.Failure<string>($"git worktree add for {branch} failed: {added.Error}");
    }

    // Whether the task's session before this start ran in the folder and no other task's record names it.
    bool LeftByOnly(Guid taskId, string folder)
    {
        lock (gate)
            return book.Of(taskId).Map(s => s.PreviousFolder is { } before && paths.Same(before, folder)).GetValueOrDefault(false)
                && !book.Sessions.Any(s => s.TaskId != taskId
                    && (paths.Same(s.Folder, folder) || s.PreviousFolder is { } before && paths.Same(before, folder)));
    }

    // The branch a worktree folder is on; none when it is detached, missing, or no worktree at all. The .git check comes
    // first: in a leftover plain folder git would answer for the clone around it (as Reuse explains).
    async Task<Maybe<string>> BranchOf(string folder) =>
        File.Exists(Path.Combine(folder, ".git"))
        && await git.Run(folder, "symbolic-ref", "--short", "HEAD").ConfigureAwait(false) is { IsSuccess: true } head
            ? head.Value.Trim()
            : Maybe<string>.None;

    // ORIGIN'S DEFAULT BRANCH AS ORIGIN SAYS IT NOW, for a fresh start sent on a branch origin lacks (Prepare, task 527bea21).
    // `git remote set-head origin --auto` asks origin over the network and stores the answer as origin/HEAD, so it also
    // mends a clone of this PC's own whose origin/HEAD went stale the same way; the answer counts only when that branch is
    // in the clone after the fetch Prepare just made. None when origin cannot be asked or the answer is not usable.
    async Task<Maybe<string>> OriginDefaultBranch(string clone)
    {
        var asked = await git.Run(clone, FetchTimeout, "remote", "set-head", "origin", "--auto").ConfigureAwait(false);
        if (asked.IsFailure) { trace($"remote hosting: asking origin's default branch in {clone} failed: {asked.Error}"); return Maybe<string>.None; }
        var head = await git.Run(clone, "symbolic-ref", "refs/remotes/origin/HEAD").ConfigureAwait(false);
        var named = head.IsSuccess ? SessionHosting.DefaultBranchFromSymbolicRef(head.Value) : Maybe<string>.None;
        // Through the same check every branch from the other PC goes through, though this one is origin's own.
        return named.HasValue && HostedClones.SafeBranch(named.Value).IsSuccess
            && (await git.Run(clone, "rev-parse", "--verify", "--quiet", $"refs/remotes/origin/{named.Value}").ConfigureAwait(false)).IsSuccess
                ? named
                : Maybe<string>.None;
    }

    // A worktree from an earlier start is used again only while it really is a worktree on that branch, nothing else is in
    // it and it holds no uncommitted work (plan, R10). Without the first two checks git would find the enclosing clone from
    // a leftover plain folder and fast-forward the person's main checkout (review finding 2).
    async Task<Result<string>> Reuse(string folder, string branch, string remote, Guid taskId)
    {
        bool inUse;
        lock (gate)
            inUse = book.Sessions.Any(s => s.TaskId != taskId && s.State is HostedState.Starting or HostedState.Running
                && string.Equals(s.Folder, folder, paths.Comparison));
        if (inUse) return Result.Failure<string>($"{folder} is in use by another hosted session.");
        if (!File.Exists(Path.Combine(folder, ".git")))
            return Result.Failure<string>($"{folder} is there but is not a git worktree; remove it on this PC first.");
        // On the branch, or detached (the worktree Prepare makes for a branch checked out elsewhere in the clone). Prepare
        // sends a folder on another branch elsewhere before it gets here, so the refusal below is only a guard.
        var head = await git.Run(folder, "symbolic-ref", "--short", "HEAD").ConfigureAwait(false);
        var detached = head.IsFailure
            && (await git.Run(folder, "rev-parse", "--abbrev-ref", "HEAD").ConfigureAwait(false)) is { IsSuccess: true } abbrev
            && abbrev.Value.Trim() == "HEAD";
        if (!detached && (head.IsFailure || head.Value.Trim() != branch))
            return Result.Failure<string>($"{folder} is not on branch {branch} any more; remove it on this PC first.");
        // Tracked files only (review of PR 3b): the leave act lets a session go with untracked files in its folder (they are
        // not work origin would carry), so the same folder must be usable again when the session comes back to this PC.
        var status = await git.Run(folder, "status", "--porcelain", "--untracked-files=no").ConfigureAwait(false);
        if (status.IsFailure) return Result.Failure<string>($"git status in {folder} failed: {status.Error}");
        // A file that differs from HEAD only in its line endings is not a change anybody made (Deskbar task 17444da3, as in
        // SessionMove.ReadWork): status lists it, so when status lists anything the changes are read again through
        // WorkCarry.Changed, and status alone stays the answer when that read fails. The fast-forward below carries such a
        // file along, or refuses if it is in the way, which loses nothing.
        if (status.Value.Trim().Length > 0
            && await WorkCarry.Changed(git, folder).ConfigureAwait(false) is not { IsSuccess: true, Value.Count: 0 })
            return Result.Failure<string>($"{folder} has changes nobody committed; clean it up on this PC first.");
        // A detached worktree is moved to origin's copy below, which would drop a commit no branch on origin has, so it is
        // refused then (second review of PR 3b). A worktree on its branch only fast-forwards, which loses nothing.
        if (detached && SessionMove.NotPushed(folder, await SessionMove.ReadWork(git, folder).ConfigureAwait(false)) is { HasValue: true } held)
            return Result.Failure<string>($"{held.Value} Clean it up on this PC first.");
        // A detached worktree moves to origin's copy as it is now; one on the branch only fast-forwards, losing nothing.
        var forward = detached
            ? await git.Run(folder, "checkout", "--detach", remote).ConfigureAwait(false)
            : await git.Run(folder, "merge", "--ff-only", remote).ConfigureAwait(false);
        return forward.IsSuccess ? folder : Result.Failure<string>($"{folder} cannot be brought up to origin/{branch}: {forward.Error}");
    }

    // A RE-START OF THE TASK IN ITS OWN FRESH FOLDER (review of PR 1209, finding 2; the rule is HostedClones.FreshReuseOf).
    // Its session may have left it on a branch of its own, which Reuse would refuse for good. It is still refused while
    // another hosted session runs in it, or when it is not a git worktree at all (git would then find the enclosing clone
    // and move the person's main checkout, as Reuse explains). Otherwise it is brought up to origin's default branch when
    // it holds nothing origin lacks, and used as it stands when it holds this task's own unpushed work.
    async Task<Result<string>> ReuseFresh(string folder, string remote, Guid taskId)
    {
        bool inUse;
        lock (gate)
            inUse = book.Sessions.Any(s => s.TaskId != taskId && s.State is HostedState.Starting or HostedState.Running
                && string.Equals(s.Folder, folder, paths.Comparison));
        if (inUse) return Result.Failure<string>($"{folder} is in use by another hosted session.");
        if (!File.Exists(Path.Combine(folder, ".git")))
            return Result.Failure<string>($"{folder} is there but is not a git worktree; remove it on this PC first.");
        var reuse = HostedClones.FreshReuseOf(folder, await SessionMove.ReadWork(git, folder).ConfigureAwait(false));
        if (!reuse.BringUp)
        {
            trace($"remote hosting: {taskId} starts again in {folder} as it stands: {reuse.Why}");
            return folder;
        }
        // --force: NotPushed found nothing of the folder's own, so whatever checkout would refuse to overwrite differs only
        // in line endings (Deskbar task 203b7362), which is not work.
        var moved = await git.Run(folder, "checkout", "--force", "--detach", remote).ConfigureAwait(false);
        return moved.IsSuccess ? folder : Result.Failure<string>($"{folder} cannot be brought up to {remote}: {moved.Error}");
    }

    // REMOVING A FRESH WORKTREE (review of PR 1209, finding 1): nothing else would, since the server's own worktree sweep
    // judges by its own task board, which has no hosted tasks. Asked for when the leave act let the session go, and when the
    // record is dropped from the book (a week after it ended, HostedBook.KeepEndedRecord). Not when the record merely ends: a
    // comment resumes an ended session in the same folder (Known). The folder goes only when it holds nothing origin lacks
    // (SessionMove.NotPushed: tracked changes, or commits no branch on origin has), no worktree of the clone lies inside it
    // (a session that made its own would lose it), and no live record uses it; otherwise it stays and the trace says why.
    // Under the repo's lock, as Prepare is, so a start of the same repo never sees it half removed.
    async Task RemoveFresh(Guid taskId, string folder, string when)
    {
        try
        {
            if (folder.Length == 0 || !Directory.Exists(folder)) return;
            bool inUse;
            lock (gate)
                inUse = book.Sessions.Any(s => s.State is HostedState.Starting or HostedState.Running && string.Equals(s.Folder, folder, paths.Comparison));
            if (inUse)
            {
                trace($"remote hosting: {taskId}'s worktree {folder} stays ({when}): a hosted session runs in it");
                return;
            }
            var held = SessionMove.NotPushed(folder, await SessionMove.ReadWork(git, folder).ConfigureAwait(false));
            if (held.HasValue)
            {
                trace($"remote hosting: {taskId}'s worktree {folder} stays ({when}): {held.Value}");
                return;
            }
            // The clone the worktree belongs to: <clone>\.claude\worktrees\<name> (HostedClones.WorktreeFolder).
            var clone = Directory.GetParent(folder)?.Parent?.Parent?.FullName;
            var origin = await git.Run(folder, "remote", "get-url", "origin").ConfigureAwait(false);
            if (clone is null || origin.IsFailure)
            {
                trace($"remote hosting: {taskId}'s worktree {folder} stays ({when}): its clone or origin could not be read");
                return;
            }
            var repoLock = repoLocks.GetOrAdd(GitOrigin.RepoOfUrl(origin.Value.Trim()).GetValueOrDefault(origin.Value.Trim()), _ => new SemaphoreSlim(1, 1));
            await repoLock.WaitAsync().ConfigureAwait(false);
            try
            {
                var list = await git.Run(clone, "worktree", "list", "--porcelain").ConfigureAwait(false);
                var inside = list.IsSuccess && list.Value.Split('\n')
                    .Where(line => line.StartsWith("worktree ", StringComparison.Ordinal))
                    .Select(line => Path.GetFullPath(line["worktree ".Length..].Trim()))
                    .Any(path => !paths.SameFull(path, Path.GetFullPath(folder))
                        && path.StartsWith(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, paths.Comparison));
                if (inside)
                {
                    trace($"remote hosting: {taskId}'s worktree {folder} stays ({when}): another worktree of the clone lies inside it");
                    return;
                }
                // --force for the untracked files a session leaves (they are not work origin would carry, NotPushed above).
                var removed = await git.Run(clone, FetchTimeout, "worktree", "remove", "--force", folder).ConfigureAwait(false);
                trace(removed.IsSuccess
                    ? $"remote hosting: {taskId}'s worktree {folder} removed ({when})"
                    : $"remote hosting: {taskId}'s worktree {folder} stays ({when}): git worktree remove failed: {removed.Error}");
            }
            finally
            {
                repoLock.Release();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            trace($"remote hosting: {taskId}'s worktree {folder} stays ({when}): {e.Message}");
        }
    }

    // Removes a folder this code made, read-only files included (git marks its objects read-only). Failure is traced only.
    void DeleteTree(string folder)
    {
        try
        {
            if (!Directory.Exists(folder)) return;
            new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).ToList()
                .ForEach(f => f.Attributes = FileAttributes.Normal);
            Directory.Delete(folder, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"remote hosting: could not remove the failed clone {folder}: {e.Message}");
        }
    }

    // The clones under the root, read from their .git\config files (no process per folder), a few levels deep. A clone is
    // not looked into, nor a hidden folder.
    static IReadOnlyCollection<HostedClones.Clone> Clones(string root)
    {
        IEnumerable<HostedClones.Clone> Under(string folder, int depth)
        {
            IEnumerable<string> children;
            try
            {
                children = Directory.EnumerateDirectories(folder).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                yield break;
            }
            foreach (var child in children.Where(c => !Path.GetFileName(c).StartsWith('.')))
            {
                if (Directory.Exists(Path.Combine(child, ".git")))
                {
                    if (GitOrigin.OfFolder(child).TryGetValue(out var repo)) yield return new HostedClones.Clone(child, repo);
                }
                else if (depth > 1)
                    foreach (var below in Under(child, depth - 1)) yield return below;
            }
        }
        return Under(root, ScanDepth).ToList();
    }

    // ---- rows ----

    // After every poll: records follow their sessions (HostedBook.Seen); then the client is sent every record.
    void Polled(AgentsRead read)
    {
        var listed = read.Agents.Select(a => new ListedSession(a.ShortId.GetValueOrDefault(), a.SessionId, a.Busy, a.HasProcess)).ToList();
        // Which of our running or ended records are listed with no process but wait on a question at their start (Deskbar
        // task d077ef48, HostedBook.Seen): judged before the lock, since it reads files, and only for such rows (rare).
        HostedBook before;
        lock (gate) before = book;
        var now = DateTimeOffset.Now;
        var waiting = before.Sessions
            .Where(s => s.State is HostedState.Running or HostedState.Ended)
            .Select(s => (Record: s, Row: listed.FirstOrDefault(l => (s.ShortId is not null && l.ShortId == s.ShortId) || (s.SessionId is not null && l.SessionId == s.SessionId))))
            .Where(x => x.Row is { HasProcess: false } && WaitsAtStart(x.Record, x.Row, now))
            .Select(x => x.Row!.SessionId)
            .ToHashSet();
        lastWaiting = waiting;
        // Which sessions the list shows waiting on a dialog or a permission prompt mid-turn (Deskbar task a1580e20,
        // HostedRow.Waiting), for the client's waiting watch.
        lastDialogWaiting = read.Agents.Where(a => a is { Waiting: true, HasProcess: true }).Select(a => a.SessionId).ToHashSet(StringComparer.Ordinal);
        lock (gate)
        {
            // Judged as of when the list was read, not now (Deskbar task 38c80a1e, HostedBook.Seen): it can arrive minutes late.
            var next = book.Seen(listed, now, (_, row) => waiting.Contains(row.SessionId), read.ReadAt);
            // Fresh records the book drops now (a week after they ended, HostedBook.KeptFor): their worktrees may go (RemoveFresh), on the pool.
            book.Sessions.Where(s => s.Fresh && s.Folder.Length > 0 && next.Of(s.TaskId).HasNoValue).ToList()
                .ForEach(s => _ = Task.Run(() => RemoveFresh(s.TaskId, s.Folder, "its record ended a week ago")));
            if (next != book)
            {
                book = next;
                Save();
            }
            // Step 6: a session's full id is learned here, so it joins the history of what this PC may share.
            Remember();
        }
        // On the pool: the rows read each session's transcript tail for its warmth (part B), never on the poll's thread.
        _ = Task.Run(SendRows);
    }

    readonly Func<string, Maybe<DateTimeOffset>> jobBegan;

    // The sessions the last poll judged waiting at their start (Polled's `waiting`), for a comment's act (Deskbar task
    // deeb36dd): the same test the rows carry, so a comment is kept only for a session that really waits, never for one
    // that is listed without a process because it ended. Replaced whole on each poll; read from the act's pool thread.
    volatile IReadOnlySet<string> lastWaiting = new HashSet<string>();

    // The sessions the last poll listed with status "waiting" (ClaudeAgent.Waiting: a dialog or a permission prompt
    // mid-turn), sent on their running rows as HostedRow.Waiting (Deskbar task a1580e20). Replaced whole on each poll.
    volatile IReadOnlySet<string> lastDialogWaiting = new HashSet<string>();

    // The files' half of HostedBook.Seen's waiting test, for a record whose session is listed with no process: no
    // transcript written by this job where Claude Code writes it for the record's folder (none, or a moved session's copy
    // last written before the job began, Deskbar task 64568c3b), a job record that is not final, a job begun within a
    // day (HostedBook.WaitsAtStart). Without a transcript path (a rig) nothing waits. A read that throws counts as no.
    bool WaitsAtStart(HostedSession record, ListedSession row, DateTimeOffset now) =>
        transcriptPathFor is { } pathFor
        && JobOf(record.ShortId, row.SessionId) is { Length: > 0 } job
        && Result.Try(() => HostedBook.WaitsAtStart(outcomeOf(job), jobBegan(job), TranscriptWritten(pathFor(row.SessionId, record.Folder)), now))
            .GetValueOrDefault(false);

    // When the transcript at this path was last written, none when there is no file. In UTC, as jobBegan's folder
    // creation time is, so the two compare on one clock even across a daylight-saving change.
    static Maybe<DateTimeOffset> TranscriptWritten(string path) =>
        File.Exists(path) ? Maybe.From(new DateTimeOffset(File.GetLastWriteTimeUtc(path))) : Maybe<DateTimeOffset>.None;

    readonly Func<string, string, Maybe<HostedWarmth>> warmth;
    readonly Func<HostedLoad>? load;
    readonly Func<string, Maybe<HostedOutcome>> outcomeOf;

    // Whether words wait in a hosted session's inbox here (see the constructor); null when this host has no inbox to look in.
    readonly Func<string, bool>? unread;
    readonly Action<IReadOnlyCollection<string>>? approveMoves;
    readonly Func<Guid, string, string, Task<Result<bool>>>? compactMoved;
    readonly Func<IReadOnlyList<string>>? logins;

    // The logins last read for the rows, and when (Environment.TickCount64). The rows go after every poll, and a read opens
    // .claude.json (which can be large) and decrypts the stored accounts, so it is read again only once LoginsEvery has
    // passed. Touched only inside SendRowsInTurn, which the sending semaphore runs one at a time.
    ValueList<string> loginsRead = [];
    long loginsReadAt = long.MinValue;
    static readonly TimeSpan LoginsEvery = TimeSpan.FromMinutes(1);

    // ONE SEND AT A TIME (review of the branch): the rows are taken, then the transcripts read for their warmth, which takes
    // a varying while; two polls close together could otherwise send their rows out of order, and the client would hold the
    // older ones until the next poll. Each send takes its rows only once the one before it has gone.
    readonly SemaphoreSlim sending = new(1, 1);

    async Task SendRows()
    {
        await sending.WaitAsync().ConfigureAwait(false);
        try
        {
            await SendRowsInTurn().ConfigureAwait(false);
        }
        finally
        {
            sending.Release();
        }
    }

    async Task SendRowsInTurn()
    {
        if (link.Server.State != LinkState.Connected) return;
        HostedRows rows;
        ValueList<HostedSession> sessions;
        lock (gate)
        {
            rows = book.Rows() with { RelaysCards = relaysCards(), Load = Result.Try(() => load?.Invoke()).GetValueOrDefault() };
            sessions = book.Sessions;
        }
        // Each row with a session gets its warmth (part B), read on the pool: a transcript tail is a file read, and this
        // runs after every poll. A read that fails leaves the row without it, so keep-warm leaves that session alone.
        rows = rows with
        {
            Rows = rows.Rows.Select(row => row.SessionId is { Length: > 0 } id
                    && sessions.FirstOrDefault(s => s.TaskId == row.TaskId) is { } record
                    && Result.Try(() => warmth(id, record.Folder)).GetValueOrDefault(Maybe<HostedWarmth>.None) is { HasValue: true } facts
                ? row with { Warmth = facts.Value }
                : row)
                // Each ended row gets why it ended (Deskbar task 16e20e78), read on the pool for the same reason: its job's
                // record is a file. Read again on every send rather than kept, since Claude Code writes the record's last
                // state a moment after the process goes, and the row may already say ended by then. Only a final record
                // goes (HostedOutcome.IsFinal): a mid-turn one's progress line is no reason, and would be taken for one.
                .Select(row => row.State == HostedState.Ended && JobOf(row) is { Length: > 0 } job
                    && Result.Try(() => outcomeOf(job)).GetValueOrDefault(Maybe<HostedOutcome>.None) is { HasValue: true, Value.IsFinal: true } outcome
                    ? row with { Outcome = outcome.Value }
                    : row)
                // Each running row says whether words still wait in its session's inbox or mid-turn file here (Deskbar task
                // e27d08ab, HostedRow.Unread), so the client can mark the comments its waiter took as read. Read on the
                // pool with the rest: it is two file looks. Without the reader (a rig, the Linux host) or when the look
                // throws, the row says nothing, and the client leaves the comments as they are.
                .Select(row => row.State == HostedState.Running && row.SessionId is { Length: > 0 } waitingFor && unread is { } waits
                    && Result.Try(() => waits(waitingFor)) is { IsSuccess: true } looked
                    ? row with { Unread = looked.Value }
                    : row)
                // Each running row that waits at its start names the MCP servers that wait for an answer in its folder
                // (Deskbar task 8495fd3e, HostedRow.McpPending), so the client's task page can offer a checkbox per server.
                // Read here, off the book's lock, with the other file looks; a read that fails leaves the row without
                // names, and the client offers the question's two buttons only, as before.
                .Select(row => row.State == HostedState.Running && HostedBook.Waits(row.Problem)
                    && sessions.FirstOrDefault(s => s.TaskId == row.TaskId) is { } waiting
                    && Result.Try(() => McpApprovalFile.Pending(waiting.Folder)) is { IsSuccess: true, Value.Count: > 0 } pending
                    ? row with { McpPending = pending.Value.ToValueList() }
                    : row)
                // Each running row says whether its session waits on a dialog or a permission prompt mid-turn (Deskbar task
                // a1580e20, HostedRow.Waiting), so the client's waiting watch can read its screen and ask the dialog on the task.
                .Select(row => row.State == HostedState.Running && row.SessionId is { Length: > 0 } listedId
                    ? row with { Waiting = lastDialogWaiting.Contains(listedId) }
                    : row)
                .ToValueList(),
        };
        // This PC's Claude logins (Deskbar task ca4f20b4, HostedRows.Logins), at most once a minute from the files; a read
        // that throws keeps the last ones (ClaudeAccountSwitch.Logins traces its own failures and gives none).
        if (logins is { } read && (loginsReadAt == long.MinValue || Environment.TickCount64 - loginsReadAt >= (long)LoginsEvery.TotalMilliseconds))
        {
            loginsRead = Result.Try(() => read().ToValueList()).GetValueOrDefault(loginsRead);
            loginsReadAt = Environment.TickCount64;
        }
        rows = rows with { Logins = loginsRead };
        var sent = await link.ToClient(rows).ConfigureAwait(false);
        if (sent.IsFailure) trace($"remote hosting: rows not sent: {sent.Error}");
    }

    // The name of a session's job folder: the short id `claude --bg` printed, or, for a record that never learned it, the
    // first eight characters of the full id, which is what Claude Code names the folder by (its record's "daemonShort").
    static string? JobOf(HostedRow row) => JobOf(row.ShortId, row.SessionId);

    static string? JobOf(string? shortId, string? sessionId) =>
        shortId is { Length: > 0 } known ? known
        : sessionId is { Length: >= 8 } id ? id[..8]
        : null;

    /// <summary>Whether a start for the client is being prepared or launched here now (App's restart holds).</summary>
    public bool StartsUnderWay
    {
        get { lock (gate) return book.Sessions.Any(s => s.State == HostedState.Starting); }
    }

    // Whether the record still says this attempt is starting: nothing gave it up or replaced it meanwhile. Reads only.
    bool StillAttempting(Guid taskId, DateTimeOffset attempt)
    {
        lock (gate) return book.Of(taskId).Map(s => s.State == HostedState.Starting && s.Since == attempt).GetValueOrDefault(false);
    }

    // Applies f to the task's record while it is still this starting attempt; whether it did.
    bool Attempt(Guid taskId, DateTimeOffset attempt, Func<HostedSession, HostedSession> f)
    {
        lock (gate)
        {
            var next = book.Attempt(taskId, attempt, f);
            if (next == book) return book.Of(taskId).Map(s => s.State == HostedState.Starting && s.Since == attempt).GetValueOrDefault(false);
            book = next;
            Save();
            return true;
        }
    }

    // ---- the file ----

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    // Under gate. A failed write is traced and the book kept in memory: the next change writes it again.
    void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            DurableFile.Write(path, JsonSerializer.Serialize(book, Json));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"remote hosting: {path} not written: {e.Message}");
        }
        finally
        {
            // The view follows the book whether or not the file could be written (Deskbar task ee0bf0c4).
            Pulse();
        }
    }

    static HostedBook Load(string path, Action<string> trace)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<HostedBook>(File.ReadAllText(path), Json) ?? HostedBook.Empty : HostedBook.Empty;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            trace($"remote hosting: {path} not read, starting empty: {e.Message}");
            return HostedBook.Empty;
        }
    }

    public void Dispose() => subscriptions.Dispose();
}

// WHY A HOSTED START IS REFUSED, apart from RemoteHosting so a test can reach every reason without a link, git or Claude
// (server-first placement PR 2 added the cap). None when the start may go ahead. The busy and cap reasons end the same way
// on purpose: the client re-sends a refused start after a while (HostedStarts.AfterRefusal), so both are "not now", where
// the reasons before them need the person to change something.
internal static class HostedRefusal
{
    internal static Maybe<string> Of(IHostSettings settings, StartHosted start, Func<Maybe<string>> busyHold, Func<int> sessionsInTurn,
        Func<string, bool> folderExists) =>
        !settings.RemoteServer ? "This PC no longer runs sessions for another PC."
        : string.IsNullOrWhiteSpace(settings.RemoteWorkRoot) ? "This PC has no folder for repos set (remote work-root)."
        : !folderExists(settings.RemoteWorkRoot) ? $"The folder for repos, {settings.RemoteWorkRoot}, does not exist on this PC."
        : !settings.ClaudeTasksInEffect ? "Claude tasks are off on this PC."
        // A background start is what this runs; its short id is read from what `claude --bg` prints.
        : start.Arguments.FirstOrDefault() != "--bg" ? "The start is not a background session start."
        : busyHold().Map(reason => $"This PC is busy now ({reason}); the start is tried again later.")
            // THE CAP (server-first placement PR 2): the client paces its own starts, but this machine also runs the person's
            // own sessions and maybe another client's, which that pace cannot see. Sessions IN A TURN, the meaning of the
            // local cap: ten idle hosted sessions waiting for answers must not close the server. Counted at the start.
            .Or(() => sessionsInTurn() is var working && working >= settings.ClaudeMaxSessions
                ? Maybe.From($"This PC already has {working} Claude sessions in a turn, its cap of {settings.ClaudeMaxSessions}; the start is tried again later.")
                : Maybe<string>.None);
}
