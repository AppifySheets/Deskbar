using System.Collections.Immutable;

namespace Deskbar.Core.Tasks;

// HOW MANY CLAUDE SESSIONS ARE RUNNING, FOR THE CAP (C2 of the limit-resume fix, 2026-11-28; AppState.ClaudeMaxSessions).
//
// When the five-hour limit reset that day the keeper resumed 132 sessions in about nine minutes. Every one started with a
// cold prompt cache and wrote its whole conversation again (12.0M of the 15.0M cache-write tokens of the next six
// minutes), and the limit was gone again. Nothing counted how many ran at once. ClaudeSessions now lets its own starts and
// wakes go only while this count is under the cap.
//
// RUNNING means one of two things:
//   * a listed session with a process whose turn is in flight: ClaudeAgent.HasProcess, Busy and not TurnOver. A session
//     busy only on a background job of its own (TurnOver) spends nothing while it waits, and a row with no process
//     (Claude Code goes on listing an ended background session, task daeaa26c) runs nothing.
//   * a session Deskbar woke or started within SessionKeeper.Grace that the list does not show working yet: a session
//     just resumed is listed late, or idle for its first seconds (measured, up to 30 s), and without this a burst of wakes
//     inside one poll would all see free slots. A start whose session id is not known yet is keyed by anything unique
//     (ClaudeSessions uses "start:<task id>"), since it only has to be counted once.
// The manager is not counted: the caller passes the list without it (ClaudeSessions.KeeperView), and never records the
// manager's own wakes here. Nor is the usage probe (UsageLimitProbe, the usage meter's request), which `claude agents`
// lists as a busy session while it runs: ClaudeSessions drops it from every list it reads by the session id it ran the
// probe under (ClaudeSessions.WithoutProbes), so it never takes a slot.
//
// THE HOOKS OVERRULE A "WORKING" ROW (task 777a8519, 2026-11-29). After the 23:10 reset on 2026-11-28, 34 resumes waited
// behind a cap of 5 for an hour. One of the five slots was held by a session whose turn had ended at 23:24:30 (its Stop
// hook, then Claude Code's idle notification a minute later) while a background build watch of its own ran on; it made
// no model call until that job finished at 00:13, yet `claude agents` listed it busy/WORKING the whole time, not the
// busy/done ClaudeAgent.TurnOver was measured to show on 2026-11-26 (same CLI, 2.1.332). So the list's state alone cannot
// be trusted to say a turn is over. Deskbar's own hooks can: every turn ends with a Stop hook (TaskService.TurnEnded,
// left out when Deskbar's reply blocked the stop, since the turn then goes on) and every new turn starts with a prompt
// (TaskService.TurnStarted: the user's, Deskbar's, a background job's notice, the comment waiter's wake). A session
// whose last Stop is later than its last prompt is idle whatever the list says. A session the hooks have not been heard
// from since Deskbar started (no entry in either) falls back to the list, as before. A Stop while a background subagent
// runs is not marked (it still calls the model), and a tie counts as working, the safe side.
// KNOWN UNDERCOUNT: a Stop hook of the user's own or a plugin's that blocks the stop continues the turn with no new prompt.
// Deskbar has already let its own Stop through and marked the turn over, so that session holds no slot until its next
// Stop or prompt. Deskbar cannot see another hook's answer.
//
// A PURE FUNCTION: the list, the wakes, the turns and "now" come in, a number goes out.
public static class ClaudeRunning
{
    static readonly IReadOnlyDictionary<string, DateTimeOffset> NoTurns = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <summary>How many sessions run now (see the header).</summary>
    /// <param name="turnsStarted">When each session last had a prompt (TaskService.TurnsStarted); none, the list decides.</param>
    /// <param name="turnsEnded">When each session's turn last ended by its Stop hook (TaskService.TurnsEnded).</param>
    public static int Count(IReadOnlyCollection<ClaudeAgent> listed, IReadOnlyDictionary<string, DateTimeOffset> woken, DateTimeOffset now,
        IReadOnlyDictionary<string, DateTimeOffset>? turnsStarted = null, IReadOnlyDictionary<string, DateTimeOffset>? turnsEnded = null)
    {
        var (started, ended) = (turnsStarted ?? NoTurns, turnsEnded ?? NoTurns);
        var working = listed.Where(agent => InTurn(agent, started, ended))
            .Select(agent => agent.SessionId).ToImmutableHashSet();
        var justWoken = woken.Where(pair => now - pair.Value < SessionKeeper.Grace && !working.Contains(pair.Key)).Count();
        return working.Count + justWoken;
    }

