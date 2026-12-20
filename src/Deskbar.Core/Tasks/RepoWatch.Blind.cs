namespace Deskbar.Core.Tasks;

// THE WATCH CANNOT READ GITHUB (Deskbar task a009b01f, 2026-12-20). A failed look used to change nothing but a trace line:
// the repository's LastSuccess aged, RepoWatch.Watched turned false after five minutes, and the "Deskbar watches your pull
// request" sentence dropped off the sessions' prompt line. But a session waiting for the watch gets no prompt of its own,
// only Deskbar's keep-warms, and an absent sentence tells it nothing: it went on waiting while nobody watched. Seen that
// morning on personalized-health: every look failed from 04:15Z for hours (gh's command line was too long, fixed in
// Deskbar #1471) and no session noticed.
//
// So a repository whose looks keep failing is BLIND, and its sessions are told so, each once per blind spell:
//   * The first failed look of a run starts FailingSince for the repository. A successful look ends the run (Recovered).
//   * Once the run is BlindAfter old, every task that relies on the watch in that repository (Relies: a pull request in
//     flight that the watch would nudge about) gets one nudge to watch its pull requests itself. A task that starts to
//     rely on it later in the same spell (a new pull request) is told on the next failed look. BlindTold keeps who was
//     told, so no task hears it twice.
//   * The first successful look after that tells the tasks that were told, and are still in flight, that the watch is back,
//     so they stop their own loops again, and forgets the spell.
// The bar shows a line while any repository is blind (Blind), so the user sees it too.
//
// BlindAfter is the same five minutes after which Watched stops saying "Deskbar watches": one failed look in a minute is
// common (a slow gh, a dropped connection) and costs nothing, since the next look sees what the failed one missed.
public static partial class RepoWatch
{
    /// <summary>How long a repository's looks must keep failing before its sessions are told to watch for themselves.</summary>
    public static readonly TimeSpan BlindAfter = TimeSpan.FromMinutes(5);

    // How old the last failed look may be for a run of failures to go on (review finding). Looks come a minute apart, so a
    // gap longer than this means no look was made meanwhile (the PC slept, the watch was off): the next failure starts a
    // new run rather than counting from one that began before the gap, which would tell every session at once, and the bar
    // drops its line for a run nobody is adding to.
    static readonly TimeSpan RunGoesOnWithin = TimeSpan.FromMinutes(3);

    // Whether the repository's run of failures is still going: it has one, and its last failure is recent.
    static bool StillFailing(RepoWatchState state, string repo, DateTimeOffset now) =>
        state.FailingSince.ContainsKey(repo) && state.LastFailed.TryGetValue(repo, out var last) && now - last <= RunGoesOnWithin;

    /// <summary>
    /// One failed look at <paramref name="repository"/> ("owner/repo", any case): starts its run of failures, and once that
    /// run is <see cref="BlindAfter"/> old, nudges each task that relies on the watch there and was not told yet in this
    /// spell. The state is returned unchanged (the same instance) when there is nothing to record.
    /// </summary>
    public static RepoWatchStep Failed(RepoWatchState state, TaskBoard board, string repository, string error, DateTimeOffset now)
    {
        var repo = repository.ToLowerInvariant();
        var goesOn = StillFailing(state, repo, now);
        var since = goesOn ? state.FailingSince[repo] : now;
        // A new run keeps the tasks told in an old one (BlindTold): they were never told the watch is back, so telling them
        // again would only repeat it, and the look that ends this run tells them it is back.
        var running = state with
        {
            FailingSince = Updated(state.FailingSince, [KeyValuePair.Create(repo, since)]),
            LastFailed = Updated(state.LastFailed, [KeyValuePair.Create(repo, now)]),
        };
        if (now - since < BlindAfter) return new RepoWatchStep(running, []);
        var told = state.BlindTold.GetValueOrDefault(repo, []);
        var toTell = Relying(board, state, repo).Where(id => !told.Contains(id)).ToArray();
        if (toTell.Length == 0) return new RepoWatchStep(running, []);
        var text = BlindText(repository, since, error);
        return new RepoWatchStep(
            running with { BlindTold = Updated(running.BlindTold, [KeyValuePair.Create(repo, (IReadOnlyList<Guid>)[.. told, .. toTell])]) },
            [.. toTell.Select(id => new WatchNudge(id, text))]);
    }

