using System.Collections.Immutable;

namespace Deskbar.Core.Tasks;

// STALLED CLAUDE TASKS COME BACK TO PETRE. Spec: docs/superpowers/specs/2026-11-23-stalled-claude-tasks-design.md.
//
// WHY. Ruling 57 took Claude's tasks off the bar: the bar lists only tasks assigned to Petre, and a session's task is
// Claude's while it works. It came back only when the session ran `task ask` or `task done`, and sessions often stop
// without either. On 2026-11-23, 13 of the 14 open Claude tasks had a session sitting idle at the prompt, most with a
// status line that already said the next move was his ("PR #442 green, ready to merge"), and none was on the bar.
// Petre: "i want the tasks that haven't had any progress from claude and are still open to reappear for me to act upon".
//
// THE SIGNAL is Claude Code's own list of sessions (`claude agents --json`), which ClaudeSessions already reads every
// 15 seconds: every row, VS Code tabs included, says busy or idle. The caller passes two sets: every session listed
// BUSY, which keeps a task with Claude and restarts its clock, and the busy sessions listed long enough for busy to mean
// it (WORKING, see BusyGrace), which alone take a task back. Two sets because the grace guards only the take-back: right
// after a Deskbar restart every session is inside it, and a busy one must still not be handed back (final review,
// Important 1). A session missing from the list is simply not busy, so a task whose session has gone counts as quiet.
//
// THE RULE, per open task that is In progress and has sessions (Petre's own notes are never touched):
//   * working (any of its sessions is in the set): LastBusy becomes now.
//   * quiet since = the later of LastBusy and the task's UpdatedAt, so a status line or a comment counts as progress.
//     A task with no LastBusy (the first poll after Deskbar started) is measured from UpdatedAt alone, so a restart does
//     not hold back a task that has been quiet for an hour. A task seen busy is measured from then, so a session that
//     worked for an hour without touching its task is not handed back the moment it goes idle.
//   * Claude's, not working, quiet for After or longer, and not asked yet: its session is ASKED first (Nudge, below).
//   * asked, and nothing on the task has changed since (no status line, comment, ask or done; LastWord), no session
//     working on it, and Answer has passed since the ask: handed back (TaskBoard.HandBack).
//   * handed back, still Petre's, and working again: taken back (TaskBoard.TakeBack).
//   * handed back, still Petre's, and its latest session waiting its turn (turnHeld: the keeper itself will resume it,
//     or it waits for the reserve's carry-on): taken back too, UpdatedAt unchanged, to wait its turn (task 5c939199).
// Everything else is left alone, and a step that changes nothing returns the SAME board, so the caller saves nothing.
//
// ASK THE SESSION BEFORE HANDING BACK (task 8710ac09). Petre, 2026-11-26: "i think what it should do is notify the session
// and if the session is still not responding, then ask the task to wait on me ... otherwise, it's just a session that's
// waiting for something else, not me necessarily". A quiet task used to come to him after 15 minutes on the assumption
// that its session was waiting on HIM, when it was as often waiting on CI, a background job or another session. So a
// quiet task's session is asked first (TaskService.StalledNudges, delivered on a comment's roads by the app's
// CommentWaker, SessionBriefing.StalledNudge): ask the user if the next move is theirs, say what it waits on in the
// status line if it is something else, `task done` once its merged change is deployed (SessionBriefing's order). Any change to the task after the ask is
// the answer, and the 15-minute clock starts again from it. Only a session that says nothing within Answer is taken to be
// waiting on Petre. Waking up and stopping without a word is not an answer: busy after the ask holds the hand-back off
// while it lasts, and does not cancel it. A session that cannot be reached at all is handed back at once
// (TaskService.NudgeUndelivered).
//
// A WENT-QUIET TASK WHOSE SESSION WAITS ITS TURN IS CLAUDE'S AGAIN (task 5c939199, 2026-11-30). Every claude process was
// killed at 23:15 the night before; after two Deskbar restarts in the morning, 19 of the 24 tasks under "Went quiet" had
// no live session, and the keeper had every one of them queued to resume while the usage pace let one session run. Petre:
// "they probably went quiet because their sessions were killed", "deskbar can attach a session to a went quiet session
// when it's the turn of that session", "so that not all tasks have sessions attached". The keeper already resumes a
// handed-back task's session in its turn (SessionKeeper.Plan does not look at the assignee), and the rule above takes the
// task back once that session works. What was wrong is where the task waited meanwhile: with Petre, under Went quiet, as
// if he had to do something. So a handed-back task whose latest session waits its turn (turnHeld: the keeper's own
// queue or the resume it has in flight, the keeper's restart after a usage limit, or the reserve's carry-on) is taken
// back at once: it is Claude's, it waits in the Claude tab ("Waiting for a slot" while Deskbar's own "Waits to resume"
// line stands, else Idle), and the keeper resumes it in turn. Its UpdatedAt stays, so its place in the keeper's queue
// stays too, and no session is resumed sooner than before. turnHeld is narrower than limitHeld on purpose (review of
// the branch): a click's wake (Open Claude, Compact) is Petre opening the session, and the settle window after a restart
// covers sessions that come back by themselves or that the keeper never steps, so neither takes a task away from him.
// If it goes quiet again after its resume, it is asked as any task is.
//
// A WENT-QUIET TASK IS WOKEN IN TURN, NOT HANDED BACK UNASKED (Deskbar task bb52a87a, 2026-11-30). Petre: "will these tasks
// be visited at any point by deskbar or do i have to nudge them manually? ... if manually, i want them woken up
// automatically". Measured that day: 30 tasks sat under "Went quiet", every one with a merged pull request. The merge's
// wake to each session waited in CommentWaker for a slot under the usage pace, and 15 minutes after the merge this rule,
// at the cap under the pace, handed the task straight back without asking (the old handBackAtCap), knowing nothing of the
// wake that waited. Deskbar's restart for the next release then dropped every held wake, and nothing sent them again. So:
//   * A task with one of Deskbar's own messages waiting for a slot (waitsForSlot, from CommentWaker's held queue) is
//     waiting its turn, not quiet: its clock is held at now, an ask already standing has its Answer counted from now (so
//     from the moment it is delivered, not from when it was held), and it is neither asked again nor handed back. The
//     panel shows it under "Waiting for a slot".
//   * At the cap under the pace (askInTurn) a quiet task is ASKED as anywhere else, and the ask waits its turn for a slot
//     in CommentWaker like Deskbar's other messages, so the task stays Claude's. Its session answers once a slot frees,
//     and only one that then says nothing within Answer comes to Petre. A restart that drops the held ask costs nothing:
//     the quiet clock restarts from UpdatedAt, and the ask is made again.
//   * A task handed back WITHOUT an ask (TaskItem.HandBackAsked unset: every hand-back made before this change) gets the
//     one ask it never had: it is taken back to Claude, UpdatedAt kept as for a task waiting its turn, and asked in turn.
//     Unanswered, it is handed back again, this time marked, and stays with Petre. The mark is stored, so the one ask is
//     made once per hand-back and not again after every restart. A snoozed task, one Petre held (`task hold`), and one
//     whose session waits for a usage limit or its turn are left as they are.
// So every hand-back now follows an ask, and "Went quiet" means what it says: the session was asked and did not answer.
//
// A SESSION WAITING ON ITS OWN JOB IS QUIET, BUT GETS AN HOUR (Deskbar task 8a915875, 2026-12-07, option B of its ask).
// The busy set used to be every session `claude agents` listed busy. A session that ended its turn with a background job
// of its own still running (a CI watch, a build, a Monitor) stays listed busy, often WORKING, for as long as the job runs,
// and its Stop hook says the turn is over (ClaudeRunning's header, task 777a8519; the working mark, task c33113c5). Counted
// busy, its task's clock restarted on every poll and it never went quiet, even when the job had long finished and the
// session still sat there: measured that day, 9 of 19 sessions listed busy had ended their turn 1 to 14 minutes before.
// So the caller now passes those sessions apart (ownJob: listed busy, and the Stop hook came after the last prompt). Not
// those the list alone calls over (ClaudeAgent.TurnOver) with no Stop heard (review of the branch): a turn that ended
// without its Stop (a StopFailure) may have no waiter to read the ask, which would then sit unread for its Answer and
// hand the task back for nothing; those stay busy, as before. They do not count as busy here: they neither restart the clock nor hold a hand-back off nor take a
// handed-back task back to Claude. But their task is asked only after AfterOwnJob instead of After, because the job wakes
// the session by itself when it fires, and an ask every 15 minutes during a long watch would only interrupt it. A task
// whose session has nothing running keeps After. An ask wakes the session with a prompt, which makes it busy in the
// usual sense again (the prompt is later than its Stop), so the Answer window and the hand-back work as for any task.
//
// A TASK WAITING FOR A MERGE THE USER CANNOT MAKE IS QUIET ON PURPOSE (task 4d890f8c, 2026-12-08; MergePermissions). A
// contributor's pull request waits on the repository's owner. Its session rightly asks nothing, yet this rule had no
// exception for it: quiet for 15 minutes, the session was asked, and the ask's first option ("the next move is the
// user's (a pull request they merge ...)") pushed it to ask the user for a merge they cannot make. A status-line answer
// only restarted the clock, so it was asked again every 15 minutes, and a session that could not be reached had its task
// handed to the user as "Went quiet". So a Claude task in progress whose own pull request GitHub says is open, in a
// repository where GitHub gives the user no push access (othersMerge), is left alone like a followed one. Only known facts
// count: an unknown permission or state, or a merge, puts it back under the usual rule. A task already handed back before
// this stays with the user: no existing take-back fits it (the turn-held one would say its session waits its turn).
//
// A STATED WAIT IS ASKED ABOUT LESS OFTEN EACH TIME, AND A SNOOZED TASK NOT AT ALL (Deskbar task ac886ef1, 2026-12-12;
// reports #51, #54, #64, #66 and #75 in AppifySheets/Deskbar-reports). The ask tells a session that waits on something
// else to say "what and until when" in its status line, and the session did, yet the answer only restarted the flat
// 15-minute clock: a session waiting on a time hours or days away, or on a merge somebody else makes, was woken every 15
// minutes until then, each wake spending a turn and cache writes. One report's task was even snoozed for a week and was
// still asked, because the quiet set never looked at the snooze (only the one-ask rule for old hand-backs did).
//   * A snoozed task is quiet on purpose, like a followed one: neither asked nor handed back. The snooze's end stamps
//     UpdatedAt (TaskBoard.WakeDue), so its session gets a full After from then and is asked if still quiet (a snooze
//     whose end is already past counts as over even before the timer clears it), which is the wake a session waiting on
//     a time wants. The ask itself now says so: for a wait on a time more than an
//     hour away, snooze the task until then (SessionBriefing.StalledNudge).
//   * Each ask a session answers without working in between makes the next wait twice as long (Streaks, StalledStep.Streaks):
//     15 minutes, then 30, 50 (not 60, see below), 120 and at most MaxAfter. The streak goes on until the session does
//     real work (A STREAK ENDS ON WORK, below) or the task leaves Claude (handed back, waiting on the user, done); then it
//     starts again from 15 minutes. Busy still restarts the clock as before, so nothing that works is ever asked; the
//     back-off only stretches how long an idle, answered task may stay idle. In memory like the other clocks: a restart
//     starts every streak over, which costs one ask at 15 minutes.
//
// A STREAK ENDS ON WORK, NOT ON TIME (Deskbar task 8d3eeb72, report #210, 2026-12-29). A streak used to lapse once the next
// ask was more than ten minutes late, on the thought that only work makes an ask late. Two sessions showed otherwise:
//   * One on the server waited for a colleague's merge and was asked "for 15 minutes" at 09:30, 10:49, 12:07 and 13:26 UTC.
//     A live hosted session is never asked (Step's `followed`). Claude Code ends an idle background session after about an
//     hour, and that end stamps UpdatedAt (TaskBoard.SessionEnded), so the task came back under the rule 62 minutes after
//     each answer with its streak lapsed: ask one, 15 minutes later, every time.
//   * One on this PC got its two and four hour asks at exactly 130 and 250 minutes: the same end had restarted its clock, and
//     the moment the streak lapsed the plain 15 minutes were long over. The next ask then waited 30 minutes again.
// So a streak now ends only when a prompt gave the session work since the ask (the user's words, a comment, a merge's news),
// when it worked for WorkTurn without a break (by the list, or by its hooks for a finished turn, which a hosted session has
// too: TaskService.WorkSince), or when its task was snoozed (the snooze's end is the wake it chose, so it gets the plain
// After). An answer's own turn, a notice about a job, a prompt the session scheduled itself and the end of an idle process
// are none of these.
//
// NO ASK LANDS JUST AFTER THE PROMPT CACHE EXPIRES (Deskbar task 4cbb78e6, 2026-12-13). Claude Code keeps a session's
// conversation in the prompt cache for one hour. An ask that arrives inside the hour reads the cache; one that arrives
// after it writes the whole conversation again, and a live session cannot be compacted first. The own-job wait and the
// third back-off step were both exactly 60 minutes, measured from the quiet clock, which starts a few minutes either side
// of the session's last API call. The daily limit audit, 12-12 00:00 to 12-13 08:30, saw asks land 55 to 62 minutes
// after the last call: 6 of 16 of them found the cache cold and wrote about 1.06M tokens (about 10 points of the
// five-hour window), against 1 cold wake in 127 for asks under 55 minutes. So both now wait CacheWarm, 50 minutes,
// which leaves ten minutes for the clock's spread and the delivery. The 2 and 4 hour back-off steps stay: they are cold
// whenever they come, and asking at 50 minutes each time instead would undo the back-off they exist for.
//
// A SESSION WATCHING ITS OWN JOB SAYS SO ONCE (Deskbar task 94286255, report #177). A session that keeps watch over a main
// branch with a background command was asked four times in just over three hours on 2026-12-20 (15:10, 16:41, 17:31, 18:21
// UTC), always after the 50-minute own-job wait, and answered the same thing each time. Every ask woke it for nothing:
// Claude Code itself checks in on a silent background command (after 30 minutes, then at growing intervals), so a hung
// one is not left alone. So the caller now says which commands and Monitors of a session still run (jobs, read from its
// transcript by BackgroundWork), an ask remembers them (AskStreak.Jobs), and once the session has answered it, the task is
// left alone while ALL of them run (`watching` in Step). What keeps a task that waits on the user from hiding behind it:
//   * The first ask stays: a job left running (a dev server) says nothing about whose move is next.
//   * One of the jobs ending ends it, whatever else runs on: a CI watch that finished beside a dev server may leave a pull
//     request to merge, and the session may have stopped without saying so.
//   * Only the session's own status line after the ask is an answer (heard). A drag, a rename or a comment is not.
//   * New work ends it (workGiven): the user's words, a message of Deskbar's or another session's. Not the ask itself, a
//     Stop nudge, or Claude Code's notice about a job.
//   * A snooze ends it: the session chose a time, and the ask after the snooze is its wake.
// A turn too short for the 15-second list to show does not restart the clock (the one at 14:50 that day did not). Counting
// those by the Stop hook was tried and dropped in review: a Monitor firing every few minutes would put the first ask off
// for good.
//
// THIS IS A PURE FUNCTION: the clocks (LastBusy, Nudged, Heard) come in, "now" comes in, the next clocks go out.
// TaskService keeps them in memory between polls; nothing about them is written to disk, because UpdatedAt already stands
// in for the quiet clock after a restart, and a restart that forgets an ask only means the session is asked again.
public static class StalledTasks
{
    /// <summary>
    /// How the status line of a task handed back because NO session of it could be reached starts (Deskbar task a72cc5e5,
    /// TaskBoard.HandBack's `unreached`, TaskService.NudgeUndelivered). Before this such a task kept its old line, such as
    /// "Waiting for merge of Deskbar #1150 (CI running)" two days after the merge, so on the bar it read as work under way,
    /// and the only trace of "it came to you" was a line deep in the thread. The old line follows after "Last: ", so where
    /// the work stood is not lost. ManagerWakes reads the prefix too: a comment cannot wake such a task, so the manager
    /// names it to the user instead of commenting.
    /// </summary>
    public const string UnreachedPrefix = "No Claude session of this task can be reached: Start Claude on it to go on.";

