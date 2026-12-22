using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// A HOSTED SESSION'S TRANSCRIPT, MIRRORED ON THE CLIENT (remote sessions step 6, design
// docs/superpowers/specs/2026-12-07-remote-sessions-design.md, "Transcripts, chat and costs").
//
// A session that runs on the paired server writes its transcript there, so until now the task's page on this PC showed none
// of its steps, its Terminal tab had nothing to draw and its cost was nothing. Claude Code's .jsonl transcripts only grow, so
// the client asks for what it does not have yet (TranscriptWant, the length of each file it holds) and the server answers
// with the bytes past those lengths (TranscriptParts). Subagents' transcripts come along: Claude Code writes them beside the
// session's own, under <session id>\subagents (a Workflow run's agents and the record of its compactions' calls deeper, SubagentFiles). The cost reads all
// of them there, the page's progress panel the subagents'.
//
// The client keeps the files in the server's own layout, under one folder per server (HostedTranscripts in the app:
// %LOCALAPPDATA%\Deskbar\remote\<server id>\projects\<project>\<session>.jsonl), so every reader that is handed the main
// file's path finds the subagents where it would on the server, and none of the readers had to change.
//
// The server says the file's path under its projects folder. The client writes only paths that IsSafe accepts for the session
// it asked about, and checks the result stays under that server's folder: a paired server is trusted with sessions, not with
// this PC's disk.
//
// Pure apart from the files it is pointed at, so the whole round trip is tested in Core with temporary folders.
public static class TranscriptMirror
{
    // The most file bytes one answer carries. Base64 makes it 4/3 bigger, about 512 KB, well under the link's 1 MB frame
    // (LinkWire.MaxFrame) with the JSON around it. A long transcript catches up in several asks, one after another.
    public const int Budget = 384 * 1024;

    const string Extension = ".jsonl";

    // Characters no path part may have, on any OS: Path.GetInvalidFileNameChars is only "/" and NUL on Linux, and the server
    // may be a Linux host one day while the file lands on Windows.
    static readonly char[] Forbidden = ['/', '\\', ':', '*', '?', '"', '<', '>', '|'];

    /// <summary>
    /// Whether a file name from the server is one the client may write for this session: "&lt;project&gt;/&lt;session&gt;.jsonl",
    /// "&lt;project&gt;/&lt;session&gt;/subagents/&lt;name&gt;.jsonl", or a Workflow agent's
    /// "&lt;project&gt;/&lt;session&gt;/subagents/workflows/&lt;run id&gt;/&lt;name&gt;.jsonl", or the record of its compactions' calls,
    /// "&lt;project&gt;/&lt;session&gt;/subagents/model-calls/&lt;name&gt;.jsonl.record", every part a plain name (no "..", no
    /// separator, no drive).
    /// </summary>
    public static bool IsSafe(string file, string sessionId) =>
        Plain(sessionId) && file.Split('/') switch
        {
            [var project, var main] => Plain(project) && main == sessionId + Extension,
            [var project, var session, SubagentFiles.Folder, var name] =>
                Plain(project) && session == sessionId && Plain(name) && name.EndsWith(Extension, StringComparison.Ordinal),
            [var project, var session, SubagentFiles.Folder, SubagentFiles.Workflows, var run, var name] =>
                Plain(project) && session == sessionId && Plain(run) && Plain(name) && name.EndsWith(Extension, StringComparison.Ordinal),
            [var project, var session, SubagentFiles.Folder, SubagentFiles.ModelCalls, var name] =>
                Plain(project) && session == sessionId && Plain(name) && name.EndsWith(SubagentFiles.RecordExtension, StringComparison.Ordinal),
            _ => false,
        };

    /// <summary>Whether a session id is one a file may be named after: a plain name, no separator, no device (SessionMove).</summary>
    public static bool IsSessionId(string sessionId) => Plain(sessionId);

    static bool Plain(string part) =>
        part.Length is > 0 and <= 255 && part is not "." and not ".."
        && part.IndexOfAny(Forbidden) < 0 && !part.Any(char.IsControl) && part.Trim() == part && !part.EndsWith('.')
        && !Device(part);

