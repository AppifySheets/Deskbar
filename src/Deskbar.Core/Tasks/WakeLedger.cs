using System.Collections.Immutable;
using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE WAKE LEDGER (section 1 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, Deskbar task ec5efb52, step 1 of
// the usage watch). Until now Deskbar did not record why a session started a turn: some roads wrote a thread line
// ("Resumed, since the usage limit it stopped on is over"), some only a trace line, and the watch's nudges and the deploy
// checks wrote nothing at all. On 2026-11-29 the parent task (a7604100, "what used 64% of the session limit so soon after
// the reset") had to work out the cause of every turn from the text of its message.
//
// So every road that starts or wakes a session records one entry: the session, its task (none for the manager), the time,
// and the reason (WakeReason; the names below are the spec's table, plus four roads it missed, marked "added"). A turn
// with no entry in front of it is TYPED: someone wrote in the session's own terminal.
//
// WHICH ENTRY A TURN BELONGS TO (CauseOf). The spec's rule is "a session's calls belong to the last entry before them,
// until its next Stop". Read literally that loses one road: a message put in the inbox of a session that is busy is
// recorded DURING the turn it does not cause, and wakes the turn after the next Stop, when that rule has already stopped
// looking at it. So the rule here goes by when turns BEGIN: a turn takes the last entry recorded after the previous turn
// began and no later than this one began. A resume or a start is recorded just before its turn begins, so it is that
// turn's; a message left for a busy session is recorded after the busy turn began, so it is the next turn's; a turn with
// nothing recorded since the previous one began is typed. A Stop hook that blocks the stop with a nudge continues the
// session at once without a new prompt, so whoever computes turns counts that block as the start of a turn of its own
// (the nudge's entry is recorded as the block is sent).
//
// WHEN AN ENTRY IS RECORDED. At the moment the wake is ISSUED (the `At` the funnel takes before it calls `claude`), but
// written only once the wake went out: `claude --bg --resume` answers after the session has begun its turn, so an entry
// stamped with the answer's time would fall into the NEXT turn, and a wake that failed would otherwise be blamed for the
// next typed turn. Entries therefore need not arrive in time order, and nothing here assumes they do.
//
// KEPT FOR SEVEN DAYS, in memory and in a small file in the state folder (WakeLog, below), one line per entry, so a
// Deskbar restart in the middle of a burst does not lose the causes. The pacing and alarm steps of the design read it;
// this step only records it and traces each entry.

/// <summary>Why a session started or woke (see the table in section 1 of the usage watch design).</summary>
public enum WakeReason
{
    /// <summary>The keeper resumed a session after the usage limit it stopped on lifted (also its "carry on" nudges).</summary>
    LimitResume,
    /// <summary>The keeper resumed a session for any other reason (a crash, a cut-off turn).</summary>
    KeeperResume,
    /// <summary>A task quiet for a while had its session asked whether it waits on the user (StalledTasks).</summary>
    StallAsk,
    /// <summary>A question waiting on a deploy woke its session to check (DeployWaits).</summary>
    DeployCheck,
    /// <summary>Another task reported a deploy this task's change may be in (DeployNotices).</summary>
    DeployNotice,
    /// <summary>The repository watch's pull request nudge: GitHub cannot land it, merged, runs finished.</summary>
    WatchNudge,
    /// <summary>The Stop hook's nudge to a session that ended its turn with its question set aside.</summary>
    SetAside,
    /// <summary>The Stop hook's nudge to a session that ended its turn with its task parked.</summary>
    Parked,
    /// <summary>The manager woken by an event (ManagerWakes).</summary>
    ManagerWake,
    /// <summary>The manager's comment on a task, delivered to the task's session.</summary>
    ManagerComment,
    /// <summary>The user's comment on a task, delivered to the task's session.</summary>
    UserComment,
    /// <summary>A start nobody clicked for: `task start`, a subtask's own session, a start held by the cap.</summary>
    QueuedStart,
    /// <summary>The user's own click started a session.</summary>
    UserStart,
    /// <summary>A run of a recurring task.</summary>
    Recurring,
    /// <summary>`task go` or `task open-session` through the pipe resumed a session.</summary>
    PipeGo,
    /// <summary>Added: a press of a task's Reevaluate button.</summary>
    Reevaluate,
    /// <summary>Added: a session asked to write its set-aside question afresh.</summary>
    Regenerate,
    /// <summary>Added: the user's click resumed a session (Go, Open Claude, the thread's Open), with no message.</summary>
    UserOpen,
    /// <summary>Added: the user's message on the manager's page.</summary>
    UserMessage,
    /// <summary>Added in step 2: Deskbar started its usage investigator on a burst (UsageInvestigations).</summary>
    UsageInvestigation,
    /// <summary>Added with the memory investigator: Deskbar started its memory investigator on a trip (kept apart so the usage digest does not count its spend as usage investigation).</summary>
    MemoryInvestigation,
    /// <summary>Added in step 2: the manager woken by the usage investigator's `usage alert` (ManagerWakes.UsageAlert).</summary>
    UsageAlert,
    /// <summary>Added with the memory investigator: the manager woken by its `memory alert` (ManagerWakes.MemoryAlert), kept apart from usage-alert in the usage log.</summary>
    MemoryAlert,
    /// <summary>Added for the reserve stop (task 543e147b): a session stopped at the usage reserve told to carry on after it.</summary>
    ReserveResume,
    /// <summary>
    /// Added for task de3fbdb6: the manager's comment that relays the user's own words ("The user says:",
    /// ManagerSession.RelaysUser). It goes past the pace as the user's comment would, so the reserve stop counts it as
    /// the user's own work (ReserveStop.OwnReasons) and does not stop the turn it starts.
    /// </summary>
    ManagerRelay,
    /// <summary>
    /// Added for the machine-busy hold (task c454d19a, BusyPause): a working session asked, mid-turn, to finish its step and
    /// wait while the machine is busy. It starts no turn of its own.
    /// </summary>
    MachineBusyPause,
    /// <summary>Added for the machine-busy hold: a session that waited out a busy spell told to carry on.</summary>
    MachineBusyResume,
    /// <summary>
    /// Added for task 7290502b: the manager handed the questions tasks asked while the user is away (ManagerWakes.Relay),
    /// apart from its event wakes so the usage investigator can tell the two apart.
    /// </summary>
    QuestionRelay,
    /// <summary>
    /// Added for Deskbar task a23a93e4: a parent's last unfinished subtask turned Done or closed, and its session is woken
    /// to look over the whole and finish it (SubtaskWait).
    /// </summary>
    SubtasksFinished,
    /// <summary>
    /// Added for Deskbar task 3255bcf5: the Stop hook's nudge to a session whose reply closed on a question to the user
    /// while its task had no open question (ClosingQuestion, SessionBriefing.QuestionNudge).
    /// </summary>
    ClosingQuestion,
    /// <summary>
    /// Added for Deskbar task 9beb03dc: messages left in the inbox of a session whose waiter was retired because its
    /// Claude process had gone, delivered by resuming the session with them (CommentWaker.Orphaned).
    /// </summary>
    LeftInInbox,
    /// <summary>
    /// Added for Deskbar task 636e2394: the timed sweep cleared the manager into a fresh conversation whose first turn looks
    /// over the whole board (ManagerSweep).
    /// </summary>
    ManagerSweep,
    /// <summary>
    /// Added for Deskbar task 9a61011a: the user asked the task inspector to look over the board now (`task manager
    /// inspect`, the manager page's Inspect button), and the manager was woken with its findings (TaskInspection).
    /// </summary>
    ManagerInspect,
    /// <summary>
    /// Added for Deskbar-reports #118 (Deskbar task 69f8d16e): a repeating subtask skipped a scheduled time because its last
    /// run was still going, and its parent's session was told, once per run (RecurringRuns.OverrunNudge).
    /// </summary>
    RepeatSkipped,
}

/// <summary>One wake: when it was issued, the session, its task (none for the manager) and why.</summary>
/// <param name="IntoTurn">
/// The words landed in a turn that was already running (Deskbar task b99ae6c5): the session's inbox or mid-turn file while
/// it worked, so this entry did not start the turn it landed in. The reserve stop does not let such an entry of Deskbar's
/// take that turn away from the wake that started it (ReserveStop.ExemptWakeAt). The turn after it is still charged to it
/// (CauseOf, the header's rule), as before.
/// </param>
public sealed record WakeEntry(DateTimeOffset At, string SessionId, Maybe<Guid> TaskId, WakeReason Reason, bool IntoTurn = false);

/// <summary>The pure half of the wake ledger: names, the file's line format, pruning and attribution.</summary>
public static class WakeLedger
{
    /// <summary>How long entries are kept.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(7);

    /// <summary>The cause named for a turn no entry stands in front of: someone typed in the session's terminal.</summary>
    public const string Typed = "typed";

    // One name per reason, as the spec's table writes them; the file and the trace use these, never the enum's numbers,
    // so reordering the enum can never change what an old line means.
    static readonly ImmutableDictionary<WakeReason, string> Names = new Dictionary<WakeReason, string>
    {
        [WakeReason.LimitResume] = "limit-resume",
        [WakeReason.KeeperResume] = "keeper-resume",
        [WakeReason.StallAsk] = "stall-ask",
        [WakeReason.DeployCheck] = "deploy-check",
        [WakeReason.DeployNotice] = "deploy-notice",
        [WakeReason.WatchNudge] = "watch-nudge",
        [WakeReason.SetAside] = "set-aside",
        [WakeReason.Parked] = "parked",
        [WakeReason.ManagerWake] = "manager-wake",
        [WakeReason.ManagerComment] = "manager-comment",
        [WakeReason.UserComment] = "user-comment",
        [WakeReason.QueuedStart] = "queued-start",
        [WakeReason.UserStart] = "user-start",
        [WakeReason.Recurring] = "recurring",
        [WakeReason.PipeGo] = "pipe-go",
        [WakeReason.Reevaluate] = "reevaluate",
        [WakeReason.Regenerate] = "regenerate",
        [WakeReason.UserOpen] = "user-open",
        [WakeReason.UserMessage] = "user-message",
        [WakeReason.UsageInvestigation] = "usage-investigation",
        [WakeReason.MemoryInvestigation] = "memory-investigation",
        [WakeReason.UsageAlert] = "usage-alert",
        [WakeReason.MemoryAlert] = "memory-alert",
        [WakeReason.ReserveResume] = "reserve-resume",
        [WakeReason.ManagerRelay] = "manager-relay",
        [WakeReason.MachineBusyPause] = "machine-busy-pause",
        [WakeReason.MachineBusyResume] = "machine-busy-resume",
        [WakeReason.QuestionRelay] = "question-relay",
        [WakeReason.SubtasksFinished] = "subtasks-finished",
        [WakeReason.ClosingQuestion] = "closing-question",
        [WakeReason.LeftInInbox] = "left-in-inbox",
        [WakeReason.ManagerSweep] = "manager-sweep",
        [WakeReason.ManagerInspect] = "manager-inspect",
        [WakeReason.RepeatSkipped] = "repeat-skipped",
    }.ToImmutableDictionary();

    static readonly ImmutableDictionary<string, WakeReason> ByName =
        Names.ToImmutableDictionary(pair => pair.Value, pair => pair.Key, StringComparer.Ordinal);

    /// <summary>The reason's name, as the spec's table, the file and the trace write it ("limit-resume").</summary>
    public static string Name(WakeReason reason) => Names[reason];

    /// <summary>The reason a name stands for; none for a name this build does not know.</summary>
    public static Maybe<WakeReason> ReasonNamed(string name) =>
        ByName.TryGetValue(name, out var reason) ? Maybe.From(reason) : Maybe<WakeReason>.None;

    /// <summary>The cause's name for a turn: its entry's reason, or <see cref="Typed"/> when it has none.</summary>
    public static string CauseName(Maybe<WakeEntry> cause) => cause.Map(entry => Name(entry.Reason)).GetValueOrDefault(Typed);

    // THE FILE'S LINE: the time (UTC, round-trip format), the session, the task ("-" for none) and the reason's name,
    // separated by tabs. A session id is a plain name (CommentInbox takes nothing else) and a reason's name has no tab, so
    // no field can contain the separator.
    // An entry that landed in a running turn (WakeEntry.IntoTurn, task b99ae6c5) has a fifth field, IntoTurnMark; every
    // other line keeps the four fields it always had. A build older than that skips a five-field line (Parse's rule for a
    // line it cannot read), which only matters after a downgrade, for a week at most.
    const char Separator = '\t';

    /// <summary>The fifth field of a line whose entry landed in a running turn (WakeEntry.IntoTurn).</summary>
    public const string IntoTurnMark = "into-turn";

    /// <summary>One entry as a line of the ledger's file (no line ending).</summary>
    public static string Line(WakeEntry entry) =>
        string.Join(Separator, new[]
        {
            entry.At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            entry.SessionId,
            entry.TaskId.Map(id => id.ToString("D")).GetValueOrDefault("-"),
            Name(entry.Reason),
        }.Concat(entry.IntoTurn ? [IntoTurnMark] : []));

    /// <summary>
    /// The entry a line of the file holds; none for a line that is not one (cut short by a crash mid-write, edited by
    /// hand, or written by a later build with a reason this one does not know). Such a line is skipped, never fatal.
    /// </summary>
    public static Maybe<WakeEntry> Parse(string line) =>
        line.Split(Separator) switch
        {
            [var at, var session, var task, var reason] => Parse(at, session, task, reason, intoTurn: false),
            [var at, var session, var task, var reason, IntoTurnMark] => Parse(at, session, task, reason, intoTurn: true),
            _ => Maybe<WakeEntry>.None,
        };

    static Maybe<WakeEntry> Parse(string at, string session, string task, string reason, bool intoTurn) =>
        DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
        && session.Length > 0
        && (task == "-" || Guid.TryParse(task, out _))
            ? ReasonNamed(reason).Map(known => new WakeEntry(when, session,
                task == "-" ? Maybe<Guid>.None : Maybe.From(Guid.Parse(task)), known, intoTurn))
            : Maybe<WakeEntry>.None;

    /// <summary>The entries of the file's lines, the ones that cannot be read left out.</summary>
    public static IReadOnlyList<WakeEntry> Read(IEnumerable<string> lines) =>
        lines.Select(Parse).Where(entry => entry.HasValue).Select(entry => entry.Value).ToList();

    /// <summary>The entries still kept at <paramref name="now"/>: issued within the last <see cref="KeptFor"/>.</summary>
    public static IReadOnlyList<WakeEntry> Kept(IEnumerable<WakeEntry> entries, DateTimeOffset now) =>
        entries.Where(entry => now - entry.At < KeptFor).ToList();

    /// <summary>
    /// The cause of a session's turn that began at <paramref name="turnStart"/>, the previous turn having begun at
    /// <paramref name="previousTurnStart"/> (none when it is the first turn known): the last entry for that session issued
    /// after the previous turn began and no later than this one began. None means the turn was typed. See the header for
    /// why it goes by turn starts rather than by Stops.
    /// </summary>
    public static Maybe<WakeEntry> CauseOf(IEnumerable<WakeEntry> entries, string sessionId, DateTimeOffset turnStart,
        Maybe<DateTimeOffset> previousTurnStart) =>
        entries
            .Where(entry => entry.SessionId == sessionId && entry.At <= turnStart
                && previousTurnStart.Map(previous => entry.At > previous).GetValueOrDefault(true))
            .OrderBy(entry => entry.At)
            .TryLast();

    /// <summary>
    /// The cause of each of a session's calls (model requests, by their times): the cause of the turn the call falls in,
    /// that is the last of <paramref name="turnStarts"/> at or before it. A call before every known turn start (the edge
    /// of what was read) is taken as beginning a turn of its own with no previous one, so it gets the last entry before it.
    /// </summary>
    /// <param name="followUps">
    /// The turn starts a turn-end hook's feedback began (ClaudeTurns.FollowUpsOf; report #159, Deskbar task a133662d). Such a
    /// turn with no entry of its own is the turn before it finishing, so it takes that turn's cause (and its wake's time,
    /// so the digest and the audit count it as the same wake) and its calls are marked FollowUp. One WITH an entry of its
    /// own (a wake that happened to come by the hook) keeps its own cause. None given: every turn stands alone, as before.
    /// </param>
    /// <param name="handBacks">
    /// The turn starts a helper agent's hand-back began, each with when the turn that started the helper began
    /// (ClaudeTurns.HelpersOf; report #213, Deskbar task 1a6665a7). Such a turn is the starting turn's work going on, so it
    /// takes that turn's cause, whatever the ledger recorded meanwhile. An entry recorded meanwhile is a wake that has not
    /// begun its turn yet, so it is left for the next turn that is no hand-back.
    /// </param>
    public static IReadOnlyList<(DateTimeOffset At, Maybe<WakeEntry> Cause, bool FollowUp)> Attribute(IEnumerable<WakeEntry> entries,
        string sessionId, IEnumerable<DateTimeOffset> turnStarts, IEnumerable<DateTimeOffset> calls,
        IReadOnlySet<DateTimeOffset>? followUps = null, IReadOnlyDictionary<DateTimeOffset, DateTimeOffset>? handBacks = null)
    {
        var own = entries.Where(entry => entry.SessionId == sessionId).ToList();
        var starts = turnStarts.Order().ToList();
        bool IsHandBack(DateTimeOffset start) => handBacks?.ContainsKey(start) == true;
        // Where the search for a turn's own entry begins: the turn before it, hand-backs passed over. When only hand-backs
        // are known before it, the first of them, so an entry from hours ago is not taken for this turn's.
        Maybe<DateTimeOffset> Before(int i) =>
            starts.Take(i).Where(start => !IsHandBack(start)).TryLast().Or(starts.Take(i).TryFirst());
        // Each turn's cause in order, so a follow-up can take the one before it (a chain of follow-ups reaches back to the
        // turn that began them) and a hand-back the one that started its helper, itself a hand-back perhaps. Aggregate keeps
        // it a fold rather than a loop with an index.
        var turns = starts
            .Select((start, i) => (Start: start, Own: IsHandBack(start) ? Maybe<WakeEntry>.None : CauseOf(own, sessionId, start, Before(i))))
            .Aggregate(new List<(Maybe<WakeEntry> Cause, bool FollowUp)>(), (all, turn) =>
            {
                if (handBacks is not null && handBacks.TryGetValue(turn.Start, out var startedIn))
                {
                    // `all` holds the turns before this one, so this finds the starting turn among them. Not found when it
                    // is older than what was read: the last entry before it then, as for a call before every known turn.
                    var starter = starts.Take(all.Count).ToList().FindLastIndex(start => start <= startedIn);
                    all.Add(starter < 0 ? (CauseOf(own, sessionId, startedIn, Maybe<DateTimeOffset>.None), false) : all[starter]);
                    return all;
                }
                var inherits = turn.Own.HasNoValue && all.Count > 0 && all[^1].Cause.HasValue && followUps?.Contains(turn.Start) == true;
                all.Add(inherits ? (all[^1].Cause, true) : (turn.Own, false));
                return all;
            });
        return calls
            .Select(call =>
            {
                var turn = starts.FindLastIndex(start => start <= call);
                return turn < 0
                    ? (call, CauseOf(own, sessionId, call, Maybe<DateTimeOffset>.None), false)
                    : (call, turns[turn].Cause, turns[turn].FollowUp);
            })
            .ToList();
    }
}

/// <summary>
/// The wake ledger as Deskbar keeps it: the entries of the last seven days in memory and in one file, one line each,
/// appended as they come and rewritten only to drop the old ones (at start, then about once a day). Safe to call from any
/// thread. A file that cannot be read or written costs the record, never the wake: the failure is traced and the entry
/// stays in memory.
/// </summary>
public sealed class WakeLog
{
    /// <summary>The file's name in the state folder.</summary>
    public const string FileName = "wakes.log";

    readonly string path;
    readonly Func<DateTimeOffset> now;
    readonly Action<string>? trace;
    readonly Action<WakeEntry>? recorded;
    readonly object gate = new();
    ImmutableList<WakeEntry> entries;

    // When the file was last rewritten without its old lines. Appending never drops anything, so a Deskbar that runs for
    // weeks prunes again once this is a day old, and the file stays about a week long.
    DateTimeOffset pruned;

    /// <param name="recorded">
    /// Told of every entry once it is kept (task 3206e543: the usage log writes each wake as a line of its own). Called
    /// outside the lock, on the recording thread.
    /// </param>
    public WakeLog(string path, Func<DateTimeOffset> now, Action<string>? trace = null, Action<WakeEntry>? recorded = null)
    {
        this.recorded = recorded;
        this.path = path;
        this.now = now;
        this.trace = trace;
        var read = Result.Try(() => File.Exists(path) ? File.ReadAllLines(path) : [])
            .TapError(e => trace?.Invoke($"wakes: {path} could not be read, the ledger starts empty: {e}"))
            .GetValueOrDefault([]);
        entries = WakeLedger.Kept(WakeLedger.Read(read), now()).ToImmutableList();
        // Rewritten at once when anything was dropped (old entries, unreadable lines), so the file never grows past a week.
        if (entries.Count != read.Length) Rewrite();
        pruned = now();
    }

    /// <summary>The entries kept now, in the order they were written.</summary>
    public IReadOnlyList<WakeEntry> Entries
    {
        get { lock (gate) return entries; }
    }

    /// <summary>
    /// One wake, issued at <paramref name="at"/> (the moment the road called `claude`, or delivered the message; see the
    /// ledger's header for why not the moment it is written), added to memory and to the file, and traced.
    /// </summary>
    public void Record(DateTimeOffset at, string sessionId, Maybe<Guid> taskId, WakeReason reason) =>
        Record(new WakeEntry(at, sessionId, taskId, reason));

    /// <summary>One wake, as the App's roads hand it over (their `recordWake`); see the other overload.</summary>
    public void Record(WakeEntry entry)
    {
        trace?.Invoke($"wakes: {WakeLedger.Name(entry.Reason)} {entry.SessionId}{entry.TaskId.Map(id => $" on {id}").GetValueOrDefault(" (no task)")} issued at {entry.At.ToUniversalTime():HH:mm:ss}{(entry.IntoTurn ? ", into its running turn" : "")}");
        lock (gate)
        {
            entries = entries.Add(entry);
            if (now() - pruned >= TimeSpan.FromDays(1))
            {
                entries = WakeLedger.Kept(entries, now()).ToImmutableList();
                pruned = now();
                Rewrite();
            }
            else
                Result.Try(() =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                        File.AppendAllText(path, WakeLedger.Line(entry) + "\n");
                    })
                    .TapError(e => trace?.Invoke($"wakes: {path} could not be appended to: {e}"));
        }
        Told(entry);
    }

    // The listener told, outside the lock; its failure costs its own record, never the wake's.
    void Told(WakeEntry entry) =>
        Result.Try(() => recorded?.Invoke(entry)).TapError(e => trace?.Invoke($"wakes: the listener failed on {entry.SessionId}: {e}"));

    // The whole file written again from memory, through a temporary file so a crash mid-write leaves the old one whole.
    void Rewrite() =>
        Result.Try(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temporary = path + ".tmp";
                File.WriteAllLines(temporary, entries.Select(WakeLedger.Line));
                File.Move(temporary, path, overwrite: true);
            })
            .TapError(e => trace?.Invoke($"wakes: {path} could not be rewritten: {e}"));
}
