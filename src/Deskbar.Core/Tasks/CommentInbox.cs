using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE INBOX A COMMENT IS DELIVERED INTO, one per Claude session, in <state dir>\claude-inbox\.
// Plan: docs/superpowers/plans/2026-11-24-comment-wakes-session.md (Tasks 3 and 4); CommentWake says when it is used.
//
// Two files per session:
//
//   <session id>.md   the message waiting for it. Deliver appends, a blank line between two, so comments posted in quick
//                     succession arrive together in one wake. The waiter claims it by renaming it away (only one rename
//                     can win), prints it and exits 2, which is what wakes the session.
//   <session id>.gen  the newest waiter's generation: the moment it registered, in milliseconds since 1970. Each Stop
//                     starts a waiter, and every waiter but the newest exits 0 when it sees a number that is not its own,
//                     so one session never has two waiters fighting over one inbox.
//
// The gen file IS the registration, read back from disk, never kept in memory only: Deskbar restarts with every release,
// and a waiter keeps running through that (it never calls Deskbar again after registering), so a restarted Deskbar must
// still know the waiter is there. A waiter lapses when Claude Code's timeout for the hook ends it, a month after it
// registered (WaiterTimeout, the hook entry's "timeout" in ClaudeHooks); CommentWake then takes another road.
//
// A session id becomes a file name, so only a plain name (letters, digits, dash, underscore, dot, not starting with a dot)
// is taken; anything that could climb out of the folder is refused.
public sealed class CommentInbox(string folder, Func<DateTimeOffset> now)
{
    /// <summary>How long a waiter lives: the Stop hook entry's "timeout" (measured accepted, 2026-11-24).</summary>
    public static readonly TimeSpan WaiterTimeout = TimeSpan.FromSeconds(2592000);

    static readonly Regex PlainName = new(@"^[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}$", RegexOptions.Compiled);

    /// <summary>The folder's name under the state folder.</summary>
    public const string FolderName = "claude-inbox";

    /// <summary>
    /// A new waiter for the session: its generation written to the gen file (newer than any before), and the paths the
    /// waiter script watches.
    /// </summary>
    // `asked`, when the waiter's client first asked (ms since 1970, ClaudeHookRequest.Asked), refuses a registration that
    // arrives after a NEWER waiter registered (task 40820b17, review of the branch). The client asks a silent Deskbar again
    // for up to a minute, so a late ask could otherwise outrank a waiter registered since, and that waiter may belong to a
    // resumed process while the late one is an orphan of the process that ended (Retire's case below): the orphan would
    // claim the next comment and type it to nobody. A gen file written at or after `asked` means a later Stop's waiter
    // registered (or Retire cleared it and one did since), so this ask is stale. A refusal makes the script exit 0.
    public Result<(string InboxPath, string GenPath, long Generation)> Register(string sessionId, long? asked = null) =>
        Named(sessionId)
            .Ensure(name => asked is not { } since || GenerationOf(GenPath(name)).GetValueOrDefault(0) < since,
                "A newer waiter registered after this one asked.")
            .Bind(name => Result.Try(() =>
        {
            Directory.CreateDirectory(folder);
            // A claim a killed mail script left behind goes back into the inbox first, so this waiter hands it over.
            RestoreClaims(name);
            var gen = GenPath(name);
            var generation = Math.Max(now().ToUnixTimeMilliseconds(), GenerationOf(gen).GetValueOrDefault(0) + 1);
            File.WriteAllText(gen, generation.ToString());
            return (InboxPath(name), gen, generation);
        }, e => $"The comment inbox could not be set up: {e.Message}"));

    /// <summary>Whether the session has no waiter that can still be alive: never registered, forgotten, or a month old.</summary>
    public bool Lapsed(string sessionId) =>
        Named(sessionId).Map(name => GenerationOf(GenPath(name))
                .Map(generation => now() > DateTimeOffset.FromUnixTimeMilliseconds(generation) + WaiterTimeout)
                .GetValueOrDefault(true))
            .GetValueOrDefault(true);