    /// <summary>The status line a task handed back unreached gets: the prefix, then the old line after "Last: " when there was one.</summary>
    public static string UnreachedLine(string statusLine) =>
        statusLine.StartsWith(UnreachedPrefix, StringComparison.Ordinal) ? statusLine
        : string.IsNullOrWhiteSpace(statusLine) ? UnreachedPrefix
        : $"{UnreachedPrefix} Last: {statusLine.Trim()}";

    /// <summary>Whether a task's status line says no session of it could be reached (<see cref="UnreachedLine"/>).</summary>
    public static bool SaysUnreached(string statusLine) => statusLine.StartsWith(UnreachedPrefix, StringComparison.Ordinal);

    /// <summary>
    /// The old line back, once a session works on the task again (TaskBoard.TakeBack): what followed "Last: ", or empty.
    /// A line that does not say unreached is returned as it is.
    /// </summary>
    public static string WithoutUnreached(string statusLine) =>
        !SaysUnreached(statusLine) ? statusLine
        : statusLine[UnreachedPrefix.Length..].TrimStart() is var rest && rest.StartsWith("Last: ", StringComparison.Ordinal) ? rest["Last: ".Length..]
        : "";

    /// <summary>How long a Claude task may sit with no session working on it before it is handed back to Petre.</summary>
    public static readonly TimeSpan After = TimeSpan.FromMinutes(15);

