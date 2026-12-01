using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;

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
//                     so one session never has two waiters fighting over one inbox. A second line names the Claude
//                     process the waiter belongs to, "<pid>:<started>" (task adccefa9, ClaudeProcess), when its client
//                     found one. The script reads only the first line (`set /p` stops at the CRLF, measured with a
//                     two-line file), and Deskbar retires the waiter once that process is gone (Orphans), so the loop
//                     does not outlive it.
//
// And, for a session in the middle of a turn (task 7bd78518), a third:
//
//   <session id>.now.md  the user's comment that arrived while the session works (DeliverNow). The waiter never reads it;
//                     the mail hook (claude-mail-hook.cmd, ClaudeSkill.MailScript) does, after the session's next tool
//                     call, and hands it over as that call's context, the way typing in the terminal reaches a working
//                     session. It has its own file so that the one reader the waiter is, and the many the mail hook is
//                     (every tool call runs it), never take turns on one file. When the turn ends before another tool
//                     call, the next waiter's registration folds it into <session id>.md (Register), and that waiter
//                     hands it over as before. A turn that ends with no registration (an API error runs no Stop
//                     hook) leaves it for the registration after the session's next turn, as such a turn always left
//                     the inbox; it counts as waiting (Waiting), and a stranded retry's Take folds it in first.
//
// The gen file IS the registration, read back from disk, never kept in memory only: Deskbar restarts with every release,
// and a waiter keeps running through that (it never calls Deskbar again after registering), so a restarted Deskbar must
// still know the waiter is there. A waiter lapses when Claude Code's timeout for the hook ends it, a month after it
// registered (WaiterTimeout, the hook entry's "timeout" in ClaudeHooks); CommentWake then takes another road.
//
// A session id becomes a file name, so only a plain name (letters, digits, dash, underscore, dot, not starting with a dot)
// is taken; anything that could climb out of the folder is refused.
//
// `processes` reads whether a waiter's Claude process still runs (ClaudeProcess.RunsIn). Without it (tests that do not
// need it) no waiter counts as orphaned, which is how the inbox behaved before the process was recorded.
public sealed class CommentInbox(string folder, Func<DateTimeOffset> now, IProcessTree? processes = null)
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
    //
    // `process`, the Claude process above the waiter's client (task adccefa9, ClaudeProcess), goes on the gen file's second
    // line, so the waiter is retired once that process is gone (Orphans). Without one the file holds the generation alone.
    public Result<(string InboxPath, string GenPath, long Generation)> Register(string sessionId, long? asked = null, ClaudeProcess? process = null) =>
        Named(sessionId)
            .Ensure(name => asked is not { } since || GenerationOf(GenPath(name)).GetValueOrDefault(0) < since,
                "A newer waiter registered after this one asked.")
            .Bind(name => Result.Try(() =>
        {
            Directory.CreateDirectory(folder);
            var gen = GenPath(name);
            var generation = Math.Max(now().ToUnixTimeMilliseconds(), GenerationOf(gen).GetValueOrDefault(0) + 1);
            // CRLF after the first line: `set /p` in the script stops there (an LF alone it reads past, review C1).
            File.WriteAllText(gen, process is null ? generation.ToString() : $"{generation}\r\n{process.Text}\r\n");
            // The turn has ended: a claim a killed mail script left behind, then whatever still waits for a mid-turn
            // hand-over, go into the inbox (oldest first), so this waiter hands them over. After the gen file is written,
            // so a waiter before this one (an orphan of an ended process among them) has already lost its claim to them.
            RestoreClaims(name);
            Fold(name);
            return (InboxPath(name), gen, generation);
        }, e => $"The comment inbox could not be set up: {e.Message}"));

    /// <summary>Whether the session has no waiter that can still be alive: never registered, forgotten, a month old, or
    /// belonging to a Claude process that has gone (task adccefa9; the sweep retires such a waiter within a minute, and
    /// until then it must not be handed a message, since it would type it to nobody).</summary>
    public bool Lapsed(string sessionId) =>
        Named(sessionId).Map(name => ReadGen(GenPath(name))
                .Map(gen => now() > DateTimeOffset.FromUnixTimeMilliseconds(gen.Generation) + WaiterTimeout || Gone(gen.Process))
                .GetValueOrDefault(true))
            .GetValueOrDefault(true);

    /// <summary>How often the app looks for waiters whose Claude process has gone (<see cref="Orphans"/>). A loop costs a
    /// ping.exe every 2 seconds, so a minute of it after its process ends is nothing; the look reads every gen file.</summary>
    public static readonly TimeSpan OrphanSweep = TimeSpan.FromMinutes(1);

    /// <summary>A waiter whose Claude process has gone: its session, and the gen file's text when it was found so.</summary>
    public sealed record Orphan(string SessionId, string GenText);

    /// <summary>
    /// The waiters whose Claude process has gone (task adccefa9): every gen file that names a process no longer running.
    /// It only READS, so it may run off the UI thread; <see cref="RetireOrphan"/> then retires each where registrations run.
    /// </summary>
    // A gen file with no process line (an older client, or one that found no Claude above it) is never an orphan here: its
    // waiter keeps the roads it had before, retired by its session's end, its next start, or a resume.
    public IReadOnlyList<Orphan> Orphans() =>
        processes is null || !Directory.Exists(folder)
            ? []
            : Result.Try(() => Directory.EnumerateFiles(folder, "*.gen")
                    .Select(path => (Name: Path.GetFileNameWithoutExtension(path), Text: Result.Try(() => File.ReadAllText(path)).GetValueOrDefault("")))
                    .Where(gen => PlainName.IsMatch(gen.Name) && Gone(ParseGen(gen.Text).Bind(found => found.Process)))
                    .Select(gen => new Orphan(gen.Name, gen.Text))
                    .ToList())
                .Map(found => (IReadOnlyList<Orphan>)found)
                .GetValueOrDefault([]);

    /// <summary>
    /// The orphan's waiter retired (its gen file deleted, so its loop exits at its next look), but only while the gen file
    /// still holds what <see cref="Orphans"/> read: a registration since then (the session resumed in a new process) is a
    /// live waiter and stays. Run it where registrations run (the UI thread), so none can land between the look and the
    /// delete. True when it was retired.
    /// </summary>
    public bool RetireOrphan(Orphan orphan) =>
        Named(orphan.SessionId).Map(name => Result.Try(() =>
            {
                var gen = GenPath(name);
                if (!File.Exists(gen) || File.ReadAllText(gen) != orphan.GenText) return false;
                File.Delete(gen);
                return true;
            }).GetValueOrDefault(false))
        .GetValueOrDefault(false);

    // A recorded process that no longer runs. No process recorded, or no way to look, is not gone.
    bool Gone(Maybe<ClaudeProcess> process) =>
        processes is { } tree && process is { HasValue: true } recorded && !recorded.Value.RunsIn(tree);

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
            Append(path, message);
        }, e => $"The comment could not be put in the session's inbox: {e.Message}"));

    /// <summary>
    /// The message for a session in the middle of a turn (task 7bd78518): into its mid-turn file, which the mail hook hands
    /// over after the session's next tool call, or into its inbox like any other when a waiter registered at or after
    /// <paramref name="turnBegan"/> (the turn has ended after all, and that waiter reads only the inbox).
    /// </summary>
    // The caller (CommentWaker) knows the turn from the hooks (TaskService.TurnsStarted and TurnsEnded); the gen file is the
    // second witness, and the one that settles the race where the Stop's waiter registers before the Stop itself is told.
    public Result DeliverNow(string sessionId, string message, DateTimeOffset turnBegan) =>
        Named(sessionId).Bind(name => GenerationOf(GenPath(name)).GetValueOrDefault(0) >= turnBegan.ToUnixTimeMilliseconds()
            ? Deliver(sessionId, message)
            : Result.Try(() =>
            {
                Directory.CreateDirectory(folder);
                Append(NowPath(name), message);
            }, e => $"The comment could not be put in the session's inbox: {e.Message}"));

    // Each message ends in a newline, so one more makes the blank line between two.
    static void Append(string path, string message) =>
        Patiently(() => File.AppendAllText(path, (File.Exists(path) && new FileInfo(path).Length > 0 ? "\n" : "") + message.Trim() + "\n"));

    // A SHARING VIOLATION IS A MOMENT, NOT A FAILURE (task 7bd78518, review of the branch). The mail script's put-back
    // (`type ... >> <session>.now.md`) holds the mid-turn file open for writing for a moment, and a write of Deskbar's
    // landing then throws; without a retry, the comment being delivered would only become an error line in the thread,
    // and a fold at the turn's end would leave the file where the new waiter never looks. So a write that meets a file
    // held open is tried again, up to ten times 30 ms apart. A missing file or folder is not retried: it will not appear.
    static void Patiently(Action write)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                write();
                return;
            }
            catch (IOException e) when (e is not (FileNotFoundException or DirectoryNotFoundException) && attempt < 10)
            {
                Thread.Sleep(30);
            }
        }
    }

    // The mid-turn file's words moved to the end of the inbox, and the file gone. Renamed away first, as Take does, so a
    // mail hook that claims it at the same moment and this can never both have it. A read or append that fails puts the
    // file back (when nothing took its place), so its words are never stranded under the claimed name.
    void Fold(string name) =>
        Result.Try(() =>
        {
            if (!File.Exists(NowPath(name))) return;
            var claimed = NowPath(name) + ".deskbar-" + Guid.NewGuid().ToString("N");
            Patiently(() => File.Move(NowPath(name), claimed));
            try
            {
                var text = File.ReadAllText(claimed);
                if (text.Trim().Length > 0) Append(InboxPath(name), text);
                File.Delete(claimed);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (!File.Exists(NowPath(name))) File.Move(claimed, NowPath(name));
                throw;
            }
        });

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

    /// <summary>Whether a message waits in the session's inbox or its mid-turn file (task 777a8519, CommentWaker's stranded
    /// comments).</summary>
    public bool Waiting(string sessionId) =>
        Named(sessionId).Map(name => Result.Try(() => new[] { InboxPath(name), NowPath(name) }.Any(path => new FileInfo(path) is { Exists: true, Length: > 0 }))
                .GetValueOrDefault(false))
            .GetValueOrDefault(false);

    // A MESSAGE THE MAIL SCRIPT CLAIMED (task 7bd78518; ClaudeSkill.MailScript, RemoteControl.ClaudeMail). The script, not
    // Deskbar, takes the mid-turn file: it makes a folder of its own, <session id>.mail-<n>-<n>, with mkdir (only one
    // mkdir of a name can win, so two tool calls' hooks never share one), moves the file into it as mail.md, and calls
    // claude-mail with the folder's name. Deskbar only READS it and answers; the script removes the folder once it has an
    // answer to print, and puts the words back into the mid-turn file when it has none (refused, Deskbar not running, the
    // call timed out). So a comment is gone from disk only after its words are on their way to the session: when Deskbar
    // took the file itself, a reply that never reached the script (Deskbar's thread stalled past the client's wait) lost it.
    static readonly Regex ClaimName = new(@"^[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}\.mail-\d{1,5}-\d{1,5}$", RegexOptions.Compiled);

    /// <summary>The words of a claimed message (see above), or none when the name is not a claim of this session's or its
    /// file is gone or empty.</summary>
    public Maybe<string> ReadClaim(string sessionId, string claim) =>
        Named(sessionId)
            .Ensure(name => ClaimName.IsMatch(claim) && claim.StartsWith(name + ".mail-", StringComparison.Ordinal), "Not a claim of this session's.")
            .Bind(_ => Result.Try(() => File.ReadAllText(Path.Combine(folder, claim, ClaimedFile))))
            .Map(Maybe.From)
            .GetValueOrDefault(Maybe<string>.None)
            .Where(text => text.Trim().Length > 0);

    // The claimed words' file inside a claim folder, and the one the script keeps what arrived meanwhile in while it puts
    // them back (MailScript). Their names are the script's too; change both together.
    const string ClaimedFile = "mail.md";
    const string LaterFile = "later.md";

    // A CLAIM LEFT BEHIND: Claude Code ended the mail script between its claim and its removal or put-back (an Esc in the
    // middle of a tool call's hooks), or a put-back could not write. Such a claim goes into the inbox when the session's
    // next waiter registers (Register, at the end of every turn), so that waiter hands it over. Oldest first, by the
    // folder's creation; the folder and anything else in it (the reply) go. None is too fresh to take: the session's own
    // tool calls, and their mail scripts, all finish before its turn can end. (A background subagent's tool call may still
    // run one; claude-mail refuses a subagent, and the script's put-back then finds the claim gone, checks for its
    // mail.md first, and does nothing.)
    // Each folder is renamed away before it is read, as Fold does with the mid-turn file, so a script putting its words
    // back at that moment finds them gone instead of writing them a second time. A folder whose words could not be read
    // goes back under its own name, for the next registration.
    void RestoreClaims(string name) =>
        Directory.EnumerateDirectories(folder, name + ".mail-*")
            .Where(path => ClaimName.IsMatch(Path.GetFileName(path)))
            .OrderBy(Directory.GetCreationTimeUtc)
            .ToList()
            .ForEach(path => Result.Try(() =>
            {
                var taken = path + ".deskbar-" + Guid.NewGuid().ToString("N");
                Directory.Move(path, taken);
                try
                {
                    new[] { ClaimedFile, LaterFile }
                        .Select(file => Path.Combine(taken, file))
                        .Where(File.Exists)
                        .Select(File.ReadAllText)
                        .Where(text => text.Trim().Length > 0)
                        .ToList()
                        .ForEach(text => Append(InboxPath(name), text));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (!Directory.Exists(path)) Directory.Move(taken, path);
                    throw;
                }
                Directory.Delete(taken, recursive: true);
            }));

    /// <summary>
    /// The session's waiting message, taken out of its inbox the way the waiter takes it (task 777a8519): renamed away
    /// first, so a waiter that starts meanwhile and Deskbar can never both have it, then read and deleted. None when the
    /// inbox is empty or another reader won the rename. The claimed name is unique (a Guid), so a leftover never blocks
    /// the next take, and a read that fails moves the file back, so the words are never stranded under the claimed name.
    /// </summary>
    // A mid-turn message is folded in first (task 7bd78518): Take serves a session with no live waiter, idle, so its turn
    // ended without the registration that would have folded it (a turn that ends on an API error runs no Stop hook).
    public Maybe<string> Take(string sessionId) =>
        Named(sessionId).Map(name => Result.Try(() =>
            {
                Fold(name);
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

    /// <summary>A session that ended: its inbox, mid-turn file, gen file and any mail claims go. A file that will not go
    /// (held open) is left.</summary>
    public void Forget(string sessionId) =>
        Named(sessionId).Tap(name =>
        {
            Result.Try(() => File.Delete(InboxPath(name)));
            Result.Try(() => File.Delete(NowPath(name)));
            Result.Try(() => File.Delete(GenPath(name)));
            Result.Try(() => Directory.EnumerateDirectories(folder, name + ".mail-*")
                .Where(path => ClaimName.IsMatch(Path.GetFileName(path)))
                .ToList()
                .ForEach(path => Result.Try(() => Directory.Delete(path, recursive: true))));
        });

    string InboxPath(string name) => Path.Combine(folder, name + ".md");

    string NowPath(string name) => Path.Combine(folder, name + ".now.md");

    string GenPath(string name) => Path.Combine(folder, name + ".gen");

    static Maybe<long> GenerationOf(string genPath) => ReadGen(genPath).Map(gen => gen.Generation);

    // The gen file: the generation on its first line, the waiter's Claude process on the second when one was recorded.
    static Maybe<(long Generation, Maybe<ClaudeProcess> Process)> ReadGen(string genPath) =>
        Result.Try(() => File.Exists(genPath) ? ParseGen(File.ReadAllText(genPath)) : Maybe<(long, Maybe<ClaudeProcess>)>.None)
            .GetValueOrDefault(Maybe<(long, Maybe<ClaudeProcess>)>.None);

    static Maybe<(long Generation, Maybe<ClaudeProcess> Process)> ParseGen(string text) =>
        text.Split('\n') is var lines && long.TryParse(lines[0].Trim(), out var generation)
            ? (generation, ClaudeProcess.Parse(lines.Length > 1 ? lines[1].Trim() : null))
            : Maybe<(long, Maybe<ClaudeProcess>)>.None;

    static Result<string> Named(string sessionId) =>
        PlainName.IsMatch(sessionId ?? "") ? sessionId! : Result.Failure<string>($"\"{sessionId}\" is not a session id");
}
