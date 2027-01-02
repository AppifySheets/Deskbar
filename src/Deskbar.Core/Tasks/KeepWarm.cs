using System.Reactive.Concurrency;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// KEEPING A WAITING SESSION'S PROMPT CACHE WARM (task c7626c04; design
// docs/superpowers/specs/2026-11-29-keep-warm-while-held-design.md, its last section "The build comes first, the pace
// takes over later", which is what this builds).
//
// WHY. A session idle for more than an hour has lost its prompt cache, and its next call writes the whole conversation
// again: on 2026-11-29, 21 limit resumes of 100K to 500K sessions used 40% of a five-hour window. The cache lives an hour
// and every call that reads it restarts the hour, and a plain resume inside the hour (no flags, same model) reads it: 74
// of 75 measured did. So about 50 minutes after a waiting session's last call, Deskbar sends it one tiny turn ("reply OK")
// that reads the conversation and writes only the new message, and the cache lives another hour.
//
// WHICH SESSIONS (Candidates). The latest session of an open task that is not Done, in one of two cases:
//   * ASKED: the task waits on the user with an open question. The user (2026-11-29): "i want to answer every question
//     or close the task". So the session stays a candidate until the question is answered or settled (his comment, a
//     merge that settles it, an answer button, `task answered`) or the task is Done or closed, each of which takes the
//     task out of Waiting on you and so out of this list at once; and then, his addition, "let the sessions that are
//     waiting for longer than 24 hours or so lapse", then, the same day, "48 hours instead of 24? maybe over the
//     weekends?" (LapseOf: AskLapse after the ask, a lapse on a weekend moved to Monday noon), whichever comes first.
//   * HELD: Deskbar holds work for it behind the cap on running sessions (a queued resume, a queued wake, a message held
//     in its inbox, one of Deskbar's messages held in CommentWaker for a slot under the pace (task 7338026e), a stop at
//     the usage reserve or a machine-busy pause). ClaudeSessions.ScanKeepWarmIfDue gathers them.
//
// WHEN A SESSION IS WARM (Judge). Its last billed call is under WarmFor old and its cache is the 1-hour kind
// (ResumeCompaction.CacheLifeOf reads which kind its newest writing call wrote). The round is due RoundAfter its last
// call, which leaves WarmFor - RoundAfter for the one-at-a-time queue to reach it.
//
// WHETHER IT PAYS (Judge), in meter points: about PointsPerMillion of the five-hour window per million tokens written to
// the cache, reads near free (the meter fit of task 2da30d5d). A round writes what is new, a cold reload the whole
// context. So a session is kept warm only while what its rounds have cost since it began waiting, plus the next round,
// stays within one reload of its context: past that, letting it go cold and reloading it once is cheaper. A round is
// estimated at FirstRound tokens the first time for a session (resume 1 of the probe wrote 14.8K), and then at what
// Deskbar measured for its last round.
//
// THE BUDGET (MayCall). Keep-warm writes at most Budget points per five-hour window, counted from Deskbar's own estimate
// of each call, and none once a window already refuses (a call then is refused and the cache goes cold anyway). From
// StopAt percent on, only a session's later rounds go (KeepWarmPlan.Later: it has had a round before), up to Full; its
// first round waits. When the budget cannot cover every due round, the biggest reload goes first (ByReload), since
// keeping it saves the most.
//
// WHY LATER ROUNDS GO ON PAST StopAt (task d0b73b28, the user's "yes" on 2026-12-01). On 2026-11-30 the window reached
// 97% at 12:44, two hours before its 14:50 reset. A waiting session's third round, due at 12:52, would have cost about
// 0.02 points; it waited, the cache went cold at 12:57, and the user's answer the next day reloaded 112K tokens cold,
// about 1.1 points. A later round's ping is so small that the user's own last turns lose nothing to it, while a first
// round (about 0.15 points, FirstRound) is still kept back for them. The test is "has had a round", not the round's
// estimate: a resumed session's first round writes about 15K (resume 1 of the probe wrote 14.8K), and the next round
// is estimated from that measurement, though it writes about 550 (resume 2); an estimate threshold would hold exactly
// the second round. A round that missed its cache does not get here at all (Judge refuses it until a real turn).
//
// A MISS (Missed). A model change, or Anthropic's cache rules changing, turns a round into a full reload. The reply says
// so: one that read less than half of its prompt wrote most of it. Such a session is not kept warm again until its next
// real turn.
//
// Pure: the board, the transcript's last call, the clock and the reading come in, verdicts go out. ClaudeSessions does the
// reading, the call and the bookkeeping; KeepWarmDesk lets the hooks know a round is under way.
public static class KeepWarm
{
    /// <summary>How long after its last call a session's 1-hour cache still counts as warm enough to keep.</summary>
    public static readonly TimeSpan WarmFor = TimeSpan.FromMinutes(55);

