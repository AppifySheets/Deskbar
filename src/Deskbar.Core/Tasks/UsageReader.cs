using CSharpFunctionalExtensions;
using System.Collections.Concurrent;
using System.Text;

namespace Deskbar.Core.Tasks;

/// <summary>
/// Reads the API calls out of session transcripts as they grow (task b0fd7957), for the per-task cost scan in
/// ClaudeSessions. Transcripts only ever get lines appended, and a long session's file runs to tens of megabytes, so each
/// file is read once from the start and after that only from the last whole line read before: the bytes past it, up to
/// the last newline (a line still being written waits for the next scan). A file that got shorter was replaced and is read
/// again from the start. The calls found are kept in memory per file; <see cref="Retain"/> lets go of files no task needs
/// any more, so counting the transcripts of old closed tasks once does not keep them in memory for good.
/// </summary>
/// <remarks>
/// A session's subagents and the agents of its Workflow runs write their calls to their own files beside the transcript
/// (SubagentFiles says where), and those count as the session's. Safe to call from any one thread at a time; the
/// cost scan runs one at a time off the UI thread.
/// </remarks>
public sealed class UsageReader
{
    // A file read so far: whose session it belongs to, how far it was read, the calls found, and the user lines' promptIds
    // and times (ClaudeTurns.PromptsOf), from which the usage alarm tells when each of the session's turns began.
    // AfterCompaction holds the keys of the first call after each compact_boundary in the file, and Pending says a boundary
    // was read whose first call has not been written yet (it may land in the next read), for the reload storm (task 55a27e9a).
    // Launches: in a helper's file, the turns that gave it work (ClaudeTurns.LaunchesOf, report #213); none in the transcript.
    sealed record Seen(string Transcript, long Offset, IReadOnlyList<UsageCall> Calls, IReadOnlyList<TurnPrompt> Prompts,
        IReadOnlyList<string> AfterCompaction, bool Pending, IReadOnlyList<HelperLaunch> Launches)
    {
        public static Seen Empty(string transcript) => new(transcript, 0, [], [], [], false, []);
    }

    readonly ConcurrentDictionary<string, Seen> files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The calls of a session: its transcript's and its subagents', each once.</summary>
    public IReadOnlyList<UsageCall> CallsOf(string transcript) =>
        FilesOf(transcript).SelectMany(file => Read(transcript, file).Calls).DistinctBy(call => call.Key).ToArray();

    /// <summary>
    /// The calls of the transcript file alone, its subagents' left out: what the session's own context holds, which is
    /// what a resume reloads (a subagent's cache is its own). Usage pacing step 2 keeps each session's last call from it.
    /// </summary>
    public IReadOnlyList<UsageCall> OwnCallsOf(string transcript) => Read(transcript, transcript).Calls;

    /// <summary>
    /// The prompts of the session's own transcript (a subagent's lines are not its turns), as far as it has been read: what
    /// ties a call to the wake that started its turn (UsageDigest.Attributed, as the digest and the audit do). Usage watch
    /// step 1's alarm, docs/superpowers/specs/2026-11-29-usage-watch-design.md section 2.
    /// </summary>
    public IReadOnlyList<TurnPrompt> PromptsOf(string transcript) => Read(transcript, transcript).Prompts;

    /// <summary>Which of the session's turns gave its helpers their work, from the helpers' files (report #213): the other half of it.</summary>
    public IReadOnlyList<HelperLaunch> LaunchesOf(string transcript) =>
        FilesOf(transcript).SelectMany(file => Read(transcript, file).Launches).ToArray();

    /// <summary>
    /// The keys of the session's calls whose big cache write is expected work rather than a context gone cold, which the
    /// usage alarm's reload storm leaves out (Deskbar task 55a27e9a, UsageAlarm.ReloadStorm says why): every call in a
    /// subagent's file, since a subagent writes to the 5-minute cache and a parent that resumes it after a pause rewrites
    /// it whole (a compaction's own call is among them, SubagentFiles.ModelCalls), and the first call after each compaction in the transcript file, which writes the compacted context.
    /// </summary>
    public IReadOnlySet<string> RewritesOf(string transcript) =>
        FilesOf(transcript)
            .SelectMany(file => string.Equals(file, transcript, StringComparison.OrdinalIgnoreCase)
                ? Read(transcript, file).AfterCompaction
                : Read(transcript, file).Calls.Select(call => call.Key))
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Lets go of every call made before <paramref name="cutoff"/>, keeping each file's read position, so a reader that
    /// only ever needs the recent hours (the usage pacing's dead reckoning) does not hold a long transcript's whole history.
    /// Of the prompts before it, the last prompt's lines stay: a call after the cutoff may belong to a turn that began
    /// before it, and attribution needs that turn's start. The helpers' launches all stay: a helper has a few at most, and one
    /// that began before the cutoff may still be calling.
    /// </summary>
    public void ForgetBefore(DateTimeOffset cutoff) =>
        files.Where(entry => entry.Value.Calls.Any(call => call.At < cutoff) || entry.Value.Prompts.Any(p => p.At < cutoff)).ToList()
            .ForEach(entry => files[entry.Key] = entry.Value with
            {
                Calls = entry.Value.Calls.Where(call => call.At >= cutoff).ToArray(),
                Prompts = KeptPrompts(entry.Value.Prompts, cutoff),
                // Only the keys of calls still kept: the others name calls no sum reads any more.
                AfterCompaction = entry.Value.AfterCompaction
                    .Where(key => entry.Value.Calls.Any(call => call.Key == key && call.At >= cutoff)).ToArray(),
            });

