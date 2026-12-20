using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>What ManagerWakes.Plan decided for one tick of the sessions poll.</summary>
public abstract record ManagerWake
{
    /// <summary>No wake. <paramref name="Record"/> is the record to keep: the same one, or one with Since filled in.</summary>
    public sealed record Nothing(ManagerRecord Record) : ManagerWake;

    /// <summary>Wake the manager with <paramref name="Message"/>, then store <paramref name="Record"/>.</summary>
    public sealed record Wake(string Message, ManagerRecord Record) : ManagerWake;
}

// DESKBAR WAKES THE MANAGER ON EVENTS (step 2 of the manager session). Design:
// docs/superpowers/specs/2026-11-25-manager-event-wakes-design.md; plan docs/superpowers/plans/2026-11-25-manager-event-wakes.md.
//
// Step 1's manager slept until the user wrote to it. Step 2 wakes it, batched and filtered, because every wake is a Fable
// turn and the user asked for the manager to be light (24 tasks went to "waiting on you" in half a day; one wake each
// would be about 25 turns a day). So:
//
//   * THE ONE TRIGGER: a Claude task handed back to the user since the last wake (StalledTasks: its session went quiet
//     for 15 minutes without `task ask` or `task done`). The manager nudges that session, which no task can do for itself.
//   * THE SECOND TRIGGER, a red run (Deskbar task c8e6967d, spec docs/superpowers/specs/2026-11-27-repo-watcher-design.md):
//     Deskbar's repository watch follows each merge commit's workflow runs and, when one FAILS, nudges the task's session and
//     records a RedRun. Petre: the watcher should "report to the manager". A red run since the last wake wakes the manager
//     (same MinGap, same busy rule) with a "Failed runs on merge commits" section that carries its own instruction: the
//     briefing is at its line cap, so the wake says what to do. A cancelled run is never red (RepoWatch), so a burst of
//     merges cancelling older release builds wakes nobody.
//   * THE THIRD TRIGGER, the triage of new tasks (Deskbar task d425527d, TaskTriage). Each new task with no session is
//     sorted into the open ones by a cheap Sonnet call, and Deskbar applies its answer on its own. Petre: "that agent
//     report to the manager every 30 minutes". So what the triage did since the last wake wakes the manager (same
//     MinGap, same busy rule) with a "New tasks Deskbar's triage sorted" section and its own instruction, as the red
//     runs do. An answer of "none" did nothing and is not reported, so a quiet day wakes nobody.
//   * QUESTIONS ARE NOT CARRIED (task 6a87df67). Step 2 also woke on a question two hours old and listed new questions
//     alongside; the manager then repeated them to the user, who said "manager doesn't have to tell me each merge and
//     needs you now" and "tasks do it themselves already on the bar". Every waiting task shows its question on the bar
//     and in the tasks panel already, so the wake no longer mentions them. Except while the user is away from the PC
//     (task 7290502b): then Relay, below, hands the new ones to the manager for the phone, in a wake of their own.
//   * THE DOT (ManagerRecord.Unread) lights only when a nudge already failed: a task handed back AGAIN today, which the
//     manager names to the user. A first hand-back is the manager's own work (one comment), with nothing for the user.
//   * At most one wake per MinGap, counted from ManagerRecord.Since (the manager's start, then each wake). Since is
//     stored in state.json, so a Deskbar restart reports nothing twice.
//   * Only today's manager (the user opened it today: that is the opt-in), and never while it is listed busy: the
//     batch waits, Since does not move, and the next idle tick takes everything that piled up.
//   * A task reported as handed back once today is marked "do not nudge again" the second time, so a session that
//     stops again after a nudge goes to the user instead of round another loop (ManagerRecord.HandedBack).
//
// A PURE FUNCTION: the record, the board, the listed sessions, the day and the time come in; nothing is read or written.
// ManagerWaker (in the app) runs it on every sessions poll and delivers the message.
public static class ManagerWakes
{
    /// <summary>The least time between two wakes, and between the manager's start and its first wake.</summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(30);

    /// <summary>
    /// How every wake's text starts. The briefing names it, and ManagerQuestion.AfterPrompt reads it to tell a wake from
    /// the user's reply (both arrive at the manager as a prompt).
    /// </summary>
    public const string Prefix = "Deskbar wake.";

