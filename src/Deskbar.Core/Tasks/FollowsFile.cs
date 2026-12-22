using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tasks;

// THE MERGES DESKBAR FOLLOWS SURVIVE A RESTART (Deskbar task 425d78cb, "stuck").
//
// RepoWatchState lives in memory only (TaskService), and the follow of a merge commit's runs was part of it. A session
// is told "Deskbar follows the runs on its merge commit and nudges you with the result; you need not wait on them in a
// loop", so it stops and waits for that nudge. In Deskbar's own repository the merge's Release run ends by publishing a
// release, and the running Deskbar updates itself to it within a minute or two: measured on 2026-12-12, the Release run
// carrying Deskbar #1131 finished at 18:07 UTC, Deskbar restarted into 2.6.212 at 18:08, the follow was gone with the
// memory, and the session sat idle with "waiting on its release run" until the owner noticed. So the list of followed
// merges is written to follows.json whenever it changes and read back at start (TaskService.RestoreFollows).
//
// Only the follows are kept, nothing else of the watch's memory: the rest is rebuilt by the next poll, and keeping it
// would change the restart behaviour other rules rely on (a pull request that still cannot land is told again, see
// RepoWatchState). A restored follow is looked at by the next poll like any other, one whose task is gone or finished is
// dropped by the poll (RepoWatch.Drop), and one past its three-hour limit, counted from the merge (FollowedMerge.Since),
// ends before its look with the "check them yourself" nudge (RepoWatchPoll.Merges), never with stale run news.
//
// Not covered: a nudge the follow already sent that still waits in CommentWaker's queue (a slot or the usage pace) when
// Deskbar restarts. That queue is in memory too; it is the follow-up task filed from 425d78cb.
public static class FollowsFile
{
    public const string FileName = "follows.json";

    // The file's shape, apart from FollowedMerge so a rename in the record cannot silently orphan a saved file.
    sealed record Entry(Guid TaskId, string Owner, string Repo, int Number, string MergeCommit, DateTimeOffset Since, string Base,
        // A merge that waits on, or was carried by, another pull request of the same repository (Deskbar-reports #179). Absent
        // in a file from before, which reads as null and false.
        int? Carrier = null, bool Waiting = false, string? Default = null);

    /// <summary>The follows saved at <paramref name="path"/>; none when there is no file or it cannot be read.</summary>
    public static IReadOnlyList<FollowedMerge> Read(string path, Action<string>? trace = null) =>
        DurableFile.Read(path, Parse, [], trace)
            .TapError(error => trace?.Invoke($"follows not restored: {error}"))
            .GetValueOrDefault([]);

    /// <summary>The text <see cref="Read"/> takes back: one entry per followed merge.</summary>
    public static string Serialize(IReadOnlyList<FollowedMerge> follows) =>
        JsonSerializer.Serialize(follows
            .Select(m => new Entry(m.TaskId, m.Link.Owner, m.Link.Repo, m.Link.Number, m.MergeCommit, m.Since, m.Base, m.Carrier?.Number, m.Waiting, m.Default))
            .ToArray());

    public static IReadOnlyList<FollowedMerge> Parse(string json) =>
        (JsonSerializer.Deserialize<Entry[]>(json) ?? [])
            .Select(e => new FollowedMerge(e.TaskId, new PullRequestLink(e.Owner, e.Repo, e.Number), e.MergeCommit, e.Since)
            {
                Base = e.Base ?? "",
                Carrier = e.Carrier is { } number ? new PullRequestLink(e.Owner, e.Repo, number) : null,
                Default = e.Default ?? "",
                Waiting = e.Waiting && e.Carrier is not null,
            })
            .ToArray();
}