    /// <summary>When a round is due: this long after the session's last call.</summary>
    public static readonly TimeSpan RoundAfter = TimeSpan.FromMinutes(50);

    /// <summary>Meter points (percent of the five-hour window) per million tokens written to the cache (task 2da30d5d).</summary>
    public const double PointsPerMillion = 9.7;

    /// <summary>What a session's first round is assumed to write (resume 1 of the design's probe wrote 14.8K).</summary>
    public const long FirstRound = 15_000;

    /// <summary>What a later round is taken to write when its reply could not be read (resume 2 of the probe wrote 552).</summary>
    public const long LaterRound = 2_000;

    /// <summary>The most meter points keep-warm rounds may write in one five-hour window.</summary>
    public const double Budget = 5;

    /// <summary>
    /// From this much of the five-hour window used (percent), a session's first round waits and only its later rounds go
    /// (see the header): the user's own last turns come first, and a later round's ping costs them next to nothing.
    /// </summary>
    public const int StopAt = 97;

    /// <summary>No round at all once the five-hour window reads this much (percent), first or later.</summary>
    public const int Full = 100;

    /// <summary>
    /// How long after its ask a session is kept warm at most, answered or not. The user, 2026-11-29: "let the sessions that
    /// are waiting for longer than 24 hours or so lapse", then "48 hours instead of 24? maybe over the weekends?". A session
    /// that lapsed is reloaded cold when he answers, and a big one is compacted first by the resume's own rule
    /// (ResumeCompaction). The per-session cost limit in Worth still applies inside it, so a longer lapse only lets a
    /// session that is cheap to keep stay warm longer.
    /// </summary>
    public static readonly TimeSpan AskLapse = TimeSpan.FromHours(48);

    /// <summary>The hour of Monday, local time, a lapse that falls on a weekend is moved to.</summary>
    public const int MondayHour = 12;

    /// <summary>
    /// When an ask made at <paramref name="asked"/> lapses: AskLapse later, unless that lands on a Saturday or Sunday in
    /// <paramref name="zone"/> (the machine's own, by default), when it is moved to the coming Monday at MondayHour. A
    /// question asked on Friday evening is then still warm when the user is back on Monday morning; one asked on Tuesday
    /// lapses on Thursday as usual.
    /// </summary>
    public static DateTimeOffset LapseOf(DateTimeOffset asked, TimeZoneInfo? zone = null)
    {
        var tz = zone ?? TimeZoneInfo.Local;
        var lapse = TimeZoneInfo.ConvertTime(asked + AskLapse, tz);
        var daysToMonday = lapse.DayOfWeek switch { DayOfWeek.Saturday => 2, DayOfWeek.Sunday => 1, _ => 0 };
        if (daysToMonday == 0) return lapse;
        var monday = lapse.Date.AddDays(daysToMonday).AddHours(MondayHour);
        return new DateTimeOffset(monday, tz.GetUtcOffset(monday));
    }

    /// <summary>How long a round may wait for its reply before Deskbar gives up on it (and stops a resumed session).</summary>
    public static readonly TimeSpan ReplyWithin = TimeSpan.FromMinutes(5);

    /// <summary>How often the candidates' transcripts are read for their last call.</summary>
    public static readonly TimeSpan ScanEvery = TimeSpan.FromMinutes(1);

    static readonly TimeSpan FiveHours = TimeSpan.FromHours(5);

    /// <summary>Meter points for writing this many tokens to the cache.</summary>
    public static double Points(long tokens) => tokens * PointsPerMillion / 1_000_000;