    public static ManagerWake Plan(ManagerRecord record, TaskBoard board, IReadOnlyCollection<ClaudeAgent> listed,
        DateOnly today, DateTimeOffset now, IReadOnlyList<RedRun>? red = null,
        IReadOnlyList<TriageDecision>? triage = null)
    {
        // Yesterday's manager is not woken: a new day's manager starts only when the user opens it.
        if (record.Day != today) return new ManagerWake.Nothing(record);
        // A record saved by step 1 has no Since: events are counted from the first tick that sees it, never from the past.
        if (record.Since is not { } since) return new ManagerWake.Nothing(record with { Since = now });
        if (now - since < MinGap) return new ManagerWake.Nothing(record);
        if (listed.Any(agent => agent.SessionId == record.SessionId && agent.Busy)) return new ManagerWake.Nothing(record);

        // Snoozed tasks are ones the user put aside on purpose: they wake nothing and are not listed.
        var open = board.Tasks.Where(t => t.IsOpen && !t.IsSnoozed).ToList();
        var handedBack = open
            .Where(t => t.HandedBack.HasValue && t.HandedBack.Value > since && t.Assignee.IsMe)
            .ToList();

        // Red runs newer than the last wake, from TaskService.RedRuns (a day's worth, in memory).
        var failed = (red ?? []).Where(r => r.At > since).ToList();

        // What the triage of new tasks did since the last wake, from TaskService.Triaged (a day's worth, in memory).
        var sorted = (triage ?? []).Where(d => d.At > since).ToList();

        if (handedBack.Count == 0 && failed.Count == 0 && sorted.Count == 0) return new ManagerWake.Nothing(record);

        var before = record.HandedBack ?? [];
        return new ManagerWake.Wake(
            Message(handedBack, before, failed, sorted, board),
            record with
            {
                Since = now,
                // Only a repeat hand-back is news for the user (THE DOT above). A dot already lit stays lit.
                Unread = record.Unread || handedBack.Any(t => before.Contains(t.Id)),
                HandedBack = before.Concat(handedBack.Select(t => t.Id)).Distinct().ToList(),
            });
    }

    /// <summary>
    /// THE USAGE ALERT (section 4 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, "Telling the manager"). The
    /// usage investigator found something abnormal, asked the user on its own task, and sent `usage alert` with a short
    /// finding; Deskbar wakes the manager with this so it puts the alert in front of the user on its question line, as it
    /// raises anything. Not planned by <see cref="Plan"/> and exempt from what keeps the manager quiet there: the
    /// <see cref="MinGap"/> between event wakes (and the pacing design's reserve stop and the hold, once they exist). It
    /// does not move the record's Since, so the event wakes keep their own rhythm. The App delivers it as Plan's wakes
    /// are delivered (a busy manager gets it in its inbox) and starts no manager for it.
    /// </summary>
    public static string UsageAlert(string finding, TaskItem investigation) =>
        string.Join("\n",
            $"{Prefix} Usage alert: {Cut(finding, 300)}",
            $"Deskbar's usage investigator found this and asked the user on task {Name(investigation)}, where the options are.",
            // Task 189617bf: --task ties the line to the task, so the user's answer there clears it (ManagerQuestion.SettledOnTask).
            $"Put it to the user in one line with your task ask - --task {ShortId(investigation)}, naming that task so they answer there; do not answer it yourself.");

    /// <summary>
    /// THE MEMORY ALERT (section 6 of docs/superpowers/specs/2026-12-05-memory-investigator-design.md). The memory
    /// investigator freed something or found something that needs the user, and sent `memory alert` with a short finding;
    /// Deskbar wakes the manager with this so it puts the alert in front of the user, exactly as <see cref="UsageAlert"/>
    /// does and exempt from the same things (<see cref="MinGap"/>, Since untouched, no manager started for it).
    /// </summary>
    public static string MemoryAlert(string finding, TaskItem investigation) =>
        string.Join("\n",
            $"{Prefix} Memory alert: {Cut(finding, 300)}",
            $"Deskbar's memory investigator found this and acted or asked the user on task {Name(investigation)}, where the details and options are.",
            // Two endings send this: "freed it" (the task is done, nothing to answer) and "needs the user" (a question waits),
            // so the words point at the task for both rather than assuming a question.
            // Task 189617bf: as UsageAlert's, --task so the user's answer on the task (or its close) clears the line.
            $"Put it to the user in one line with your task ask - --task {ShortId(investigation)}, naming that task, where the details and any question are; do not answer it yourself.");

