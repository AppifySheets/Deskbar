using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>A task's markdown taken apart: its text, and the images that were lines of their own in it.</summary>
public sealed record TaskMarkdown(string Text, IReadOnlyList<string> Images);

// IMAGES IN A TASK'S MARKDOWN (comments and the description). Design: docs/superpowers/specs/2026-11-24-task-images-design.md,
// "PR 1: pasting and showing images".
//
// An image Petre pastes is saved as a file under the state folder (%APPDATA%\Deskbar, or DESKBAR_APPDATA's), in
// task-images\<task id>\, and the markdown points at it with a line of its own:
//
//     ![image](task-images/<task id>/20261124-050607-089.png)
//
// The path is RELATIVE to the state folder on purpose. An absolute one would be wrong under DESKBAR_APPDATA, on another
// profile, and in the cloud task list the tasks-in-the-bar design plans for, and changing the stored form later would
// mean migrating every comment. Whatever a Claude session reads (`task list`, the briefing, a delivered comment) gets the
// absolute path instead (Expand), because a session hands it straight to its Read tool.
//
// What counts as one of OURS is deliberately narrow (IsOurs): under task-images/, forward slashes only, no "." or ".."
// segment, no spaces, and a picture extension. A comment may come from a session, so a crafted path must never make
// Deskbar show or open a file anywhere else; anything that is not ours stays the text it was written as. An image in the
// middle of a sentence is text too: only a whole line is an image.
public static class TaskImages
{
    /// <summary>The folder, under the state folder, that holds every task's images (one subfolder per task).</summary>
    public const string Folder = "task-images";

    // A whole line that is only an image: ![alt](path) or ![alt](<path>), spaces around allowed.
    static readonly Regex ImageLine = new(@"^\s*!\[(?<alt>[^\]\n]*)\]\(\s*<?(?<path>[^)<>\s]+)>?\s*\)\s*$", RegexOptions.Compiled);