    /// <summary>
    /// The sessions worth judging: each open, not Done task's latest session (one /clear did not replace) when the task
    /// waits on the user with a question (since WaitingSince, or Raised for a file without it), or when
    /// <paramref name="held"/> names that session (Deskbar holds work for it behind the cap; since when it was first
    /// seen held, <paramref name="heldSince"/>). A task that is both counts as asked.
    /// </summary>
    public static IReadOnlyList<KeepWarmCandidate> Candidates(TaskBoard board, IReadOnlyDictionary<string, DateTimeOffset> heldSince,
        IReadOnlyCollection<ClaudeAgent>? listed = null, Func<TaskSession, bool>? unbegun = null, DateTimeOffset now = default,
        Func<TaskSession, bool>? hostedWarmable = null) =>
        board.Tasks
            .Where(task => task.IsOpen && !task.Status.IsSettled() && task.IsClaudes)
            // NOR A HELPER (Deskbar task 2cac9192): its session is its starter's to run, and a round would write into it.
            .Where(task => !task.IsHelper)
            // NOR A TASK WHOSE SESSION WAITS ON A QUESTION AT ITS START (Deskbar-reports #32, WaitingAtStart's header): a round
            // resumes the session, and a resume in that folder stops at the same question (the project's MCP servers to
            // approve), so warming it would only pile one more waiting resume on the task. Left out, none waits.
            .Where(task => unbegun is null || WaitingAtStart.Of(task, listed ?? [], unbegun, now).HasNoValue)
            // The session the reserve stop and the hold act on (ReserveStop.SessionToStop, task 7b445bda), so the one kept
            // warm is the one stopped: on 2026-11-30 a task's running session had joined before an ended copy, and the
            // latest by Joined would have warmed the copy. With nothing listed it is the latest by Joined, as before.
            .Select(task => (Task: task, Latest: ReserveStop.SessionToStop(task.Sessions, listed ?? [])))
            // Nor one the user ended with End (TaskSession.EndedByUser, Deskbar-reports #32): warming it would wake it.
            // One on the paired server (TaskSession.Hosted) only when `hostedWarmable` says its server can take a round and
            // has sent the facts to judge it by (remote sessions step 5, part B: this PC decides, the server carries it out).
            // Left out, no hosted session is a candidate, as before step 5.
            .Where(pair => pair.Latest is { HasValue: true, Value.Replaced: false, Value.EndedByUser: false, Value.Moved: false }
                && (!pair.Latest.Value.Hosted || hostedWarmable?.Invoke(pair.Latest.Value) == true))
            .Select(pair => (pair.Task, Session: pair.Latest.Value,
                // Not for a repeating task's question that its finished run did not ask (Deskbar-reports #216): that run
                // has no work left and the next one starts a fresh session. Work held for the session still counts.
                Since: pair.Task is { Status: TaskStatus.WaitingOnYou, Question.HasValue: true } && !RecurringRuns.RunFinished(pair.Task)
                    ? Maybe.From((At: pair.Task.WaitingSince.GetValueOrDefault(pair.Task.Raised), Asked: true))
                    : heldSince.TryGetValue(pair.Latest.Value.Id, out var held) ? Maybe.From((At: held, Asked: false))
                    : Maybe<(DateTimeOffset At, bool Asked)>.None))
            .Where(item => item.Since.HasValue)
            .Select(item => new KeepWarmCandidate(item.Task.Id, item.Task.Title, item.Session, item.Since.Value.At, item.Since.Value.Asked) { SealId = item.Task.SealId })
            // ONE CANDIDATE PER SESSION (review of the branch): a session that moved to another task can be the latest of
            // two open tasks, and two candidates for it would send it two rounds and break the caller's lookup by session.
            // The task it is on now wins (TaskBoard.TaskOf, else the one it joined last), as everywhere else a session's
            // task is asked.
            .GroupBy(candidate => candidate.Session.Id)
            .Select(same => board.TaskOf(same.Key).Or(() => board.LastTaskOf(same.Key))
                .Bind(own => same.TryFirst(candidate => candidate.TaskId == own.Id))
                .GetValueOrDefault(same.First()))
            .ToList();