    /// <summary>
    /// The longest quiet wait that still finds the session's prompt cache warm when the ask arrives (Deskbar task
    /// 4cbb78e6, the header): the cache lasts an hour from the last call, and ten minutes are left for the quiet clock
    /// starting a little before that call and for the ask's delivery.
    /// </summary>
    public static readonly TimeSpan CacheWarm = TimeSpan.FromMinutes(50);

    /// <summary>
    /// How long a Claude task may sit quiet before its session is asked when that session ended its turn and only waits on
    /// a background job of its own (ownJob; see the header, Deskbar task 8a915875): the job wakes it when it fires. It was
    /// an hour, which put the ask just past the prompt cache's hour (Deskbar task 4cbb78e6), so it is CacheWarm.
    /// </summary>
    public static readonly TimeSpan AfterOwnJob = CacheWarm;

    /// <summary>
    /// The longest a Claude task may sit quiet before its session is asked again, however many asks in a row it answered
    /// (Deskbar task ac886ef1, the header): the doubling stops here, so a task waiting days is asked every four hours,
    /// not every 15 minutes. A wait on a time further off is the snooze's job.
    /// </summary>
    public static readonly TimeSpan MaxAfter = TimeSpan.FromHours(4);

    /// <summary>
    /// How long a session must be busy without a break after an ask for it to count as real work, which starts the streak
    /// over (Deskbar task 8d3eeb72, the header). Longer than an answer's turn or a notice about a job takes.
    /// </summary>
    public static readonly TimeSpan WorkTurn = TimeSpan.FromMinutes(10);