    // ---- THE RELAY WHILE AWAY (Deskbar task 7290502b) ------------------------------------------------------------------
    //
    // The user: "can you ask tasks to send questions to you so that you can ask me in the mobile app?" The manager is the
    // one session in the Claude phone app (Remote Control is on for it alone, task 1c9eefdf), so a task's own question
    // never reached the phone: it shows on the bar and in the tasks panel, which the user cannot see away from the PC.
    // Task 6a87df67 had taken questions OUT of the wakes because at the desk the manager only repeated the bar. Both hold
    // with one rule, the user's pick (option A, "make it 30 minutes"): questions go to the manager only while the user is
    // AWAY, that is no keyboard or mouse input for Away, or the screen locked. At the desk nothing changes.
    //
    //   * WHICH QUESTIONS: an open, unsnoozed task waiting on the user whose question was asked (TaskItem.Raised, which
    //     TaskBoard.Ask sets on every ask) after BOTH the user's last input and the last relay (RelayedThrough). A question
    //     asked after the user's last input is one they cannot have read at the desk; one asked before it they may have,
    //     and "what's waiting on me?" (the briefing) covers those. A task that asks again gets a new Raised, so a changed
    //     question is relayed again.
    //   * NEVER THE SAME QUESTION TWICE: Raised also moves without a new question (a session re-running `task ask` with
    //     the same words, a set-aside question restored by RepliedTasks or by the session's re-ask), so the time alone
    //     would send it to the phone again on every such cycle (the review of this task found it). ManagerRecord
    //     .RelayedQuestions keeps each relayed question by content (RelayKey), and a question whose key is there is
    //     skipped. The list is pruned to the questions still open whenever a relay goes out.
    //   * A DIALOG QUESTION (DialogQuestion's two leads) waits in Claude Code's AskUserQuestion dialog, which only the
    //     terminal or the card on the task's page can answer; a comment does nothing there. It is relayed so the user
    //     knows of it, marked as needing the PC.
    //   * A BATCH: questions often come in bursts (a stack of PRs, a round of tasks), and each wake is a manager turn. So
    //     the relay waits until the newest new question is RelaySettle old, unless the oldest has waited RelayLongest.
    //   * NOT UNDER MinGap, and it does not move Since: a question an hour late on the phone is the failure this fixes.
    //     The event wakes keep their own rhythm, as with the usage alert.
    //   * Only today's manager, as with every wake: the user opening it that day is the opt-in, and no manager is started
    //     for a relay.
    //   * The instructions travel with the wake (the briefing is at its 40 line cap); the briefing's two lines only lift
    //     its "never relay" for a wake that hands questions over, and say where the user's answer goes.
    //
    // A PURE FUNCTION, like Plan: the away reading (how long since the last input, whether the screen is locked) comes in.

    /// <summary>How long without keyboard or mouse input counts as away (the user: "make it 30 minutes").</summary>
    public static readonly TimeSpan Away = TimeSpan.FromMinutes(30);

    /// <summary>How long the newest new question must have stood before a relay, so a burst goes as one wake.</summary>
    public static readonly TimeSpan RelaySettle = TimeSpan.FromMinutes(1);

    /// <summary>The longest the oldest new question waits for the burst to settle.</summary>
    public static readonly TimeSpan RelayLongest = TimeSpan.FromMinutes(5);

    /// <summary>The most of one question the wake carries, so a pasted page cannot blow it up.</summary>
    public const int RelayQuestionLimit = 1500;

