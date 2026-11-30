using System.Collections.Immutable;
using System.Text.Json;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// COMMENTS ON THEIR WAY TO A SESSION, KEPT ACROSS A RESTART (Deskbar task 42d9a932, "this task should have been awakened").
//
// The app's CommentWaker delivers one message at a time, in a queue that lived in memory only. Measured 2026-11-30: at
// 19:48:32 local the manager fanned "wake sleeping tasks" out to about forty tasks, each a comment of its own, and each
// delivery that compacted its session first took about 40 seconds. The user's own comment on a finished task, posted at
// 19:48:54, was fourteenth in line. At 19:52:23 Deskbar restarted for the 2.6.124 update with it still waiting, and with
// it went the user's comment and about thirty of the manager's: the thread showed them as posted, and no session ever saw
// them.
//
// So every comment (the user's own and the manager's) is written here as it joins the waker's queue, and taken out once
// the waker has finished with it: delivered, put in an inbox, given up, or failed. One the waker parks in memory to go
// later (held for a slot under the pace, or a typed skill waiting for its session) keeps its entry until then. At the
// next start the waker queues again what is still here, as long as its comment still exists on a task that is not
// closed and is younger than KeptFor. Deskbar's own held messages (nudges, notices) are not comments and are not here.
//
// The file is comment-queue.json in Deskbar's state folder. A file that is missing or cannot be read holds nothing: losing
// it only loses what the waker lost before this file existed. Safe to call from any thread.
public sealed class PendingComments(string path, Action<string>? trace = null)
{
    /// <summary>One comment waiting in the waker's queue: its task, its id and when it joined the queue.</summary>
    public sealed record Entry(Guid TaskId, Guid CommentId, DateTimeOffset At);

    /// <summary>The file's name in Deskbar's state folder.</summary>
    public const string FileName = "comment-queue.json";

    /// <summary>
    /// How old a comment may be and still be queued again at a start. A day, as long as a stranded comment is retried
    /// (CommentWaker.StrandedFor): a comment older than that answers a situation that has moved on.
    /// </summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(1);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly object gate = new();

    /// <summary>What the file holds now; empty when it is missing or unreadable.</summary>
    public IReadOnlyList<Entry> Read()
    {
        lock (gate) return Load().GetValueOrDefault(ImmutableList<Entry>.Empty);
    }

    // A FILE THAT COULD NOT BE READ IS NOT SAVED OVER (review of the branch). A read can fail for a moment (a virus scanner
    // holding the file), and saving what Add or Remove made of "nothing" would then drop every other comment in it. So
    // a failed read changes nothing; that one comment is not kept, or not taken out, which the next start sorts out.

    /// <summary>Records a comment as waiting. One already recorded is not recorded twice.</summary>
    public void Add(Entry entry)
    {
        lock (gate)
            Load().Tap(entries =>
            {
                if (entries.All(e => e.CommentId != entry.CommentId)) Save(entries.Add(entry));
            });
    }

    /// <summary>The comment no longer waits. A comment not recorded leaves the file as it is.</summary>
    public void Remove(Guid commentId)
    {
        lock (gate)
            Load().Tap(entries =>
            {
                if (entries.Any(e => e.CommentId == commentId)) Save(entries.RemoveAll(e => e.CommentId == commentId));
            });
    }

    // A missing file is an empty queue; one that cannot be read or parsed is a failure (above).
    Result<ImmutableList<Entry>> Load() =>
        Result.Try(() => File.Exists(path) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(path), Json) : null)
            .Map(entries => (entries ?? []).ToImmutableList())
            .TapError(e => trace?.Invoke($"comment queue: {path} not read: {e}"));

    // Through a temporary file, so a crash mid-write leaves the old file whole. A failed write is traced, never thrown: the
    // comment still goes, it only would not survive a restart.
    void Save(ImmutableList<Entry> entries) =>
        Result.Try(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(entries, Json));
                File.Move(temporary, path, overwrite: true);
            })
            .TapError(e => trace?.Invoke($"comment queue: {path} not saved: {e}"));
}
