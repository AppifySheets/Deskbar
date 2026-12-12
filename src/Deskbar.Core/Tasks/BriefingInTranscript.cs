using System.Text;
using System.Text.Json;

namespace Deskbar.Core.Tasks;

// WHETHER A RESUMED SESSION STILL HOLDS ITS START BRIEFING (task c1c79bff, "spend fewer tokens", pick 4, 2026-12-12).
//
// Why. Every SessionStart gets the start briefing (SessionBriefing.Start), close to its 9,800 character cap, and most
// of it is the same list of `task` commands every time. A resume that was not compacted since its last briefing still
// has that copy in its conversation: Claude Code reloads the transcript's hook attachments with the rest of it and sends
// them again (seen in a transcript's api-request-blob lines, where earlier SessionStart:resume texts went out with the
// resumed request). Measured 12-01/12-02: 151 resumes in a day, each writing the whole briefing to the cache again.
// So such a resume gets the briefing's own-task part and family only, and a line pointing at the earlier copy
// (SessionBriefing.Start, `held`).
//
// What counts as holding it. Read from the END of the transcript backwards, the first of these decides:
//   * a compaction boundary: the conversation was replaced by a summary, which does not carry the commands. False.
//   * a FULL briefing of this session's: a SessionStart hook output naming this session's id (a forked copy's inherited
//     briefing names another) and carrying the commands' digest line (SessionBriefing.DigestLine). True only if its
//     digest is today's (a Deskbar release since may have changed the commands or the rules, review of the branch) and
//     it is on the conversation's live chain (below).
//   * a held briefing (the marker, no digest line) is passed over: the full one it pointed at is further back.
// THE LIVE CHAIN (review of the branch). A transcript is a tree linked by parentUuid, and a /rewind leaves the old branch
// in the file. So the briefing must be an ancestor of the last non-sidechain line: walked back through the parentUuid
// links of the lines read. Measured on 214 recent transcripts with a briefing since their last boundary: the walk reached
// it in all of them, so the check costs no savings in practice and only refuses a real rewind.
// Anything unreadable, or nothing decided within MaxBack bytes from the end, answers false: the full briefing is always
// the safe answer.
//
// COST. This runs on the control pipe's turn (the UI thread), so it reads backwards in chunks and stops at the first
// deciding line, usually the last resume's briefing, close to the end. MaxBack bounds a transcript where none is near.
public static class BriefingInTranscript
{
    const int Chunk = 256 * 1024;
    const long MaxBack = 8L * 1024 * 1024;

    static readonly byte[] BoundaryTag = "\"subtype\":\"compact_boundary\""u8.ToArray();
    static readonly byte[] HookTag = "\"hookEvent\":\"SessionStart\""u8.ToArray();
    static readonly byte[] DigestTag = Encoding.UTF8.GetBytes(SessionBriefing.DigestPrefix);

    public static bool StillHeld(string? path, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            if (!File.Exists(path)) return false;
            // ReadWrite sharing, because Claude Code has the transcript open and is still appending to it.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return StillHeld(Backwards(stream), sessionId);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    // The rule on the transcript's lines, NEWEST FIRST. Plain byte matches for the tags (all ASCII, and Claude Code writes
    // compact JSON); a request blob that quotes a briefing carries no hookEvent, so it does not count. Each line's uuid,
    // parentUuid and isSidechain are read for the live-chain walk.
    public static bool StillHeld(IEnumerable<byte[]> newestFirst, string sessionId)
    {
        var marker = Encoding.UTF8.GetBytes(SessionBriefing.IntroMarker(sessionId));
        var current = Encoding.UTF8.GetBytes(SessionBriefing.DigestLine(sessionId));
        var parents = new Dictionary<string, string?>();
        string? leaf = null;
        foreach (var line in newestFirst)
        {
            var span = line.AsSpan();
            if (span.IndexOf(BoundaryTag) >= 0) return false;
            var (uuid, parent, sidechain) = Links(line);
            if (uuid is not null)
            {
                parents.TryAdd(uuid, parent);
                if (!sidechain) leaf ??= uuid;
            }
            if (span.IndexOf(HookTag) < 0 || span.IndexOf(marker) < 0 || span.IndexOf(DigestTag) < 0) continue;
            // This session's latest FULL briefing decides: today's commands, and on the live chain.
            return span.IndexOf(current) >= 0 && uuid is not null && OnChain(parents, leaf, uuid);
        }
        return false;
    }

    // The same rule on text lines, oldest first (the tests' form).
    public static bool StillHeld(IReadOnlyList<string> oldestFirst, string sessionId) =>
        StillHeld(oldestFirst.Reverse().Select(Encoding.UTF8.GetBytes), sessionId);

    // Whether `target` is `leaf` or one of its ancestors, through the parent links of the lines read.
    static bool OnChain(IReadOnlyDictionary<string, string?> parents, string? leaf, string target)
    {
        var seen = new HashSet<string>();
        for (var at = leaf; at is not null && seen.Add(at); at = parents.GetValueOrDefault(at))
            if (at == target) return true;
        return false;
    }

    // A line's top-level uuid, parentUuid and isSidechain, skipping every other value unread. Not JSON, or a line with
    // no uuid (a request blob, a snapshot): no links.
    static (string? Uuid, string? Parent, bool Sidechain) Links(byte[] line)
    {
        try
        {
            var reader = new Utf8JsonReader(line);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return (null, null, false);
            string? uuid = null, parent = null;
            var sidechain = false;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                var name = reader.GetString();
                reader.Read();
                switch (name)
                {
                    case "uuid" when reader.TokenType == JsonTokenType.String: uuid = reader.GetString(); break;
                    case "parentUuid" when reader.TokenType == JsonTokenType.String: parent = reader.GetString(); break;
                    case "isSidechain" when reader.TokenType is JsonTokenType.True: sidechain = true; break;
                    default: reader.Skip(); break;
                }
            }
            return (uuid, parent, sidechain);
        }
        catch (JsonException)
        {
            return (null, null, false);
        }
    }

    // The file's lines from the last to the first, read in chunks from the end, at most MaxBack bytes. Lines are split
    // on '\n' bytes, which never occur inside a UTF-8 sequence; a trailing '\r' is harmless to the byte matches.
    static IEnumerable<byte[]> Backwards(FileStream stream)
    {
        var end = stream.Length;
        var carry = Array.Empty<byte>();
        while (end > 0 && stream.Length - end < MaxBack)
        {
            var size = (int)Math.Min(Chunk, end);
            end -= size;
            var data = new byte[size + carry.Length];
            stream.Seek(end, SeekOrigin.Begin);
            stream.ReadExactly(data, 0, size);
            carry.CopyTo(data, size);
            var stop = data.Length;
            for (var at = stop - 1; at >= 0; at--)
            {
                if (data[at] != (byte)'\n') continue;
                if (stop - at > 1) yield return data[(at + 1)..stop];
                stop = at;
            }
            carry = data[..stop];
        }
        if (end == 0 && carry.Length > 0) yield return carry;
    }
}
