using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE ORDER WAITING STARTS GO IN (task 6f5463e6, 2026-11-30). ClaudeSessions keeps the starts nobody clicked for (the
// manager's and the sessions' `task start`, a subtask's own session, a recurring run) in a queue while the usage pace has
// no free slot, and lets them go one by one as slots free (ReleaseStarts).
//
// Until this, that queue was sorted by SessionKeeper.QueueOrder, the resume queue's order: Waiting on you first, then
// important, then THE MOST RECENTLY UPDATED FIRST. For starts the last key starves the oldest one. Measured on 2026-11-30
// under a pace of 1: 7b445bda was asked for at 15:02:42, 80d999cf at 15:05:19 and e2e5a6e3 at 15:43:55. When the one
// slot freed at 17:50 e2e5a6e3 went, then 80d999cf at 17:55, and 7b445bda still waited at 20:09, when Petre started it by
// hand. Every new task is touched by its describe and its "Waits to start" line, so it is always the newest, and a start
// asked for first goes last for as long as new ones keep coming. Petre: "i want sessions that ... are waiting for me to
// give way to other sessions that haven't had a chance to start".
//
// So the starts go:
//   1. a task that has never had a session before one that has (a recurring run, a second session on a task): it has
//      not had a chance to start at all;
//   2. within that, the tasks he marked important first, as everywhere else;
//   3. within that, in the order they were asked for: by the moment each was asked (ClaudeSessions.PendingStart.Asked),
//      not by the queue's position. ReleaseStarts writes the sorted queue back every poll, so a position would remember
//      an earlier sort: a start marked important and then unmarked would keep the place the flag gave it (review). The
//      sort is stable, so starts asked in the same moment keep the queue's order.
// A start whose task is gone sorts last; ReleaseStarts drops it when its turn comes.
//
// Ahead of all three: a PRIORITY task's start (Deskbar task 861bbb5a, TaskItem.Priority). Petre marked it so it would not
// wait, and ReleaseStarts lets the queue's head go past the cap and the reserve only while that head is a priority start
// Deskbar may run (ClaudeSessions.PriorityRuns), so the priority starts have to be at the head to go at all.
//
// Status is left out on purpose: a start is asked for a task that has no running session, so "Waiting on you first" says
// nothing about who is waiting on whom, and it was what put a start for a task with an open question ahead of a task
// that never ran.
//
// The resume queue and CommentWaker's held messages keep SessionKeeper.QueueOrder: they wake sessions that already
// exist, and their order is reworked by usage pacing step 4 (warm before cold), not here.
public static class StartOrder
{
    /// <summary>The waiting starts in the order they go (see the header). Stable, so equal keys keep the queue's order.</summary>
    /// <param name="askedAt">When each start was asked for.</param>
    public static IEnumerable<T> Of<T>(IEnumerable<T> queued, Func<T, Maybe<TaskItem>> taskOf, Func<T, DateTimeOffset> askedAt) =>
        queued.Select(item => (Item: item, Task: taskOf(item)))
            .OrderBy(pair => pair.Task.HasValue ? 0 : 1)
            .ThenByDescending(pair => pair.Task.Map(task => task.Priority).GetValueOrDefault(false))
            .ThenBy(pair => pair.Task.Map(task => task.Sessions.Count > 0).GetValueOrDefault(true))
            .ThenByDescending(pair => pair.Task.Map(task => task.Important).GetValueOrDefault(false))
            .ThenBy(pair => askedAt(pair.Item))
            .Select(pair => pair.Item);
}