    /// <summary>
    /// The relay while away (see above): a wake handing the manager the questions asked since the user left, or Nothing.
    /// <paramref name="sinceLastInput"/> is GetLastInputInfo's reading (TimeSpan.MaxValue when it failed, read as away);
    /// <paramref name="locked"/> whether the screen is locked now.
    /// </summary>
    public static ManagerWake Relay(ManagerRecord record, TaskBoard board, DateOnly today, DateTimeOffset now,
        TimeSpan sinceLastInput, bool locked)
    {
        if (record.Day != today) return new ManagerWake.Nothing(record);
        if (!locked && sinceLastInput < Away) return new ManagerWake.Nothing(record);

        // When the user last touched the PC. A failed reading (MaxValue) or one older than a day puts it a day back, which
        // only keeps `now - sinceLastInput` from overflowing; RelayedThrough still bounds what goes.
        var lastInput = now - (sinceLastInput > TimeSpan.FromDays(1) ? TimeSpan.FromDays(1) : sinceLastInput);
        var floor = record.RelayedThrough is { } relayed && relayed > lastInput ? relayed : lastInput;

        var open = board.Tasks
            .Where(t => t.IsOpen && !t.IsSnoozed && t.Status == TaskStatus.WaitingOnYou && t.Question.HasValue)
            .ToList();
        var relayedBefore = (record.RelayedQuestions ?? []).ToHashSet(StringComparer.Ordinal);
        var asked = open
            .Where(t => t.Raised > floor && !relayedBefore.Contains(RelayKey(t)))
            .OrderBy(t => t.Raised)
            .ToList();
        if (asked.Count == 0) return new ManagerWake.Nothing(record);
        // The burst rule: wait while questions are still arriving, but never past RelayLongest for the first one.
        if (now - asked[^1].Raised < RelaySettle && now - asked[0].Raised < RelayLongest) return new ManagerWake.Nothing(record);

        // What stays remembered: the earlier keys whose question is still open (an answered one is dropped, so the list
        // cannot grow over the day), then the ones relayed now.
        var openKeys = open.Select(RelayKey).ToHashSet(StringComparer.Ordinal);
        var remembered = (record.RelayedQuestions ?? []).Where(openKeys.Contains).Concat(asked.Select(RelayKey)).Distinct().ToList();
        return new ManagerWake.Wake(RelayMessage(asked, sinceLastInput, locked),
            record with { RelayedThrough = now, RelayedQuestions = remembered });
    }

    /// <summary>
    /// A relayed question by content: the task's id and a stable hash of its trimmed question (64-bit FNV-1a, since
    /// string.GetHashCode differs from one process to the next and the key is stored in state.json).
    /// </summary>
    public static string RelayKey(TaskItem task) =>
        $"{task.Id:N}:{task.Question.GetValueOrDefault("").Trim().Aggregate(14695981039346656037UL, (hash, c) => (hash ^ c) * 1099511628211UL):x16}";

    // A question that waits in Claude Code's dialog (see the header): the comment road cannot answer it.
    static bool InDialog(string question) =>
        question.StartsWith(DialogQuestion.Lead, StringComparison.Ordinal) || question.StartsWith(DialogQuestion.PageLead, StringComparison.Ordinal);

    // The relay's text: why the questions come (away, and how), each question whole with its task's short id and title,
    // then what to do with them and with the user's answer. ManagerSession.QuoteMarker is the marker a task's session takes
    // as the user's own words (SessionBriefing), so the answer can settle the question there.
    static string RelayMessage(IReadOnlyList<TaskItem> asked, TimeSpan sinceLastInput, bool locked) =>
        string.Join("\n", new[]
            {
                new[]
                {
                    $"{Prefix} The user is away from the PC ({AwayReason(sinceLastInput, locked)}) and reads you on the phone.",
                    "These tasks asked them something since they left:",
                },
                asked.Select(t => $"- {Name(t)}{(t.QuestionIsDeploy ? " (a deploy to do)" : "")}"
                    + $"{(InDialog(t.Question.Value) ? " (waits in a dialog: only the PC can answer it, so do not post an answer)" : "")}"
                    + $": {Indented(t.Question.Value)}"),
                new[]
                {
                    "Write them in your reply, numbered, each with its task's title and short id, the question whole with its links.",
                    "Not with task ask, and no other news in that reply.",
                    $"When the user answers one, post their words on that task: task comment <id> - starting \"{ManagerSession.QuoteMarker}\".",
                    "A merge or a deploy stays theirs to do: point them at its link.",
                },
            }.SelectMany(lines => lines));

    static string AwayReason(TimeSpan sinceLastInput, bool locked) =>
        locked ? "the screen is locked"
        : sinceLastInput >= TimeSpan.FromDays(1) ? "no input for a long time"
        : $"no keyboard or mouse for {(int)sinceLastInput.TotalMinutes} minutes";