    /// <summary>
    /// Whether to keep this candidate warm, and when its next round is due; the failure says why not (for the trace and
    /// `keep-warm status`). See the header for each rule.
    /// </summary>
    /// <param name="last">The session's last billed call (ResumeCompaction.LastCall), none when its transcript has none.</param>
    /// <param name="cacheLife">How long its cache lives (ResumeCompaction.CacheLifeOf).</param>
    /// <param name="measured">What its last round wrote, as measured; none before its first round.</param>
    /// <param name="spentSince">The points its rounds have cost since the candidate's Since.</param>
    /// <param name="missed">Its last round missed the cache and no real turn came since.</param>
    /// <param name="cacheSince">When the signed-in Claude account last changed (AppState.UsageAccountSince), none when it has
    /// not. A session whose last call came before it is not kept warm (task f6fc30fc): its cache was the old account's, so a
    /// round would pay the whole conversation's write only to warm it for nobody. Its next real turn, under the new
    /// account, makes it a candidate again.</param>
    public static Result<KeepWarmPlan> Judge(KeepWarmCandidate candidate, Maybe<UsageCall> last, TimeSpan cacheLife, Maybe<long> measured,
        double spentSince, bool missed, DateTimeOffset now, TimeZoneInfo? zone = null, DateTimeOffset? cacheSince = null) =>
        missed ? Result.Failure<KeepWarmPlan>("its last keep-warm missed the cache; it waits for its next real turn")
        : last.HasNoValue ? Result.Failure<KeepWarmPlan>("its transcript has no billed call")
        : cacheLife != ResumeCompaction.HourCache ? Result.Failure<KeepWarmPlan>("its cache is not the 1-hour kind")
        // Named by the switch's moment, not its age, for the reason the cold verdict below gives (task cd7d1694).
        : cacheSince is { } since && last.Value.At < since ? Result.Failure<KeepWarmPlan>("its cache was the Claude account's before the switch at "
            + TimeZoneInfo.ConvertTime(since, zone ?? TimeZoneInfo.Local).ToString("ddd HH:mm", System.Globalization.CultureInfo.InvariantCulture))
        // The cold verdict names WHEN the last call was, never how long ago (task cd7d1694): the caller traces a verdict only
        // when its text changes (ClaudeSessions.Judged), and "N minutes ago" changed on every scan, so each cold candidate
        // wrote a line per scan (about 194,000 such lines in one trace log). The moment stays put until the session makes a
        // new call. Invariant culture, as the other "ddd HH:mm" texts in Core, so the text is the same on every machine.
        : now - last.Value.At >= WarmFor ? Result.Failure<KeepWarmPlan>("its cache is cold, its last call was at "
            + TimeZoneInfo.ConvertTime(last.Value.At, zone ?? TimeZoneInfo.Local).ToString("ddd HH:mm", System.Globalization.CultureInfo.InvariantCulture))
        : candidate.Asked && now >= LapseOf(candidate.Since, zone) ? Result.Failure<KeepWarmPlan>($"its ask lapsed at {LapseOf(candidate.Since, zone):ddd HH:mm}")
        : Worth(candidate, last.Value, measured, spentSince);

    /// <summary>
    /// Judge, from the session's transcript tail itself: its last call and its cache's lifetime are read from it, and a
    /// session whose tail holds what its held work depends on is not kept warm at all (Blocked). What the caller asks
    /// before every scan's verdict and again right before a round goes.
    /// </summary>
    public static Result<KeepWarmPlan> JudgeTail(KeepWarmCandidate candidate, IReadOnlyList<string> tail, IReadOnlyCollection<string> stoppedTurns,
        Maybe<long> measured, double spentSince, bool missed, DateTimeOffset now, TimeZoneInfo? zone = null, DateTimeOffset? cacheSince = null) =>
        Blocked(tail, stoppedTurns, now).Or(() => Interrupted(ClaudeTranscript.InterruptedTurn(tail), stoppedTurns)).Match(
            why => Result.Failure<KeepWarmPlan>(why),
            () => Judge(candidate, ResumeCompaction.LastCall(tail), ResumeCompaction.CacheLifeOf(tail), measured, spentSince, missed, now, zone, cacheSince));

