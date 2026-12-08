using System.Globalization;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE WAITER SCRIPT'S ANSWER FOLDERS, SWEPT (task 46e9b000).
//
// Every run of claude-hold-hook.cmd takes a folder of its own, claude-inbox\hold-<n>-<n> (ClaudeSkill.WaitScript has why),
// where its client writes "<session id> <generation>" to reply.txt and a claimed comment to words.txt. The script deletes
// the folder itself at its :woke and :quiet ends. But Claude Code KILLS the script when the session goes on before a
// comment arrives (the user typed in the terminal, the session was resumed), and a killed script never reaches its `rd`:
// measured on 2026-12-08, 51 such folders after one afternoon, against about twenty live waiters.
//
// So the app's minute sweep (App.xaml.cs, beside Orphans) deletes a folder nothing can use any more:
//
//   * reply.txt names a waiter that is no longer the session's: its gen file is gone (retired, forgotten) or holds a
//     different generation (a later turn registered). No script can act on such a folder: a client started on it with
//     --held ends at its first look, and the script's own `rd` then finds nothing to delete, which it ignores.
//   * reply.txt names no waiter (the script was killed before its client registered, or an older exe refused the verb)
//     and nothing in the folder has changed for a day.
//
// The session's CURRENT waiter is never touched, even when its script sits in its :back loop waiting for Deskbar to come
// back (a restart, an update), which is exactly when this sweep runs first: that script's next call writes into this
// folder again. A gen file that is there but does not read (being rewritten that instant) keeps the folder too, and so
// does any folder changed in the last two minutes, a margin against a race nobody has found.
//
// Off the UI thread: it only reads (shared, as Orphans does) and deletes folders no registration writes to.
public sealed partial class CommentInbox
{
    /// <summary>The name of a waiter script's answer folder: "hold-" and the two %RANDOM% numbers it drew.</summary>
    static readonly Regex HoldFolderName = new(@"^hold-\d{1,5}-\d{1,5}$", RegexOptions.Compiled);

    /// <summary>The waiter script's answer file, where its client writes "&lt;session id&gt; &lt;generation&gt;".</summary>
    const string HoldReplyName = "reply.txt";

    /// <summary>A folder changed more recently than this is never swept, whatever it holds.</summary>
    public static readonly TimeSpan HoldFolderQuiet = TimeSpan.FromMinutes(2);

    /// <summary>How long a folder whose reply.txt names no waiter is kept after its last change.</summary>
    public static readonly TimeSpan HoldFolderKept = TimeSpan.FromDays(1);

    /// <summary>
    /// Deletes the waiter scripts' answer folders that no waiter can use any more (see the header) and returns the ones
    /// deleted. A folder that will not go (a file held open) is left for the next sweep.
    /// </summary>
    public IReadOnlyList<string> SweepHoldFolders() =>
        Result.Try(() => Directory.Exists(folder)
                ? Directory.EnumerateDirectories(folder, "hold-*").Where(path => HoldFolderName.IsMatch(Path.GetFileName(path))).ToList()
                : [])
            .GetValueOrDefault([])
            .Where(HoldFolderLeftOver)
            .Where(path => Result.Try(() => Directory.Delete(path, recursive: true)).IsSuccess)
            .ToList();

    bool HoldFolderLeftOver(string path) =>
        LastChange(path) is { HasValue: true } changed && now() - changed.Value >= HoldFolderQuiet
        && HoldReplyWaiter(path) switch
        {
            { HasValue: true } waiter => NoLongerTheSessions(waiter.Value.Name, waiter.Value.Generation),
            _ => now() - changed.Value >= HoldFolderKept,
        };

    // The newest write to the folder or any file in it. None when it cannot be read: such a folder is left.
    static Maybe<DateTimeOffset> LastChange(string path) =>
        Result.Try(() => new DirectoryInfo(path).EnumerateFiles()
                .Select(file => file.LastWriteTimeUtc)
                .Append(Directory.GetLastWriteTimeUtc(path))
                .Max())
            .Map(at => Maybe.From(new DateTimeOffset(at, TimeSpan.Zero)))
            .GetValueOrDefault(Maybe<DateTimeOffset>.None);

    // The waiter reply.txt names, as the script reads it back (two words, the second a generation), with a session id
    // the inbox would take.
    static Maybe<(string Name, long Generation)> HoldReplyWaiter(string path) =>
        SharedRead(Path.Combine(path, HoldReplyName))
            .Bind(text => text.Split((char[])[' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries) is [var session, var number]
                          && PlainName.IsMatch(session)
                          && long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
                ? Maybe.From((session, generation))
                : Maybe<(string, long)>.None);

    // Gone, or replaced by a later waiter. A gen file that is there but does not read is NOT taken for either.
    bool NoLongerTheSessions(string name, long generation) =>
        !File.Exists(GenPath(name))
        || SharedGenerationOf(GenPath(name)).Map(found => found != generation).GetValueOrDefault(false);
}
