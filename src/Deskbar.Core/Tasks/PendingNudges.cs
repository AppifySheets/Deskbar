using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WATCH NUDGES ON THEIR WAY TO A SESSION, KEPT ACROSS A RESTART (Deskbar task 2d78c194, follow-up of 425d78cb).
//
// Task 425d78cb saved the merges Deskbar follows (FollowsFile), so a restart in the middle of a follow still wakes the
// session when the merge's runs finish. But the follow ends the moment the runs are seen finished: its nudge ("your
// merge's runs finished") then goes into the app's CommentWaker queue, which lived in memory only. A nudge that waited
// there for a free slot or for the usage pace was lost when Deskbar restarted in that window, and in Deskbar's own
// repository the restart is exactly what the merge's Release run brings about: Deskbar updates itself into the release.
// The session then waited for a nudge that never came, the same symptom 425d78cb fixed one step earlier.
//
// So each watch nudge worth keeping is written here as it joins the waker's queue, under an id of its own, and taken out
// once the waker has finished with it: delivered, put in an inbox, dropped as no longer due, or failed. One the waker
// parks in memory to go later (held for a slot under the pace, or behind the user's hold) keeps its entry until it really
// goes. At the next start the waker queues again what is still here, as long as its task is still open and the entry is
// younger than KeptFor. This mirrors PendingComments, the comments' own file; the two are apart because a comment is
// looked up on the board by its id, while a nudge has no home on the board and is kept whole.
//
// Only the watch's own news is kept (CommentWaker decides, KeepsAcrossRestart). Not a rebase nudge, which the repository
// watch tells again after a restart anyway (its memory starts empty), not a mid-turn-only nudge (the machine-busy pause),
// which speaks to a turn the restart has ended, and not the keepers' carry-ons, which their senders send again themselves.
//
// The file is watch-nudges.json in Deskbar's state folder. A file that is missing or cannot be read holds nothing: losing
// it only loses what the waker lost before this file existed. Safe to call from any thread.
public sealed class PendingNudges(string path, Action<string>? trace = null)
{
    /// <summary>One watch nudge waiting in the waker's queue: its own id, when it first joined the queue, and the nudge.</summary>
    public sealed record Entry(Guid Id, DateTimeOffset At, WatchNudge Nudge);

    /// <summary>The file's name in Deskbar's state folder.</summary>
    public const string FileName = "watch-nudges.json";

    /// <summary>
    /// How old a nudge may be and still be queued again at a start: a day, as for a comment (PendingComments.KeptFor).
    /// News older than that answers a situation that has moved on.
    /// </summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(1);

    // The nudge's WakeReason as its name, not its number (review of the branch): the file exists to outlive a self-update,
    // and an update that adds a reason before an old one would otherwise read a kept nudge back as another reason.
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    readonly object gate = new();

    /// <summary>What the file holds now; empty when it is missing or unreadable.</summary>
    public IReadOnlyList<Entry> Read()
    {
        lock (gate) return Load().GetValueOrDefault(ImmutableList<Entry>.Empty);
    }

    // A FILE THAT COULD NOT BE READ IS NOT SAVED OVER, as in PendingComments: a read can fail for a moment (a virus scanner
    // holding the file), and saving what Add or Remove made of "nothing" would drop every other nudge in it.

    /// <summary>Records a nudge as waiting. One already recorded (by its id) is not recorded twice.</summary>
    public void Add(Entry entry)
    {
        lock (gate)
            Load().Tap(entries =>
            {
                if (entries.All(e => e.Id != entry.Id)) Save(entries.Add(entry));
            });
    }

    /// <summary>The nudge no longer waits. An id not recorded leaves the file as it is.</summary>
    public void Remove(Guid id)
    {
        lock (gate)
            Load().Tap(entries =>
            {
                if (entries.Any(e => e.Id == id)) Save(entries.RemoveAll(e => e.Id == id));
            });
    }

    // A missing file is an empty queue; one that cannot be read or parsed is a failure (above).
    Result<ImmutableList<Entry>> Load() =>
        Result.Try(() => File.Exists(path) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path), Json) : null)
            .Map(entries => (entries ?? []).ToImmutableList())
            .TapError(e => trace?.Invoke($"watch nudges: {path} not read: {e}"));

    // Through a temporary file, so a crash mid-write leaves the old file whole. A failed write is traced, never thrown: the
    // nudge still goes, it only would not survive a restart.
    void Save(ImmutableList<Entry> entries) =>
        Result.Try(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(entries, Json));
                File.Move(temporary, path, overwrite: true);
            })
            .TapError(e => trace?.Invoke($"watch nudges: {path} not saved: {e}"));
}
