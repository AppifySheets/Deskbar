using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tasks;

// THE WATCH'S SIGHTINGS OF OPEN PULL REQUESTS SURVIVE A RESTART (Deskbar-reports #146 and #152, Deskbar task baf87ba9;
// the rules and the reports' stories are in RepoWatch.Memory.cs).
//
// The repository watch tells a merge only of a pull request it saw Open before, and the end of the checks only on a head
// it saw unfinished before. Both sightings were in memory alone, so a restart (a shutdown overnight, an update into a new
// release) between the sighting and the event lost the nudge, while the session waited for it as told. They are written
// here whenever they change (TaskService.WatchMemoryChanged: a pull request joins or leaves, a push, checks that start or
// end, never the minute's poll by itself) and read back at start (TaskService.RestoreWatchMemory), the shape of
// FollowsFile and RedMainsFile.
public static class WatchMemoryFile
{
    public const string FileName = "watch-memory.json";

    // The file's shape, apart from RememberedPull so a rename in the record cannot silently orphan a saved file. The
    // checks are kept by name, so a reordered HeadChecks cannot turn a saved Pending into something else.
    sealed record Entry(string Key, string Head, string Checks);

    /// <summary>The sightings saved at <paramref name="path"/>; none when there is no file or it cannot be read.</summary>
    public static IReadOnlyList<RememberedPull> Read(string path, Action<string>? trace = null) =>
        DurableFile.Read(path, Parse, [], trace)
            .TapError(error => trace?.Invoke($"watch memory not restored: {error}"))
            .GetValueOrDefault([]);

    /// <summary>The text <see cref="Read"/> takes back: one entry per open pull request in flight.</summary>
    public static string Serialize(IReadOnlyList<RememberedPull> pulls) =>
        JsonSerializer.Serialize(pulls.Select(p => new Entry(p.Key, p.Head, p.Checks.ToString())).ToArray());

    // An entry without a key is skipped, and checks with a name this build does not know read as None (no checks seen),
    // which can only make the watch quieter, never tell a session something false.
    public static IReadOnlyList<RememberedPull> Parse(string json) =>
        (JsonSerializer.Deserialize<Entry[]>(json) ?? [])
            .Where(e => !string.IsNullOrEmpty(e.Key))
            .DistinctBy(e => e.Key)
            .Select(e => new RememberedPull(e.Key, e.Head ?? "",
                Enum.TryParse<HeadChecks>(e.Checks, out var checks) ? checks : HeadChecks.None))
            .ToArray();
}
