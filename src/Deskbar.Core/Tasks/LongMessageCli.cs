using System.Security.Cryptography;
using System.Text;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A MESSAGE TOO LONG FOR A COMMAND LINE GOES THROUGH A FILE (Deskbar-reports #178). A session's first message, or the one it
// is resumed with, is an argument of `claude --bg`, and Windows refuses to start a program whose whole command line passes
// 32,767 characters ("The filename or extension is too long", measured with claude.exe on 2026-12-22: 32,600 characters of
// filler started, 32,800 did not). A session moved to another machine takes up to 64K characters of unread words with it
// (SessionMove.UnreadLimit), and a stopped session is resumed with a comment as long as the user pasted, so such a resume
// failed outright. The rule lives here, so no caller cuts: the app puts it around both CLIs that start and resume sessions,
// ClaudeSessions' (this PC's own) and RemoteHosting's (the starts a paired PC sends, a session moved here among them).
//
// The whole message is written to a file on the machine the session runs on, and the session gets the message's beginning,
// a line naming the file, and its end. Both ends are kept because they are read by more than the model:
//   * the opening says which message of Deskbar's this is and which task it names (SessionBriefing.DeliveredByDeskbar,
//     TaskNamedIn), and
//   * the last line names the task of a resumed session (SessionKeeper.TaskLine, matched at the very end).
//
// THE BUDGET IS LOWER THAN WINDOWS' LIMIT, because the message is put on a command line three times: ours, then twice by
// Claude Code's daemon, whose own are longer. Seen in the process list on 2026-12-22 (claude 2.1.355):
//     claude.exe --bg-pty-host \\.\pipe\... 200 50 -- claude.exe --resume <transcript> <saved options> "<message>"
// It names claude.exe twice, a pipe, the transcript's full path and the options saved with the session, about 1,000
// characters in all where ours has a hundred. Budget leaves more than 4,000 for that.
//
// THE FILE IS UNDER task-images, the one folder outside its own that a session may read without asking: Deskbar keeps a
// Read rule on it (ClaudeHooks.ImagesRule), and a background session cannot answer a permission question. Files older than
// KeptFor are deleted when the next one is written; the session has long read them by then.
//
// ONLY `--bg`. The one-shot `-p` calls (the triage, the placement check, the usage probe) run with no tools, so they could
// not open a file, and they keep their prompts inside a budget of their own (TaskTriage.PromptBudget).
public sealed class LongMessageCli(IClaudeCli inner, string stateFolder, Action<string>? trace = null, Func<DateTimeOffset>? now = null) : IClaudeCli
{
    /// <summary>The longest command line, as <see cref="LengthOf"/> counts it, that is passed on as it is.</summary>
    public const int Budget = 28_000;

    /// <summary>
    /// How much of a long message's beginning and end the session still gets directly. Together at most 10,000 characters,
    /// so even one made of quotes alone, which double when escaped, stays inside <see cref="Budget"/>.
    /// </summary>
    public const int Head = 8_000, Tail = 2_000;

    /// <summary>How long a message's file is kept.</summary>
    public static readonly TimeSpan KeptFor = TimeSpan.FromDays(30);

    /// <summary>The folder of the files, under the state folder's task-images.</summary>
    public const string Folder = "long-messages";

    readonly string folder = Path.Combine(stateFolder, TaskImages.Folder, Folder);
    readonly Func<DateTimeOffset> clock = now ?? (() => DateTimeOffset.UtcNow);

    public async Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout)
    {
        if (!TooLong(arguments)) return await inner.Run(arguments, workingDirectory, timeout).ConfigureAwait(false);
        var message = arguments[^1];
        // A message whose file cannot be written is not sent cut: the words left out would be lost without anyone being
        // told. The failure goes to the caller, which says it on the task and keeps the words where they were.
        var saved = Save(message);
        if (saved.IsFailure) return Result.Failure<string>(saved.Error);
        trace?.Invoke($"claude cli: a message of {message.Length} characters is too long for a command line; it is in {saved.Value}");
        return await inner.Run([.. arguments.SkipLast(1), Shortened(message, saved.Value)], workingDirectory, timeout).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the call is a session's start or resume whose command line passes <see cref="Budget"/> because of its
    /// message, always the last argument. One that is long for any other reason is left to fail in Windows' words.
    /// </summary>
    public static bool TooLong(IReadOnlyList<string> arguments) =>
        arguments.Contains("--bg") && arguments[^1].Length > Head + Tail && LengthOf(arguments) > Budget;

    /// <summary>
    /// The most characters the arguments can take on a command line: each with its quotes and the space before it, and
    /// every quote and backslash escaped by one more. An upper bound (only backslashes in front of a quote are doubled).
    /// </summary>
    public static int LengthOf(IReadOnlyList<string> arguments) =>
        arguments.Sum(argument => argument.Length + 3 + argument.Count(c => c is '"' or '\\'));

    /// <summary>The message as the session gets it: its beginning, where the whole of it is, and its end.</summary>
    public static string Shortened(string message, string path)
    {
        // Neither cut falls between the halves of a surrogate pair (an emoji): a lone half is not valid text.
        var head = char.IsHighSurrogate(message[Head - 1]) ? Head - 1 : Head;
        var tail = char.IsLowSurrogate(message[^Tail]) ? Tail - 1 : Tail;
        return $"{message[..head]}\n\n[Deskbar left out {message.Length - head - tail} characters here, because the message is too long to "
               + $"pass to Claude Code in one piece. Read the whole message in {path} before you act on it.]\n\n{message[^tail..]}";
    }

    // The file is named after its content, so a start or resume that is tried twice (RunStart without the bypass flag) finds
    // its own file again. Written beside and moved into place, so a session never reads half a message.
    Result<string> Save(string message) => Result.Try(() =>
    {
        Directory.CreateDirectory(folder);
        Sweep();
        var path = Path.Combine(folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(message)))[..16] + ".md");
        var written = $"{path}.{Guid.NewGuid():N}.part";
        File.WriteAllText(written, message);
        File.Move(written, path, overwrite: true);
        return path;
    }, e => $"The message is too long for a command line ({message.Length} characters) and could not be saved to a file: {e.Message}");

    // Best effort: a file still open somewhere goes at a later sweep.
    void Sweep() =>
        Directory.EnumerateFiles(folder)
            .Where(file => File.GetLastWriteTimeUtc(file) < (clock() - KeptFor).UtcDateTime)
            .ToList()
            .ForEach(file => Result.Try(() => File.Delete(file)));
}
