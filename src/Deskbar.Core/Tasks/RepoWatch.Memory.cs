namespace Deskbar.Core.Tasks;

// WHAT THE WATCH REMEMBERS OF EACH OPEN PULL REQUEST OUTLIVES A RESTART, A SLEEP AND A RUN OF FAILED POLLS
// (Deskbar-reports #146 and #152, Deskbar task baf87ba9).
//
// Two nudges are told only against an earlier sighting, by design: "merged" needs the pull request seen Open before
// (RepoWatch.Poll's IsNewMerge), and "the checks finished" needs its head seen unfinished, or another head, before
// (ChecksFinished). Both rules are right: a first sighting says nothing about what the session already knows. But the
// earlier sighting lived only in memory, and the checks' one also went stale after five minutes. So:
//   * #152: personalized-health #1657 merged at 20:42 Tbilisi time. A Deskbar that was shut down, or restarted into an
//     update, between the last poll that saw it Open and the merge first saw it Merged, said nothing and followed no
//     runs, while the session had been told "Deskbar watches your pull request" and waited about a day for nothing.
//   * #146: stock#808's checks went green on head 4edaf991 and the session was never told. A restart while they ran
//     empties the memory the same way; so does a PC asleep for more than five minutes, or five minutes of failed polls
//     (gh signed out, offline, the shared rate limit spent), which aged the Pending entry out before the poll that saw
//     Success.
// Neither report came with a log (both from a colleague's machine), so which of those it was is not known; all of them
// are closed here, since each loses the nudge the same way.
//
// The fix has two halves:
//   * The sightings are saved (WatchMemoryFile, watch-memory.json) and taken back at start (TaskService.RestoreWatchMemory):
//     per pull request in flight and last seen Open, its head and that head's checks. Nothing else of the watch's memory
//     is kept, on purpose: the rebase rules rely on starting empty (a pull request GitHub still cannot land is told again
//     after a restart, see RepoWatchState and CommentWaker.KeepsAcrossRestart), and the follows and red mains have files
//     of their own.
//   * The checks memory no longer goes stale by age. Age stood in for "its task left flight, so nobody refreshed it"
//     (the review finding on task e741a4e0: a task back in flight hours later must not hear checks that ended long ago
//     as news). That is now said directly: an entry is dropped once its pull request is no longer in flight anywhere on
//     the board (Pruned, run at every tick of RepoWatchPoll and inside Poll). A pull request still in flight keeps its
//     entry however long the gap, so the first poll after it tells what finished meanwhile, once.
//     The price, accepted: after a long spell of failed polls the prompt line had already told the session to watch for
//     itself (RepoWatch.Watched), so the late nudge may tell it what it found out on its own. One wake, against a
//     session that waits for ever.
public static partial class RepoWatch
{
    // Every pull request in flight on the board, across all repositories (the keys of InFlight's groups).
    static HashSet<string> FlyingKeys(TaskBoard board, RepoWatchState state) =>
        InFlight(board, state).Values.SelectMany(g => g).Select(x => x.Link.Key).ToHashSet();

    /// <summary>
    /// The memory without the sightings of pull requests no longer in flight (their task Done, closed, between runs, or
    /// the link gone): their checks, and their "seen Open", so a task that returns to flight after its pull request merged
    /// meanwhile is not told a day-old merge (review finding). "Seen Closed" stays: it is what keeps a closed link out of
    /// flight (FlightLinks). The same instance when nothing is dropped, so a tick with nothing to forget changes nothing.
    /// </summary>
    public static RepoWatchState Pruned(RepoWatchState state, TaskBoard board)
    {
        var flying = FlyingKeys(board, state);
        bool Stale(KeyValuePair<string, PullRequestState> kv) => kv.Value == PullRequestState.Open && !flying.Contains(kv.Key);
        // A repository no longer asked about forgets its run of failed looks and its blind spell (task a009b01f): nothing
        // would end them otherwise, and a failure months later would count from the old start and tell at once.
        var asked = InFlight(board, state).Keys.ToHashSet();
        return state.ChecksSeen.Keys.All(flying.Contains) && !state.Seen.Any(Stale)
            && state.FailingSince.Keys.All(asked.Contains) && state.LastFailed.Keys.All(asked.Contains) && state.BlindTold.Keys.All(asked.Contains)
            ? state
            : state with
            {
                ChecksSeen = state.ChecksSeen.Where(kv => flying.Contains(kv.Key)).ToDictionary(),
                Seen = state.Seen.Where(kv => !Stale(kv)).ToDictionary(),
                FailingSince = state.FailingSince.Where(kv => asked.Contains(kv.Key)).ToDictionary(),
                LastFailed = state.LastFailed.Where(kv => asked.Contains(kv.Key)).ToDictionary(),
                BlindTold = state.BlindTold.Where(kv => asked.Contains(kv.Key)).ToDictionary(),
            };
    }

    /// <summary>
    /// What is saved to watch-memory.json: each pull request in flight that the watch last saw Open, with the head and
    /// checks it last saw on it ("" and None when no poll has read its checks yet). Ordered by key, so two equal memories
    /// compare equal (TaskService saves only when this changes, never on every minute's poll).
    /// </summary>
    public static IReadOnlyList<RememberedPull> Remembered(RepoWatchState state, TaskBoard board)
    {
        var flying = FlyingKeys(board, state);
        return state.Seen
            .Where(kv => kv.Value == PullRequestState.Open && flying.Contains(kv.Key))
            .Select(kv => state.ChecksSeen.TryGetValue(kv.Key, out var seen)
                ? new RememberedPull(kv.Key, seen.Head, seen.Checks)
                : new RememberedPull(kv.Key, "", HeadChecks.None))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    /// The memory with the saved sightings taken back (TaskService.RestoreWatchMemory, at start, before the first poll):
    /// each becomes "seen Open" and, when it carries a head, "checks seen" as of <paramref name="now"/>. What the watch
    /// already holds wins. Only pull requests in flight on <paramref name="board"/> now are taken back (review finding):
    /// one whose task left flight since the save must be first seen again when the task comes back, not told as news.
    /// </summary>
    public static RepoWatchState Restored(RepoWatchState state, TaskBoard board, IReadOnlyList<RememberedPull> pulls, DateTimeOffset now) =>
        Restored(state, pulls.Where(p => FlyingKeys(board, state).Contains(p.Key)).ToArray(), now);

    static RepoWatchState Restored(RepoWatchState state, IReadOnlyList<RememberedPull> pulls, DateTimeOffset now) =>
        state with
        {
            Seen = Updated(state.Seen, pulls
                .Where(p => !state.Seen.ContainsKey(p.Key))
                .Select(p => KeyValuePair.Create(p.Key, PullRequestState.Open))),
            ChecksSeen = Updated(state.ChecksSeen, pulls
                .Where(p => p.Head.Length > 0 && !state.ChecksSeen.ContainsKey(p.Key))
                .Select(p => KeyValuePair.Create(p.Key, new SeenChecks(p.Head, p.Checks, now)))),
        };
}

/// <summary>
/// One pull request as watch-memory.json keeps it (RepoWatch.Remembered): its link key, last seen Open, and the head
/// commit and checks the watch last saw on it ("" and None when none were read yet).
/// </summary>
public sealed record RememberedPull(string Key, string Head, HeadChecks Checks);
