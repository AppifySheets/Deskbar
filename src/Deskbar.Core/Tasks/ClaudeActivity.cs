using System.Collections.Immutable;

namespace Deskbar.Core.Tasks;

// WHICH CLAUDE SESSIONS ARE WORKING RIGHT NOW, AS THE TASKS PANEL SHOWS IT (task 10b49554, 2026-11-26, Petre: "separate
// claude sessions that are actively working from the ones that are idle in the tasks"; option B of the mockup).
//
// The panel's "Claude working" block used to hold every task with a LIVE session, so a session that ended its turn twenty
// minutes ago sat beside one writing code right now, told apart only by the halo on its session square. The block now
// splits: the tasks whose session is WORKING first, then the IDLE ones under a divider, and the halo follows the same
// rule. This record decides, from each `claude agents --json` list, which sessions count as working.
//
// THE RULE, per listed session:
//   * RAW WORKING: listed busy, its turn not over (ClaudeAgent.TurnOver: a background session that ended its turn and
//     only waits on its own job, a PR watch or a sleep, is listed busy with state "done" or "blocked", and nothing is
//     happening), and listed for at least Grace. The grace is StalledTasks.BusyGrace: a session just resumed reports busy
//     for up to 30 seconds while idle (measured, ClaudeAgents). The sessions in the FIRST list after Deskbar starts are
//     trusted at once (FirstSeen is MinValue for them): a fresh Deskbar would otherwise show every session idle for half
//     a minute, and a session resumed within 30 seconds of a Deskbar start is rare enough to accept. A PROMPT waives the
//     grace too: a session whose UserPromptSubmit hook fired since shortly before it was first listed (TaskService.
//     TurnsStarted, every prompt, Deskbar's own included) has a turn running, so a session Petre just started with
//     "Start Claude on this", or one he typed into, shows working at once instead of idle for 30 to 45 seconds.
//   * THE HOOKS OVERRULE A "WORKING" ROW (task c33113c5, 2026-12-01), as they already do for the cap (ClaudeRunning's
//     header, task 777a8519). A session whose Stop hook came after its last prompt (ClaudeRunning.TurnEndedByHook over
//     TaskService.TurnsStarted and TurnsEnded) is not raw-working, whatever the list says. Measured that day: the
//     /iam-check-data session ended its turn at 13:22:05 UTC (Stop hook, then Claude Code's idle notification a minute
//     later) with a background watch of its own still running, and `claude agents --json` listed it busy/WORKING for
//     over an hour after, not the busy/done TurnOver reads. Its page said "Claude is working" the whole time and Petre
//     read the task as stuck. The next prompt (a comment, a wake, the watch's own notice) is later than that Stop, so the
//     session counts as working again from it. A session the hooks have not been heard from falls back to the list.
//     The hold below still applies, so the mark turns idle about 30 seconds after the Stop, not on the poll it lands in.
//     The cap's KNOWN UNDERCOUNT (ClaudeRunning's header) comes with it: a Stop hook of the user's own or a plugin's that
//     blocks the stop, or a prompt whose hook call Deskbar never received, shows a running turn as idle until the next
//     Stop or prompt.
//   * WORK HANDED TO SUBAGENTS COUNTS (Deskbar task a4094a85; a user's report: a page said "Claude is idle" over its
//     own card "Running in the background · 1"). A session that hands its work to background subagents ends its turn at
//     once, and by the two rules above it read idle for the ten or twenty minutes they worked. Now a session with a
//     subagent out (BackgroundWork, read from its transcript: launched or started again, not reported back, alive within
//     BackgroundWork.StaleAfter) is raw-working while the list shows it busy with a process, its Stop hook or turn over
//     notwithstanding. No grace: a resumed session's new process ends every job the transcript held (ChatProgress.
//     Background), so the resume's false busy never meets an agent out. Only subagents: a session whose turn ended with
//     a Monitor or a background command alone still reads idle (the 2026-12-01 case above), since it only waits.
//     Measured live on 2026-12-12: a session whose turn ended with one subagent out was listed status "busy", state
//     "working", with a pid. ThroughAgents holds the working sessions that work by their subagents alone, for the
//     page's words ("Claude's agents are working").
//   * HELD: a session shown working stays working until HoldPolls lists IN A ROW find it not raw-working, so a line does
//     not jump between the panel's two parts on one quiet poll (a list is read every 15 seconds, ClaudeSessions.Poll, so
//     the hold is about 30 seconds).
//   * A session missing from the list is not working, at once: it has ended.
//   * A GAP in the lists (none for StaleAfter: the feature was off, or `claude` could not be read) starts the record over,
//     as at a Deskbar start: what it held before says nothing about the sessions now.
//
// PURE: the list and "now" come in, the next record goes out. ClaudeTaskActions keeps the latest one.
public sealed record ClaudeActivity(
    ImmutableDictionary<string, DateTimeOffset> FirstSeen,
    ImmutableDictionary<string, int> QuietLists,
    ImmutableHashSet<string> Working,
    bool Started)
{
    /// <summary>Before the first list: nothing is working.</summary>
    public static readonly ClaudeActivity None = new(
        ImmutableDictionary<string, DateTimeOffset>.Empty, ImmutableDictionary<string, int>.Empty, ImmutableHashSet<string>.Empty, false);

    /// <summary>When the last list was read; MinValue before the first.</summary>
    public DateTimeOffset LastList { get; private init; } = DateTimeOffset.MinValue;

    /// <summary>
    /// The working sessions that work by their subagents alone (see the header): their own turn is over or ended by its
    /// Stop hook, and a subagent of theirs is out. Empty before the first list.
    /// </summary>
    public ImmutableHashSet<string> ThroughAgents { get; private init; } = ImmutableHashSet<string>.Empty;

    /// <summary>A gap in the lists this long starts the record over (see the header): four polls missed.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(1);

    /// <summary>How long a session must have been listed before its busy counts (see the header).</summary>
    public static readonly TimeSpan Grace = StalledTasks.BusyGrace;

    /// <summary>How many lists in a row must find a working session quiet before it shows idle (see the header).</summary>
    public const int HoldPolls = 2;

    /// <summary>The record after <paramref name="list"/>, read at <paramref name="now"/>.</summary>
    /// <param name="turnsStarted">When each session last had a prompt (TaskService.TurnsStarted); none, no waiver.</param>
    /// <param name="turnsEnded">When each session's turn last ended by its Stop hook (TaskService.TurnsEnded); none, the
    /// list alone decides whether a turn is over.</param>
    /// <param name="agentsOut">The sessions with a subagent out (BackgroundWork, Deskbar task a4094a85); none, the turn
    /// alone decides.</param>
    public ClaudeActivity Next(IReadOnlyCollection<ClaudeAgent> list, DateTimeOffset now,
        IReadOnlyDictionary<string, DateTimeOffset>? turnsStarted = null, IReadOnlyDictionary<string, DateTimeOffset>? turnsEnded = null,
        IReadOnlySet<string>? agentsOut = null)
    {
        // After a gap the record starts over, as at a Deskbar start (see the header).
        if (Started && now - LastList >= StaleAfter) return None.Next(list, now, turnsStarted, turnsEnded, agentsOut);
        // One row per session id: a duplicate row (two processes on one id) counts as working if either is.
        var rows = list.GroupBy(agent => agent.SessionId).ToArray();
        // Each listed session keeps the moment it was first listed; the first list's are trusted at once (see the header).
        var firstSeen = rows.ToImmutableDictionary(g => g.Key,
            g => FirstSeen.TryGetValue(g.Key, out var seen) ? seen : Started ? now : DateTimeOffset.MinValue);
        // Past the grace, or prompted since shortly before it was first listed (the hook can fire before the list shows it).
        bool Trusted(string id) =>
            now - firstSeen[id] >= Grace
            || (turnsStarted is not null && turnsStarted.TryGetValue(id, out var prompt) && prompt >= firstSeen[id] - Grace);
        // The Stop hook after the last prompt says the turn is over even when the list still says working (see the header).
        bool EndedByHook(string id) =>
            turnsEnded is not null && ClaudeRunning.TurnEndedByHook(id, turnsStarted ?? ImmutableDictionary<string, DateTimeOffset>.Empty, turnsEnded);
        bool TurnWorking(IGrouping<string, ClaudeAgent> g) =>
            g.Any(agent => agent.Busy && !agent.TurnOver) && Trusted(g.Key) && !EndedByHook(g.Key);
        // A subagent out, while the list shows the session busy with a process (see the header).
        bool AgentsWorking(IGrouping<string, ClaudeAgent> g) =>
            agentsOut is not null && agentsOut.Contains(g.Key) && g.Any(agent => agent.Busy && agent.HasProcess);
        // Quiet lists in a row for every listed session that was showing working and is not raw-working now.
        var states = rows.Select(g => (Id: g.Key, Turn: TurnWorking(g), Agents: AgentsWorking(g),
                Quiet: Working.Contains(g.Key) ? QuietLists.GetValueOrDefault(g.Key) + 1 : HoldPolls))
            .Select(s => (s.Id, s.Turn, s.Agents, Working: s.Turn || s.Agents || s.Quiet < HoldPolls, Quiet: s.Turn || s.Agents ? 0 : s.Quiet))
            .ToArray();
        return new ClaudeActivity(
            firstSeen,
            states.Where(s => s.Working && s.Quiet > 0).ToImmutableDictionary(s => s.Id, s => s.Quiet),
            states.Where(s => s.Working).Select(s => s.Id).ToImmutableHashSet(),
            true) { LastList = now, ThroughAgents = states.Where(s => s.Agents && !s.Turn).Select(s => s.Id).ToImmutableHashSet() };
    }

    /// <summary>How far before the last list a prompt still counts as after it (see TurnBeganSinceList): one poll.</summary>
    public static readonly TimeSpan ListSlack = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether the hooks saw the session's turn begin after the last list was read, and saw no Stop since (task 94b4a204):
    /// a session resumed or started since that read, which the list cannot show yet. The task's page counts it as working
    /// (TaskViews.SessionList) instead of ended, until the next list shows it.
    /// </summary>
    // Measured on task 94b4a204 (2026-12-03): a comment resumed the session at 23:53:43, its prompt hook fired a second
    // later, and the page said "Session ended" at 23:53:50, the list not read again yet. On the duplicate 933ad7c0 the
    // same on a fresh start: the prompt hook at 11:04:30, the session joined the task at 11:04:36, and the page said
    // "Session ended" until the next list.
    //
    // Why "after the last list" and not "any turn with no Stop": a session that dies mid-turn never sends its Stop, and
    // would then read as working forever. Bound to the list, the claim lapses by itself: once a list read ListSlack after
    // the prompt still lacks the session, the list's word (ended) stands again. The slack, one poll, covers a session
    // that takes a moment to appear in `claude agents` after its first prompt (the read itself takes about 0.3 s,
    // measured 2026-12-04). Before the first list LastList is MinValue and every running turn counts, which only
    // matters to a caller that asks without a list (ClaudeTaskActions does not).
    //
    // Bound by `now` too (review finding): the next list is what ends the claim, and while `claude agents` cannot be read
    // no list comes, LastList stays where it was, and a session prompted after it that then died, or was interrupted with
    // Esc (Claude Code sends no Stop hook then), would read as working until the lists came back. So the claim holds only
    // while the last list is fresh, StaleAfter, the same gap after which Next starts the record over.
    public bool TurnBeganSinceList(string sessionId, IReadOnlyDictionary<string, DateTimeOffset> turnsStarted,
        IReadOnlyDictionary<string, DateTimeOffset> turnsEnded, DateTimeOffset now) =>
        now - LastList < StaleAfter
        && turnsStarted.TryGetValue(sessionId, out var prompt)
        && prompt + ListSlack >= LastList
        && !ClaudeRunning.TurnEndedByHook(sessionId, turnsStarted, turnsEnded);

    /// <summary>How many of the task's LIVE sessions are working (the tasks panel's halos and its working part).</summary>
    // Live by the hooks' word AND working by the list, as TaskViews.WorkingCount has it: a session the hooks have ended can
    // linger in the list for a poll, and a halo on an ended session's square would contradict the square's dim colour.
    public int WorkingCount(TaskItem task) => task.Sessions.Count(s => s.IsLive && Working.Contains(s.Id));
}
