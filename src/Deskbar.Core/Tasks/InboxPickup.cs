using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A MESSAGE HANDED TO A HOSTED SESSION'S INBOX THAT NOBODY CLAIMS (Deskbar task 2a40fdf5).
//
// A comment for a session this PC runs for another PC goes into the session's inbox when the session is idle and its
// waiter looks alive (HostedSessionActs.CommentByRoad). A live waiter claims the inbox within two seconds (its hold looks
// on every change to the session's files, and every CommentInbox.HoldTick besides). But "looks alive" is only the gen file
// on disk, and that can outlive the waiter:
//
//   * Measured on 2026-12-13: a hosted session's Stop at 19:26:25 UTC registered its waiter only at 19:27:08, while
//     Deskbar's UI thread was stuck. The client had given up after its 30 s reply wait and exited with no waiter (the
//     late registration is now refused, CommentInbox.Register's `sent`), yet the gen file said one was there.
//   * The waiter that woke the session for its last turn leaves its gen file behind, so a Stop whose waiter never
//     reaches Deskbar at all (the pipe busy for the client's whole minute) leaves the same gen file standing.
//
// Either way the user's "why draft?" and "hello" sat unclaimed for as long as anyone cared to look, and the task's page on
// the other PC showed them sent and nothing after. The client PC's own comments have a net for this (CommentWaker's
// NotPickedUp restarts a session whose turn did not start within a minute), but a hosted session's comment never passes
// through it. So the hosting PC looks again InboxPickup.Within after handing a message over, and Missed says whether the
// waiter it trusted was dead: the inbox is still there, unclaimed, under the SAME waiter generation as at the hand-over
// (a turn that ran and ended since registered a newer one), and the session is still a background one that is idle with a
// process (a turn under way would read the inbox at its own Stop; a dialog must not be stopped; a session with no short id
// cannot be stopped). Then it is stopped and resumed with what its inbox holds, as a lapsed waiter's comment would be.
public static class InboxPickup
{
    /// <summary>How long after a hand-over the hosting PC looks whether the inbox was claimed. A live waiter claims it in
    /// under two seconds; the rest is margin for a slow disk, a busy machine and the list's own lag.</summary>
    public static readonly TimeSpan Within = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Whether the waiter trusted at the hand-over never took the message: the inbox is still <paramref name="unread"/>,
    /// the session's waiter generation is the one it was at the hand-over, and <paramref name="row"/> shows the session idle
    /// in the background with a process Deskbar can stop.
    /// </summary>
    public static bool Missed(bool unread, Maybe<long> handedTo, Maybe<long> generationNow, Maybe<ClaudeAgent> row) =>
        unread
        && handedTo.HasValue && generationNow.HasValue && handedTo.Value == generationNow.Value
        && row is { HasValue: true, Value: { Background: true, HasProcess: true, TurnOver: true, WaitsOnPrompt: false, ShortId.HasValue: true } };

    /// <summary>When an unclaimed inbox was first seen under one waiter generation (<see cref="Watch"/>).</summary>
    public sealed record Sighting(long Generation, Maybe<DateTime> Written, DateTimeOffset At);

    // THE SAME LOOK FOR THE MANAGER, FROM ITS TICK (Deskbar task 348947a6). The manager's wakes and page messages go into its
    // inbox whenever its waiter looks alive, and nothing looked whether that waiter took them. On 2026-12-15 its turn ended
    // on Claude Code's "Autocompact is thrashing" stop, which runs no Stop hook: the waiter that had woken it for that turn
    // had exited, its gen file stood, its Claude process still ran, so Lapsed stayed false. Three wakes and the user's
    // message went into the inbox (02:40, 08:15, 09:59 local) and sat there, the list reading the manager idle, until the
    // user typed into its terminal by hand. Rather than a timer per hand-over, as the hosting PC does, the manager's tick
    // (every poll of the list) asks Watch, so an inbox that was already stranded when Deskbar started is caught too.
    //
    // Watch keeps the first sighting while the inbox stays unclaimed, under the same generation and the same last write,
    // with the session idle (Missed with the generation now as the hand-over's); anything else clears it or starts it
    // again. The write time matters because the looks are a poll apart (review of the branch): a live waiter can claim
    // the inbox, its turn can run, and a later wake can refill the inbox, all between two looks and before that turn's
    // Stop registers a newer generation (a busy UI thread delays it). The refilled file has a new write time, so the
    // clock starts again instead of stopping a healthy session. Overdue says the sighting has stood Within.

    /// <summary>The sighting to keep after this look: the one before while nothing changed, a new one from now, or none
    /// when the inbox is claimed, the waiter changed or retired, or the session is not idle (Missed).</summary>
    public static Maybe<Sighting> Watch(Maybe<Sighting> before, bool unread, Maybe<long> generation, Maybe<DateTime> written,
        Maybe<ClaudeAgent> row, DateTimeOffset now) =>
        !Missed(unread, generation, generation, row) ? Maybe<Sighting>.None
        : before is { HasValue: true } seen && seen.Value.Generation == generation.Value && seen.Value.Written == written ? seen
        : new Sighting(generation.Value, written, now);

    /// <summary>Whether the sighting has stood <see cref="Within"/>: no live waiter will claim that inbox.</summary>
    public static bool Overdue(Maybe<Sighting> seen, DateTimeOffset now) => seen.HasValue && now - seen.Value.At >= Within;
}
