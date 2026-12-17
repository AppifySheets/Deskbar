using System.IO;
using System.Collections.Concurrent;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// ONE TAIL READ PER CHANGED TRANSCRIPT PER POLL, OFF THE UI THREAD (Deskbar task e01a7608, a subtask of e40b0f5f "is there
// room in deskbar to make things more asynchronous?").
//
// Several answers are read from a session's transcript tail on every poll, each with its own cache keyed by the file's
// length and write time: LastTurnError (turnErrors), HeldAfterLift (heldStops), StoppedOnLimitNote (noteStops) and
// ReapWaiting (reapStops, ClaudeSessions.MachineBusy.cs), and LastTurnCutOff (cutOffs). Heard asks them on the UI thread.
// A working session's file grows between polls, so they all missed together and the same last 256 KB was read and split
// once per answer per session per poll, on the dispatcher: an estimated 50 to 400 ms a poll with ten busy sessions.
//
// So the poll's background step (Read, the same OffThread call that runs `claude agents`) now warms the first four: for
// each open task's session whose transcript is already known (transcriptFound), it looks at the file's length and write
// time and, when any of the four caches does not hold that version, reads the tail ONCE and fills all four. Heard then
// finds those answers cached. Nothing about the answers changes, only where and how often the file is read:
//   - each answer is computed by the same Core parser the UI-thread path calls, from the same Tail, with the same "length
//     and write time BEFORE the content" rule;
//   - a cache entry for this version of the file or a newer one is never overwritten (Keep), so a warm that read an older
//     version while the UI thread stored a newer answer does not put the old one back;
//   - a file that changes between the warm and Heard (a session writing at that moment) misses as before and is read on
//     the UI thread, as every miss was; the next poll warms it again;
//   - a session the warm does not cover (no transcript found yet, a closed task's, a hosted one) is read on demand as
//     before.
//
// cutOffs is NOT warmed (review of this change, finding 1). Its verdict depends on the session as well as the file: a turn
// the Stop button ended is finished even when the tail holds no whole entry (LastTurnCutOff's fallback, session.StoppedTurn).
// Before, it was filled only when the keeper asked, which is after the session left the list, so after any Stop. Warming it
// for running sessions would freeze the "not stopped" answer of a poll before the click, and a bare `claude stop` does not
// write to the file, so that answer would outlive the stop and the keeper could resume a session Petre stopped. It is also
// cheap to leave: the keeper asks it only for sessions no longer listed, whose files have stopped growing.
//
// The caches are ConcurrentDictionary already (NoteFinished writes cutOffs off the UI thread), so filling them from the
// background is safe; transcriptFound is concurrent too.
partial class ClaudeSessions
{
    // The transcripts the warm covers, taken on the UI thread (the board and transcriptFound are read here, where they
    // change): every session of an open task whose transcript has been found. No lookup runs for a session not found yet:
    // that can sweep every project folder (TranscriptOf), and the poll's own asks still do it, spaced as before.
    IReadOnlyList<string> TailsToWarm() =>
        tasks.Board.Tasks
            .Where(task => task.IsOpen)
            .SelectMany(task => task.Sessions)
            .Where(session => !session.Hosted)
            .Select(session => transcriptFound.TryGetValue(session.Id, out var path) ? path : null)
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    // Off the UI thread, inside the poll's background step. A failure here never costs the poll its list: one file that
    // cannot be read is skipped (Heard reads it on demand, which says "no error" as before), and anything else is traced.
    void WarmTails(IReadOnlyList<string> paths, DateTimeOffset now)
    {
        try
        {
            paths.ToList().ForEach(path => WarmTail(path, now));
        }
        catch (Exception e)
        {
            trace?.Invoke($"claude sessions: warming transcript tails threw, the poll reads them on demand: {e.Message}");
        }
    }

    void WarmTail(string path, DateTimeOffset now)
    {
        try
        {
            // Length and write time BEFORE the content, as in LastTurnError: an append between the two is read next time.
            var file = new FileInfo(path);
            if (!file.Exists) return;
            var (length, written) = (file.Length, file.LastWriteTimeUtc);
            var current = Holds(turnErrors, path, length, written) && Holds(heldStops, path, length, written)
                && Holds(noteStops, path, length, written) && Holds(reapStops, path, length, written);
            if (current) return;
            var tail = Tail(path);
            Keep(turnErrors, path, length, written, ClaudeTranscript.LastTurnError(tail));
            Keep(heldStops, path, length, written, UsageLimitSigns.HeldAfterLift(tail));
            Keep(noteStops, path, length, written, UsageLimitSigns.StoppedOnNote(tail));
            // ReapWaiting caches the verdict for the moment it was read, so the poll's moment is the one to use here.
            Keep(reapStops, path, length, written, MemoryReap.Waiting(tail, now));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Not warmed: Heard reads it on demand, as every miss was read before.
        }
    }

    // Whether a cache holds this version of the file.
    static bool Holds<T>(ConcurrentDictionary<string, (long Length, DateTime Written, T Value)> cache, string path, long length, DateTime written) =>
        cache.TryGetValue(path, out var known) && known.Length == length && known.Written == written;

    // Stores an answer for this version of the file only over an entry for an OLDER version (review, finding 2): an entry
    // for this version is the same answer, and one for a newer version (the UI thread read the file after the warm looked
    // at it) must not be put back to the warm's older one. Older means written earlier, or, with the same write time (the
    // clock's resolution), shorter: a transcript only grows between writes.
    static void Keep<T>(ConcurrentDictionary<string, (long Length, DateTime Written, T Value)> cache, string path, long length, DateTime written, T value) =>
        cache.AddOrUpdate(path, (length, written, value),
            (_, old) => old.Written < written || (old.Written == written && old.Length < length) ? (length, written, value) : old);
}