    /// <summary>
    /// How long a task may stay quiet before its next ask after <paramref name="asked"/> asks in a row answered (Deskbar
    /// task ac886ef1): After doubled once per answered ask, at most MaxAfter. Zero asks is the plain After. A step that
    /// would land past CacheWarm but within the cache's hour (the 60-minute step) waits CacheWarm instead, so the ask still
    /// finds the cache warm (Deskbar task 4cbb78e6): 15, 30, 50, 120, then 240 minutes.
    /// </summary>
    public static TimeSpan Backoff(int asked) =>
        TimeSpan.FromTicks(Math.Min(MaxAfter.Ticks, After.Ticks << Math.Min(asked, 8))) is var doubled
            && doubled > CacheWarm && doubled <= CacheTtl
            ? CacheWarm
            : doubled;

    // Claude Code's prompt cache lifetime: an ask arriving within it reads the conversation from the cache (Deskbar task
    // 4cbb78e6). Only Backoff uses it, to tell the step that would land just past the cache from those cold by design.
    static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

    // The task's latest session that is still its own: not an entry its session left for another task (TaskSession.Moved,
    // Deskbar task 7aeaa377), whose limit hold or turn belongs to that other task. Null when there is none.
    static TaskSession? OwnLatest(TaskItem task) => task.Sessions.Where(s => !s.Moved).MaxBy(s => s.Joined);

    /// <summary>
    /// How long a session must have been listed before its busy counts: a session just resumed reports busy for up to
    /// 30 seconds while idle (measured, ClaudeAgents), and that must not take a task back.
    /// </summary>
    public static readonly TimeSpan BusyGrace = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a session has to answer Deskbar's ask (see the header) before its quiet task is handed back to Petre. A
    /// woken session is busy within seconds and answers in one short turn; five minutes leaves room for a resume.
    /// </summary>
    public static readonly TimeSpan Answer = TimeSpan.FromMinutes(5);