    /// <summary>The message added to the session's inbox (after any already waiting there, a blank line between).</summary>
    // A KEEP-WARM ROUND NEVER RIDES WITH WORK (task c7626c04, review of the branch). Its message tells the session to reply
    // OK and not continue, so joined in one wake with a comment it would contradict it. A round's message still waiting
    // unread is dropped when another message arrives: that message's turn reads the cache anyway.
    public Result Deliver(string sessionId, string message) =>
        Named(sessionId).Bind(name => Result.Try(() =>
        {
            Directory.CreateDirectory(folder);
            var path = InboxPath(name);
            if (!SessionBriefing.OnlyKeepWarm(message) && File.Exists(path) && SessionBriefing.OnlyKeepWarm(File.ReadAllText(path))) File.Delete(path);
            // Each message ends in a newline, so one more makes the blank line between two.
            File.AppendAllText(path, (File.Exists(path) && new FileInfo(path).Length > 0 ? "\n" : "") + message.Trim() + "\n");
        }, e => $"The comment could not be put in the session's inbox: {e.Message}"));

    /// <summary>
    /// A keep-warm round's message taken back while still unread (task c7626c04): the round timed out or another wake takes
    /// its place. Only when the inbox holds nothing but that message; whatever else waits there is left alone. True when
    /// it was taken.
    /// </summary>
    public bool TakeKeepWarm(string sessionId) =>
        Named(sessionId).Map(name => Result.Try(() =>
            {
                var path = InboxPath(name);
                if (!File.Exists(path) || !SessionBriefing.OnlyKeepWarm(File.ReadAllText(path))) return false;
                File.Delete(path);
                return true;
            }).GetValueOrDefault(false))
        .GetValueOrDefault(false);

    /// <summary>Whether a message waits in the session's inbox (task 777a8519, CommentWaker's stranded comments).</summary>
    public bool Waiting(string sessionId) =>
        Named(sessionId).Map(name => Result.Try(() => new FileInfo(InboxPath(name)) is { Exists: true, Length: > 0 }).GetValueOrDefault(false))
            .GetValueOrDefault(false);

    // A MESSAGE THE MAIL SCRIPT CLAIMED (task 7bd78518; ClaudeSkill.MailScript, RemoteControl.ClaudeMail). The script, not
    // Deskbar, takes the inbox file, by renaming it to <session id>.mail-<n>-<n> (the waiter's rule: only one rename can
    // win), and calls claude-mail with that name. Deskbar only READS it and answers; the script deletes it once it has an
    // answer to print, and puts it back into the inbox when it has none (refused, Deskbar not running, the call timed
    // out). So a comment is gone from disk only after its words are on their way to the session: when Deskbar took the
    // file itself, a reply that never reached the script (Deskbar's thread stalled past the client's wait) lost it.
    static readonly Regex ClaimName = new(@"^[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}\.mail-\d{1,5}-\d{1,5}$", RegexOptions.Compiled);

    /// <summary>A claimed message (see above): its words and when it was last written, or none when the name is not a claim
    /// of this session's or the file is gone.</summary>
    public Maybe<(string Text, DateTimeOffset Written)> ReadClaim(string sessionId, string claim) =>
        Named(sessionId)
            .Ensure(name => ClaimName.IsMatch(claim) && claim.StartsWith(name + ".mail-", StringComparison.Ordinal), "Not a claim of this session's.")
            .Bind(name => Result.Try(() =>
            {
                var path = Path.Combine(folder, claim);
                return (Text: File.ReadAllText(path), Written: (DateTimeOffset)File.GetLastWriteTimeUtc(path));
            }))
            .Map(Maybe.From)
            .GetValueOrDefault(Maybe<(string Text, DateTimeOffset Written)>.None)
            .Where(found => found.Text.Trim().Length > 0);