    /// <summary>
    /// How a round reaches a session, from the fresh list: not listed, it is resumed for the round; listed as an idle
    /// BACKGROUND session with a live waiter and an empty inbox, the message goes through that waiter (a second resume
    /// of a running session would fork it). Anything else gets no round, said why. An interactive session (a VS Code
    /// panel, a terminal) never does (review of the branch): the user would see the wake and the "OK" in a window he reads.
    /// <para>
    /// AN IDLE BACKGROUND SESSION WITHOUT A LIVE WAITER is restarted for the round (task 81f679fe): stopped, then resumed
    /// plainly with the message, the way CommentWaker reaches such a session with a comment. Measured on 2026-12-02: Claude
    /// Code updated itself (2.1.333 to 2.1.334) at 02:18 and restarted its background sessions; the SessionStart retired
    /// each one's waiter (task 36c683c2), no turn ended overnight to start a new one, and four asking sessions were refused
    /// every round ("it runs without a live waiter") until their caches went cold, so the user's next reply paid for a
    /// compaction. A plain resume inside the hour reads the cache (74 of 75 measured), so the restart keeps it warm, and
    /// FinishRound stops the session after its reply as on the Resume road. A message already in such a session's inbox
    /// still refuses the round: CommentWaker's stranded retry owns that inbox and restarts the session with it.
    /// </para>
    /// <para>
    /// A BACKGROUND SESSION LISTED WITHOUT A PROCESS is restarted for the round too (task 81fda3d1). Measured on 2026-12-09:
    /// at 22:51 Claude Code's daemon retired 17 idle background sessions at once for low memory ("bg retire ...: idle-prompt
    /// [low memory]" in ~/.claude/daemon.log). Most dropped off `claude agents`, and their rounds went by a resume. Three
    /// stayed listed with no pid, which this road refused as "listed, but not idle in a running process", exactly as a busy
    /// one, so their caches went cold; one of them, a 226K-token session, was compacted when the user answered it at 00:04.
    /// Such a row runs nothing (ClaudeAgents.Runs, task 7e59e27c), so it is reached the way CommentWake reaches it
    /// (WakePlan.StopThenResume): stopped, which takes it off the list and is harmless on a session with no process, then
    /// resumed. Only a session a process runs counts as busy. A message in its inbox still refuses the round, as above.
    /// </para>
    /// </summary>
    public static Result<KeepWarmRoad> RoadOf(Maybe<ClaudeAgent> listed, Func<bool> waiterAlive, Func<bool> inboxEmpty) =>
        listed.HasNoValue ? KeepWarmRoad.Resume
        : !listed.Value.Background ? Result.Failure<KeepWarmRoad>("it runs in a window (a VS Code panel or a terminal), where the round would show")
        : listed.Value is { HasProcess: true, Busy: true } ? Result.Failure<KeepWarmRoad>("it is listed as busy in a turn")
        : !inboxEmpty() ? Result.Failure<KeepWarmRoad>("a message already waits in its inbox")
        // No process (a retired background session Claude Code still lists) or no live waiter: stop, then resume.
        : !listed.Value.HasProcess || !waiterAlive() ? KeepWarmRoad.Restart
        : KeepWarmRoad.Inbox;

    /// <summary>
    /// Why a session must not get a round, from its transcript tail, or none (review of the branch, the blocker). A round
    /// appends a prompt and an "OK", which is a finished turn, and that would erase the very evidence Deskbar's held work
    /// reads from the end of the transcript:
    ///   * a turn cut off: the keeper's resume tells it to continue (ClaudeTranscript.WasCutOff); after an "OK" it would
    ///     wake bare and wait;
    ///   * a turn that died on an API error, a usage limit above all: the keeper wakes it after the reset
    ///     (ClaudeTranscript.LastTurnError);
    ///   * a session that stopped on the limit's wrap_up note (UsageLimitSigns.StoppedOnNote), or holds itself on a limit
    ///     that is gone (UsageLimitSigns.HeldAfterLift, while its reset is ahead): its wake or nudge needs those last words.
    /// The readers also skip rounds (WithoutRounds), but a session in such a state gains nothing from a round anyway: its
    /// work is the keeper's, and the keeper's resume reads the cache if it comes inside the hour.
    /// <para>
    /// NOR ONE THAT LEFT SUBAGENTS UNFINISHED (Deskbar-reports #209; ClaudeTranscript.SubagentsLeft). A round is judged by what
    /// the ping itself writes, and a resume of such a session starts more than the ping: the report saw five interrupted
    /// subagents come back with it, each writing its whole context cold. While they still run in a live process the session
    /// is busy and gets no round anyway, and the turn their report starts is a real call that keeps the cache warm.
    /// </para>
    /// </summary>
    public static Maybe<string> Blocked(IReadOnlyList<string> tail, IReadOnlyCollection<string> stoppedTurns, DateTimeOffset now) =>
        ClaudeTranscript.LastTurnError(tail).HasValue ? "its last turn ended on an API error, which the keeper's wake reads"
        : ClaudeTranscript.WasCutOff(tail, stoppedTurns) ? "its last turn was cut off, which the keeper's resume reads"
        : UsageLimitSigns.StoppedOnNote(tail).HasValue ? "it stopped on the usage limit's wrap_up note, which its wake reads"
        : UsageLimitSigns.HeldAfterLift(tail).Where(error => error.ResetsAt > now).HasValue ? "it holds itself on a usage limit, which its nudge reads"
        : ClaudeTranscript.SubagentsLeft(tail) ? "it has unfinished subagents, which a resume would start again"
        : Maybe<string>.None;