    // The prompts at or after the cutoff, and every line of the last prompt that began before it.
    static IReadOnlyList<TurnPrompt> KeptPrompts(IReadOnlyList<TurnPrompt> prompts,
        DateTimeOffset cutoff) =>
        prompts.Where(p => p.At < cutoff).OrderBy(p => p.At).TryLast()
            .Match(
                last => prompts.Where(p => p.At >= cutoff || p.PromptId == last.PromptId).ToArray(),
                () => prompts.ToArray());

    /// <summary>Forgets every file that does not belong to one of these transcripts.</summary>
    public void Retain(IReadOnlySet<string> transcripts) =>
        files.Where(entry => !transcripts.Contains(entry.Value.Transcript)).ToList()
            .ForEach(entry => files.TryRemove(entry.Key, out _));

    // The session's files: its transcript, its subagents' files on disk, and those read before that are gone since (Read
    // keeps what was read from a gone file). A folder that vanishes while it is listed lists as empty.
    IEnumerable<string> FilesOf(string transcript) =>
        new[] { transcript }.Concat(SubagentFiles.Of(transcript))
            .Concat(files.Where(entry => string.Equals(entry.Value.Transcript, transcript, StringComparison.OrdinalIgnoreCase)).Select(entry => entry.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // The file's calls: the ones read before plus those in the whole lines appended since. A file that is gone keeps what
    // was read from it, which still counts for its session (the stored cost never shrinks anyway, TaskBoard.RecordCosts).
    Seen Read(string transcript, string file)
    {
        var had = files.TryGetValue(file, out var seen) ? seen : Seen.Empty(transcript);
        var length = File.Exists(file) ? new FileInfo(file).Length : had.Offset;
        if (length == had.Offset)
            return had;
        // The model-calls record is read whole each time it grew: a compaction's call is spread over lines written up to a
        // minute apart (ClaudeUsage's header), and the file is a few kilobytes.
        var record = SubagentFiles.IsRecord(file);
        var from = record || length < had.Offset ? Seen.Empty(transcript) : had;
        var (lines, read) = WholeLinesFrom(file, from.Offset);
        // Nothing readable this time: what was read of the record before still stands.
        if (record && read == 0) return had;
        // A boundary read last time whose call comes in these lines still names that call (Pending carries it over).
        var compacted = ClaudeUsage.FirstCallsAfterCompaction(lines, from.Pending);
        var now = new Seen(transcript, from.Offset + read, [.. from.Calls, .. ClaudeUsage.CallsOf(lines)],
            [.. from.Prompts, .. ClaudeTurns.PromptsOf(lines)], [.. from.AfterCompaction, .. compacted.Keys], compacted.Pending,
            [.. from.Launches, .. ClaudeTurns.LaunchesOf(lines, from.Launches)]);
        files[file] = now;
        return now;
    }

    // The whole lines past offset, and how many bytes they take. Opened with every share flag: the session is writing
    // the file and Claude Code may delete it, and neither may fail because Deskbar is reading.
    static (IReadOnlyList<string> Lines, long Read) WholeLinesFrom(string file, long offset)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(offset, SeekOrigin.Begin);
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.GetBuffer().AsSpan(0, (int)buffer.Length);
            var end = bytes.LastIndexOf((byte)'\n') + 1;
            return end == 0
                ? ([], 0)
                : (Encoding.UTF8.GetString(bytes[..end]).Split('\n', StringSplitOptions.RemoveEmptyEntries), end);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Gone or locked between the length check and the read: nothing new this time, the next scan tries again.
            return ([], 0);
        }
    }
}
