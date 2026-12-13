using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Remote;

// TASK PICTURES FOR A SESSION ON A SERVER (remote sessions design, "Pictures": docs/superpowers/specs/2026-12-07-remote-sessions-design.md).
//
// A picture pasted into a task is a file under the client's state folder, task-images\<task id>\<name>.png, and whatever a
// session reads (the briefing, `task show`, a delivered comment) names it by its ABSOLUTE path on the client (TaskImages.
// Expand). A session hosted on a server got that path and could not read it: the file was on the other PC (three tasks on
// 2026-12-13 asked for the screenshot in words). So:
//
//   1. The client, before it sends a message whose text can name a picture (CarriedTexts: StartHosted, HostedAct, HostedTask,
//      ProxyReply), finds the pictures of its own state folder the text names (Named) and sends each one the server does not
//      have yet in chunks (TaskPicturePut), each answered (TaskPicturePutDone), before the message itself
//      (PictureCarryingLink). Answered chunks, not fire and forget: the server handles messages on the pool, so only an
//      answer proves the file is in place before the message that names it is read.
//   2. The server writes the picture under its OWN state folder's task-images (Stage), where the Read rule Deskbar keeps in
//      Claude Code's settings already lets its sessions read it (ClaudeHooks.ImagesRule), and rewrites the client's paths in
//      those messages' text to its own (Rewrite), for the pictures it holds.
//
// A path is named in three forms in the texts that cross: as it is (C:\Users\p\...), JSON-escaped (C:\\Users\\p\\..., `task
// show` prints JSON) and with forward slashes (a file:/// URL). The rewrite keeps the form it found, so JSON stays JSON.
// What counts as a picture is TaskImages.IsOurs (task-images/ then plain segments, a picture extension, no "." or ".."),
// so a crafted path can make the server write nowhere but under its own task-images.
public static class HostedPictures
{
    /// <summary>A picture larger than this is not carried (the message still goes, naming the client's path).</summary>
    public const long MaxBytes = 32L * 1024 * 1024;

