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
//                     so one session never has two waiters fighting over one inbox.
//   <session id>.claude  the Claude process that newest waiter belongs to, "<pid>:<started>" (task adccefa9,
//                     ClaudeProcess), when its client found one. Deskbar retires the waiter once that process is gone
//                     (Orphans), so its loop does not outlive it. A file of its own rather than a second line in the gen
//                     file, because every Deskbar built before it parses the whole gen file as one number (review of
//                     the branch: a test build beside a release would have read every live waiter as lapsed).
//   <session id>.retired  when the session's waiter was last retired (Retire, RetireOrphan), in milliseconds since 1970,
//                     until the next waiter registers (task 26b050e2): a Stop's registration asked before that moment is
//                     refused unless its Claude process still runs, so a late one from the replaced process cannot bring
//                     the retired waiter back.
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
public sealed partial class CommentInbox(string folder, Func<DateTimeOffset> now, IProcessTree? processes = null)
{
    /// <summary>How long a waiter lives: the Stop hook entry's "timeout" (measured accepted, 2026-11-24).</summary>
    public static readonly TimeSpan WaiterTimeout = TimeSpan.FromSeconds(2592000);

    static readonly Regex PlainName = new(@"^[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}$", RegexOptions.Compiled);

    /// <summary>The folder's name under the state folder.</summary>
    public const string FolderName = "claude-inbox";

    /// <summary>The inbox's folder, where the retry hook also looks for a refused call's marker (RefusedCalls, task 686bc5c6).</summary>
    public string Folder => folder;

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
    // `process`, the Claude process above the waiter's client (task adccefa9, ClaudeProcess), goes into the session's
    // .claude file, so the waiter is retired once that process is gone (Orphans). Without one that file goes, so a process
    // recorded for an earlier waiter never speaks for this one. Written BEFORE the gen file, and both on the UI thread,
    // where RetireOrphan reads them, so the two always describe the same waiter when it looks.
    //
    // A RETIRED SESSION refuses an ask from before the retire as well (task 26b050e2, review finding 2 of task 36c683c2).
    // Retire deletes the gen file, so the check above saw no generation at all and let a late ask through: an old process's
    // Stop that reached a busy pipe only after the new process's SessionStart retired the waiter brought the orphan back.
    // With a live process recorded that was mended by the process check (Lapsed, Orphans), but a client whose Claude had
    // already ended found nothing above it (ProcessTree ends the walk at a parent that is gone), recorded no process, and
    // its waiter then counted as alive for a month, claiming the session's next message for nobody. So Retire leaves the
    // moment it ran in a .retired file, and an ask from before it is refused unless it names a Claude process that still
    // runs: that one is a real waiter (a retire Deskbar misjudged, such as a session listed without its pid), the process
    // check retires it once its process goes, and refusing it would only send its next message the long way round.
    //
    // `atStart` exempts the waiter a SessionStart registers (task 9884f7ec): the same start runs the task hook that retires
    // the old waiter (RemoteControl.OrphanedWaiterRetired) side by side with it, so its ask can be a moment older than that
    // retire, yet it always belongs to the NEW process. Only a Stop's waiter can come from the process being replaced.
    //
    // `sent`, when the client sent THIS attempt (ms since 1970, ClaudeHookRequest.Sent), refuses a registration that reaches
    // it after the client has stopped listening for the answer (Deskbar task 2a40fdf5). The client waits ReplyTimeout
    // (30 s, ControlClient) for the reply and then exits with no waiter; Deskbar's UI thread, stuck meanwhile, used to handle
    // the queued ask afterwards and register it all the same. Measured on 2026-12-13: a hosted session's Stop at 19:26:25
    // UTC wrote its gen file at 19:27:08, no client was holding after that, and the user's two comments sat in an inbox
    // Deskbar believed was read. So an ask older than LateAfter is refused, and the session's waiter is RETIRED as well:
    // the waiter the previous turn's Stop registered has already woken the session and exited, yet its gen file stays and
    // would keep Lapsed false for the same nobody. Retired, the session reads as lapsed, and a comment takes the roads
    // that do not trust the inbox (a stop and resume with it) until the next Stop registers a real waiter.
    public Result<(string InboxPath, string GenPath, long Generation)> Register(string sessionId, long? asked = null, ClaudeProcess? process = null,
        bool atStart = false, long? sent = null) =>
        Named(sessionId)
            .Ensure(name => asked is not { } since || GenerationOf(GenPath(name)).GetValueOrDefault(0) < since,
                "A newer waiter registered after this one asked.")
            .Bind(name => Late(sent) ? RetiredForLateAsk(name) : Result.Success(name))
            .Ensure(name => atStart || asked is not { } since || GenerationOf(RetiredPath(name)).GetValueOrDefault(0) <= since
                    || (process is not null && processes is { } tree && process.RunsIn(tree)),
                "The session's waiter was retired after this one asked, and its Claude process is gone.")
            .Bind(name => Result.Try(() =>
        {
            Directory.CreateDirectory(folder);
            var gen = GenPath(name);
            var generation = Math.Max(now().ToUnixTimeMilliseconds(), GenerationOf(gen).GetValueOrDefault(0) + 1);
            if (process is null) File.Delete(ProcessPath(name));
            else File.WriteAllText(ProcessPath(name), process.Text);
            File.WriteAllText(gen, generation.ToString());
            // The retire is answered: any ask older than it is also older than this generation, so the check above
            // refuses it from here on, and the session's folder keeps no file it no longer needs. A delete that fails
            // (the file held) must not fail a registration that has already taken effect (review of the branch): a
            // leftover mark only refuses asks older than this waiter, which the gen check refuses anyway.
            Result.Try(() => File.Delete(RetiredPath(name)));
            // The turn has ended: a claim a killed mail script left behind, then whatever still waits for a mid-turn
            // hand-over, go into the inbox (oldest first), so this waiter hands them over. After the gen file is written,
            // so a waiter before this one (an orphan of an ended process among them) has already lost its claim to them.
            RestoreClaims(name);
            Fold(name);
            return (InboxPath(name), gen, generation);
        }, e => $"The comment inbox could not be set up: {e.Message}"));