    // A CLAIM LEFT BEHIND: Claude Code ended the mail script between its rename and its delete or put-back (an Esc in the
    // middle of a tool call's hooks). Such a claim goes back into the inbox, after anything delivered since, when the
    // session's next waiter registers (Register, at the end of every turn), so that waiter hands it over. No age is asked:
    // a rename keeps the file's times, so they cannot tell a fresh claim from an old one, and none is needed, since the
    // session's own tool calls, and their mail scripts, all finish before its turn can end. (A background subagent's tool
    // call may still run one; claude-mail refuses a subagent, and the script's put-back then finds the claim gone and does
    // nothing.) The script's reply files go too.
    void RestoreClaims(string name) =>
        Directory.EnumerateFiles(folder, name + ".mail-*")
            .OrderBy(File.GetLastWriteTimeUtc)
            .ToList()
            .ForEach(path => Result.Try(() =>
            {
                if (path.EndsWith(".reply", StringComparison.Ordinal)) File.Delete(path);
                else if (ClaimName.IsMatch(Path.GetFileName(path)))
                {
                    File.AppendAllText(InboxPath(name), (File.Exists(InboxPath(name)) && new FileInfo(InboxPath(name)).Length > 0 ? "\n" : "")
                        + File.ReadAllText(path).Trim() + "\n");
                    File.Delete(path);
                }
            }));

    /// <summary>
    /// The session's waiting message, taken out of its inbox the way the waiter takes it (task 777a8519): renamed away
    /// first, so a waiter that starts meanwhile and Deskbar can never both have it, then read and deleted. None when the
    /// inbox is empty or another reader won the rename. The claimed name is unique (a Guid), so a leftover never blocks
    /// the next take, and a read that fails moves the file back, so the words are never stranded under the claimed name.
    /// </summary>
    public Maybe<string> Take(string sessionId) =>
        Named(sessionId).Map(name => Result.Try(() =>
            {
                var path = InboxPath(name);
                var claimed = path + ".deskbar-" + Guid.NewGuid().ToString("N");
                File.Move(path, claimed);
                try
                {
                    var text = File.ReadAllText(claimed);
                    File.Delete(claimed);
                    return text;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Put back, after anything delivered meanwhile; the message itself is not lost either way.
                    if (!File.Exists(path)) File.Move(claimed, path);
                    throw;
                }
            })
            .Map(Maybe.From)
            .GetValueOrDefault(Maybe<string>.None)
            .Where(text => text.Trim().Length > 0))
        .GetValueOrDefault(Maybe<string>.None);

    /// <summary>
    /// The session's waiter is retired, its inbox kept: only the gen file goes, so every waiter still running for it exits
    /// at its next look (task daeaa26c). Deskbar calls this right before it resumes a session. A waiter outlives the Claude
    /// process that started it (measured 2026-11-26: two waiters were still polling a day after their sessions' processes
    /// had gone, and six more had emptied their inboxes to nobody that morning), so without this an orphan could claim a
    /// comment meant for the resumed session during its first turn, before that turn's Stop starts a waiter of its own.
    /// Until then the session counts as having no waiter (Lapsed), which is true.
    /// </summary>
    public void Retire(string sessionId) =>
        Named(sessionId).Tap(name => Result.Try(() => File.Delete(GenPath(name))));

    /// <summary>A session that ended: its inbox and gen file go. A file that will not go (held open) is left.</summary>
    public void Forget(string sessionId) =>
        Named(sessionId).Tap(name =>
        {
            Result.Try(() => File.Delete(InboxPath(name)));
            Result.Try(() => File.Delete(GenPath(name)));
        });

    string InboxPath(string name) => Path.Combine(folder, name + ".md");

    string GenPath(string name) => Path.Combine(folder, name + ".gen");

    static Maybe<long> GenerationOf(string genPath) =>
        Result.Try(() => File.Exists(genPath) && long.TryParse(File.ReadAllText(genPath).Trim(), out var g) ? g : (long?)null)
            .Map(g => g.HasValue ? Maybe.From(g.Value) : Maybe<long>.None)
            .GetValueOrDefault(Maybe<long>.None);

    static Result<string> Named(string sessionId) =>
        PlainName.IsMatch(sessionId ?? "") ? sessionId! : Result.Failure<string>($"\"{sessionId}\" is not a session id");
}
