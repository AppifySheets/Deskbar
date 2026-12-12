using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>A comment's markdown with its attached files taken out: the text, and the files' full paths in order.</summary>
public sealed record TaskAttachments(string Text, IReadOnlyList<string> Files);

// FILES ATTACHED TO A COMMENT (Deskbar-reports #11, "I want to be able to add documents from my computer").
//
// A file dropped on a comment box, pasted with Ctrl+V after a copy in Explorer, or picked with the box's paperclip is
// attached BY ITS PATH: nothing is copied. The user, when asked how files should be kept: "those files are only paths,
// because they're locally stored". So a comment carries one line per file, on a line of its own:
//
//     [invoice-march.pdf](<C:\Users\me\Documents\invoice-march.pdf>)
//
// That is an ordinary markdown link, so a Claude session reading the comment (a delivered comment, `task list`, the
// briefing) gets the full path and the file's type from its extension, and reads it with its own tools. The tasks
// panel draws such a line as a chip (name, type, size) instead of text. The trade-off of keeping paths is that a file
// moved or deleted after the comment was posted is gone from the comment too: its chip says so, and nothing breaks.
//
// Pictures are not files here: a dropped PNG or JPEG is still a picture, copied under task-images and shown as a
// thumbnail (TaskImages), because a thumbnail needs a file Deskbar keeps. Their lines come after the file lines.
//
// What counts as an attachment line is narrow, because a comment may come from a session, which may have read something
// hostile: only a WHOLE line that is a link in angle brackets to a path on a drive of this machine (IsOurs: no share,
// which would make Windows sign in to someone's server, no second colon, no ".." segment), so anything else stays the
// text it was written as. The chip shows the file name from the path, never the link's label, so a label cannot dress one
// file up as another. What a click does is Plan's call (below), which leans on FileLink's rules.
public static class TaskFiles
{
    // A whole line that is only a link to an address in angle brackets: [label](<address>), spaces around allowed.
    static readonly Regex FileLine = new(@"^\s*\[(?<label>[^\]\n]*)\]\(\s*<(?<path>[^<>\n]+)>\s*\)\s*$", RegexOptions.Compiled);