    /// <summary>How old an attempt to register may be when Deskbar handles it (Register's `sent`). Well inside the client's
    /// 30 s ReplyTimeout (ControlClient), so the answer to an ask handled in time still reaches a client that listens.</summary>
    public static readonly TimeSpan LateAfter = TimeSpan.FromSeconds(20);

    bool Late(long? sent) => sent is { } at && now().ToUnixTimeMilliseconds() - at > (long)LateAfter.TotalMilliseconds;

    // A late ask (Register's `sent`): no waiter registers, and the one on the books goes, see there.
    Result<string> RetiredForLateAsk(string name)
    {
        Retire(name);
        return Result.Failure<string>("The waiter's client stopped waiting for this answer before it came, so the session's waiter is retired instead.");
    }

    /// <summary>Whether the session has no waiter that can still be alive: never registered, forgotten, a month old, or
    /// belonging to a Claude process that has gone (task adccefa9; the sweep retires such a waiter within a minute, and
    /// until then it must not be handed a message, since it would type it to nobody).</summary>
    public bool Lapsed(string sessionId) =>
        Named(sessionId).Map(name => GenerationOf(GenPath(name))
                .Map(generation => now() > DateTimeOffset.FromUnixTimeMilliseconds(generation) + WaiterTimeout || Gone(ProcessOf(name)))
                .GetValueOrDefault(true))
            .GetValueOrDefault(true);

    /// <summary>How often the app looks for waiters whose Claude process has gone (<see cref="Orphans"/>). A loop costs a
    /// ping.exe every 2 seconds, so a minute of it after its process ends is nothing.</summary>
    public static readonly TimeSpan OrphanSweep = TimeSpan.FromMinutes(1);

    /// <summary>A waiter whose Claude process has gone: its session, and the gen file's text when it was found so.</summary>
    public sealed record Orphan(string SessionId, string GenText);

