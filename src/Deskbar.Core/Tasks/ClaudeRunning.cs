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
// manager's own wakes here.
//
// A PURE FUNCTION: the list, the wakes and "now" come in, a number goes out.
public static class ClaudeRunning
{
    /// <summary>How many sessions run now (see the header).</summary>
    public static int Count(IReadOnlyCollection<ClaudeAgent> listed, IReadOnlyDictionary<string, DateTimeOffset> woken, DateTimeOffset now)
    {
        var working = listed.Where(Working).Select(agent => agent.SessionId).ToImmutableHashSet();
        var justWoken = woken.Where(pair => now - pair.Value < SessionKeeper.Grace && !working.Contains(pair.Key)).Count();
        return working.Count + justWoken;
    }

    /// <summary>A listed session whose turn is in flight in a running process.</summary>
    public static bool Working(ClaudeAgent agent) => agent is { HasProcess: true, Busy: true, TurnOver: false };

    /// <summary>How many more may start or wake now under <paramref name="cap"/>; never below zero.</summary>
    public static int FreeSlots(int cap, int running) => Math.Max(0, cap - running);
}
