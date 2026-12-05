using System.Collections.Immutable;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE TRIGGERS OF THE WORKTREE SWEEP (Deskbar task f3a15645, 2026-12-05; WorktreeCleanup does the sweeping, the design is
// docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md, "When it runs"). ClaudeSessions only says WHEN and for
// WHICH repos, through the `repoClosed` callback the constructor takes (so it knows nothing of WorktreeCleanup, which
// itself reads ClaudeSessions' transcripts and agent list: the app wires one to the other late).
//   1. A Closed task's session was just stopped (Stop's success path): its worktree is free of a live session now.
//   2. A task was newly seen Closed since the previous poll: a task closed while its session is already gone (or never had
//      one) gets its worktree swept without waiting for the 6-hour tick. The FIRST poll after Deskbar starts only records
//      the closed tasks: every task closed before this start is the periodic sweep's business, not a burst of triggers.
// Both are cheap: a board scan and a callback that only records a request.
public sealed partial class ClaudeSessions
{
    // The ids of the tasks that were Closed at the previous poll; null until the first poll has recorded them.
    ImmutableHashSet<Guid>? closedAtLastPoll;

    /// <summary>The latest `claude agents` rows (read-only snapshot): WorktreeCleanup's "a session is still at this worktree" fact.</summary>
    public IReadOnlyCollection<ClaudeAgent> LiveAgents => lastLive;

    // The repos of a task's sessions' folders (a worktree folder gives its repo, any other folder itself).
    static IEnumerable<string> ReposOf(TaskItem task) =>
        task.Sessions.Select(s => s.Folder).Where(f => f.Length > 0).Select(ClaudeStart.RepoOf).Distinct(StringComparer.OrdinalIgnoreCase);

    // Trigger 1, from Stop's success path: only a Closed task (a Done one keeps its worktree until Petre closes it).
    void SweepAfterStop(Guid taskId) =>
        tasks.Board.Tasks.Where(t => t.Id == taskId && t.Status == TaskStatus.Closed)
            .SelectMany(ReposOf)
            .ToList()
            .ForEach(repoClosed);

    // Trigger 2, from the poll: tasks Closed now and not at the previous poll.
    void SweepNewlyClosed()
    {
        var closed = tasks.Board.Tasks.Where(t => t.Status == TaskStatus.Closed).Select(t => t.Id).ToImmutableHashSet();
        if (closedAtLastPoll is { } before)
            tasks.Board.Tasks.Where(t => closed.Contains(t.Id) && !before.Contains(t.Id))
                .SelectMany(ReposOf)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
                .ForEach(repoClosed);
        closedAtLastPoll = closed;
    }
}
