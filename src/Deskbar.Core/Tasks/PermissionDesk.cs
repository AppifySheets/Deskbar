using System.Security.Cryptography;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE PERMISSION QUESTIONS WAITING ON THE USER, and the folder their answers go through (Allow / Deny from a task's
// page; plan notes/tasks-inbox-permission-plan.md in the PM's workspace, sections 1 to 3).
//
// WHY FILES AND NOT THE PIPE. A permission hook must wait until the user answers, and the control pipe cannot hold a
// caller: it serves one client at a time on one instance (ControlPipeServer), gives up on any request after 10 seconds,
// and runs the handler on the UI thread. So the hook script (claude-permission-hook.cmd, written by the app) makes a SLOT,
// a folder of its own under <state dir>\claude-permission named req-<n>-<n>, calls the running Deskbar ONCE to register
// (`claude-permission --slot <name>`, RemoteControl.Permission), and then polls the slot for an answer file. That is the
// comment waiter's pattern (CommentInbox, ClaudeSkill.WaitScript), and for the same reason: the script never holds the
// pipe, and a restarted Deskbar does not leave it hanging.
//
// WHAT IS HELD, AND WHERE. The request itself (the command, the file, the input) is held in MEMORY only, never written to
// disk by Deskbar and never traced. A Deskbar that restarts has forgotten its questions, so it sweeps every slot left
// over (Sweep): their scripts find their slot gone and print nothing, which leaves Claude Code's own terminal dialog.
//
// THE CODE. Register hands the script a fresh 128-bit code (32 hex digits, from the system's secure random generator)
// as the pipe's reply, and the script takes it straight from the call's output into a variable: it is never in a file
// before the click (the plan first had the script park the reply in the slot's reply.txt for a moment; the review's M1
// showed a file watcher could read it there, so a slot must now be EMPTY to register). An answer is "<code> <word>" in
// the slot's answer.txt, written once at the click, and the script acts on it only when the code is its own
// (PermissionAnswer.LineFor). Any process of the same user can write into the slot folder, another Claude session
// included, so the folder's ACL alone would let one session approve another's request; the code is what stops that. Its
// boundary, said plainly: the code lives in the hook script's environment, so a process of the same user that can read
// another process's memory or environment can learn it; Deskbar does not defend against that (ClaudeSkill.PermissionScript
// says where the code is and is not). A code answers once: Answer takes the request out of the desk, so a second click,
// or a click after the request expired or ended, finds nothing and writes nothing.
//
// ONE CARD PER ASKER (the review's L5, narrowed by Deskbar task b6865c5d). An asker is a session's main thread or one of
// its agents (PermissionRequest.AgentId): each waits on one dialog at a time, so its newer question means its older one is
// settled: answered in the terminal, or given up. So a registration first takes the asker's older question off and deletes
// its slot (Register; RemoteControl.Permission does it for a question it does not show, too), and a click can never reach
// a hook that no longer waits on it. It says nothing of the session's OTHER askers. Measured on 2026-12-22 with Claude
// Code 2.1.355, in a terminal and in a background session with two agents: the second agent's PermissionRequest came
// while the first one's dialog was still up, and the main thread's Stop came 0.2 to 0.5 s after an agent's
// PermissionRequest with that dialog still waiting.
//
// EVERY WAY A QUESTION ENDS WITHOUT A CLICK deletes its slot, and a script whose slot is gone exits printing nothing:
//   * Expire: the question has been held for HeldFor (the script's own wait less a margin, so a card never offers a
//     click the script would no longer read), or for a dialog nothing can watch the shorter UnwatchedHeldFor;
//   * Forget: the session ended, or was resumed in a new process;
//   * TurnWentOn: the main thread's turn ended or the user typed to it, so its own question was settled elsewhere (in the
//     terminal); an agent's question stays while its transcript can say when it is answered;
//   * Register, AskedAgain: a newer question of the same asker arrived, so the older one was settled (one card per asker);
//   * Keep: the session list says the session no longer waits on a permission prompt (a BACKGROUND session's question
//     only: `claude agents` lists nothing else, see TranscriptMark);
//   * Settle: the transcript of a session in a terminal or VS Code shows the conversation went on past the question
//     (TranscriptMark: the tool ran or was refused, measured 2026-11-27), and so does a background session's
//     where the list cannot tell (several questions on show, or an agent's);
//   * Quiet: the hook script stopped touching its heartbeat file, killed on its timeout or gone with its session's
//     console (task ca73633d);
//   * ReleaseAll: Deskbar exits, or the setting is turned off;
//   * Sweep: Deskbar starts, with nothing in memory, and deletes every slot it was not handed (below).
//
// A RESTART IS NOT AN END (task 760a75f5, PermissionHandover). A copy that is restarting takes its questions off WITHOUT
// deleting their slots (HandOver), and the copy after it puts back every one whose slot is still there (Resume) before it
// sweeps the rest, so a card survives an update instead of leaving the question to the terminal.
public sealed class PermissionDesk(string folder, Func<DateTimeOffset> now)
{
    /// <summary>The folder's name under the state folder.</summary>
    public const string FolderName = "claude-permission";

    /// <summary>
    /// How long the hook script waits for an answer before it gives up and prints nothing. Long, because the terminal is
    /// never blocked by the wait: probe Q1 (a spike's probe, 2026-11-26) saw a background session's own dialog
    /// already drawn 4 s into the hook's wait, and closed with "Allowed by PermissionRequest hook" once the hook answered.
    /// An interactive terminal session behaves the same (measured 2026-11-27, TranscriptMark): its dialog is drawn the
    /// moment the hook starts, and answering it there runs the tool at once while the hook sleeps on.
    /// So the terminal is always a parallel way to answer, and the card can stay as long as a person might take to look.
    ///
    /// A DAY, NOT TEN MINUTES (task ca73633d, "question not asked in the chat"). Petre runs many sessions and comes back
    /// to one later, and ten minutes was shorter than that: on 2026-11-28 a session asked an AskUserQuestion at 13:06, its
    /// card left the page at 13:16 when the hold ran out, and at 13:19 the task's page showed nothing of the dialog that
    /// still waited in the terminal. The session had run its own `task ask` ten seconds before the dialog, and a task
    /// waiting on a `task ask` keeps that question (RemoteControl.SessionPrompts, TakesDialogQuestion), so no dialog
    /// question had been placed that could be reworded to the terminal's lead once the card went.
    ///
    /// The length costs nothing while the question waits: the script looks at its slot once a second, and every way the
    /// question ends without a click (the session's next event, its transcript moving on, Deskbar starting with the slot
    /// swept) deletes the slot, which ends the script within a second. Claude Code puts no ceiling on a command hook's
    /// timeout (2.1.332 computes it as `timeout*1000` with no cap; only remote tool hooks are clamped), and a day in
    /// milliseconds is far below the 2^31 limit of a JavaScript timer.
    /// </summary>
    public static readonly TimeSpan ScriptWait = TimeSpan.FromHours(24);

    /// <summary>How long Deskbar offers a question: the script's wait less a margin, so a click always lands while it reads.</summary>
    public static readonly TimeSpan HeldFor = ScriptWait - TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long Deskbar offers a dialog it cannot watch (task 9c9dcdb0): not a background session's, so `claude agents`
    /// does not list it (Keep), and with no transcript to mark (Settle), typically a subagent's question whose own
    /// transcript file was not there. Answered in the terminal, such a question leaves no trace Deskbar can see, and its
    /// hook script sleeps on and keeps beating (TranscriptMark's header: answering in the terminal does not end the
    /// hook), so only the session's next Stop or prompt takes the card off, and an autonomous turn can run for hours
    /// without one.
    /// <para>
    /// An hour, not the ten minutes every card had before the day-long hold: ten minutes is what sent Petre to the
    /// terminal twice (tasks ca73633d and 4d222f97, he came back after half an hour), and a card that stays a while after
    /// the terminal answered it is the cheaper wrong, since its click reaches a script whose decision no longer counts
    /// ("whichever decides first applies"). An hour covers stepping away; it does not cover the night.
    /// </para>
    /// <para>
    /// DIALOGS ONLY (AskUserQuestion and ExitPlanMode, the review of task 9c9dcdb0). When a dialog's card goes, its task
    /// still says where to answer: an AskUserQuestion's page-led question is reworded to the terminal's lead
    /// (RemoteControl.CardsGone), and a plan's question names no place. A tool permission's card is its only question
    /// (RemoteControl.PromptAsked places nothing while it shows), so taking it off after an hour would leave the task
    /// blank while the terminal still waits, the very thing the day-long hold cured. A tool permission nobody can watch
    /// keeps the day, and still goes with the session's next Stop or prompt, or its script's silence.
    /// </para>
    /// </summary>
    public static readonly TimeSpan UnwatchedHeldFor = TimeSpan.FromHours(1);

    /// <summary>The script's wait in its own ticks: one look a second, each tick a second or a little more.</summary>
    public static int ScriptSeconds => (int)ScriptWait.TotalSeconds;

    /// <summary>
    /// The hook entry's "timeout", in seconds: the script's wait plus room for ticks that run slow, so Claude Code never
    /// kills the script while it prints. Were it killed, nothing would be lost: Claude Code drops a killed hook's output
    /// and keeps its own dialog (the spike's run B5), and the slot is deleted when the question expires.
    /// The room grows with the wait (a tenth of it, plus two minutes): the script counts ticks, not the clock, and over a
    /// day of ticks that each run a little over a second the drift is minutes, not seconds.
    /// </summary>
    public static int HookTimeoutSeconds => ScriptSeconds + ScriptSeconds / 10 + 120;

    /// <summary>Raised after a question is added or taken off, so the page and the bar can redraw.</summary>
    public event Action? Changed;

    /// <summary>The answer file's name inside a slot.</summary>
    public const string AnswerFile = "answer.txt";

    /// <summary>A slot's name as the script makes it: req-%RANDOM%-%RANDOM%, each number 0 to 32767.</summary>
    public static readonly Regex SlotName = new(@"^req-\d{1,5}-\d{1,5}$", RegexOptions.Compiled);

    /// <summary>
    /// One question on show: its slot, the request, when it arrived and until when it is offered. <c>Listed</c>: the
    /// session is a background one, which `claude agents` lists, so the list says when it stops waiting (Keep).
    /// <c>Mark</c>: where the asker's transcript stood when it asked, which says when it moved on (Settle); null when that
    /// transcript could not be found, and the question then goes only with its session's next event, a newer question of
    /// the same asker or its expiry (a background session's by the list, too).
    /// <c>Manager</c>: the question is the manager session's (task 1e8c8b98). The manager has no task, so its card goes on
    /// the manager's page instead of a task's (OfManager); its answers are a task's answers, auto mode included (task 01e576f8).
    /// <c>RelayId</c> and <c>Host</c>: a hosted session's question (plan docs/superpowers/plans/2026-12-11-hosted-permission-
    /// cards.md, the HOSTED QUESTIONS section below). On the server that runs the session, RelayId alone: the question is
    /// registered here with its slot and code as usual, and relayed to the paired client under that id. On the client, both:
    /// a COPY of the server's question with that id, held by the server whose link id is Host, with no slot or code here.
    /// </summary>
    public sealed record Pending(string Slot, PermissionRequest Request, DateTimeOffset Arrived, DateTimeOffset Until,
        bool Listed = true, TranscriptMark? Mark = null, bool Manager = false, Guid? RelayId = null, Guid? Host = null)
    {
        /// <summary>A client's copy of a question the paired server holds (no slot, no code here).</summary>
        public bool IsCopy => Host.HasValue;

        /// <summary>
        /// Whether <paramref name="request"/> comes from the asker of this question: the same session, and in it the same
        /// agent, or the main thread for both (one card per asker, the header).
        /// </summary>
        public bool SameAsker(PermissionRequest request) =>
            Request.SessionId == request.SessionId && Request.AgentId == request.AgentId;
    }

    readonly List<(Pending Pending, string Code)> held = [];

    /// <summary>Every question on show, the oldest first.</summary>
    public IReadOnlyList<Pending> All => held.Select(h => h.Pending).ToList();

    /// <summary>A session's questions, the oldest first.</summary>
    public IReadOnlyList<Pending> Of(string sessionId) => held.Where(h => h.Pending.Request.SessionId == sessionId).Select(h => h.Pending).ToList();

    /// <summary>Whether a session has a question on show.</summary>
    public bool Asks(string sessionId) => held.Any(h => h.Pending.Request.SessionId == sessionId);

    /// <summary>
    /// A task's questions: those of every session the board has open on it (TaskBoard.TaskOf), the oldest first. What the
    /// task's page draws as cards and what its line's mark reads.
    /// </summary>
    public IReadOnlyList<Pending> OfTask(TaskBoard board, Guid taskId) =>
        held.Select(h => h.Pending).Where(p => board.TaskOf(p.Request.SessionId).Map(t => t.Id == taskId).GetValueOrDefault(false)).ToList();

    /// <summary>
    /// The manager session's questions, the oldest first (task 1e8c8b98): what the manager's page draws as cards and what
    /// the manager line on the bar and the panel says while one waits. Registered with <c>manager</c> set (Register).
    /// </summary>
    public IReadOnlyList<Pending> OfManager => held.Select(h => h.Pending).Where(p => p.Manager).ToList();

    /// <summary>
    /// A question registered under the script's slot, and the code the script must see in its answer. Refused for a
    /// slot name the script would not make, a slot that is not a folder in the desk's folder, one already registered, or
    /// one holding anything at all (a file planted before the question was asked). The asker's older question is taken
    /// off first and its slot deleted (one card per asker, the header's L5). <paramref name="listed"/>
    /// and <paramref name="mark"/> say how the question is watched (Pending).
    /// </summary>
    public Result<string> Register(string slot, PermissionRequest request, bool listed = true, TranscriptMark? mark = null,
        bool manager = false, Guid? relayId = null) =>
        Result.SuccessIf(SlotName.IsMatch(slot ?? ""), $"\"{slot}\" is not a permission slot")
            .Ensure(() => held.All(h => h.Pending.Slot != slot), $"The slot {slot} is already registered")
            .Bind(() => Result.Try(() => Directory.Exists(SlotPath(slot!)) && !Directory.EnumerateFileSystemEntries(SlotPath(slot!)).Any(),
                e => $"The slot could not be read: {e.Message}"))
            .Ensure(usable => usable, $"The slot {slot} is not a fresh, empty folder of the permission box")
            .Map(_ =>
            {
                AskedAgain(request);
                var code = RandomNumberGenerator.GetHexString(32, lowercase: true);
                var at = now();
                // A day when the list or a transcript can say the question was answered elsewhere, an hour for a dialog
                // when nothing can (UnwatchedHeldFor, task 9c9dcdb0).
                var shortened = !listed && mark is null && request.IsDialog;
                held.Add((new Pending(slot!, request, at, at + (shortened ? UnwatchedHeldFor : HeldFor), listed, mark, manager, relayId), code));
                Changed?.Invoke();
                return code;
            });

    /// <summary>
    /// The user's click: the answer written to the question's slot, atomically (a temporary file moved into place, so the
    /// script never reads half a line), and the question taken off the desk. Refused, with nothing written, for a
    /// question that is not on show: never asked, already answered, expired or ended.
    /// </summary>
    public Result Answer(string slot, PermissionDecision decision) =>
        // A dialog's slot takes its answers (AnswerDialog, AnswerPlan) or Pass; Allow and Deny are not answers to a dialog,
        // and its script would print nothing for them anyway (PermissionAnswer.LineFor).
        held.FirstOrDefault(h => h.Pending.Slot == slot).Pending is { } found && DecisionFits(found.Request, decision) is { IsFailure: true } refused
            ? refused
            // The manager may be switched to auto mode like any session (task 01e576f8 lifted task 1e8c8b98's refusal: the
            // manager starts in auto mode now, so the switch only brings a manager resumed in manual mode back to it).
            : Handed(slot, (path, code) => Write(path, AnswerFile, $"{code} {PermissionAnswer.WordOf(decision)}\n"));

    /// <summary>
    /// The user's answers to a multiple-choice dialog (question text to answer, DialogAsk): the hook's line kept IN
    /// MEMORY for the script to fetch (<see cref="Fetch"/>), then "&lt;code&gt; dialog" written to the slot's answer file,
    /// and the question taken off the desk. Refused, with nothing written and the question left on show, for answers that
    /// do not cover every question; refused like <see cref="Answer"/> for a question no longer on show.
    ///
    /// WHY THE LINE IS NOT A FILE (the branch's review, finding 1): the code authenticates the answer file's word, not a
    /// second file beside it. A dialog.json in the slot could be swapped by any process of the user that watches the
    /// folder, in the tick between Deskbar writing it and the script reading it, without knowing the code, and the hook
    /// would then print that process's JSON: a decision with permission rules of its own, say. So the script asks Deskbar
    /// for the line over the control pipe, whose server it checks is Deskbar's own executable (PipeTrust), showing its
    /// code; what it prints can only be what Deskbar holds.
    /// </summary>
    public Result AnswerDialog(string slot, IReadOnlyDictionary<string, string> answers) =>
        HandedLine(slot, request => DialogLine(request, answers));

    /// <summary>
    /// The user's click on a plan card (task 8dbbaa0b, PlanAsk): approve, approve and accept edits, or keep planning with
    /// a note. The hook's line travels as a dialog's answers do (<see cref="AnswerDialog"/>): kept in memory for the
    /// script to fetch, "&lt;code&gt; dialog" in the slot. Refused, with nothing written and the plan left on show, for
    /// keep planning without a note; refused like <see cref="Answer"/> for a plan no longer on show.
    /// </summary>
    public Result AnswerPlan(string slot, PlanDecision decision, string note = "") =>
        HandedLine(slot, request => PlanLine(request, decision, note));

    /// <summary>
    /// The user's click on a "Yes, and ..." built from one of Claude Code's permission_suggestions (task bd55bd54,
    /// PermissionChoices): the line that allows the call and hands that entry back (PermissionAnswer.SuggestionLine) kept
    /// in memory for the script to fetch, as a dialog's is, and "&lt;code&gt; fetch" written to the slot. Refused, with
    /// nothing written and the question left on show, for a dialog's slot and for an index the request does not have;
    /// refused like <see cref="Answer"/> for a question no longer on show.
    /// </summary>
    public Result AnswerSuggestion(string slot, int index) =>
        HandedLine(slot, request => SuggestionLine(request, index), PermissionAnswer.FetchWord);

    // An answer with a line built from data (a dialog's, or a picked suggestion's): the line `lineOf` makes for the slot's
    // request is kept for the script's fetch, then `word` goes into the slot and the question off the desk. A refused line
    // leaves everything as it was.
    Result HandedLine(string slot, Func<PermissionRequest, Result<string>> lineOf, string word = PermissionAnswer.DialogWord)
    {
        var found = held.FirstOrDefault(h => h.Pending.Slot == slot).Pending;
        if (found is null) return Result.Failure(Ended);
        if (found.IsCopy) return Result.Failure(AnsweredOnServer);
        return lineOf(found.Request)
            .Bind(line => Handed(slot, (path, code) =>
            {
                handedLines[slot] = (code, line, now() + FetchWindow, found.RelayId.HasValue);
                Write(path, AnswerFile, $"{code} {word}\n");
            }))
            // Noted for RemoteControl.CardsGone (task 28fd8550): the card leaves the desk the moment Send is pressed, a few
            // seconds before the dialog's PostToolUse settles the question, and in that gap the question must not be
            // reworded to "Answer in the session's terminal" as if the card had been handed back. A dialog's only: a
            // tool permission answered with Allow notes nothing either.
            .TapIf(word == PermissionAnswer.DialogWord, () => answeredOnCard[found.Request.SessionId] = now());
    }

    // When each session's dialog was last answered on its card (AnswerDialog), for AnsweredOnCardSince.
    readonly Dictionary<string, DateTimeOffset> answeredOnCard = new(StringComparer.Ordinal);

    /// <summary>Whether the session's dialog was answered on its card at or after <paramref name="since"/> (AnswerDialog).</summary>
    public bool AnsweredOnCardSince(string sessionId, DateTimeOffset since) =>
        answeredOnCard.TryGetValue(sessionId, out var at) && at >= since;

    /// <summary>How long a fetched answer line waits to be fetched: the script reads the answer file within a tick or two.</summary>
    public static readonly TimeSpan FetchWindow = TimeSpan.FromMinutes(1);

    // The answer lines waiting for their scripts, by slot, with the code a fetch must show: a dialog's or a plan's
    // (AnswerDialog, AnswerPlan) and a picked suggestion's (AnswerSuggestion, task bd55bd54). Fetch hands them over.
    // Relayed: the line is a relayed question's (hosted cards plan), which ReleaseAllButRelayed leaves for its script.
    readonly Dictionary<string, (string Code, string Line, DateTimeOffset Until, bool Relayed)> handedLines = [];

    /// <summary>
    /// An answer line (a dialog's, a plan's or a picked suggestion's), handed ONCE to the script of <paramref name="slot"/> that shows its code
    /// (`claude-permission --fetch`, RemoteControl.Permission). Refused for a wrong code, a slot with no line waiting, and
    /// a line past <see cref="FetchWindow"/>; a line handed or expired is gone.
    /// </summary>
    public Result<string> Fetch(string slot, string code)
    {
        handedLines.Where(h => now() >= h.Value.Until).Select(h => h.Key).ToList().ForEach(k => handedLines.Remove(k));
        if (!handedLines.TryGetValue(slot, out var handed) || !PermissionAnswer.Code.IsMatch(code) || handed.Code != code)
            return Result.Failure<string>("No answer waits for this slot.");
        handedLines.Remove(slot);
        return handed.Line;
    }

    const string Ended = "This question has ended. Answer it in the terminal.";
    const string AnsweredOnServer = "This question is answered through the server that runs its session.";

    // Takes the question off the desk and hands its answer to the script by `write` (the slot's folder and the code), or
    // says why it cannot: not on show, held past its time, or the slot gone.
    Result Handed(string slot, Action<string, string> write)
    {
        var index = held.FindIndex(h => h.Pending.Slot == slot);
        if (index < 0) return Result.Failure(Ended);
        // A copy has no slot here: its click goes to the server that holds the question (TakeCopy), never into a file.
        if (held[index].Pending.IsCopy) return Result.Failure(AnsweredOnServer);
        var (pending, code) = held[index];
        held.RemoveAt(index);
        Changed?.Invoke();
        if (now() >= pending.Until)
        {
            Delete(slot);
            return Result.Failure(Ended);
        }
        return Result.Try(() =>
        {
            var path = SlotPath(slot);
            if (!Directory.Exists(path)) throw new IOException("the slot is gone");
            write(path, code);
        }, e => $"The answer could not be handed to Claude Code ({e.GetType().Name}). Answer it in the terminal.");
    }

    // A file of the slot written atomically: a temporary file moved into place, so the script never reads half of it.
    static void Write(string path, string name, string text)
    {
        var temporary = Path.Combine(path, name + ".tmp");
        File.WriteAllText(temporary, text);
        File.Move(temporary, Path.Combine(path, name), overwrite: false);
    }

    /// <summary>Questions held past <see cref="HeldFor"/> taken off, their slots deleted. True when any went.</summary>
    public bool Expire()
    {
        RetryUndeleted();
        return Drop(h => now() >= h.Until);
    }

    // THE SCRIPT'S HEARTBEAT (task ca73633d, the review of the day-long hold). A card is only worth a click while its hook
    // script still reads the slot, and a day is long enough for the script to stop without a word reaching Deskbar:
    //   * a session started before the hold went from ten minutes to a day keeps the hook timeout it read at its start
    //     (Claude Code takes the hooks once per session), so Claude Code kills the script after twelve minutes, while the
    //     rewritten script and HeldFor would keep the card for a day and a click would answer nothing;
    //   * a session whose console closed or whose process was killed sends no SessionEnd, and its transcript never moves,
    //     so neither Forget nor Settle would take its card off.
    // So the script touches AliveFile in its slot every BeatTicks ticks (ClaudeSkill.PermissionScript), and Quiet takes off
    // a question whose script has not touched it for Silent. A script that dies with its session's console stops beating;
    // one that Claude Code kills on its timeout does too.
    //
    // SLEEP IS NOT SILENCE. While the machine sleeps the scripts stop ticking and Deskbar stops looking, and on waking the
    // last beat is as old as the sleep. A look that comes more than half of Silent after the one before it (the keeper
    // looks every five seconds) therefore starts the count again from that look, which gives every script time to beat.

    /// <summary>The empty file the hook script touches in its slot while it waits (its heartbeat, see Quiet).</summary>
    public const string AliveFile = "alive";

    /// <summary>How many of its ticks (about a second each) the script waits between beats.</summary>
    public const int BeatTicks = 15;

    /// <summary>How long a script may go without a beat before its question is taken off: five beats' room.</summary>
    public static readonly TimeSpan Silent = TimeSpan.FromSeconds(BeatTicks * 5);

    // The keeper's last look, and the moment silence is counted from after a gap between looks (the header above).
    DateTimeOffset? lastQuietLook;
    DateTimeOffset quietFrom = DateTimeOffset.MinValue;

    /// <summary>
    /// Questions whose hook script has stopped beating for <see cref="Silent"/> taken off, their slots deleted: the script
    /// is gone, so a click would answer nothing (the header above). Silence counts from the question's arrival when no
    /// beat has come yet. True when any went.
    /// </summary>
    public bool Quiet()
    {
        var at = now();
        if (lastQuietLook is { } last && at - last > Silent / 2) quietFrom = at;
        lastQuietLook = at;
        // A copy has no heartbeat here: the server's own Quiet ends its question, and the server's next set takes the copy.
        return Drop(h => !h.IsCopy && at - new[] { h.Arrived, LastBeat(h.Slot), quietFrom }.Max() >= Silent);
    }

    // When the slot's heartbeat file was last written; long ago when it is missing (the API's answer for no file is the
    // year 1601) or cannot be read.
    DateTimeOffset LastBeat(string slot) =>
        Result.Try(() => new DateTimeOffset(File.GetLastWriteTimeUtc(Path.Combine(SlotPath(slot), AliveFile)), TimeSpan.Zero))
            .GetValueOrDefault(DateTimeOffset.MinValue);

    /// <summary>
    /// Every question of a session taken off, its agents' included, their slots deleted: the process that asked is gone.
    /// True when any went.
    /// </summary>
    /// <remarks>
    /// A client's copies are passed by (plan 2026-12-11-hosted-permission-cards, R2): the server sees the same hooks first
    /// (RemoteControl.ClaudeHook settles a hosted session's questions there before carrying the hook), ends its question,
    /// and its next set takes the copy. Dropping the copy here as well would lose it for good if the server's question
    /// lived on, since a set that did not change is not sent again until the server's resend.
    /// </remarks>
    public bool Forget(string sessionId) => Drop(h => !h.IsCopy && h.Request.SessionId == sessionId);

    /// <summary>
    /// The older question of <paramref name="newer"/>'s asker taken off, its slot deleted: it asks again, so it no longer
    /// waits on that one. The session's other askers may still wait on theirs (the header). True when it went.
    /// </summary>
    public bool AskedAgain(PermissionRequest newer) => Drop(h => !h.IsCopy && h.SameAsker(newer));

    /// <summary>
    /// The session's main thread went on (its turn ended, or the user typed to it): its own question is settled. An
    /// agent's dialog can wait on through that (measured, the header), so an agent's question goes only when no transcript
    /// mark watches it and the session list does not either (Pending.Listed): nothing else would then take it off.
    /// True when any went.
    /// </summary>
    public bool TurnWentOn(string sessionId) =>
        Drop(h => !h.IsCopy && h.Request.SessionId == sessionId && (h.Request.AgentId.HasNoValue || h.Mark is null && !h.Listed));

    /// <summary>
    /// After a read of the session list: the questions of sessions that no longer wait on a permission prompt taken off
    /// (answered in the terminal, or the session went). Only questions that arrived before <paramref name="seenBefore"/>
    /// count, because a question newer than the read may not show in it yet. True when any went.
    /// </summary>
    public bool Keep(Func<string, bool> stillAsking, DateTimeOffset seenBefore) =>
        Drop(h => h.Listed && h.Arrived < seenBefore && !stillAsking(h.Request.SessionId));

    /// <summary>
    /// The questions whose asker's transcript went on past them taken off: the user answered in the session's own dialog
    /// (TranscriptMark). A terminal or VS Code session's, and a background session's where the list cannot tell (below).
    /// True when any went.
    /// </summary>
    /// <remarks>
    /// A BACKGROUND session's question is the list's to judge (Keep), but the list says "blocked" of the whole session for
    /// as long as any of its dialogs waits (measured 2026-12-22: it still said so after one of two agents was answered),
    /// and also after a turn that ended with a question (ClaudeAgents). So with several on show their marks judge them,
    /// and an agent's lone question is judged by its mark too when that names the asking call. A lone question whose mark
    /// names no call stays the list's: another call's result could pass for its answer (TranscriptMark's header).
    /// </remarks>
    public bool Settle()
    {
        // Counted before any goes, so two answered between two ticks leave together.
        var several = held.Where(h => !h.Pending.IsCopy).GroupBy(h => h.Pending.Request.SessionId, StringComparer.Ordinal)
            .Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        return Drop(h => h.Mark is { } mark && (!h.Listed || mark.Call.HasValue || several.Contains(h.Request.SessionId)) && mark.MovedOn());
    }

    /// <summary>Every question taken off and its slot deleted: Deskbar exits, or the setting went off.</summary>
    public bool ReleaseAll()
    {
        // Answer lines not yet fetched go too: their scripts find no slot, or no line, and print nothing.
        handedLines.Clear();
        return Drop(_ => true);
    }

    /// <summary>
    /// On start: every slot folder left in the box deleted, except those of questions handed over and put back
    /// (<see cref="Resume"/>): no other slot can be answered by a Deskbar that just started. Only folders named as slots
    /// are touched.
    /// </summary>
    public void Sweep()
    {
        if (!Directory.Exists(folder)) return;
        foreach (var slot in Result.Try(() => Directory.GetDirectories(folder)).GetValueOrDefault([])
                     .Select(Path.GetFileName).Where(n => n is not null && SlotName.IsMatch(n) && held.All(h => h.Pending.Slot != n)))
            Delete(slot!);
    }

    /// <summary>
    /// A restarting Deskbar's exit (task 760a75f5, PermissionHandover): every question taken off the desk as it is, its
    /// slot LEFT in place so its script keeps reading it, and handed back for the copy that follows. A question not read
    /// from a hook has nothing to read again and is released instead. Answer lines not yet fetched are dropped: their
    /// scripts fetch over the pipe, which is down while Deskbar restarts, and then print nothing, so the terminal asks.
    /// </summary>
    public IReadOnlyList<PermissionHandover.Entry> HandOver()
    {
        handedLines.Clear();
        var handed = held.Select(h => PermissionHandover.Entry.Of(h.Pending, h.Code)).Where(e => e.HasValue).Select(e => e.Value).ToList();
        // What cannot be handed over goes as ReleaseAll would take it, slot and all; the rest leave the desk only.
        Drop(h => handed.All(e => e.Slot != h.Slot));
        // Raised only when something left, as Drop does: on an exit, the handlers repaint windows that are going.
        if (held.Count > 0)
        {
            held.Clear();
            Changed?.Invoke();
        }
        return handed;
    }

    /// <summary>
    /// A starting Deskbar putting back the questions the copy before it handed over (<see cref="HandOver"/>), then sweeping
    /// every other slot (<see cref="Sweep"/>). An entry is put back only while it is still offered, its slot is a folder
    /// of the box with no answer written in it, its code is well formed, its hook's JSON reads again, and no question
    /// already holds the slot; one per asker, the newest (one card per asker, the header's L5). The count put back.
    /// </summary>
    public int Resume(IEnumerable<PermissionHandover.Entry> entries)
    {
        var at = now();
        var back = entries
            .Where(e => SlotName.IsMatch(e.Slot) && PermissionAnswer.Code.IsMatch(e.Code) && at < e.Until && Waiting(e.Slot))
            .Select(e => e.ToPending().Map(p => (Pending: p, e.Code)))
            .Where(h => h.HasValue && held.All(k => k.Pending.Slot != h.Value.Pending.Slot))
            .Select(h => h.Value)
            .GroupBy(h => (h.Pending.Request.SessionId, h.Pending.Request.AgentId))
            .Select(g => g.MaxBy(h => h.Pending.Arrived))
            .ToList();
        held.AddRange(back);
        Sweep();
        if (back.Count > 0) Changed?.Invoke();
        return back.Count;
    }

    // A handed-over slot its script may still be reading: the folder is there and holds no answer yet.
    bool Waiting(string slot) =>
        Result.Try(() => Directory.Exists(SlotPath(slot)) && !File.Exists(Path.Combine(SlotPath(slot), AnswerFile))).GetValueOrDefault(false);

    bool Drop(Func<Pending, bool> which)
    {
        var going = held.Where(h => which(h.Pending)).ToList();
        going.ForEach(h =>
        {
            held.Remove(h);
            // A copy's slot is a name only (relay-<id>), not a folder of the box.
            if (!h.Pending.IsCopy) Delete(h.Pending.Slot);
        });
        if (going.Count > 0) Changed?.Invoke();
        return going.Count > 0;
    }

    // A slot that will not go (held open by the script for a moment) is left; the script's own deadline ends it.
    // A slot whose folder could not be deleted is tried again on every Expire (every five seconds from the keeper) until it
    // goes (the branch's review). Since the heartbeat a dropped slot is no longer empty: the script reopens its alive file
    // every beat (and a virus scanner may look at it), so a delete landing in that instant meets a sharing violation, or a
    // file made again between the file delete and the folder's removal. Nothing else would retry, the question is already
    // off the desk, and the script, finding its slot still there, would beat on until its day-long deadline.
    readonly HashSet<string> undeleted = new(StringComparer.Ordinal);

    void Delete(string slot)
    {
        if (!Deleted(slot)) undeleted.Add(slot);
    }

    bool Deleted(string slot) =>
        Result.Try(() =>
        {
            var path = SlotPath(slot);
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }).IsSuccess;

    // The slots left over from an earlier failed delete, tried again.
    void RetryUndeleted() => undeleted.RemoveWhere(Deleted);

    string SlotPath(string slot) => Path.Combine(folder, slot);

    // ---- HOSTED QUESTIONS (plan docs/superpowers/plans/2026-12-11-hosted-permission-cards.md) ----
    //
    // A session the paired server runs for one of the client's tasks asks its permissions on the server: its hook script
    // makes its slot there and registers with the server's Deskbar. THE SERVER OWNS THE QUESTION: the slot, the code and
    // every rule that ends it (the heartbeat, its own `claude agents`, the session's hooks, the hold) stay there, and the
    // question is registered with a RelayId. The server sends the client every relayed question as a set
    // (HostedQuestions), and the client holds a COPY of each (Host set), drawn as a card like a local question. A copy's
    // click never writes anything here: the board checks it with the same rules the desk applies (DecisionFits,
    // DialogLine, PlanLine, SuggestionLine), takes the copy off (TakeCopy) and sends the decision to the server, whose desk
    // writes the slot through Answer, AnswerDialog, AnswerPlan or AnswerSuggestion from its own request. The code never
    // crosses the link.
    //
    // A copy is touched only by Mirror (the server's set), TakeCopy and PutBack (a click), Expire (its hold) and the
    // releases (ReleaseAll, HandOver). Quiet, Keep, Settle, Forget and a local Register pass it by: each of them watches
    // something that exists only on the server, which ends the question there, and the next set follows.

    /// <summary>A copy as the server's set describes it: the server's id, the request, and how long it is still offered.</summary>
    public sealed record Copy(Guid Id, PermissionRequest Request, TimeSpan Held);

    /// <summary>The slot name a copy is kept under: never one the hook script makes (SlotName), so no folder is touched.</summary>
    public static string CopySlot(Guid id) => $"relay-{id:N}";

    /// <summary>On the server: the questions relayed to the paired client, the oldest first.</summary>
    public IReadOnlyList<Pending> Relayed => held.Select(h => h.Pending).Where(p => p.RelayId.HasValue && !p.IsCopy).ToList();

    /// <summary>On the server: the slot of the relayed question with this id, if it is still on show.</summary>
    public Maybe<string> SlotOfRelay(Guid id) =>
        Maybe.From(held.Select(h => h.Pending).FirstOrDefault(p => !p.IsCopy && p.RelayId == id)?.Slot);

    /// <summary>
    /// On the client: the copies of <paramref name="host"/>'s questions made to match its set. A new one is added (one card
    /// per asker: it takes the place of that asker's older question of either kind), one no longer in the set goes, and
    /// one already held stays as it is. <paramref name="stillPaired"/> says which other hosts are still paired: their
    /// copies are theirs to change; a copy of any other host goes. Left out, every other host's copies go. True when
    /// anything changed.
    /// </summary>
    public bool Mirror(Guid host, IReadOnlyList<Copy> copies, Func<Guid, bool>? stillPaired = null)
    {
        var wanted = copies.GroupBy(c => (c.Request.SessionId, c.Request.AgentId)).Select(g => g.Last()).ToList();
        var slots = wanted.Select(c => CopySlot(c.Id)).ToHashSet(StringComparer.Ordinal);
        // A copy of a host no longer paired goes too: it would otherwise wait out its hold, and nothing could send its
        // click. With several servers paired (docs/superpowers/specs/2026-12-12-server-first-placement-design.md), a copy of
        // another paired server stays: only that server's own sets change its copies.
        bool Other(Guid? of) => of != host && !(of is { } id && stillPaired is not null && stillPaired(id));
        var changed = Drop(h => h.IsCopy && (Other(h.Host) || h.Host == host && !slots.Contains(h.Slot)));
        var at = now();
        var added = wanted.Where(c => held.All(h => h.Pending.Slot != CopySlot(c.Id))).ToList();
        added.ForEach(c =>
        {
            Drop(h => h.SameAsker(c.Request));
            held.Add((new Pending(CopySlot(c.Id), c.Request, at, at + c.Held, Listed: false, Mark: null, Manager: false, RelayId: c.Id, Host: host), ""));
        });
        if (added.Count > 0) Changed?.Invoke();
        return changed || added.Count > 0;
    }

    /// <summary>
    /// On the client: a copy taken off for the user's click, after <paramref name="check"/> (the rule its kind of answer
    /// has on the desk) passed. A refused check leaves the copy, so the card keeps its picks and says why. <paramref
    /// name="onCard"/>: a dialog's or plan's answer, noted for AnsweredOnCardSince as HandedLine notes a local one, so the
    /// dialog's question is not reworded in the moment before the server's next set.
    /// </summary>
    public Result<Pending> TakeCopy(string slot, Func<PermissionRequest, Result> check, bool onCard)
    {
        var index = held.FindIndex(h => h.Pending.Slot == slot && h.Pending.IsCopy);
        if (index < 0) return Result.Failure<Pending>(Ended);
        var pending = held[index].Pending;
        if (now() >= pending.Until)
        {
            held.RemoveAt(index);
            Changed?.Invoke();
            return Result.Failure<Pending>(Ended);
        }
        return check(pending.Request)
            .Map(() =>
            {
                held.RemoveAt(index);
                if (onCard) answeredOnCard[pending.Request.SessionId] = now();
                Changed?.Invoke();
                return pending;
            });
    }

    /// <summary>
    /// On the client: a copy put back after its answer could not be sent, unless its asker has another question on show
    /// by now or the copy's hold has run out.
    /// </summary>
    public void PutBack(Pending copy)
    {
        if (!copy.IsCopy || now() >= copy.Until || held.Any(h => h.Pending.SameAsker(copy.Request))) return;
        held.Add((copy, ""));
        Changed?.Invoke();
    }

    /// <summary>
    /// Every question taken off except those relayed to the paired client: the keeper's release when this PC's Inbox look
    /// is off (PermissionKeeper). A relayed question is drawn on the client, whose own Inbox look decides (R3); this PC's
    /// copies of a server's questions go, since this PC can no longer draw them.
    /// </summary>
    public bool ReleaseAllButRelayed()
    {
        // As ReleaseAll does, the answer lines not yet fetched go too, except a relayed question's (review of the code).
        handedLines.Where(h => !h.Value.Relayed).Select(h => h.Key).ToList().ForEach(k => handedLines.Remove(k));
        return Drop(h => h.RelayId is null || h.IsCopy);
    }

    /// <summary>
    /// On the server: the questions relayed to the paired client taken off, their slots deleted (the scripts then print
    /// nothing and the terminal asks): this PC's permission setting went off, so it no longer offers them.
    /// </summary>
    public bool ReleaseRelayed() => Drop(h => h.RelayId.HasValue && !h.IsCopy);

    // ---- the desk's rules for each kind of answer, shared by a local click and a copy's (the board checks a copy's with
    // them before taking it, so a refusal keeps the card as a local one does) ----

    /// <summary>Allow, Deny and AllowAuto answer a tool permission; a dialog takes its answers, or Pass.</summary>
    public static Result DecisionFits(PermissionRequest request, PermissionDecision decision) =>
        request.IsDialog && decision != PermissionDecision.Pass
            ? Result.Failure("This question takes its answers, not Allow or Deny.")
            : Result.Success();

    /// <summary>The hook's line for a multiple-choice dialog's answers, or why there is none.</summary>
    public static Result<string> DialogLine(PermissionRequest request, IReadOnlyDictionary<string, string> answers) =>
        DialogAsk.Of(request)
            .ToResult("This question is not a dialog Deskbar can answer. Answer it in the terminal.")
            .Bind(dialog => dialog.AnswerLine(answers));

    /// <summary>The hook's line for a plan's decision and note, or why there is none.</summary>
    public static Result<string> PlanLine(PermissionRequest request, PlanDecision decision, string note) =>
        PlanAsk.Of(request)
            .ToResult("This question is not a plan Deskbar can answer. Answer it in the terminal.")
            .Bind(plan => plan.AnswerLine(decision, note));

    /// <summary>The hook's line for one of Claude Code's permission suggestions, or why there is none.</summary>
    public static Result<string> SuggestionLine(PermissionRequest request, int index) =>
        request.IsDialog
            ? Result.Failure<string>("This question takes its answers, not Allow or Deny.")
            : index >= 0 && index < request.Suggestions.Count
                // Re-serialising the entry can throw on text JSON allows but .NET will not write (a lone surrogate
                // escape, say), which must not reach the click handler as an exception.
                ? Result.Try(() => PermissionAnswer.SuggestionLine(request.Suggestions[index]),
                    _ => "This choice could not be handed to Claude Code. Answer it in the terminal.")
                : Result.Failure<string>("This choice is not one Claude Code offered. Answer it in the terminal.");
}