    /// <summary>A listed session whose turn is in flight in a running process, by the list alone.</summary>
    public static bool Working(ClaudeAgent agent) => agent is { HasProcess: true, Busy: true, TurnOver: false };

    /// <summary>
    /// Whether a listed session is in a turn, by the hook-aware rule the cap counts with: Working, and no Stop hook since its
    /// last prompt (see the header). Every place that asks "is this session in a turn" for pacing or pausing asks this,
    /// so they all agree with the cap (Deskbar-reports #20, 2026-12-03). The machine-busy pause asked the list alone: four
    /// sessions it paused ended their turns with a background build or a Monitor still running, stayed listed WORKING, so
    /// they were never marked as waiting and never told to carry on. And CommentWaker held a nudge for a slot while its
    /// session was in a turn the cap already counted.
    /// </summary>
    public static bool InTurn(ClaudeAgent agent, IReadOnlyDictionary<string, DateTimeOffset> turnsStarted,
        IReadOnlyDictionary<string, DateTimeOffset> turnsEnded) =>
        Working(agent) && !TurnEndedByHook(agent.SessionId, turnsStarted, turnsEnded);

    /// <summary>
    /// Whether the session's Stop hook came after its last prompt, so its turn is over whatever the list says (see the
    /// header). A Stop with no prompt heard since Deskbar started is over too; no Stop heard at all says nothing.
    /// </summary>
    public static bool TurnEndedByHook(string sessionId, IReadOnlyDictionary<string, DateTimeOffset> turnsStarted,
        IReadOnlyDictionary<string, DateTimeOffset> turnsEnded) =>
        turnsEnded.TryGetValue(sessionId, out var endedAt)
        && (!turnsStarted.TryGetValue(sessionId, out var startedAt) || endedAt > startedAt);

    /// <summary>
    /// How long a hosted session's Stop hook must stand before it overrules its server's busy row (HostedInTurn): the server
    /// reads its list every 15 s, so by then a row that is merely late has usually turned idle by itself.
    /// </summary>
    public static readonly TimeSpan HostedStopSettles = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Whether a session on a paired server is in a turn, for a move that waits for the turn's end (SessionMover):
    /// <paramref name="serverBusy"/>, the server's latest row, unless the session's Stop hook came after its last prompt.
    /// </summary>
    // THE HOOKS OVERRULE A SERVER'S BUSY ROW TOO (Deskbar-reports #205). The row carries `claude agents`' plain status,
    // which stays busy while a background command of the session's own runs on. Measured in the reported session on
    // 2026-12-25: its turn ended at 07:26:33 UTC, a file search it had left in the background ran until 08:16:35, and its
    // job's state read "working" all that time, so ClaudeAgent.TurnOver on the server would not have helped. The move
    // queued with `task restart --after-turn` took it for one long turn and gave up at 07:56. The session's hooks reach this
    // PC, and a Stop with a background subagent still out is not marked as an end (RemoteControl.TurnOver), so a session
    // whose subagents still work goes on counting as in a turn here.
    public static bool HostedInTurn(string sessionId, bool serverBusy, IReadOnlyDictionary<string, DateTimeOffset> turnsStarted,
        IReadOnlyDictionary<string, DateTimeOffset> turnsEnded, DateTimeOffset now) =>
        serverBusy && !(TurnEndedByHook(sessionId, turnsStarted, turnsEnded) && now - turnsEnded[sessionId] >= HostedStopSettles);

    /// <summary>How many more may start or wake now under <paramref name="cap"/>; never below zero.</summary>
    public static int FreeSlots(int cap, int running) => Math.Max(0, cap - running);
}
