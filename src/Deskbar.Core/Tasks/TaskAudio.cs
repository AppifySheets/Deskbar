using System.Globalization;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

/// <summary>One kept voice note in a task's markdown: its relative path (task-audio/...) and how long it is.</summary>
public sealed record TaskRecording(string Path, TimeSpan Duration);

/// <summary>A task's markdown taken apart: its text, and the voice notes that were lines of their own in it.</summary>
public sealed record TaskRecordings(string Text, IReadOnlyList<TaskRecording> Recordings);

// VOICE NOTES IN A TASK'S MARKDOWN (comments and the description). Design:
// docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Pieces". The twin of TaskImages, and deliberately shaped
// like it, so the two read the same and keep the same safety rules.
//
// A recording the user keeps (Manage's "Keep recordings with the task", on by default) is saved as a 16-bit PCM WAV
// under the state folder, in task-audio\<task id>\, and the markdown points at it with a line of its own:
//
//     [Recording 0:14](task-audio/<task id>/20261212-050607-089.wav)
//
// A plain markdown link rather than an image line, so anything that renders markdown without Deskbar (GitHub, a
// session's terminal) shows a readable "Recording 0:14" link instead of a broken picture. The label carries the
// duration, so the thread's play chip can show it without opening the file.
//
// The path is RELATIVE to the state folder for the reasons TaskImages gives (DESKBAR_APPDATA, another profile, the
// cloud list). Unlike a picture, a recording is never handed to a Claude session: the Claude API takes text and
// pictures, not sound, and the words of the note are already in the comment as text. So TaskService.ExpandImages,
// the one door every session-bound text goes through, Strips these lines instead of expanding them.
//
// What counts as one of OURS is as narrow as for pictures (IsOurs): under task-audio/, forward slashes only, no "." or
// ".." segment, no spaces, and the .wav extension. A comment may come from a session, so a crafted path must never make
// Deskbar play a file anywhere else; a link that is not ours stays the text it was written as. Only a whole line is a
// recording: a link in the middle of a sentence is text.
public static class TaskAudio
{
    /// <summary>The folder, under the state folder, that holds every task's recordings (one subfolder per task).</summary>
    public const string Folder = "task-audio";

    // A whole line that is only a link: [label](path) or [label](<path>), spaces around allowed. Not an image line:
    // the "!" in front is refused, so a picture is never read as a recording.
    static readonly Regex LinkLine = new(@"^\s*(?<!!)\[(?<label>[^\]\n]*)\]\(\s*<?(?<path>[^)<>\s]+)>?\s*\)\s*$", RegexOptions.Compiled);

    // A relative path of ours: task-audio/ then segments of letters, digits, dot, dash and underscore, ending in .wav.
    // The "." and ".." segments the character class allows are refused separately (IsOurs).
    static readonly Regex OurPath = new(@"^task-audio(/[A-Za-z0-9._-]+)+\.wav$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // The duration in a label: the last m:ss in it ("Recording 0:14", "Recording 12:05"). A label without one reads as
    // zero, which the chip shows as no duration rather than refusing the recording.
    static readonly Regex Clock = new(@"(?<m>\d{1,3}):(?<s>[0-5]\d)(?!.*\d:\d)", RegexOptions.Compiled);

    /// <summary>The recording lines of ours taken out, in order; the rest is the text, without trailing blank lines.</summary>
    /// <remarks>Markdown with no recording of ours comes back exactly as given, line ends included, as TaskImages.Split.</remarks>
    public static TaskRecordings Split(string markdown)
    {
        var lines = Lines(markdown);
        var recordings = lines.Select(RecordingOf).Where(r => r.HasValue).Select(r => r.Value).ToArray();
        var text = string.Join("\n", lines.Where(line => RecordingOf(line).HasNoValue)).TrimEnd();
        return new TaskRecordings(recordings.Length == 0 ? markdown ?? "" : text, recordings);
    }

    /// <summary>
    /// The markdown without its recording lines, for whatever a Claude session reads (it cannot hear them, see the
    /// header). As given when it holds none.
    /// </summary>
    public static string Strip(string markdown) => Split(markdown).Text;

    /// <summary>
    /// The text, a blank line, then one recording line per recording in order. Recordings alone have no blank line in
    /// front; text alone is the text as it was. Pictures joined before (TaskImages.Join) stay where they are: Split finds
    /// both kinds of line wherever they sit.
    /// </summary>
    public static string Join(string text, IEnumerable<TaskRecording> recordings)
    {
        var lines = recordings.Select(r => Line(r.Path, r.Duration)).ToArray();
        var body = (text ?? "").TrimEnd();
        return lines.Length == 0 ? text ?? ""
            : body.Length == 0 ? string.Join("\n", lines)
            : body + "\n\n" + string.Join("\n", lines);
    }

    /// <summary>The one markdown line of a kept recording: <c>[Recording 0:14](task-audio/&lt;task&gt;/&lt;stamp&gt;.wav)</c>.</summary>
    public static string Line(string relative, TimeSpan duration) => $"[Recording {ClockOf(duration)}]({relative})";

    /// <summary>
    /// A duration as the chip and the line show it: minutes and two-digit seconds, "0:14", "4:59", "12:05". Rounded down
    /// to the second, so a 4.9 s note reads 0:04 as the clock showed it while recording. Negative reads as 0:00.
    /// </summary>
    public static string ClockOf(TimeSpan duration)
    {
        var seconds = Math.Max(0L, (long)Math.Floor(duration.TotalSeconds));
        return $"{seconds / 60}:{seconds % 60:00}";
    }

    /// <summary>Whether a relative path is one of Deskbar's own recordings (see the header for why so narrow).</summary>
    public static bool IsOurs(string relative) =>
        OurPath.IsMatch(relative ?? "") && relative!.Split('/').All(segment => segment is not ("." or ".."));

    /// <summary>
    /// The relative path a new recording gets: named by the moment it was saved, in universal time to the millisecond,
    /// with "-index" for the second and later recordings saved together, so one save never names two files alike.
    /// </summary>
    public static string RelativeFor(Guid taskId, DateTimeOffset at, int index) =>
        $"{Folder}/{taskId}/{at.UtcDateTime:yyyyMMdd-HHmmss-fff}{(index > 0 ? $"-{index}" : "")}.wav";

    /// <summary>The absolute path of one of ours under the state folder, or none for anything else.</summary>
    public static Maybe<string> Resolve(string relative, string stateDir) =>
        IsOurs(relative) ? Path.Combine([stateDir, .. relative.Split('/')]) : Maybe<string>.None;

    static string[] Lines(string markdown) => (markdown ?? "").Replace("\r\n", "\n").Split('\n');

    // The recording a line of ours names, or none for any other line.
    static Maybe<TaskRecording> RecordingOf(string line) =>
        LinkLine.Match(line) is { Success: true } m && IsOurs(m.Groups["path"].Value)
            ? new TaskRecording(m.Groups["path"].Value, DurationIn(m.Groups["label"].Value))
            : Maybe<TaskRecording>.None;

    static TimeSpan DurationIn(string label) =>
        Clock.Match(label) is { Success: true } m
            ? TimeSpan.FromSeconds(int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) * 60
                                   + int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture))
            : TimeSpan.Zero;
}
