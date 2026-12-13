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
}
