using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tasks;

// THE RED MAINS SURVIVE A RESTART (Deskbar task 53e2e06b, "Red main: stale waits and ended sessions nobody wakes").
//
// The repository watch keeps one red main per repository (RepoWatchState.RedMains, RepoWatch.RedMain.cs): who owns its
// fix, and which tasks were told to leave it to the owner and wait for "main is green again". It lived in memory only,
// and Deskbar restarts each time it updates itself, several times a day. A red main in another repository outlives many
// of those restarts (iam.ge's on 2026-12-14 was red from 18:54Z to 21:17Z), and every restart lost the waiting list, so
// at green nobody was told: seven iam.ge tasks still named the red main or an older fix afterwards, their sessions
// waiting for a nudge nothing would send. A restart also saw main "just went red" and told the owner again (report #80).
// So the red mains are written to redmains.json whenever they change and read back at start, as the followed merges
// are (FollowsFile, task 425d78cb). The next poll carries a restored red main like any other (RepoWatch.MainStep):
// green tells its waiters, the same red keeps its owner without a word, a red on other checks starts afresh.
//
// Only the red mains are kept, not the breakers: a breaker waits at most an hour for the poll, and a restart's minute is
// covered by RepoWatch.Breaking, which reads the merge that broke main from GitHub.
public static class RedMainsFile
{
    public const string FileName = "redmains.json";

    // The file's shape, apart from RedMain and StoodDown so a rename in the records cannot silently orphan a saved file.
    sealed record Waiter(Guid TaskId, string Owner, string Repo, int Number, bool Merged);

    sealed record Entry(string Repository, string Branch, string Since, string[] Checks, string Url, DateTimeOffset At, string Head,
        Guid? Owner, Guid? Awaits, string? Held, Waiter[]? Told, string[]? Landed = null, Guid[]? Sharers = null, Guid? FixTask = null, bool FixTaskReleased = false,
        Guid[]? HandedBack = null);

    /// <summary>The red mains saved at <paramref name="path"/>, by "owner/repo" lower case; none when there is no file or it cannot be read.</summary>
    public static IReadOnlyDictionary<string, RedMain> Read(string path, Action<string>? trace = null) =>
        DurableFile.Read(path, Parse, new Dictionary<string, RedMain>(), trace)
            .TapError(error => trace?.Invoke($"red mains not restored: {error}"))
            .GetValueOrDefault(new Dictionary<string, RedMain>());

    /// <summary>The text <see cref="Read"/> takes back: one entry per repository whose main is red.</summary>
    public static string Serialize(IReadOnlyDictionary<string, RedMain> reds) =>
        JsonSerializer.Serialize(reds
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new Entry(kv.Key, kv.Value.Branch, kv.Value.Since, [.. kv.Value.Checks], kv.Value.Url, kv.Value.At, kv.Value.Head,
                kv.Value.Owner.HasValue ? kv.Value.Owner.Value : null,
                kv.Value.Awaits.HasValue ? kv.Value.Awaits.Value : null,
                kv.Value.Held.GetValueOrDefault(),
                [.. kv.Value.Told.Select(s => new Waiter(s.TaskId, s.Link.Owner, s.Link.Repo, s.Link.Number, s.Merged))],
                // The owner's fixes already told they left main red (report #122); absent in a file from before it.
                [.. kv.Value.Landed],
                // The tasks fixing a part of it alongside the owner (report #139); absent in a file from before it.
                [.. kv.Value.Sharers],
                // The task Deskbar made to fix it when no task could own it (task adf1e10d); absent in a file from before it.
                kv.Value.FixTask.HasValue ? kv.Value.FixTask.Value : null,
                kv.Value.FixTaskReleased,
                // The tasks the owner asked at this red head (report #171); absent in a file from before it.
                [.. kv.Value.HandedBack]))
            .ToArray());

    public static IReadOnlyDictionary<string, RedMain> Parse(string json) =>
        (JsonSerializer.Deserialize<Entry[]>(json) ?? [])
            .Where(e => !string.IsNullOrEmpty(e.Repository) && !string.IsNullOrEmpty(e.Branch))
            .DistinctBy(e => e.Repository.ToLowerInvariant())
            .ToDictionary(
                e => e.Repository.ToLowerInvariant(),
                e => new RedMain(e.Branch, e.Since ?? "", (e.Checks ?? []).ToValueList(), e.Url ?? "", e.At)
                {
                    Head = e.Head ?? "",
                    Owner = e.Owner is { } owner ? Maybe.From(owner) : Maybe<Guid>.None,
                    Awaits = e.Awaits is { } awaits ? Maybe.From(awaits) : Maybe<Guid>.None,
                    Held = e.Held is { } held ? Maybe.From(held) : Maybe<string>.None,
                    Told = (e.Told ?? []).Select(w => new StoodDown(w.TaskId, new PullRequestLink(w.Owner, w.Repo, w.Number)) { Merged = w.Merged }).ToValueList(),
                    Landed = (e.Landed ?? []).ToValueList(),
                    Sharers = (e.Sharers ?? []).ToValueList(),
                    FixTask = e.FixTask is { } fix ? Maybe.From(fix) : Maybe<Guid>.None,
                    FixTaskReleased = e.FixTaskReleased,
                    HandedBack = (e.HandedBack ?? []).ToValueList(),
                });
}