    /// <param name="busy">Every session the list shows busy now. Keeps a task with Claude and restarts its clock.</param>
    /// <param name="working">The busy sessions listed for at least <see cref="BusyGrace"/>. Only these take a task back.</param>
    /// <param name="nudged">When each quiet task's session was asked (the previous step's <see cref="StalledStep.Nudged"/>).</param>
    /// <param name="heard">
    /// When a session last set each task's status line, even to the line it already had (TaskService.SetStatusLine): the
    /// same line again changes nothing on the board, yet it is a session answering the ask with "still waiting on CI".
    /// </param>
    /// <param name="following">
    /// The tasks whose merge Deskbar's repository watch is following (RepoWatchState.Following, Deskbar task c8e6967d,
    /// spec docs/superpowers/specs/2026-11-27-repo-watcher-design.md). Such a task is quiet ON PURPOSE: its session was told
    /// not to wait on the merge commit's runs in a loop, and Deskbar nudges it when they finish. Asking it whether it waits
    /// on Petre, or handing it back after the ask, would be noise; it is excluded from both. Only in memory: after a restart
    /// the follow is gone and so is this exception, and the ask reaches the session within 15 minutes.
    /// </param>
    /// <param name="limitHeld">
    /// The sessions stopped on a usage limit whose reset (plus SessionKeeper.LimitMargin) is still ahead (ClaudeSessions,
    /// A4 of the limit-resume fix). A task whose LATEST session is one of them is waiting for the limit, which its status
    /// line already says (ClaudeSessions.NoteLimits): it is neither asked nor handed back, an ask already standing for it
    /// is dropped, and its quiet clock is held at now, so it gets a fresh StalledTasks.After once the limit lifts and the
    /// keeper has woken it. Measured on 2026-11-28: the ask went to limit-stopped sessions every 15 minutes all through
    /// the limit, each refused resume wrote two lines on the task, and those lines restarted the clock for the next ask.
    /// </param>
    /// <param name="turnHeld">
    /// The sessions whose resume the keeper itself will make in turn, or that wait for the reserve's carry-on (task
    /// 5c939199, ClaudeSessions.KeeperOwedSessions with turnOnly). A handed-back task whose latest session is one of them
    /// goes back to Claude to wait its turn (StalledStep.WaitsItsTurn). Held like limitHeld too.
    /// </param>
    /// <param name="holdAsks">
    /// The cap on running task sessions is reached (ClaudeSessions.AtCap; C3 of the limit-resume fix). Unless askInTurn
    /// says otherwise, no ask is sent and no task is handed back this poll: an ask now could only wait in a dead session's
    /// inbox, nobody would answer it, and the task would come to the user five minutes later for no reason of its own.
    /// Asks already standing keep standing, and the next poll under the cap decides as usual.
    /// </param>
    /// <param name="askInTurn">
    /// The usage pace, not the plain setting, holds the slots (UsagePace, step 3 of
    /// docs/superpowers/specs/2026-11-29-usage-pacing-design.md, section 4), which can last hours. Then, with holdAsks, a
    /// task quiet for After is still asked: the ask waits its turn for a slot in CommentWaker (waitsForSlot reports it
    /// back), and an ask already standing is handed back after its Answer as usual. It used to hand the task straight back
    /// unasked (handBackAtCap), which put 30 tasks under "Went quiet" on 2026-11-30 (Deskbar task bb52a87a, the header).
    /// </param>
    /// <param name="waitsForSlot">
    /// The tasks with one of Deskbar's own messages waiting in CommentWaker for a slot under the pace (a merge's wake, this
    /// rule's own ask, the manager's comment; Deskbar task bb52a87a): waiting their turn, so their clock is held at now and
    /// an ask standing for them counts its Answer from now. Not those Petre held by hand: their messages wait for him.
    /// </param>
    /// <param name="ownJob">
    /// The sessions listed busy whose turn is over by their Stop hook, which came after their last prompt
    /// (ClaudeRunning.TurnEndedByHook). They only wait on a background job of their own (see
    /// the header, Deskbar task 8a915875), so they are taken out of <paramref name="busy"/> and <paramref name="working"/>
    /// here, and their task is asked after <see cref="AfterOwnJob"/>. Left out, none is, and the sets count as given.
    /// </param>
    /// <param name="othersMerge">
    /// The tasks waiting for a merge the user cannot make (task 4d890f8c, MergePermissions.Awaits, worked out by
    /// TaskService.Stalled from what the watches know): one of their own pull requests is known open in a repository where
    /// GitHub gives the user no push access. Quiet on purpose, as a followed task is: nothing is the user's to do, and the
    /// merge wakes the session (RepoWatch). Neither asked nor handed back while that holds. Once the pull request merges or
    /// closes, or nothing is known, the task drops out of the set and the usual rule applies. Left out, none is.
    /// </param>
    /// <param name="streaks">
    /// Each Claude task's run of asks answered back to back (the previous step's <see cref="StalledStep.Streaks"/>; Deskbar
    /// task ac886ef1, the header): the task's next ask waits <see cref="Backoff"/> of its count instead of After. Left
    /// out, none is, and every task is asked after After as before.
    /// </param>
    /// <param name="jobs">
    /// For each session of <paramref name="ownJob"/>, the ids of its own commands and Monitors still running (BackgroundWork,
    /// Deskbar task 94286255, the header). Left out, or a session missing from it: not known, and its task is asked as usual.
    /// </param>
    /// <param name="workGiven">When each session was last given work (TaskService.WorkSince), or finished a long turn: later than an ask, that ask's answer no longer holds.</param>
    public static StalledStep Step(TaskBoard board, IReadOnlySet<string> busy, IReadOnlySet<string> working,
        ImmutableDictionary<Guid, DateTimeOffset> lastBusy, DateTimeOffset now,
        ImmutableDictionary<Guid, DateTimeOffset>? nudged = null, IReadOnlyDictionary<Guid, DateTimeOffset>? heard = null,
        IReadOnlySet<Guid>? following = null, IReadOnlySet<string>? limitHeld = null, bool holdAsks = false, bool askInTurn = false,
        IReadOnlySet<string>? turnHeld = null, IReadOnlySet<Guid>? waitsForSlot = null, IReadOnlySet<string>? ownJob = null,
        IReadOnlySet<Guid>? othersMerge = null, ImmutableDictionary<Guid, AskStreak>? streaks = null,
        IReadOnlyDictionary<string, IReadOnlySet<string>>? jobs = null,
        IReadOnlyDictionary<string, DateTimeOffset>? workGiven = null)
    {
        // Deskbar task 8a915875: a session waiting only on its own job is not busy for this rule (see the header and ownJob).
        // From here on `inTurn` and `inTurnWorking` stand where the raw sets stood.
        var own = ownJob ?? new HashSet<string>();
        var inTurn = busy.Where(id => !own.Contains(id)).ToHashSet();
        var inTurnWorking = working.Where(id => !own.Contains(id)).ToHashSet();
        // Deskbar task bb52a87a: a task whose wake waits for a slot is waiting its turn (see the header and waitsForSlot).
        var slotted = waitsForSlot ?? new HashSet<Guid>();
        var turn = turnHeld ?? new HashSet<string>();
        // A session waiting its turn (turnHeld, task 5c939199) is held too: the app's limitHeld always holds it already, and
        // a caller passing turnHeld alone must not see the task it takes back asked in the next poll.
        var held = (limitHeld ?? new HashSet<string>()).Union(turn).ToHashSet();
        // Quiet on purpose, so neither asked nor handed back: a task whose merge the repository watch follows, and one whose
        // deploy Deskbar checks itself with a live recipe (Deskbar task 30a1e404, DeployRecipe.cs): its session handed the
        // check over and stopped, and asking it whether it waits on the user would wake it for nothing. Read from the
        // board, so a recipe that matches or is dropped puts the task back under the usual rule at once.
        // A parent whose Done was refused for an unfinished subtask (Deskbar task a23a93e4, SubtaskWait.Waits) is quiet on
        // purpose as well: it waits for its subtasks, which its status line says, and the last one to finish wakes it. So is
        // a parent with a subtask in flight, refused Done or not (task 9169f018, report #79: asked every 15 minutes, it only
        // rewrote the same "waiting on the subtask" line).
        // So is one waiting for a merge the user cannot make (task 4d890f8c, othersMerge).
        var followed = (following ?? new HashSet<Guid>())
            .Union(board.Tasks.Where(t => t.IsOpen && t.HasLiveRecipe).Select(t => t.Id))
            .Union(board.Tasks.Where(t => SubtaskWait.Waits(board, t)).Select(t => t.Id))
            // An evergreen task (Deskbar task 8e5b3ab2, TaskItem.Evergreen): it is never done, so resting In progress with a
            // quiet session between the user's messages is its normal state, not a stall.
            .Union(board.Tasks.Where(t => t.IsOpen && t.Evergreen).Select(t => t.Id))
            .Union(othersMerge ?? new HashSet<Guid>())
            // A task whose session runs on the paired server (TaskSession.Hosted, remote sessions step 3) too: this PC
            // never sees that session busy, so it would always look quiet. Step 4 carries its hooks here.
            .Union(board.Tasks.Where(t => OwnLatest(t) is { Hosted: true, IsLive: true }).Select(t => t.Id))
            // A snoozed task (Deskbar task ac886ef1, report #75): its session or the user put it off until a time, and the
            // snooze's end wakes it (the header). A snooze already past its end counts as over, timer or not.
            .Union(board.Tasks.Where(t => t.SnoozedUntil.HasValue && t.SnoozedUntil.Value > now).Select(t => t.Id))
            // A Done task the user's message reopened, before its session has picked it up (TaskItem.ReopenedByReply,
            // Deskbar task f1168835): nothing has begun that could go quiet. Its session may be on an offline server or
            // held for the usage limits, and an ask there would only hand the task straight back. For TaskItem.PickUpFor
            // at most: a task nothing picks up in that time is asked and handed back like any other, so it is seen again.
            .Union(board.Tasks.Where(t => t.AwaitsPickUpAt(now)).Select(t => t.Id))
            .ToHashSet();
        var said = heard ?? ImmutableDictionary<Guid, DateTimeOffset>.Empty;
        // Not a helper (Deskbar task 2cac9192, TaskItem.IsHelper): its starter answers for it, so it is never asked or
        // handed back. A probe sits idle on purpose, and the ask would wake it (the idle probes on 2026-12-12).
        var watched = board.Tasks.Where(t => t is { IsOpen: true, Status: TaskStatus.InProgress, IsClaudes: true, IsHelper: false }).ToArray();
        // The tasks waiting for the usage limit (see limitHeld): their latest session is held by it.
        var waitingForLimit = watched
            .Where(t => OwnLatest(t) is { } latest && held.Contains(latest.Id))
            .Select(t => t.Id).ToHashSet();
        var asked = (nudged ?? ImmutableDictionary<Guid, DateTimeOffset>.Empty).RemoveRange(waitingForLimit);
        // The last time anything was heard about the task: a change on the board, or its status line set again unchanged.
        // A SNOOZE THAT HAS ENDED COUNTS AS A WORD AT ITS END (Deskbar task 8514ef26, report #120). The snooze's end is
        // meant to give the session a full After from then (the header), and TaskBoard.WakeDue stamps UpdatedAt for that,
        // but WakeDue runs on its own 30-second sweep: a poll that came first saw the snooze already over (it no longer
        // counts as followed above) with UpdatedAt still from before it, so the task looked quiet for the whole snooze and
        // was asked at once. Measured on 2026-12-15: task 9a61011a, snoozed 3h twice, was asked at 13:21:56 and 16:22:26,
        // each within a minute of its snooze's end. The end itself now counts, whichever of the two runs first.
        DateTimeOffset LastWord(TaskItem t) =>
            new[]
            {
                t.UpdatedAt,
                said.TryGetValue(t.Id, out var at) ? at : DateTimeOffset.MinValue,
                t.SnoozedUntil.HasValue && t.SnoozedUntil.Value <= now ? t.SnoozedUntil.Value : DateTimeOffset.MinValue,
            }.Max();

        // Deskbar task 8a915875: the tasks a live session of which ended its turn and waits on a job of its own (ownJob). Not
        // worked (below), so their clock runs, but they are asked only after AfterOwnJob (see the header).
        var onOwnJob = watched.Where(t => t.Sessions.Any(s => s.IsLive && own.Contains(s.Id))).Select(t => t.Id).ToHashSet();
        // Deskbar task ac886ef1: a task whose session answered the asks before it back to back waits longer each time
        // (Backoff), and the longer of that and the own-job wait wins. A streak that real work ended is dropped here (Deskbar
        // task 8d3eeb72, A STREAK ENDS ON WORK in the header), and with it what the session said about its own jobs.
        bool GivenWork(TaskItem t, AskStreak run) =>
            t.Sessions.Any(s => !s.Moved && workGiven is not null && workGiven.TryGetValue(s.Id, out var given) && given > run.At);
        // Since when the task's session has been busy without a break, as each poll sees it; null once it rests.
        DateTimeOffset? BusySince(TaskItem t, AskStreak run) =>
            t.Sessions.Any(s => s.IsLive && inTurn.Contains(s.Id)) ? run.BusySince ?? now : null;
        var runs = watched
            .Where(t => t.Assignee.IsClaude && !t.SnoozedUntil.HasValue && streaks is not null && streaks.ContainsKey(t.Id))
            .Select(t => (Task: t, Run: streaks![t.Id] with { BusySince = BusySince(t, streaks[t.Id]) }))
            .Where(x => !GivenWork(x.Task, x.Run) && !(x.Run.BusySince is { } since && now - since >= WorkTurn))
            .ToImmutableDictionary(x => x.Task.Id, x => x.Run);
        // Deskbar task 94286255 (the header): the tasks whose session answered an ask with its status line while jobs of its
        // own ran, all of them still running, and that got no new work since (its run is gone from `runs` then). Counted as worked below, so the clock is held:
        // when a job ends, or one read of the transcript fails, the task gets a full wait before the next ask.
        IReadOnlySet<string> Running(TaskItem t) => t.Sessions
            .Where(s => s.IsLive && own.Contains(s.Id))
            .SelectMany(s => jobs is not null && jobs.TryGetValue(s.Id, out var found) ? found : new HashSet<string>())
            .ToHashSet(StringComparer.Ordinal);
        var watching = watched
            .Where(t => runs.TryGetValue(t.Id, out var run) && run.Jobs is { } then && said.TryGetValue(t.Id, out var answered) && answered > run.At
                && then.IsSubsetOf(Running(t)))
            .Select(t => t.Id).ToHashSet();
        // Only LIVE entries count: a session that moved to another task (Join, Create) leaves an ended entry with the same
        // id on the old one, and its work there is not work on the old task (final review, Important 2). A task waiting for
        // the limit counts as worked for the clock: nothing is late while the limit holds. So does one whose wake waits for a
        // slot (Deskbar task bb52a87a): nothing is late while it waits its turn, and once the wake goes, the session has a
        // full After from then.
        var worked = watched.Where(t => t.Sessions.Any(s => s.IsLive && inTurn.Contains(s.Id)) || waitingForLimit.Contains(t.Id) || slotted.Contains(t.Id) || watching.Contains(t.Id))
            .Select(t => t.Id).ToHashSet();
        var settled = watched.Where(t => t.Sessions.Any(s => s.IsLive && inTurnWorking.Contains(s.Id))).Select(t => t.Id).ToHashSet();
        TimeSpan Streaked(Guid id) => runs.TryGetValue(id, out var run) ? Backoff(run.Count) : After;
        TimeSpan QuietFor(TaskItem t) =>
            new[] { onOwnJob.Contains(t.Id) ? AfterOwnJob : After, Streaked(t.Id) }.Max();
        // The clock after this poll: now for a task being worked on, what it had for the rest, and nothing for a task no
        // longer watched (closed, done, waiting on Petre or gone).
        var clock = watched
            .Select(t => worked.Contains(t.Id) ? KeyValuePair.Create(t.Id, now)
                : lastBusy.TryGetValue(t.Id, out var at) ? KeyValuePair.Create(t.Id, at)
                : (KeyValuePair<Guid, DateTimeOffset>?)null)
            .OfType<KeyValuePair<Guid, DateTimeOffset>>()
            .ToImmutableDictionary();

        DateTimeOffset QuietSince(TaskItem t) =>
            clock.TryGetValue(t.Id, out var at) && at > LastWord(t) ? at : LastWord(t);

        var claudes = watched.Where(t => t.Assignee.IsClaude).ToArray();
        // An ask still waiting for its answer: the task is still Claude's, and nothing was heard about it since the ask.
        // Busy alone does not answer it (see the header), so the session's own turn after the ask keeps it standing.
        // An ask that still waits for a slot (slotted) is dated now, so its Answer runs from its delivery (Deskbar task
        // bb52a87a). Only after the answered ones are told apart: a session's word while the ask waited still answers it.
        var standing = claudes
            .Where(t => asked.TryGetValue(t.Id, out var at) && LastWord(t) <= at)
            .ToImmutableDictionary(t => t.Id, t => slotted.Contains(t.Id) ? now : asked[t.Id]);

        // Whether a session can be asked this poll: under the cap, or at it under the pace, where the ask waits its turn
        // for a slot (askInTurn, Deskbar task bb52a87a). At the cap with pacing off, asks and hand-backs wait as before.
        var canAsk = !holdAsks || askInTurn;
        var quiet = claudes
            .Where(t => !standing.ContainsKey(t.Id) && !worked.Contains(t.Id) && !followed.Contains(t.Id) && now - QuietSince(t) >= QuietFor(t))
            .Select(t => t.Id).ToArray();
        var handBack = claudes
            .Where(t => canAsk && standing.TryGetValue(t.Id, out var at) && !worked.Contains(t.Id) && !followed.Contains(t.Id) && now - at >= Answer)
            .Select(t => t.Id)
            .ToArray();
        var takeBack = watched
            .Where(t => t.HandedBack.HasValue && t.Assignee.IsMe && settled.Contains(t.Id))
            .Select(t => t.Id).ToArray();
        // A HANDED-BACK TASK WHOSE SESSION WAITS ITS TURN GOES BACK TO CLAUDE (task 5c939199, see the header). Its latest
        // session is in turnHeld (the keeper itself has its resume queued or in flight, or will restart it once a usage
        // limit is behind it, or it waits for the reserve's carry-on), so it is not waiting on Petre: it is Claude's work
        // that the keeper resumes when its turn comes, and it shows in the Claude tab instead of under "Went quiet". Not one
        // taken back above already (working again).
        var waitsItsTurn = watched
            .Where(t => t.HandedBack.HasValue && t.Assignee.IsMe
                && OwnLatest(t) is { } latest && turn.Contains(latest.Id) && !settled.Contains(t.Id))
            .Select(t => t.Id).ToArray();
        // A WENT-QUIET TASK NEVER ASKED GETS ITS ONE ASK (Deskbar task bb52a87a, see the header). Handed back without the
        // mark that an ask came first (TaskItem.HandBackAsked), so its session was never asked: it goes back to Claude to be
        // asked in turn, UpdatedAt kept as for a task waiting its turn. Not one a rule above moves already (working again,
        // its session waiting its turn), nor one whose session is busy at all (inside BusyGrace right after a restart, it
        // goes back by the working rule once the grace is over; a session only waiting on its own job, ownJob, is not busy
        // here, and gets the one ask at once), waiting for a usage limit, snoozed, held by Petre
        // (`task hold`), or quiet on purpose (followed). Only when an ask can be made this poll.
        var unasked = canAsk
            ? watched
                .Where(t => t.HandedBack.HasValue && t.Assignee.IsMe && !t.HandBackAsked && !t.IsSnoozed && !ReserveStop.IsHeld(t.StatusLine)
                    && !t.Sessions.Any(s => s.IsLive && inTurn.Contains(s.Id)) && !waitingForLimit.Contains(t.Id) && !followed.Contains(t.Id))
                .Select(t => t.Id).ToArray()
            : [];
        // Asked now: the quiet tasks, and those never asked, except one whose wake already waits for a slot: that wake
        // reaches its session in turn, and the usual rule asks once it is quiet again after it.
        var nudge = canAsk ? quiet.Concat(unasked.Where(id => !slotted.Contains(id))).ToArray() : [];
        // The asks after this poll: those still waiting, less the tasks handed back now, plus the asks made now.
        var nextNudged = standing.RemoveRange(handBack).SetItems(nudge.Select(id => KeyValuePair.Create(id, now)));
        // The streaks after this poll (Deskbar task ac886ef1): an ask made now goes on the task's streak or starts a new one;
        // a task handed back now, or one `runs` dropped above (worked on, snoozed, no longer Claude's), starts over next time.
        var nextStreaks = runs
            .RemoveRange(handBack)
            .SetItems(nudge.Select(id => KeyValuePair.Create(id,
            new AskStreak(now, runs.TryGetValue(id, out var run) ? run.Count + 1 : 1)
            {
                // What the session had running when asked (Deskbar task 94286255): its answer holds while all of these run.
                Jobs = Running(board.Tasks.Single(t => t.Id == id)) is { Count: > 0 } running ? running : null,
                Waited = quiet.Contains(id) ? QuietFor(board.Tasks.Single(t => t.Id == id)) : After,
            })));

        // A task waiting its turn keeps its UpdatedAt (TakeBack's touch: false): the keeper's queue is ordered by it
        // (SessionKeeper.QueueOrder), and a take-back must not move its resume ahead of the others (review of the branch).
        // A task taken back for its one ask keeps it too, for the same queue, and so that only a word from its session
        // after the ask answers it.
        var next = waitsItsTurn.Concat(unasked).Aggregate(
            takeBack.Aggregate(handBack.Aggregate(board, (b, id) => b.HandBack(id, now)), (b, id) => b.TakeBack(id, now)),
            (b, id) => b.TakeBack(id, now, touch: false));
        return new StalledStep(next, clock, handBack, takeBack, nudge, nextNudged) { WaitsItsTurn = waitsItsTurn, Unasked = unasked, OnOwnJob = quiet.Where(onOwnJob.Contains).ToArray(), Streaks = nextStreaks };
    }
}