    // A relative path of ours: task-images/ then segments of letters, digits, dot, dash and underscore, ending in a
    // picture extension. The "." and ".." segments the character class allows are refused separately (IsOurs).
    static readonly Regex OurPath = new(@"^task-images(/[A-Za-z0-9._-]+)+\.(png|jpe?g)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The image lines of ours taken out, in order; the rest is the text, without trailing blank lines.</summary>
    public static TaskMarkdown Split(string markdown)
    {
        var lines = Lines(markdown);
        var images = lines.Select(PathOf).Where(p => p.HasValue).Select(p => p.Value).ToArray();
        var text = string.Join("\n", lines.Where(line => PathOf(line).HasNoValue)).TrimEnd();
        return new TaskMarkdown(images.Length == 0 ? (markdown ?? "") : text, images);
    }

    /// <summary>
    /// The text, a blank line, then one image line per image in order. Images alone have no blank line in front;
    /// text alone is the text as it was.
    /// </summary>
    public static string Join(string text, IEnumerable<string> images)
    {
        var lines = images.Select(path => $"![image]({path})").ToArray();
        var body = (text ?? "").TrimEnd();
        return lines.Length == 0 ? text ?? ""
            : body.Length == 0 ? string.Join("\n", lines)
            : body + "\n\n" + string.Join("\n", lines);
    }

    /// <summary>
    /// The title of a new task made in an add box or the new-task window: the words typed, or, when only pictures were pasted
    /// (Petre: "let me add just the image without a title too"), "Picture" or "Pictures", because a task always needs a
    /// title (the bar, the briefing and `task list` all lead with it) and that one says what the task holds. Rename it
    /// later like any other. Nothing typed and nothing pasted stays empty, which the board refuses as before.
    /// </summary>
    public static string TitleFor(string text, int pictures) =>
        !string.IsNullOrWhiteSpace(text) || pictures == 0 ? text ?? "" : pictures == 1 ? "Picture" : "Pictures";

    /// <summary>
    /// Whether a task's title is still the stand-in <see cref="TitleFor"/> gave a task of pictures alone: "Picture" or
    /// "Pictures", with at least one picture in the description to say what the work is. Task a662f8c3 (Petre: "when a
    /// task is just a picture, give it a title yourself"): the Claude session on such a task reads the picture and names
    /// the work, because "Picture" says nothing in the bar or in `task list` once there are two of them. Text added to
    /// the description later does not change the answer: the title is still the stand-in, and the session can use both.
    /// </summary>
    public static bool HasStandInTitle(string title, string description) =>
        title.Trim() is "Picture" or "Pictures" && Split(description).Images.Count > 0;

    /// <summary>Whether a relative path is one of Deskbar's own task images (see the header for why so narrow).</summary>
    public static bool IsOurs(string relative) =>
        OurPath.IsMatch(relative ?? "") && relative!.Split('/').All(segment => segment is not ("." or ".."));

    /// <summary>
    /// The relative path a new image gets: named by the moment it was saved, in universal time to the millisecond, with
    /// "-index" for the second and later images saved together, so one save never names two files alike.
    /// </summary>
    public static string RelativeFor(Guid taskId, DateTimeOffset at, int index, bool jpeg) =>
        $"{Folder}/{taskId}/{at.UtcDateTime:yyyyMMdd-HHmmss-fff}{(index > 0 ? $"-{index}" : "")}.{(jpeg ? "jpg" : "png")}";

    /// <summary>The absolute path of one of ours under the state folder, or none for anything else.</summary>
    public static Maybe<string> Resolve(string relative, string stateDir) =>
        IsOurs(relative) ? Path.Combine([stateDir, .. relative.Split('/')]) : Maybe<string>.None;

    /// <summary>The markdown with every image line of ours pointing at its absolute path, for a session to read.</summary>
    public static string Expand(string markdown, string stateDir) =>
        string.Join("\n", Lines(markdown).Select(line =>
            ImageLine.Match(line) is { Success: true } m && Resolve(m.Groups["path"].Value, stateDir) is { HasValue: true } path
                ? $"![{m.Groups["alt"].Value}](<{path.Value}>)"
                : line));

    // A whole line that is only an image, for Compact: like ImageLine, but a path in angle brackets may hold spaces,
    // because an absolute Windows path can (C:\Users\Jane Doe\...). Either alternative fills the one "path" group.
    static readonly Regex AnyImageLine = new(
        @"^\s*!\[(?<alt>[^\]\n]*)\]\(\s*(?:<(?<path>[^<>\n]+)>|(?<path>[^)<>\s]+))\s*\)\s*$", RegexOptions.Compiled);

    /// <summary>
    /// Expand run backwards, for markdown a Claude session or the manager writes (task 98f5441f): every image line whose
    /// path is an absolute one inside the state folder's task-images (as `task list` and the briefing hand them out, in
    /// angle brackets or bare, with either slash, or as a file:/// URL) is stored in the relative form again, so it shows
    /// as a thumbnail like a pasted picture instead of a line of text. The manager quoting a picture the user pasted on
    /// its page into a new task's description is the case that asked for it (task dafcfa83's description). Anything
    /// else, a path outside task-images, one climbing out with "..", another drive, a URL, stays the text it was written
    /// as, and markdown with nothing to change comes back exactly as given (its line ends included).
    /// </summary>
    public static string Compact(string markdown, string stateDir)
    {
        var lines = Lines(markdown);
        var compacted = lines.Select(line =>
            AnyImageLine.Match(line) is { Success: true } m && RelativeOf(m.Groups["path"].Value, stateDir) is { HasValue: true } relative
                ? $"![{m.Groups["alt"].Value}]({relative.Value})"
                : line).ToArray();
        return compacted.SequenceEqual(lines) ? markdown ?? "" : string.Join("\n", compacted);
    }

    // The relative path of ours an absolute path names, or none. Both sides go through GetFullPath, so "." and ".."
    // segments are folded before the comparison, and GetRelativePath compares the way Windows does (no case). A path
    // that is not under the state folder comes back climbing out ("..\") or absolute (another drive), and IsOurs refuses
    // both, as it refuses anything outside task-images or that is not a picture. A malformed path or URL is simply not ours.
    static Maybe<string> RelativeOf(string path, string stateDir) =>
        Result.Try(() =>
            {
                var local = path.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? new Uri(path).LocalPath : path;
                if (!Path.IsPathFullyQualified(local)) return Maybe<string>.None;
                var relative = Path.GetRelativePath(Path.GetFullPath(stateDir), Path.GetFullPath(local)).Replace('\\', '/');
                return IsOurs(relative) ? relative : Maybe<string>.None;
            })
            .GetValueOrDefault(Maybe<string>.None);

    static string[] Lines(string markdown) => (markdown ?? "").Replace("\r\n", "\n").Split('\n');

    // The relative path of an image line of ours, or none for any other line.
    static Maybe<string> PathOf(string line) =>
        ImageLine.Match(line) is { Success: true } m && IsOurs(m.Groups["path"].Value) ? m.Groups["path"].Value : Maybe<string>.None;
}