    // A question keeps its own lines (a numbered choice reads badly flattened), each indented under its bullet, cut to
    // RelayQuestionLimit characters.
    static string Indented(string question) =>
        (question.Trim() is var text && text.Length > RelayQuestionLimit ? text[..(RelayQuestionLimit - 1)].TrimEnd() + "…" : text)
            .ReplaceLineEndings("\n").Replace("\n", "\n  ");

    // The wake's text: what happened, one line per task, then one line pointing at the briefing's wake rules
    // (ManagerSession.Briefing), which say what to do with it. Kept short: the manager pays for every character.
    static string Message(IReadOnlyList<TaskItem> handedBack, IReadOnlyList<Guid> nudgedBefore, IReadOnlyList<RedRun> failed,
        IReadOnlyList<TriageDecision> sorted, TaskBoard board) =>
        string.Join("\n", new[]
            {
                new[] { $"{Prefix} Since your last look:" },
                Section("Handed back to the user (the session stopped without task ask or task done):",
                    handedBack.Select(t => nudgedBefore.Contains(t.Id)
                        ? $"{Name(t)}: handed back AGAIN today. Do not nudge; list it for the user."
                        // Deskbar task a72cc5e5: no session of it could be reached (StalledTasks.UnreachedLine). Since
                        // Deskbar-reports #168 the manager's comment on such a task starts a new session there, which
                        // reads the thread and carries on (CommentWaker's startsNew), so the manager nudges it once like
                        // any other; a new session that stops again comes back marked AGAIN. The old line after
                        // "Last: " says where the work stood.
                        : StalledTasks.SaysUnreached(t.StatusLine)
                        ? $"{Name(t)}: UNREACHED, no session of it can be reached, so a comment starts a new session on it. "
                          + $"{Cut(StalledTasks.WithoutUnreached(t.StatusLine), 100)}".TrimEnd()
                        : $"{Name(t)}: status line \"{Cut(t.StatusLine, 100)}\"")),
                Section("Failed runs on merge commits:",
                    failed.Select(f => $"{f.Repository}: {f.Name} {f.Url}, task {TaskName(board, f.TaskId)}")),
                failed.Count > 0
                    ? new[] { "Tell the user in one line only if several tasks are blocked by it; the task's session was nudged." }
                    : [],
                Section("New tasks Deskbar's triage sorted (already done, nobody waited on the user):",
                    sorted.Where(d => d.Applied).Select(d => $"{TaskName(board, d.TaskId)} is now "
                        + $"{TaskTriage.Phrase(d.Kind)} {TaskName(board, d.Target)}: {Cut(d.Reason, 160)}")),
                sorted.Any(d => d.Applied)
                    ? new[] { "Undo one only if it is clearly wrong (reopen the task, or move it out), and then tell the user in one line." }
                    : [],
                Section("New tasks whose session got the triage's answer as a suggestion (the session decides; nothing for you):",
                    sorted.Where(d => !d.Applied).Select(d => $"{TaskName(board, d.TaskId)} looks "
                        + $"{TaskTriage.Phrase(d.Kind)} {TaskName(board, d.Target)}: {Cut(d.Reason, 160)}")),
                new[] { "Handle it as your briefing says for a Deskbar wake, then stop." },
            }.SelectMany(lines => lines));

    static IEnumerable<string> Section(string heading, IEnumerable<string> lines) =>
        lines.ToList() is { Count: > 0 } list ? [heading, .. list.Select(line => "- " + line)] : [];

    // A red run's task by name; the id alone when the task is gone from the board.
    static string TaskName(TaskBoard board, Guid id) =>
        board.Tasks.TryFirst(t => t.Id == id).Match(Name, () => id.ToString()[..8]);

    static string Name(TaskItem task) => $"{ShortId(task)} \"{Cut(task.Title, 60)}\"";

    static string ShortId(TaskItem task) => task.Id.ToString()[..8];

    // One line, at most `limit` characters, so a long question or a pasted paragraph cannot blow up the wake.
    static string Cut(string text, int limit) =>
        text.ReplaceLineEndings(" ").Trim() is var line && line.Length > limit ? line[..(limit - 1)].TrimEnd() + "…" : line;
}