    /// <summary>
    /// Why a session whose last turn was interrupted gets no round, or none (Deskbar-reports #209): the user pressed Esc in
    /// it, so nothing of Deskbar's resumes it before their next prompt. <paramref name="turn"/> is
    /// ClaudeTranscript.InterruptedTurn. A turn DESKBAR stopped (<paramref name="stoppedTurns"/>: Hold, the reserve stop, the
    /// Stop button) can end on the same marker and is not refused here: a held task is kept warm on purpose, for when it
    /// carries on. Apart from Blocked because only the PC that keeps the task list knows which turns Deskbar stopped, so a
    /// server sends the turn's id with its facts (HostedWarmth.InterruptedTurn) and this is asked on the client.
    /// </summary>
    public static Maybe<string> Interrupted(Maybe<string> turn, IReadOnlyCollection<string> stoppedTurns) =>
        turn.Where(id => !stoppedTurns.Contains(id)).Map(_ => "its last turn was interrupted; it waits for its next real turn");

    /// <summary>
    /// The transcript lines without its keep-warm rounds (belt and braces for Blocked): a user entry carrying the round's
    /// message and everything after it up to the next user entry that is not a tool's result. The readers of a session's
    /// last turn (ClaudeTranscript's LastEntry, UsageLimitSigns.HeldAfterLift) read through this, so a round's "OK" is never
    /// the turn they judge. A cheap string test first: most lines are not a round's.
    /// </summary>
    public static IReadOnlyList<string> WithoutRounds(IEnumerable<string> lines) =>
        (lines as IReadOnlyList<string> ?? lines.ToList()) is var all && !all.Any(line => line.Contains(SessionBriefing.KeepWarmOpening, StringComparison.Ordinal))
            ? all
            : all.Aggregate((Kept: System.Collections.Immutable.ImmutableList<string>.Empty, Skipping: false), (state, line) =>
                IsRoundPrompt(line) ? (state.Kept, true)
                : state.Skipping && !IsUserPrompt(line) ? state
                : (state.Kept.Add(line), false))
            .Kept;

    /// <summary>
    /// A ROUND CLAUDE CODE IS STILL TRYING TO SEND (Deskbar task d58aa7c7): when the prompt cache the round was to keep
    /// expires. None when the transcript does not end in an unanswered round, or nothing says when its cache expires.
    /// <para>
    /// WHY. Measured on 2027-01-01: from 18:11 to about 18:27 UTC the office network of the server reset every outgoing
    /// connection (ECONNRESET within 7 ms, too fast for any answer from Anthropic; Tailscale's own requests too). Claude Code
    /// retries for many minutes, so two rounds sent ten minutes before their caches expired were answered 7 minutes after,
    /// and wrote 198K and 239K tokens for an "OK". The same had happened on 12-26 (147K and 158K). Past the expiry an answer
    /// can only cost a reload, so the session is stopped then (ClaudeSessions.StopWhenCold); its next real wake compacts it
    /// first. NOT EARLIER: a third session's retry that evening got through 59 minutes after its last call and read its
    /// whole cache, so ending the turn with the round (ReplyWithin) would have thrown that away.
    /// </para>
    /// An assistant entry after the prompt is an answer, or an API error that ended the turn; a user entry is real work.
    /// So is anything queued after it: words typed into the session during a turn stand in the transcript as a queue
    /// "enqueue" line alone until Claude takes them, which a retrying turn never does, and a stop would lose them. The
    /// round's own enqueue line comes before its prompt.
    /// </summary>
    public static Maybe<DateTimeOffset> UnansweredUntil(IReadOnlyList<string> lines) =>
        lines.Select((line, index) => (Line: line, Index: index)).LastOrDefault(item => IsRoundPrompt(item.Line)) is { Line: not null } round
        && !lines.Skip(round.Index + 1).Any(Enqueued.IsMatch)
        && !ClaudeTranscript.AnyEntry(lines.Skip(round.Index + 1))
            ? ResumeCompaction.LastCall(lines).Map(call => call.At + ResumeCompaction.CacheLifeOf(lines))
            : Maybe<DateTimeOffset>.None;