    /// <summary>The relative paths ("task-images/...") of the pictures under <paramref name="clientFolder"/> the text names.</summary>
    public static IReadOnlyList<string> Named(string text, string clientFolder) =>
        Pattern(clientFolder).Matches(text ?? "")
            .Select(m => RelativeOf(m))
            .Where(r => r.HasValue)
            .Select(r => r.Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// The text with every client path of a picture the server holds (<paramref name="held"/>, by relative path) pointing at
    /// the server's copy under <paramref name="serverFolder"/>, in the form it was found (one backslash, two, or a slash).
    /// A server whose separator is "/" (a Linux host) gets forward slashes whatever the form. Paths of pictures it does not
    /// hold stay as they were.
    /// </summary>
    public static string Rewrite(string text, string clientFolder, string serverFolder, Func<string, bool> held, char serverSeparator) =>
        string.IsNullOrEmpty(text)
            ? text ?? ""
            : Pattern(clientFolder).Replace(text, m =>
                RelativeOf(m) is { HasValue: true } relative && held(relative.Value)
                    ? Render(ServerPath(serverFolder, relative.Value), serverSeparator == '\\' ? m.Groups["sep"].Value : "/")
                    : m.Value);

    /// <summary>The server's absolute path of one of ours under its state folder.</summary>
    public static string ServerPath(string serverFolder, string relative) =>
        Path.Combine([Path.GetFullPath(serverFolder), .. relative.Split('/')]);

    /// <summary>The texts of a message that may name a picture; none for any other message.</summary>
    public static IReadOnlyList<string> CarriedTexts(LinkMessage message) => message switch
    {
        StartHosted s => [s.Briefing, s.TaskRecord, .. s.Arguments],
        HostedAct a => [a.Text],
        HostedTask t => [t.Record],
        ProxyReply r => [r.Output],
        _ => [],
    };

    /// <summary>The message with each of the texts CarriedTexts lists put through <paramref name="map"/>.</summary>
    public static LinkMessage MapTexts(LinkMessage message, Func<string, string> map) => message switch
    {
        StartHosted s => s with
        {
            Briefing = map(s.Briefing),
            TaskRecord = map(s.TaskRecord),
            Arguments = s.Arguments.Select(map).ToValueList(),
        },
        HostedAct a => a with { Text = map(a.Text) },
        HostedTask t => t with { Record = map(t.Record) },
        ProxyReply r => r with { Output = map(r.Output) },
        _ => message,
    };

    /// <summary>
    /// The server's side of one TaskPicturePut: the chunk written into a staging file beside the picture's place (its
    /// name carries the transfer's id, so two transfers never share one), started again at offset 0, appended at its end
    /// and refused anywhere else; on the last chunk the staging file replaces the picture, so a half-written picture is
    /// never where a rewritten path points. The staged length afterwards.
    /// </summary>
    public static Result<long> Stage(string serverFolder, TaskPicturePut put)
    {
        if (!TaskImages.IsOurs(put.Relative)) return Result.Failure<long>($"refused the picture path {put.Relative}");
        byte[] bytes;
        try
        {
            bytes = TranscriptMirror.Decode(put.Data);
        }
        catch (FormatException)
        {
            return Result.Failure<long>("unreadable bytes");
        }
        var target = ServerPath(serverFolder, put.Relative);
        var staging = $"{target}.{put.Put:N}.part";
        return Result.Try(() =>
        {
            var held = File.Exists(staging) ? new FileInfo(staging).Length : 0;
            if (put.Offset != 0 && put.Offset != held)
                throw new InvalidDataException($"a chunk at {put.Offset} does not follow the {held} bytes staged");
            if (put.Offset + bytes.Length > MaxBytes) throw new InvalidDataException($"a picture over {MaxBytes} bytes");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // A new transfer of this picture: every other one's staging file is dead (the client sends one picture to a
            // server at a time, so an older transfer was cut off by a dropped link and is never finished). Without this they
            // stayed for good: 2,234 of them, 900 MB, on one server on 2026-12-13 (task 3c74b7be).
            if (put.Offset == 0) DeleteStaging(target, except: staging);
            long length;
            using (var stream = new FileStream(staging, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read | FileShare.Delete))
            {
                if (put.Offset == 0) stream.SetLength(0);
                stream.Seek(put.Offset, SeekOrigin.Begin);
                stream.Write(bytes);
                length = stream.Length;
            }
            if (put.Last) MoveIntoPlace(staging, target);
            return length;
        }, e => e.Message);
    }

    // The staged picture over its place. Replacing a file another program has open without FILE_SHARE_DELETE (a session's
    // Read, a scanner) is "Access to the path is denied" until it lets go, which on 2026-12-13 failed one picture on every
    // attempt (task 3c74b7be): a few short tries before the error goes back to the client, which tries again with its next
    // message anyway.
    static void MoveIntoPlace(string staging, string target)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(staging, target, overwrite: true);
                return;
            }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException && attempt < 4)
            {
                Thread.Sleep(250 * attempt);
            }
        }
    }

    // The staging files of a picture's transfers ({target}.{put}.part), but `except`. Best effort: one still open is left
    // for the next sweep.
    static void DeleteStaging(string target, string? except) =>
        Directory.EnumerateFiles(Path.GetDirectoryName(target)!, Path.GetFileName(target) + ".*.part")
            .Where(f => !string.Equals(f, except, StringComparison.OrdinalIgnoreCase))
            .ToList()
            .ForEach(f => Result.Try(() => File.Delete(f)));

    /// <summary>
    /// Deletes the staging files under the server's task-images last written before <paramref name="before"/>: transfers cut
    /// off by a dropped link or a restart, which nothing finishes. Run once when the server starts. The count deleted.
    /// </summary>
    public static int SweepStaging(string serverFolder, DateTime before)
    {
        var images = Path.Combine(serverFolder, TaskImages.Folder);
        if (!Directory.Exists(images)) return 0;
        return Directory.EnumerateFiles(images, "*.part", SearchOption.AllDirectories)
            .Where(f => File.GetLastWriteTimeUtc(f) < before)
            .Count(f => Result.Try(() => File.Delete(f)).IsSuccess);
    }

    /// <summary>
    /// The server's side of one TaskPictureHeld: whether its copy of the picture is the one the client asks about, the same
    /// length and the same SHA-256. False for a path that is not one of ours, a missing file, or one that cannot be read.
    /// </summary>
    public static bool Holds(string serverFolder, TaskPictureHeld held) =>
        TaskImages.IsOurs(held.Relative)
        && ServerPath(serverFolder, held.Relative) is var path
        && File.Exists(path)
        && new FileInfo(path).Length == held.Length
        && Sha256Of(path) is { HasValue: true } hash
        && string.Equals(hash.Value, held.Sha256, StringComparison.OrdinalIgnoreCase);

    // The hashes already worked out, by full path, each with the length and write time it was worked out for. Both sides ask
    // for every picture a task names on each reconnect (thousands of files, hundreds of megabytes on 2026-12-13), and a
    // picture is never rewritten in place, so each file is read once per run and not once per reconnect.
    static readonly ConcurrentDictionary<string, (long Length, DateTime Written, string Hash)> hashes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The file's SHA-256 in lowercase hex, or none when it cannot be read (gone, locked).</summary>
    public static Maybe<string> Sha256Of(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return Maybe<string>.None;
            var (length, written) = (info.Length, info.LastWriteTimeUtc);
            if (hashes.TryGetValue(path, out var known) && known.Length == length && known.Written == written) return known.Hash;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var hash = Convert.ToHexStringLower(SHA256.HashData(stream));
            hashes[path] = (length, written, hash);
            return hash;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Never cached: a file locked now can be read later (CLAUDE.md, "never cache a lookup failure").
            return Maybe<string>.None;
        }
    }

    // One separator between two parts of a path in any of the three forms. Two backslashes first, so JSON's escaped form
    // is taken whole and not as one backslash followed by a stray one.
    const string Sep = @"(?:\\\\|\\|/)";

    // The client's state folder, then task-images, then the picture's own segments. The first separator is captured as
    // "sep", the form the rewrite repeats. The path ends at its picture extension, so JSON's "\u003E" for the closing ">"
    // after it is not taken for one more segment, and JSON's "\u003C" for the "<" before it is allowed (`task show` writes
    // both: review finding 1). Not preceded by a letter or digit, so C:\x\Deskbar does not match inside
    // AC:\x\Deskbar (a "/" may precede it: file:///C:/...); not followed by a name character, so a longer name is not cut short.
    static Regex Pattern(string clientFolder)
    {
        // Each part as it is, or as JSON writes it with its default encoder (a non-ASCII name becomes \uXXXX escapes).
        // The folder as the client gave it, never through this PC's GetFullPath: on a Linux server that would make the
        // client's C:\... a path under the server's working folder. The client sends its own full path.
        var parts = clientFolder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => System.Text.Json.JsonEncodedText.Encode(part).Value is var json && json != part
                ? $"(?:{Regex.Escape(part)}|{Regex.Escape(json)})"
                : Regex.Escape(part))
            .ToArray();
        // The first separator after the first part ("C:") is the captured one; the rest are plain Sep. A folder of one part
        // (a drive's root) has no separator before task-images but that one.
        // A rooted folder (/home/p/.config/Deskbar, a test on Linux) starts with its separator, which is the captured one.
        var rooted = clientFolder.StartsWith('/') || clientFolder.StartsWith('\\');
        var folder = rooted
            ? @"(?<sep>\\\\|\\|/)" + string.Join(Sep, parts)
            : parts.Length == 1
                ? parts[0]
                : parts[0] + @"(?<sep>\\\\|\\|/)" + string.Join(Sep, parts.Skip(1));
        var beforeImages = !rooted && parts.Length == 1 ? @"(?<sep>\\\\|\\|/)" : Sep;
        return new Regex(
            @"(?:(?<=\\u003[Cc])|(?<![A-Za-z0-9._-]))" + folder + beforeImages + Regex.Escape(TaskImages.Folder) +
            @"(?<rest>(?:" + Sep + @"[A-Za-z0-9._-]+)*?" + Sep + @"[A-Za-z0-9._-]+?\.(?:png|jpe?g))(?![A-Za-z0-9._-])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    // The relative path a match names, or none when it is not one of ours (a "..", a stray extension).
    static Maybe<string> RelativeOf(Match m)
    {
        var relative = TaskImages.Folder + Regex.Replace(m.Groups["rest"].Value, Sep, "/");
        return TaskImages.IsOurs(relative) ? relative : Maybe<string>.None;
    }

    // A path with its separators written as `sep`. A Linux path keeps its leading "/" (the empty first part joins to it).
    static string Render(string path, string sep) => string.Join(sep, path.Split('\\', '/'));
}
