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
/// A session's subagents write their calls to their own files, <c>&lt;transcript without .jsonl&gt;\subagents\*.jsonl</c>
/// (measured, see TranscriptMark), and those count as the session's. Safe to call from any one thread at a time; the
/// cost scan runs one at a time off the UI thread.
/// </remarks>
public sealed class UsageReader
{
    sealed record Seen(string Transcript, long Offset, IReadOnlyList<UsageCall> Calls);

    readonly ConcurrentDictionary<string, Seen> files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The calls of a session: its transcript's and its subagents', each once.</summary>
    public IReadOnlyList<UsageCall> CallsOf(string transcript) =>
        FilesOf(transcript).SelectMany(file => Read(transcript, file)).DistinctBy(call => call.Key).ToArray();

    /// <summary>
    /// The calls of the transcript file alone, its subagents' left out: what the session's own context holds, which is
    /// what a resume reloads (a subagent's cache is its own). Usage pacing step 2 keeps each session's last call from it.
    /// </summary>
    public IReadOnlyList<UsageCall> OwnCallsOf(string transcript) => Read(transcript, transcript);

    /// <summary>
    /// Lets go of every call made before <paramref name="cutoff"/>, keeping each file's read position, so a reader that
    /// only ever needs the recent hours (the usage pacing's dead reckoning) does not hold a long transcript's whole history.
    /// </summary>
    public void ForgetBefore(DateTimeOffset cutoff) =>
        files.Where(entry => entry.Value.Calls.Any(call => call.At < cutoff)).ToList()
            .ForEach(entry => files[entry.Key] = entry.Value with { Calls = entry.Value.Calls.Where(call => call.At >= cutoff).ToArray() });

    /// <summary>Forgets every file that does not belong to one of these transcripts.</summary>
    public void Retain(IReadOnlySet<string> transcripts) =>
        files.Where(entry => !transcripts.Contains(entry.Value.Transcript)).ToList()
            .ForEach(entry => files.TryRemove(entry.Key, out _));

    // The session's files: its transcript, its subagents' files on disk, and those read before that are gone since (Read
    // keeps what was read from a gone file). A folder that vanishes while it is listed lists as empty.
    IEnumerable<string> FilesOf(string transcript)
    {
        var subagents = Path.Combine(Path.GetDirectoryName(transcript) ?? "", Path.GetFileNameWithoutExtension(transcript), "subagents");
        IReadOnlyList<string> OnDisk()
        {
            try
            {
                return Directory.Exists(subagents) ? Directory.EnumerateFiles(subagents, "*.jsonl").ToArray() : [];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return [];
            }
        }
        return new[] { transcript }.Concat(OnDisk())
            .Concat(files.Where(entry => string.Equals(entry.Value.Transcript, transcript, StringComparison.OrdinalIgnoreCase)).Select(entry => entry.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    // The file's calls: the ones read before plus those in the whole lines appended since. A file that is gone keeps what
    // was read from it, which still counts for its session (the stored cost never shrinks anyway, TaskBoard.RecordCosts).
    IReadOnlyList<UsageCall> Read(string transcript, string file)
    {
        var had = files.TryGetValue(file, out var seen) ? seen : new Seen(transcript, 0, []);
        var length = File.Exists(file) ? new FileInfo(file).Length : had.Offset;
        var from = length < had.Offset ? new Seen(transcript, 0, []) : had;
        if (length == from.Offset)
            return from.Calls;
        var (lines, read) = WholeLinesFrom(file, from.Offset);
        var now = new Seen(transcript, from.Offset + read, [.. from.Calls, .. ClaudeUsage.CallsOf(lines)]);
        files[file] = now;
        return now.Calls;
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