/// <summary>
/// What one poll did: the board (the same reference when nothing changed), the clock to pass to the next poll, the
/// tasks handed back to Petre and taken back by Claude, for the trace, the tasks whose sessions are to be asked now, and
/// every ask still waiting for its answer, to pass to the next poll.
/// </summary>
public sealed record StalledStep(TaskBoard Board, ImmutableDictionary<Guid, DateTimeOffset> LastBusy,
    IReadOnlyList<Guid> HandedBack, IReadOnlyList<Guid> TakenBack, IReadOnlyList<Guid> Nudge,
    ImmutableDictionary<Guid, DateTimeOffset> Nudged)
{
    /// <summary>
    /// The handed-back tasks given back to Claude because their session waits its turn (task 5c939199): the keeper owes it
    /// a resume, or it waits for the usage limit or the reserve. Apart from <see cref="TakenBack"/> for the trace only.
    /// </summary>
    public IReadOnlyList<Guid> WaitsItsTurn { get; init; } = [];

    /// <summary>
    /// The went-quiet tasks given back to Claude for the one ask their session never had (Deskbar task bb52a87a): handed
    /// back before every hand-back followed an ask. Apart from <see cref="TakenBack"/> for the trace; each is in
    /// <see cref="Nudge"/> too, unless a wake of Deskbar's for it already waits for a slot.
    /// </summary>
    public IReadOnlyList<Guid> Unasked { get; init; } = [];

    /// <summary>
    /// The tasks of <see cref="Nudge"/> asked after <see cref="StalledTasks.AfterOwnJob"/> because a session of theirs
    /// ended its turn and waits on a job of its own (Deskbar task 8a915875), for the trace.
    /// </summary>
    public IReadOnlyList<Guid> OnOwnJob { get; init; } = [];

    /// <summary>
    /// Each Claude task's run of asks answered back to back after this poll (Deskbar task ac886ef1, StalledTasks' header),
    /// to pass to the next poll's streaks.
    /// </summary>
    public ImmutableDictionary<Guid, AskStreak> Streaks { get; init; } = ImmutableDictionary<Guid, AskStreak>.Empty;
}