    /// <summary>
    /// The waiters whose Claude process has gone (task adccefa9): every session whose .claude file names a process no
    /// longer running and that still has a gen file. It only READS, and shares every file it opens with writers and
    /// deleters, so it may run off the UI thread; <see cref="RetireOrphan"/> then retires each where registrations run.
    /// </summary>
    // A waiter with no process recorded (an older client, or one that found no Claude above it) is never an orphan here: it
    // keeps the roads it had before, retired by its session's end, its next start, or a resume.
    //
    // The reads are SHARED (review of the branch): File.ReadAllText opens with FileShare.Read alone, so a read in progress
    // here would make the UI thread's Register fail to write the gen file (the session would get no waiter for the turn) or
    // Retire fail to delete it (an orphan would keep the inbox, the bug of task 36c683c2). Every other read of these files
    // runs on the UI thread with the writes, so only these need it.
    public IReadOnlyList<Orphan> Orphans() =>
        processes is null || !Directory.Exists(folder)
            ? []
            : Result.Try(() => Directory.EnumerateFiles(folder, "*" + ProcessExtension)
                    .Select(path => Path.GetFileNameWithoutExtension(path))
                    .Where(name => PlainName.IsMatch(name) && Gone(SharedRead(ProcessPath(name)).Bind(ClaudeProcess.Parse)))
                    .Select(name => (Name: name, Gen: SharedRead(GenPath(name))))
                    .Where(found => found.Gen.HasValue)
                    .Select(found => new Orphan(found.Name, found.Gen.Value))
                    .ToList())
                .Map(found => (IReadOnlyList<Orphan>)found)
                .GetValueOrDefault([]);

    /// <summary>
    /// The orphan's waiter retired (its gen file and process file deleted, so its loop exits at its next look), but only
    /// while the gen file still holds what <see cref="Orphans"/> read AND the process it records is still gone, looked at
    /// again here. A registration since then (the session resumed in a new process) is a live waiter and stays, and so is
    /// one whose process only failed to open for a moment the first time (review of the branch: handle or desktop heap
    /// pressure, as on 2026-11-25, must take two looks a thread hop apart to retire a live waiter). Run it where
    /// registrations run (the UI thread), so none can land between the look and the delete. True when it was retired.
    /// </summary>
    public bool RetireOrphan(Orphan orphan) =>
        Named(orphan.SessionId).Map(name => Result.Try(() =>
            {
                var gen = GenPath(name);
                if (!File.Exists(gen) || File.ReadAllText(gen) != orphan.GenText || !Gone(ProcessOf(name))) return false;
                File.Delete(gen);
                File.Delete(ProcessPath(name));
                // As Retire does (task 26b050e2): a late ask from the gone process, which finds no Claude above it any
                // more and so records none, must not bring the waiter back. Its own Try (review of the branch): the waiter
                // is retired by now whatever the mark does, and the answer must say so.
                Result.Try(() => File.WriteAllText(RetiredPath(name), now().ToUnixTimeMilliseconds().ToString()));
                return true;
            }).GetValueOrDefault(false))
        .GetValueOrDefault(false);

    /// <summary>How long a retire's mark is kept for a session that registers no waiter after it (task 26b050e2). The mark
    /// only has to outlast a late ask, and a waiter's client gives up asking after a minute (ControlClient.WaiterPatience),
    /// so ten minutes is ample and an ended session that is never resumed does not leave a file behind for ever.</summary>
    public static readonly TimeSpan RetiredKept = TimeSpan.FromMinutes(10);