    /// <summary>
    /// A successful look at <paramref name="repository"/>: ends its run of failures, and when its sessions were told the
    /// watch was blind, tells those still relying on it that the watch is back. The same instance comes back when the
    /// repository was not failing.
    /// </summary>
    public static RepoWatchStep Recovered(RepoWatchState state, TaskBoard board, string repository)
    {
        var repo = repository.ToLowerInvariant();
        if (!state.FailingSince.ContainsKey(repo) && !state.LastFailed.ContainsKey(repo) && !state.BlindTold.ContainsKey(repo)) return new RepoWatchStep(state, []);
        var relying = Relying(board, state, repo).ToHashSet();
        var back = state.BlindTold.GetValueOrDefault(repo, []).Where(relying.Contains).ToArray();
        var text = $"Deskbar can read GitHub for {repository} again and watches your pull request once more: stop the watch loop you ran meanwhile (no gh pr checks --watch, no gh run watch). It nudges you when its checks finish, when GitHub cannot rebase and merge it and when its merge's runs finish.";
        return new RepoWatchStep(
            state with
            {
                FailingSince = state.FailingSince.Where(kv => kv.Key != repo).ToDictionary(),
                LastFailed = state.LastFailed.Where(kv => kv.Key != repo).ToDictionary(),
                BlindTold = state.BlindTold.Where(kv => kv.Key != repo).ToDictionary(),
            },
            [.. back.Select(id => new WatchNudge(id, text))]);
    }

    /// <summary>
    /// The repositories whose looks have failed for at least <see cref="BlindAfter"/> and that still have a task relying on
    /// the watch, each with when its failures began, oldest first: what the bar's line names.
    /// </summary>
    public static IReadOnlyList<(string Repository, DateTimeOffset Since)> Blind(RepoWatchState state, TaskBoard board, DateTimeOffset now) =>
        [.. state.FailingSince
            .Where(kv => now - kv.Value >= BlindAfter && StillFailing(state, kv.Key, now) && Relying(board, state, kv.Key).Any())
            .OrderBy(kv => kv.Value)
            .Select(kv => (kv.Key, kv.Value))];

    // What a session hears when the watch of its repository has gone blind. The error is gh's own words, cut, so the session
    // can tell a sign-out (which only the user can fix) from a network outage.
    static string BlindText(string repository, DateTimeOffset since, string error) =>
        $"Deskbar cannot read GitHub for {repository}: every look since {since.UtcDateTime:HH:mm}Z failed ({Cut(error)}). Until it tells you the watch is back, nobody watches your pull request: watch it yourself as the briefing says (its checks, whether GitHub can rebase and merge it, and after the merge its runs), and do not wait for Deskbar's nudges.";

    static string Cut(string error)
    {
        var line = error.ReplaceLineEndings(" ").Trim();
        return line.Length <= 160 ? line : line[..159] + "…";
    }

    // The tasks that rely on the watch in a repository (lower case): one of their own pull requests there is in flight and
    // would be nudged about (Relies). Deploy pull requests do not count: their sessions watch the deploy themselves.
    static IEnumerable<Guid> Relying(TaskBoard board, RepoWatchState state, string repo) =>
        board.Tasks
            .Where(task => FlightLinks(task, state).Any(link => RepositoryOf(link) == repo && Relies(state, task, link)))
            .Select(task => task.Id);

    // Whether the watch would nudge the task about this pull request: open as last seen, not seen yet (a pull request
    // opened moments ago, which the `gh pr create` hook already said Deskbar watches), or merged and followed. A pull
    // request seen merged and not followed has nothing watching it, as in Covers.
    static bool Relies(RepoWatchState state, TaskItem task, PullRequestLink link) =>
        !state.Seen.TryGetValue(link.Key, out var seen)
        || seen == PullRequestState.Open
        || state.Following.Any(m => m.TaskId == task.Id && m.Link.Key == link.Key);
}
