namespace Deskbar.Core.Tasks;

// A RED MAIN'S FIX STANDS OUT FROM THE OTHER MERGES (Deskbar task ac76f81c, a subtask of 53e2e06b). On 2026-12-14 a
// one-line pull request that turned a red main green sat 2h20m among the ordinary merge questions, while every other task
// on that repository had been told to wait for it. The repository watch already knows both halves (RepoWatch.RedMain.cs):
// each red main has ONE owner, the task that fixes it (RedMain.Owner), and the tasks told to leave the failure to that
// owner (RedMain.Told), which hear when main is green. So when the owner's task asks Petre to merge a pull request, that
// merge is the one that unblocks the others, and the Inbox puts it in a section of its own above "To merge"
// (InboxSection.FixesRedMain, InboxTabs.ForMergeAsk), the line says how many tasks wait (WordsOf), and the bar's
// "to merge" button names it (FloatingBar.KindButtons.cs).
//
// The owner's merge ask is taken as the fix without matching the asked pull request's base against the red branch: the
// owner has been told to fix that main and nothing else, and while it owns the fix its merge asks are that work. A merge
// ask the owner raises after main is green no longer matches, since the red main is gone from RepoWatchState.RedMains.
//
// Pure, from the watch's memory (TaskService.Watch) and the board; the app asks it once per paint.

/// <summary>One red main's fix: the repository ("owner/repo") and how many other open tasks wait for it.</summary>
public sealed record RedMainFix(string Repository, int Waiting);

public static class RedMainFixes
{
    /// <summary>
    /// The owner task of each red main, and each task sharing its fix (report #139), with the fix's repository and the number of open tasks (other than the owner)
    /// told to wait for it. A task owning red mains in two repositories keeps the one more tasks wait on.
    /// </summary>
    public static IReadOnlyDictionary<Guid, RedMainFix> Of(RepoWatchState watch, TaskBoard board)
    {
        // Only open tasks count as waiting: a closed one waits on nothing any more.
        var open = board.Tasks.Where(t => t.IsOpen).Select(t => t.Id).ToHashSet();
        // Every task fixing a red main counts: the owner and the tasks fixing a part of it alongside (RedMain.Sharers,
        // Deskbar-reports #139), since main is green only once each of their fixes merged.
        return watch.RedMains
            .SelectMany(kv => kv.Value.Fixers.Select(fixer => (Owner: fixer, Fix: new RedMainFix(kv.Key,
                kv.Value.Told.Select(s => s.TaskId).Distinct().Count(id => !kv.Value.Fixers.Contains(id) && open.Contains(id))))))
            .GroupBy(x => x.Owner)
            .ToDictionary(g => g.Key, g => g.MaxBy(x => x.Fix.Waiting).Fix);
    }

    /// <summary>The line's words for a fix: "Fixes red main · 3 tasks wait", "· 1 task waits", or just "Fixes red main".</summary>
    public static string WordsOf(RedMainFix fix) =>
        fix.Waiting switch
        {
            0 => "Fixes red main",
            1 => "Fixes red main · 1 task waits",
            var n => $"Fixes red main · {n} tasks wait",
        };
}