    /// <summary>The marks of retires older than <see cref="RetiredKept"/> deleted (review of task 26b050e2's branch). Run
    /// where registrations run (the UI thread), as the orphan sweep's retires are.</summary>
    public void PruneRetired() =>
        Result.Try(() => Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, "*" + RetiredExtension)
                .Where(path => GenerationOf(path).Map(at => now() - DateTimeOffset.FromUnixTimeMilliseconds(at) > RetiredKept).GetValueOrDefault(true))
                .ToList()
            : [])
            .GetValueOrDefault([])
            .ForEach(path => Result.Try(() => File.Delete(path)));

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
            ToInbox(name, message);
        }, e => $"The comment could not be put in the session's inbox: {e.Message}"));

    /// <summary>
    /// The message added to the inbox of a session whose turn is over, after whatever its mid-turn file still holds
    /// (Deskbar task 9bb5abef). Outside a turn no tool call comes to hand that file over, so its words are stranded: they
    /// go into the inbox first, oldest first, and the waiter (or the next resume, through <see cref="Take"/>) hands them
    /// over together with this message, instead of the session answering the new one and finding the older ones only
    /// after its next tool call.
    /// </summary>
    // A turn that starts between the caller's look and this fold loses nothing: its Stop's waiter reads the inbox, so the
    // folded words arrive at that turn's end rather than at its first tool call, the inbox road's usual delay.
    public Result DeliverAfterTurn(string sessionId, string message) =>
        Named(sessionId).Tap(Fold).Bind(_ => Deliver(sessionId, message));

    // EVERY WORD BOUND FOR THE WAITER GOES IN HERE (task 0a2ec478, WakeEcho): the waiter's wake shows the user only the
    // hook's label, so a message carries the request to say what woke the session, once per inbox, never on a keep-warm
    // round. The mid-turn file stays without it (the mail hook hands its words over during a turn, not as a wake); its
    // words get the request when they are folded in here at the turn's end. A waiter that claims the inbox between the
    // read and the append leaves the new message in a fresh file, which then lacks the request only when what was read
    // held one: the session is still woken, its terminal just shows the label alone.
    void ToInbox(string name, string message)
    {
        var path = InboxPath(name);
        var waiting = TextOf(path);
        if (AlreadyWaiting(waiting, message)) return;
        Append(path, WakeEcho.For(message, waiting));
    }

    // ONE COPY OF A MESSAGE PER WAKE (Deskbar-reports #72). Every delivery is appended, so the same message delivered again
    // before the session took the first (a Reevaluate pressed three times while nothing seemed to happen, a retry of a
    // delivery that had in fact landed) reached the session as three identical paragraphs in one wake. A message whose
    // whole text already waits unread is the same request, so it is not added again. Every message Deskbar writes opens
    // with its own words and the task's id, and the match is on whole lines (the message from the start of a line to the
    // end of one), so a short message cannot pass for part of a different one. Once the session took the inbox the file
    // is gone, and the next delivery of the same text is a new wake, as it should be.
    static bool AlreadyWaiting(string waiting, string message) =>
        message.Replace("\r\n", "\n").Trim() is { Length: > 0 } text
        && ("\n" + waiting.Replace("\r\n", "\n") + "\n").Contains("\n" + text + "\n", StringComparison.Ordinal);

    static string TextOf(string path) =>
        File.Exists(path) ? Result.Try(() => File.ReadAllText(path)).GetValueOrDefault("") : "";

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
                // The mid-turn file takes one copy of a message too (AlreadyWaiting).
                if (!AlreadyWaiting(TextOf(NowPath(name)), message)) Append(NowPath(name), message);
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
                if (text.Trim().Length > 0) ToInbox(name, text);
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

    /// <summary>Whether a message waits in the session's inbox itself, the file a waiter claims (not the mid-turn file,
    /// which only the mail hook reads). InboxPickup reads it: a live waiter claims the inbox within seconds, so one still
    /// there long after it was written to an idle session means nobody is reading it (Deskbar task 2a40fdf5).</summary>
    public bool Unread(string sessionId) =>
        Named(sessionId).Map(name => Result.Try(() => new FileInfo(InboxPath(name)) is { Exists: true, Length: > 0 }).GetValueOrDefault(false))
            .GetValueOrDefault(false);

    /// <summary>When the session's inbox file was last written, or none when it is not there (Deskbar task 348947a6:
    /// InboxPickup.Watch starts its clock again on a new write, so an inbox a live waiter claimed and a later message refilled
    /// between two looks is not taken for one that sat unclaimed all along).</summary>
    public Maybe<DateTime> WrittenAt(string sessionId) =>
        Named(sessionId).Map(name => Result.Try(() => new FileInfo(InboxPath(name)) is { Exists: true } file ? Maybe.From(file.LastWriteTimeUtc) : Maybe<DateTime>.None)
                .GetValueOrDefault(Maybe<DateTime>.None))
            .GetValueOrDefault(Maybe<DateTime>.None);

    /// <summary>The session's waiter generation as its gen file says now, or none when it has no gen file (never
    /// registered, retired). Read SHARED, as a hold reads it, so it never collides with a registration's write.</summary>
    public Maybe<long> Generation(string sessionId) =>
        Named(sessionId).Map(name => SharedGenerationOf(GenPath(name))).GetValueOrDefault(Maybe<long>.None);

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
                        .ForEach(text => ToInbox(name, text));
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
                    // Taken, the words become a resume's prompt, which the terminal shows as the user's own line, so
                    // the request to echo them goes (task 0a2ec478, WakeEcho).
                    return WakeEcho.Without(text);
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
    /// Everything still waiting for a session whose process has just been stopped (task 060f6502, the comment box's "Stop
    /// Claude's turn and send now"): a claim a mail script left behind when the stop ended it mid-hook, the mid-turn file
    /// and the inbox, oldest first, taken out as <see cref="Take"/> takes them. None when nothing waits.
    /// </summary>
    // Only once the process is gone (`claude stop` returns then): a claim left behind is safe to take only when no tool
    // call of the session can still be in its hooks, which Register otherwise waits for by running at the turn's end.
    public Maybe<string> TakeAfterStop(string sessionId) =>
        Named(sessionId).Map(name =>
            {
                Result.Try(() => RestoreClaims(name));
                return Take(sessionId);
            })
            .GetValueOrDefault(Maybe<string>.None);

    /// <summary>
    /// The session's waiter is retired, its inbox kept: only the gen file goes, so every waiter still running for it exits
    /// at its next look (task daeaa26c). Deskbar calls this right before it resumes a session. A waiter outlives the Claude
    /// process that started it (measured 2026-11-26: two waiters were still polling a day after their sessions' processes
    /// had gone, and six more had emptied their inboxes to nobody that morning), so without this an orphan could claim a
    /// comment meant for the resumed session during its first turn, before that turn's Stop starts a waiter of its own.
    /// Until then the session counts as having no waiter (Lapsed), which is true.
    /// </summary>
    // The waiter's process file goes with it (task adccefa9): no waiter is left for it to describe. The moment of the
    // retire stays behind in the .retired file (task 26b050e2), so a registration asked before it, arriving late from the
    // process being replaced, cannot bring the retired waiter back (Register).
    public void Retire(string sessionId) =>
        Named(sessionId).Tap(name =>
        {
            Result.Try(() => File.Delete(GenPath(name)));
            Result.Try(() => File.Delete(ProcessPath(name)));
            Result.Try(() =>
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(RetiredPath(name), now().ToUnixTimeMilliseconds().ToString());
            });
        });

    /// <summary>A session that ended: its inbox, mid-turn file, gen file, process file and any mail claims go. A file that
    /// will not go (held open) is left.</summary>
    public void Forget(string sessionId) =>
        Named(sessionId).Tap(name =>
        {
            Result.Try(() => File.Delete(InboxPath(name)));
            Result.Try(() => File.Delete(NowPath(name)));
            Result.Try(() => File.Delete(GenPath(name)));
            Result.Try(() => File.Delete(ProcessPath(name)));
            Result.Try(() => File.Delete(RetiredPath(name)));
            // A leaving mark (CommentInbox.Leaving.cs) goes with the rest: the session it held is gone.
            Result.Try(() => File.Delete(LeavingPath(name)));
            Result.Try(() => Directory.EnumerateDirectories(folder, name + ".mail-*")
                .Where(path => ClaimName.IsMatch(Path.GetFileName(path)))
                .ToList()
                .ForEach(path => Result.Try(() => Directory.Delete(path, recursive: true))));
        });

    string InboxPath(string name) => Path.Combine(folder, name + ".md");

    string NowPath(string name) => Path.Combine(folder, name + ".now.md");

    string GenPath(string name) => Path.Combine(folder, name + ".gen");

    // The newest waiter's Claude process (task adccefa9), beside its gen file.
    const string ProcessExtension = ".claude";

    string ProcessPath(string name) => Path.Combine(folder, name + ProcessExtension);

    // When the session's waiter was last retired, in milliseconds since 1970 (task 26b050e2): kept until the next waiter
    // registers, so a late ask from before the retire is refused (Register).
    const string RetiredExtension = ".retired";

    string RetiredPath(string name) => Path.Combine(folder, name + RetiredExtension);

    Maybe<ClaudeProcess> ProcessOf(string name) =>
        Result.Try(() => File.Exists(ProcessPath(name)) ? File.ReadAllText(ProcessPath(name)) : null)
            .GetValueOrDefault(null)
            is { } text ? ClaudeProcess.Parse(text.Trim()) : Maybe<ClaudeProcess>.None;

    // A read that lets a writer or a deleter in while it holds the file (Orphans, off the UI thread). None when the file is
    // not there or cannot be read.
    static Maybe<string> SharedRead(string path) =>
        Result.Try(() =>
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            })
            .Map(Maybe.From)
            .GetValueOrDefault(Maybe<string>.None);

    static Maybe<long> GenerationOf(string genPath) =>
        Result.Try(() => File.Exists(genPath) && long.TryParse(File.ReadAllText(genPath).Trim(), out var g) ? g : (long?)null)
            .Map(g => g.HasValue ? Maybe.From(g.Value) : Maybe<long>.None)
            .GetValueOrDefault(Maybe<long>.None);

    static Result<string> Named(string sessionId) =>
        PlainName.IsMatch(sessionId ?? "") ? sessionId! : Result.Failure<string>($"\"{sessionId}\" is not a session id");
}