    static readonly System.Text.RegularExpressions.Regex Enqueued = new(@"""operation""\s*:\s*""enqueue""", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    static readonly System.Text.RegularExpressions.Regex UserEntry = new(@"""type""\s*:\s*""user""", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool IsRoundPrompt(string line) =>
        line.Contains(SessionBriefing.KeepWarmOpening, StringComparison.Ordinal) && UserEntry.IsMatch(line);

    internal static bool IsUserPrompt(string line) =>
        UserEntry.IsMatch(line) && !line.Contains("\"tool_result\"", StringComparison.Ordinal);

    // The break-even (see the header): what the rounds cost since it began waiting, plus the next, within one reload.
    static Result<KeepWarmPlan> Worth(KeepWarmCandidate candidate, UsageCall last, Maybe<long> measured, double spentSince)
    {
        var round = Points(RoundTokens(measured));
        var reload = Points(last.Prompt);
        return spentSince + round <= reload
            ? new KeepWarmPlan(candidate, last.Prompt, last.At + RoundAfter, round, reload, spentSince, Later: measured.HasValue)
            : Result.Failure<KeepWarmPlan>($"not worth it: its rounds cost {spentSince:0.00} points so far, one more ({round:0.00}) passes a reload ({reload:0.00})");
    }

    /// <summary>What the session's next round is expected to write: FirstRound before any, else the last measured.</summary>
    public static long RoundTokens(Maybe<long> measured) => measured.GetValueOrDefault(FirstRound);

    /// <summary>
    /// Whether a round estimated at <paramref name="round"/> points may go now: no window refuses, the five-hour window
    /// is under StopAt (or under Full for a <paramref name="later"/> round, one of a session that has had a round before),
    /// and the window's keep-warm spend plus this round stays within Budget.
    /// </summary>
    public static Result MayCall(UsageReading? reading, double spent, double round, DateTimeOffset now, bool later = false) =>
        reading?.FiveHour is { } five && !five.ResetBy(now) && !five.Allows ? Result.Failure("the five-hour window is limited")
        : reading?.SevenDay is { } week && !week.ResetBy(now) && !week.Allows ? Result.Failure("the weekly window is limited")
        : reading?.FiveHour is { } full && !full.ResetBy(now) && full.Percent >= Full ? Result.Failure($"the five-hour window is at {full.Percent}%")
        // Past StopAt a first round waits and a later one goes (see the header): the message says so, since the same
        // window lets another session's later round through.
        : reading?.FiveHour is { } used && !used.ResetBy(now) && used.Percent >= StopAt && !later
            ? Result.Failure($"the five-hour window is at {used.Percent}%, where only a session's later rounds go")
        : spent + round > Budget ? Result.Failure($"the keep-warm budget of {Budget:0} points this window is spent ({spent:0.00})")
        : Result.Success();

    /// <summary>The due rounds in the order they go: the biggest reload first (see the header).</summary>
    public static IReadOnlyList<KeepWarmPlan> ByReload(IEnumerable<KeepWarmPlan> due) =>
        due.OrderByDescending(plan => plan.ReloadPoints).ToList();

    /// <summary>
    /// Where the current five-hour window began: five hours before the reading's reset while that is ahead, else five
    /// hours ago (no reading, or one from a window that has reset since). The budget counts rounds since then.
    /// </summary>
    public static DateTimeOffset WindowStart(UsageReading? reading, DateTimeOffset now) =>
        reading?.FiveHour is { } five && !five.ResetBy(now) ? five.ResetsAt - FiveHours : now - FiveHours;

    /// <summary>The points the rounds at or after <paramref name="since"/> wrote.</summary>
    public static double Spent(IEnumerable<KeepWarmRound> rounds, DateTimeOffset since) =>
        rounds.Where(r => r.At >= since).Sum(r => r.Points);

    /// <summary>
    /// The points one task's rounds wrote since it began waiting: the per-session limit of Judge. Counted by task, not by
    /// session id, since a round's resume can bring the conversation up under a new id (a copy) that the task follows.
    /// </summary>
    public static double SpentOn(IEnumerable<KeepWarmRound> rounds, KeepWarmCandidate candidate) =>
        Spent(rounds.Where(r => r.TaskId == candidate.TaskId), candidate.Since);

    /// <summary>Whether a round's reply missed the cache: it read less than half of its prompt (see the header).</summary>
    public static bool Missed(UsageCall reply) => reply.Read * 2 < reply.Prompt;

    // WHY A REPLY IS LOOKED FOR MORE THAN ONCE (task 6020125a). Claude Code runs a turn's Stop hook BEFORE it writes the
    // turn's last assistant line to the transcript: measured 2026-12-06 on two waiter rounds, the Stop hook reached
    // Deskbar at 00:10:53.222 and 00:18:37.815, Deskbar read the transcript 2 ms later, and the reply's line landed in
    // the file 145 ms and 190 ms after the hook (its own timestamp 2.4 s older still: the line is buffered, not written,
    // when the API answers). So one read at the hook found no reply on every waiter round (932 in the trace, never a
    // hit), the round was never measured, and the miss check (Missed) never saw one. Reading again a few times over a
    // short window finds it; a reply still absent after ReplyLineWithin is really not there (a turn that errored).

    /// <summary>How long after a round's Stop hook its reply's line may take to reach the transcript (see above).</summary>
    public static readonly TimeSpan ReplyLineWithin = TimeSpan.FromSeconds(3);

    /// <summary>How often the transcript is read again for the reply's line within <see cref="ReplyLineWithin"/>.</summary>
    public static readonly TimeSpan ReplyLineEvery = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// A round's reply: <paramref name="read"/> (the transcript's first call after the round went) at once, then every
    /// <see cref="ReplyLineEvery"/> until it finds one or <see cref="ReplyLineWithin"/> has passed. One value, then
    /// done: the call, or None when every read came back empty. A read that throws (the file locked, or gone) counts
    /// as not found yet, so one bad read does not end the look. Reads run on <paramref name="scheduler"/>.
    /// </summary>
    public static IObservable<Maybe<UsageCall>> ReplyOf(Func<Maybe<UsageCall>> read, IScheduler scheduler) =>
        Observable.Timer(TimeSpan.Zero, ReplyLineEvery, scheduler)
            .Take((int)(ReplyLineWithin.Ticks / ReplyLineEvery.Ticks) + 1)
            .Select(_ => Result.Try(read).GetValueOrDefault(Maybe<UsageCall>.None))
            .Where(found => found.HasValue)
            // Nothing found by the last read: the one None, only once the timer has run out (Concat waits for it).
            .Concat(Observable.Return(Maybe<UsageCall>.None, ImmediateScheduler.Instance))
            .Take(1);
}

/// <summary>
/// How a round reaches its session (KeepWarm.RoadOf): resumed for it (it does not run), through its live waiter's inbox,
/// or restarted for it (it runs idle with no live waiter: stopped, then resumed as on the Resume road).
/// </summary>
public enum KeepWarmRoad { Resume, Inbox, Restart }

/// <summary>
/// A session that may be kept warm: its task, its latest session, and since when it waits (the ask's moment when
/// <paramref name="Asked"/>, else when Deskbar first held work for it).
/// </summary>
public sealed record KeepWarmCandidate(Guid TaskId, string Title, TaskSession Session, DateTimeOffset Since, bool Asked)
{
    /// <summary>The task whose seal the round carries when it is not this one's own (TaskItem.SealId).</summary>
    public Maybe<Guid> SealId { get; init; }

    /// <summary>The round's message to this candidate's session.</summary>
    public string Message => SessionBriefing.KeepWarm(TaskId, SealId);
}

/// <summary>
/// A session judged worth keeping warm: its context (the last call's whole prompt), when its next round is due, what one
/// round is estimated to cost and what a reload would cost, in meter points, what its rounds have cost so far, and
/// whether the session has had a round before (<paramref name="Later"/>: only such a round goes past StopAt).
/// </summary>
public sealed record KeepWarmPlan(KeepWarmCandidate Candidate, long Context, DateTimeOffset NextAt, double RoundPoints, double ReloadPoints, double SpentPoints,
    bool Later = false)
{
    public bool Due(DateTimeOffset now) => now >= NextAt;
}

/// <summary>
/// One keep-warm round Deskbar made: its task, the session it went to, when, and what it wrote in meter points (the
/// estimate when it was issued, the measurement once its reply was read).
/// </summary>
public sealed record KeepWarmRound(Guid TaskId, string SessionId, DateTimeOffset At, double Points);