/// <summary>
/// A task's run of stalled asks (Deskbar task ac886ef1, StalledTasks' header): when the latest was made and how many came
/// back to back. Its next ask waits StalledTasks.Backoff(Count).
/// </summary>
public readonly record struct AskStreak(DateTimeOffset At, int Count)
{
    /// <summary>
    /// The session's own commands and Monitors that ran when it was asked (Deskbar task 94286255, StalledTasks' header), or
    /// null for none: once answered, the ask is not repeated while all of them still run.
    /// </summary>
    public IReadOnlySet<string>? Jobs { get; init; }

    /// <summary>
    /// Since when the session has been busy without a break, by the polls since this ask; null while it rests. Once that is
    /// StalledTasks.WorkTurn the streak is over (Deskbar task 8d3eeb72).
    /// </summary>
    public DateTimeOffset? BusySince { get; init; }

    /// <summary>How long the task had to be quiet before this ask, for the ask's own words and the trace.</summary>
    public TimeSpan Waited { get; init; }

    /// <summary>
    /// When the task's snooze ran out (local time), if nothing was heard about the task between that and this ask (Deskbar
    /// task 7f745ad8, report #153), else null. Set by TaskService.Stalled, for the ask's own words and the trace.
    /// </summary>
    public DateTimeOffset? SnoozeEnded { get; init; }

    /// <summary>
    /// <see cref="SnoozeEnded"/> as text, "18:33 on 18 Dec", "" for none. Always with its day: an ask can wait for a slot
    /// overnight, and a bare time would then read as today's.
    /// </summary>
    public string SnoozeEndedText => SnoozeEnded?.ToString("HH:mm 'on' d MMM", System.Globalization.CultureInfo.InvariantCulture) ?? "";
}