    // Windows' reserved device names, with or without an extension ("COM1.jsonl" opens the serial port on Windows 10), so a
    // server cannot make this PC write to a device (review of step 6, finding 5).
    static readonly HashSet<string> Devices = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", .. Enumerable.Range(0, 10).SelectMany(n => new[] { $"COM{n}", $"LPT{n}" }),
            "COM\u00B9", "COM\u00B2", "COM\u00B3", "LPT\u00B9", "LPT\u00B2", "LPT\u00B3"],
        StringComparer.OrdinalIgnoreCase);

    static bool Device(string part) => Devices.Contains(part.Split('.')[0].TrimEnd());

    // Base64url (see TranscriptPart): plain base64 with "+" and "/" swapped for "-" and "_", padding kept.
    public static string Encode(ReadOnlySpan<byte> bytes) => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_');

    public static byte[] Decode(string data) => Convert.FromBase64String(data.Replace('-', '+').Replace('_', '/'));

    // ---- the server's side ----

    /// <summary>
    /// The session's files, as names under the projects folder (the folder above the main transcript's project folder): the
    /// main transcript first, then its subagents' in name order, with its Workflow agents' when <paramref name="workflows"/>
    /// and the record of its compactions' calls when <paramref name="modelCalls"/> says the client takes them
    /// (TranscriptWant.Workflows, ModelCalls). Only files that exist.
    /// </summary>
    public static IReadOnlyList<(string File, string Path)> FilesOf(string mainPath, string sessionId, bool workflows, bool modelCalls)
    {
        var project = Path.GetFileName(Path.GetDirectoryName(mainPath) ?? "");
        var main = File.Exists(mainPath) ? [($"{project}/{sessionId}{Extension}", mainPath)] : Array.Empty<(string, string)>();
        var subagents = Helpers(mainPath)
            .Where(f => workflows || !f.File.Contains($"/{SubagentFiles.Folder}/{SubagentFiles.Workflows}/", StringComparison.Ordinal))
            .Where(f => modelCalls || !f.File.Contains($"/{SubagentFiles.Folder}/{SubagentFiles.ModelCalls}/", StringComparison.Ordinal))
            .OrderBy(f => f.File, StringComparer.Ordinal);
        return main.Concat(subagents).Where(f => IsSafe(f.Item1, sessionId)).ToList();
    }

    // The helper agents' files of the session with this main transcript, each with its name under the projects folder ("/"
    // between the parts). The main transcript need not exist.
    static IEnumerable<(string File, string Path)> Helpers(string mainPath)
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(mainPath)) ?? "";
        return SubagentFiles.Of(mainPath).Select(path => (Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), path));
    }

    /// <summary>
    /// The answer to a TranscriptWant: for each file of the session, the bytes past what the client holds, the main transcript
    /// first, at most <paramref name="budget"/> bytes in all. A file shorter on the server than the client says (replaced)
    /// is sent again from 0. More when some bytes were held back.
    /// </summary>
    public static TranscriptParts Read(TranscriptWant want, string mainPath, int budget = Budget)
    {
        var have = want.Have.GroupBy(h => h.File, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Max(h => h.Length), StringComparer.Ordinal);
        var parts = new List<TranscriptPart>();
        var left = (long)budget;
        var more = false;
        foreach (var (file, path) in FilesOf(mainPath, want.SessionId, want.Workflows, want.ModelCalls))
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var held = have.GetValueOrDefault(file);
            var from = held > length ? 0 : held;
            if (from == length) continue;
            if (left == 0)
            {
                more = true;
                continue;
            }
            var count = (int)Math.Min(length - from, left);
            var bytes = new byte[count];
            stream.Seek(from, SeekOrigin.Begin);
            stream.ReadExactly(bytes);
            parts.Add(new TranscriptPart(file, from, Encode(bytes)));
            left -= count;
            more |= from + count < length;
        }
        return new TranscriptParts(want.Ask, want.TaskId, want.SessionId, parts.ToValueList(), more, null);
    }

    // ---- the client's side ----

    /// <summary>What the client holds of a session under one server's projects folder, to ask past (TranscriptWant.Have).</summary>
    public static IReadOnlyList<TranscriptHave> HaveIn(string root, string sessionId)
    {
        if (!Directory.Exists(root) || !Plain(sessionId)) return [];
        return Directory.EnumerateDirectories(root)
            .SelectMany(project =>
            {
                var name = Path.GetFileName(project);
                var main = Path.Combine(project, sessionId + Extension);
                return (File.Exists(main) ? [new TranscriptHave($"{name}/{sessionId}{Extension}", new FileInfo(main).Length)] : Array.Empty<TranscriptHave>())
                    .Concat(Helpers(main).Where(f => IsSafe(f.File, sessionId))
                        .Select(f => new TranscriptHave(f.File, new FileInfo(f.Path).Length)));
            })
            .ToList();
    }

    /// <summary>
    /// The session's main transcript in the mirror, the most recently written when the server's answer named more than one
    /// project folder over the session's life (it went on into a worktree). None until its first bytes came.
    /// </summary>
    public static Maybe<string> MainIn(string root, string sessionId)
    {
        if (!Directory.Exists(root) || !Plain(sessionId)) return Maybe<string>.None;
        return Directory.EnumerateDirectories(root)
            .Select(project => Path.Combine(project, sessionId + Extension))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .TryFirst();
    }

    /// <summary>
    /// Writes one part into the mirror under <paramref name="root"/> (one server's projects folder). Appended when it starts
    /// where the file ends; the file started again when it starts at 0 (the server's file was replaced, or two answers to
    /// one ask crossed, which writes the same bytes again); skipped, as None, when it starts anywhere else (a late answer to
    /// an older ask, whose bytes this file already has or which would leave a gap). The file's length afterwards otherwise.
    /// A name IsSafe refuses, or one that would land outside the root, is a failure and nothing is written.
    /// </summary>
    public static Result<Maybe<long>> Apply(string root, string sessionId, TranscriptPart part)
    {
        if (!IsSafe(part.File, sessionId)) return Result.Failure<Maybe<long>>($"refused the file name {part.File}");
        var full = Path.GetFullPath(Path.Combine(root, part.File.Replace('/', Path.DirectorySeparatorChar)));
        var under = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(under, StringComparison.OrdinalIgnoreCase)) return Result.Failure<Maybe<long>>($"refused the file name {part.File}");
        byte[] bytes;
        try
        {
            bytes = Decode(part.Data);
        }
        catch (FormatException)
        {
            return Result.Failure<Maybe<long>>($"unreadable bytes for {part.File}");
        }
        var held = File.Exists(full) ? new FileInfo(full).Length : 0;
        if (part.Offset != held && part.Offset != 0) return Maybe<long>.None;
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        // Readers (the page's chat, the terminal tab, the cost) may hold the file open for reading at the same moment.
        using var stream = new FileStream(full, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        if (part.Offset == 0) stream.SetLength(0);
        stream.Seek(part.Offset, SeekOrigin.Begin);
        stream.Write(bytes);
        return Maybe.From(stream.Length);
    }
}