    // The types a click OPENS on a chip in the user's own comment, beyond FileLink's list (pages, pictures, PDFs, plain
    // text), which opens for anyone. It is a list of what opens, not of what is dangerous, for FileLink's reason: a type
    // nobody thought of is only shown in Explorer, the harmless side to be wrong on (the review of this change found a
    // dozen runnable types a blocklist had missed). Here: Office's and OpenDocument's macro-free documents (the old
    // .doc, .xls and .ppt, and the "m" formats, can carry macros and are shown instead), archives, which Explorer opens
    // as folders, and sound and video. "Own" is only a hint, since anything that posts without naming a session posts
    // as the user (a hook, a script), so nothing on this list may run code when opened.
    static readonly IReadOnlySet<string> OwnOpens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".docx", ".xlsx", ".pptx", ".odt", ".ods", ".odp", ".rtf",
        ".zip",
        ".mp3", ".wav", ".m4a", ".flac", ".mp4", ".mov", ".mkv", ".avi", ".webm",
    };

    /// <summary>The attachment lines taken out, in order; the rest is the text, without trailing blank lines.</summary>
    public static TaskAttachments Split(string markdown)
    {
        var lines = (markdown ?? "").Replace("\r\n", "\n").Split('\n');
        var files = lines.Select(PathOf).Where(p => p.HasValue).Select(p => p.Value).ToArray();
        return files.Length == 0
            ? new TaskAttachments(markdown ?? "", [])
            : new TaskAttachments(string.Join("\n", lines.Where(line => PathOf(line).HasNoValue)).TrimEnd(), files);
    }

    /// <summary>
    /// The text, a blank line, then one attachment line per file in order. Files alone have no blank line in front; text
    /// alone is the text as it was. A path that is not one of ours (see the header) is left out rather than written as
    /// a line the panel would show as text.
    /// </summary>
    public static string Join(string text, IEnumerable<string> files)
    {
        var lines = files.Where(IsOurs).Select(LineFor).ToArray();
        var body = (text ?? "").TrimEnd();
        return lines.Length == 0 ? text ?? ""
            : body.Length == 0 ? string.Join("\n", lines)
            : body + "\n\n" + string.Join("\n", lines);
    }

    /// <summary>Whether a full path can be an attachment: on a drive of this machine, as Windows writes it (see the header).</summary>
    /// <remarks>
    /// Checked by hand rather than through a Uri, which would cut a name at "#" or read "%20" as a space, and a file may
    /// be called either. The rules are FileLink's for a link to a local file: a drive letter and its root, no second
    /// colon (a stream hidden inside a file), nothing a path cannot hold (a quote would end the argument Explorer gets),
    /// and backslashes only, as Explorer and the file picker hand paths over. A "." or ".." segment is refused, so the
    /// path a chip names is the path a click acts on.
    /// </remarks>
    public static bool IsOurs(string path) =>
        path is { Length: > 3 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'
        && path.IndexOf(':', 2) < 0 && path.IndexOfAny(['"', '<', '>', '|', '*', '?', '/']) < 0 && !path.Any(char.IsControl)
        && path[3..].Split('\\').All(segment => segment.Length > 0 && segment.Trim() is not ("." or ".."));

    /// <summary>The name a chip shows: the file's or folder's own name, from the path.</summary>
    public static string NameOf(string path) =>
        Path.GetFileName(path.TrimEnd('\\', '/')) is { Length: > 0 } name ? name : path;

    /// <summary>
    /// The short type a chip shows under the name: "Folder", the extension in capitals ("PDF", "DOCX"), or "File" for one
    /// without an extension.
    /// </summary>
    public static string KindOf(string path, bool folder) =>
        folder ? "Folder"
        : Path.GetExtension(path) is { Length: > 1 } extension ? extension[1..].ToUpperInvariant()
        : "File";

    /// <summary>A size as a chip shows it: bytes, KB or MB, one decimal from 10 MB down to 1 MB.</summary>
    public static string SizeOf(long bytes) =>
        bytes < 1024 ? $"{bytes} B"
        : bytes < 1024 * 1024 ? $"{Math.Max(1, bytes / 1024)} KB"
        : bytes < 10L * 1024 * 1024 ? (bytes / (1024.0 * 1024)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " MB"
        : $"{bytes / (1024 * 1024)} MB";

    /// <summary>
    /// What a click on an attached file's chip does. FileLink.Plan decides, as for any file link (a page, picture, PDF or
    /// text file opens, a folder opens in Explorer, anything else is shown in Explorer); in the user's own comment
    /// (<paramref name="own"/>) the documents, archives and media of OwnOpens open in their own program too. A path that is gone opens the nearest
    /// folder above it in both cases.
    /// </summary>
    public static (FileLinkAction Action, string Path) Plan(string path, bool own, Func<string, bool> fileExists, Func<string, bool> folderExists) =>
        own && OwnOpens.Contains(Path.GetExtension(path)) && !folderExists(path) && fileExists(path)
            ? (FileLinkAction.Open, path)
            : FileLink.Plan(path, fileExists, folderExists);

    // The line a file is written as. The label is the file's name with square brackets swapped for round ones, which the
    // line's own pattern could not hold; only Claude reads the label (the chip shows the name from the path).
    static string LineFor(string path) => $"[{NameOf(path).Replace('[', '(').Replace(']', ')')}](<{path}>)";

    // The full path of an attachment line, or none for any other line.
    static Maybe<string> PathOf(string line) =>
        FileLine.Match(line) is { Success: true } m && IsOurs(m.Groups["path"].Value) ? m.Groups["path"].Value : Maybe<string>.None;
}
