using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

using Deskbar.Core.Remote;

namespace Deskbar.Core.Control;

// `claude-hook`: WHAT CLAUDE CODE'S HOOKS SAY TO DESKBAR, and the `task` forms a session runs for its own task.
// Design: docs/superpowers/specs/2026-11-22-tasks-board-design.md ("Claude sessions", "What a session is offered",
// "Asking and the blink", "After Done or Closed", "Non-interactive sessions", "Who gets it"); plan Tasks 7 and 8;
// measurements in docs/superpowers/notes/2026-11-22-claude-hook-probes.md.
//
//   claude-hook [--entry <value>] [--attended <value>] [--job <value>] [--from <folder>] --json <text>
//
// The hook scripts (written by ClaudeSkill in the app: claude-hook.cmd for Notification and Stop, claude-task-hook.cmd
// for SessionStart, UserPromptSubmit and SessionEnd) run this on every event they are registered for, with the
// hook's JSON on the client's stdin; the client sends it on as --json (ControlArguments.WithInput). --entry and
// --attended are CLAUDE_CODE_ENTRYPOINT and CLAUDE_CODE_SESSION_ATTENDED as the script passed them, and --job is
// CLAUDE_JOB_DIR (set only for a background session, which counts as attended though ATTENDED says 0); ClaudeHookEvent
// turns them into Headless. --from is the session's folder: CLAUDE_PROJECT_DIR, or the client's own folder when Claude
// Code did not set it (ControlArguments.WithCallerFolder). It is normalised (FolderPath: the long form of an 8.3 path,
// one kind of slash, no trailing separator) before it finds a VS Code window or is stored on the task's session.
//
// THE REPLY'S OUTPUT IS WHAT THE SESSION READS: Claude Code adds a SessionStart or UserPromptSubmit hook's stdout to the
// session's context. So it is plain text (SessionBriefing), not the JSON every other command answers, and it is EMPTY
// unless there is something for the session to know. A PostToolUse hook's plain stdout reaches no model, so the one
// PostToolUse answer (ToolRan: PullRequestsOpened, AskEndsTurn, CommentAnswersOnce, PlanChoice) is Claude Code's hookSpecificOutput JSON instead (MailContext). Exit 0 always, except for JSON that is not a hook's (exit 1,
// nothing on stdout): the script turns every exit into 0 anyway, because a Stop hook that exits 2 tells Claude to keep
// going.
//
// The events:
//   Notification, Stop   ask for the user, exactly as the script's `attention` did before this verb existed: the
//                        session's workspace blinks unless the user is on it. Nothing comes back for the session. A
//                        permission prompt never changes a task's status (spec: only an explicit ask does), and a
//                        headless session's asks blink as before (no ruling changes that).
//   SessionStart         the briefing (SessionBriefing.Start). A session that already has a task (a resumed one keeps its
//                        id; a compacted one never ended) is named its task, live on it again; any other is offered the
//                        tasks of its workspace (TaskBoard.Offered; the workspace found as `task new` finds it,
//                        SessionWorkspace) and told how to join one or create its own.
//   UserPromptSubmit     the user's next message changes no status. A task waiting on the user stays waiting (Ruling 49):
//                        the session resolves it with `task answered`. A Done task stays Done (2026-11-23): the session
//                        runs `task join <id>` if the message gives it more work. Then one line reminding the session of
//                        its task, its open question, that it is done, or that the user closed it (SessionBriefing.Prompt).
//   SessionEnd           the session is marked ended; its task stays open ("no live session"). Nothing to read.
//   PostToolUse          only for a Bash or PowerShell command matching `gh pr create*`, `*task ask*` or `*task comment*` (the entries' `if` filter,
//                        ClaudeHooks): the pull request it opened goes on the session's own task (task e7aa49b1,
//                        TaskPullRequests). When that task is in flight, the hook's JSON additionalContext tells the
//                        session Deskbar watches it (task 17239085, SessionBriefing.Opened); otherwise nothing to
//                        read. `gh issue create` the same way, and `gh pr comment` puts the pull request on as asked
//                        (PR comment watch, PullRequestsOpened). A command matching `*task ask*` that left the session's
//                        task waiting on the user hears EndTurnText (task 283c3505, AskEndsTurn). One matching
//                        `*task comment*` that left the session's comment on its task hears that an answer belongs in
//                        the closing reply instead (CommentAnswersOnce). Also for
//                        AskUserQuestion (DialogAnswered, below), and for the Skill tool (no `if`, matched to the tool):
//                        loading writing-plans while AppState.ClaudePlanChoiceInEffect hears PlanExecution.Text, so the
//                        session picks the plan's execution method itself (task 1d9b2ce5, PlanChoice).
//   PreToolUse           only for AskUserQuestion, Claude Code's multiple-choice dialog: its questions become the task's
//                        question, as `task ask` would make them (task 493b7ba9, DialogQuestion). Nothing to read.
//   Interrupt            a turn was stopped (Esc, a stop request, a refused permission, a rewind; Claude Code 2.1.335 and
//                        later): the turn ends for the cap and the working halo, as a Stop ends it, and any question a
//                        dialog of that turn left on a task is settled (task 5dd21d5c, TurnInterrupted). Nothing to read.
//   PermissionDenied     auto mode refused a call: recorded, and answered `retry: true`, so the session's retry goes to the
//                        user's approval instead (task 686bc5c6, RemoteControl.Refused.cs). Only while the card is on.
//
// A THROWAWAY session (a temp or job tmp folder, no task ever; task 98a6378a, IsThrowaway) gets nothing from SessionStart
// and UserPromptSubmit and is never adopted, like the manager.
//
// A SESSION THE USER STARTED BY HAND (VS Code, a terminal) is left out the same way while AppState.ClaudeOwnSessionsOnly is
// in effect (task 00cf2ab1, IsLeftOut), unless it is on a task. Off by default: nothing differs from a session that is not.
//
// The three task events do nothing at all, and print nothing, for a HEADLESS session (`claude -p`, SDK runs, scheduled
// agents; ClaudeHookEvent's rule), when sessions do not keep tasks (AppState.ClaudeTasksInEffect: a hook entry left
// behind by a crash must not act on a setting that is off), and in a copy with no task service.
//
// FORMER LIMITATION (Ruling 33, gone with Ruling 49): a /loop check-in inside an attended session arrives as a
// UserPromptSubmit that cannot be told from the user's own message, so it used to count as the user answering. Now a
// prompt answers nothing: the session runs `task answered` when the question is settled, and a loop's prompt only
// repeats the reminder that the question is open.
public sealed partial class RemoteControl
{
    ControlReply ClaudeHook(IReadOnlyList<string> rest) =>
        ControlArguments.ParseClaudeHook(rest)
            .Bind(request => HookIn(request).Map(hook => (request, hook)))
            // Before the keep-warm split: a new process orphans the old waiter whatever started it (OrphanedWaiterRetired).
            .Tap(found => OrphanedWaiterRetired(found.hook))
            // Before the keep-warm split too: a round's Stop names the session's scheduled prompts like any other
            // (ScheduledHeard), and a cron of a session idle under keep-warm must still not pass for the user.
            .Tap(found => ScheduledHeard(found.hook))
            // A SESSION THIS PC RUNS FOR A TASK ON THE PAIRED PC (remote sessions step 4, plan
            // docs/superpowers/plans/2026-12-10-remote-sessions-step4.md): this PC has no task for it, so none of the rules
            // below may see its hook here. The hook goes to the paired PC, whose rules run it against the task (Hosted
            // answers Pending and the caller polls), or, when it cannot go, gets the quiet answer step 3 gave.
            // A KEEP-WARM ROUND'S HOOK (task c7626c04, KeptWarm below) is answered here, before every rule that follows:
            // none of them may see it, since each would take the round for a turn of work (a reply, a turn begun or
            // ended, a question settled, a nudge, a delivery, a blink).
            // THE HOSTED RELAY COMES FIRST (task de76f36f). A hosted session's keep-warm round is the paired PC's: it judges
            // the round, sends it here (HostedActKind.KeepWarm) and ends it when the round's Stop reaches it, through its
            // own KeptWarm, which then keeps the round from its task. Split here first, the round's marked prompt set a
            // turn mark on THIS PC's desk (KeepWarmDesk.Prompted needs no round of its own), the Stop that followed was
            // taken for this PC's own round and answered quietly, and the client never heard it. Measured on 2026-12-16:
            // every round IT-PC094 ran for session 9fdb2501 overnight ended "got no reply within 5 minutes", so each was
            // measured only by the server's timeout and its session left running for the whole five minutes. This PC
            // never keeps a hosted session warm itself (it has no task for it). One exception keeps its own round first:
            // the relay also holds a hook by its FOLDER while a hosted launch there has not printed its id yet
            // (RemoteHosting's held branch), so a round of this PC's own in that folder would lose its start and marked
            // prompt to the hold and its Stop would reach Heard as real work. OwnRoundHook catches that, and only while a
            // round of this PC's own is in flight, so a hosted session's hooks always go on.
            .Match(found => OwnRoundHook(found.hook, found.request.From) && KeptWarm(found.hook, found.request.From)
                ? Quiet
                : HostedHook(found.hook, Folder(found.request.From) ?? Folder(found.hook.Folder), rest)
                    // A hosted session's Stop, the user's prompt, its end or a resume settle the question this PC holds for
                    // it (plan 2026-12-11-hosted-permission-cards): the hook goes on to the client, so Heard's own settle
                    // never runs here, and the client's copy follows the relay's next set.
                    .Map(reply =>
                    {
                        QuestionsSettledBy(found.hook);
                        return reply;
                    })
                    .GetValueOrDefault(() => KeptWarm(found.hook, found.request.From) ? Quiet : Heard(found.request, found.hook)),
                ControlReply.Fail);

    // THE HOOK IN A REQUEST, WITH A CLEARED SESSION KNOWN AS ITS OWN JOB (Deskbar tasks a550456f and 5d29f42c). Every
    // claude-* verb reads its hook here.
    //
    // A background session is told from a headless `claude -p` by its job folder being named after its own id
    // (ClaudeHookEvent.OwnJob). A /clear breaks that: the conversation gets a new id while the job folder keeps the old
    // one. Every hook of it then read as headless, so its Stop registered no comment waiter. Measured on 2026-12-29: two
    // messages the user wrote on an assistant's page while it was compacting went into its inbox, and nobody ever
    // read them. No cleared assistant had registered one waiter in the whole trace, while uncleared ones did on every turn.
    // A task's session the user typed /clear in lost more: its SessionStart was dropped too, so it never took the cleared
    // conversation's place on the task (JoinAfterClear).
    //
    // So a hook that reads as headless is a background session's after all when its job runs that very conversation
    // (RunsInJob). A `claude -p` started from the session's Bash inherits the job folder but has an id of its own, which
    // the job does not name, so it stays headless.
    Result<ClaudeHookEvent> HookIn(ClaudeHookRequest request) =>
        ClaudeHookEvent.Parse(request.Json!, request.Entrypoint, request.Attended, request.Job)
            .Map(hook => hook.Headless && (KnownCleared(hook, request) || RunsInJob(hook, request))
                ? hook with { Headless = false, Background = true, ClearedJob = ClaudeHookEvent.JobFolder(request.Job).Map(JobName) }
                : hook)
            .Tap(hook => hook.ClearedJob.Tap(job => clearedJobs = clearedJobs.SetItem(hook.SessionId, job)));

    // The conversations found running in another's job, with that job's name. A second /clear moves the job's file on to the
    // third conversation, and the second one's SessionEnd can be read here after that: without this it would count as
    // headless, the clear would go unnoticed and the task would lose its session.
    ImmutableDictionary<string, string> clearedJobs = ImmutableDictionary<string, string>.Empty;

    bool KnownCleared(ClaudeHookEvent hook, ClaudeHookRequest request) =>
        clearedJobs.TryGetValue(hook.SessionId, out var known)
        && ClaudeHookEvent.JobFolder(request.Job).Map(JobName).Map(job => string.Equals(job, known, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false);

    static string JobName(string jobFolder) => jobFolder.Split('\\', '/').Last();

    // Whether the job a hook's CLAUDE_JOB_DIR names runs the hook's conversation (HookIn). An assistant's record is asked
    // first: it holds both ids and costs no read. For everything else the job's own file says
    // (TaskSessionCommands.JobConversation). It is read only for a hook that looks headless and has a job folder, and it
    // names the new conversation by the time the /clear's own SessionStart comes (measured 2026-12-29 on 2.1.358).
    bool RunsInJob(ClaudeHookEvent hook, ClaudeHookRequest request)
    {
        var folder = Folder(request.From) ?? Folder(hook.Folder);
        return ClaudeHookEvent.JobFolder(request.Job) is { HasValue: true } job
            && ((IsManagerFolder(folder) && ManagerRecordOf(AssistantOf(folder)) is { } record && record.SessionId == hook.SessionId
                    && string.Equals(record.JobShortId, JobName(job.Value), StringComparison.OrdinalIgnoreCase))
                || (taskSessions?.JobConversation(job.Value) ?? Maybe<string>.None) == hook.SessionId);
    }

    // A cleared hosted session's hook as the paired PC must read it (Deskbar task 5d29f42c): that PC has no job file of a
    // session running here, so --job goes along named after the conversation, which it reads as the session's own job.
    static IReadOnlyList<string> ForPairedPc(ClaudeHookEvent hook, IReadOnlyList<string> args) =>
        hook.ClearedJob.HasNoValue
            ? args
            : args.Select((word, i) => i > 0 && args[i - 1] == "--job" ? hook.SessionId[..Math.Min(8, hook.SessionId.Length)] : word).ToList();

    // Whether this hook belongs to a keep-warm round THIS PC has in flight (task de76f36f, see ClaudeHook): its session
    // or copy is the round's, its turn is a round's, it is the round's resume or fork, or it is a marked prompt in the
    // round's folder while the copy's id is not known yet (the prompt that teaches it, KeepWarmDesk.Prompted). Nothing
    // without a round in flight here, so on a server a hosted session's round, which is the client's, never matches.
    bool OwnRoundHook(ClaudeHookEvent hook, string? from) =>
        taskSessions?.KeepWarm is { InFlight: { HasValue: true } inFlight } desk
        && (desk.Touches(hook.SessionId)
            || RoundStarting(hook, from)
            || (hook.Event == "UserPromptSubmit" && inFlight.Value is { Resumed: true, Copy.HasValue: false } call
                && hook.Prompt.Map(SessionBriefing.OnlyKeepWarm).GetValueOrDefault(false)
                && (Folder(from) ?? Folder(hook.Folder)) is { } folder && FolderPath.Same(call.Folder, folder, LongPath)));

    // The answer for a hosted session's hook (TaskSessionCommands.Hosted); none for every other session's.
    Maybe<ControlReply> HostedHook(ClaudeHookEvent hook, string? folder, IReadOnlyList<string> rest) =>
        string.IsNullOrWhiteSpace(hook.SessionId) || taskSessions is null
            ? Maybe<ControlReply>.None
            : taskSessions.Hosted(new HostedCaller(hook.SessionId.Trim(), folder, [ControlArguments.ClaudeHookVerb, .. ForPairedPc(hook, rest)], Hook: true)
                { ClearedJob = hook.ClearedJob });

    // A NEW CLAUDE PROCESS FOR A SESSION ORPHANS ITS COMMENT WAITER (task 36c683c2). The waiter a turn's Stop starts
    // (claude-wait-hook.cmd) outlives the process that started it, and its generation stays in the gen file, so Deskbar
    // keeps counting it as alive (CommentInbox.Lapsed false) and sends the session's next message into the inbox, where
    // the orphan claims it and prints it to nobody (it is left behind as <id>.md.<its generation>). Deskbar's own resumes
    // retire the waiter first (ManagerActions.ResumeRetiringWaiter, ClaudeSessions.WakeNow), but a process Deskbar did not
    // start was not covered. Measured on 2026-12-01: at 02:36 local Claude Code restarted every background session itself
    // (a burst of SessionStart hooks within two minutes, 2.1.332 before and 2.1.333 after), the manager among them. The
    // manager's 02:04 waiter claimed the 02:52 wake and the session never saw it, and the user's two page messages of
    // 08:52 sat in the inbox until a typed message's turn ended; nine task sessions restarted in the same burst lost
    // their keep-warm rounds the same way.
    //
    // So a SessionStart that means a new process (startup, resume, or none named) retires the session's waiter:
    // the orphan sees its gen file gone and exits within one poll, and the session counts as having no waiter until its
    // next turn's Stop registers one. A message in that gap takes the lapsed waiter's road (CommentWake.PlanFor): an idle
    // background session is stopped and resumed with it, and any other keeps it in the inbox for its next turn, where no
    // orphan can take it first. A compact or a /clear happens INSIDE the running process, whose waiter is still the live
    // one, so those leave it alone; so does a fork, which starts under a new id, and any source a later Claude Code adds,
    // since only the sources named here are known to mean a new process (review of the branch). A headless run (`claude -p --resume`, Deskbar's own compaction among them) gets
    // no waiter of its own (ClaudeWait) and is left out too, so it never takes the live process's waiter away; a
    // subagent never starts a session.
    //
    // THE WAITER AT A SESSION'S START IS NOT AN ORPHAN (task 9884f7ec). Since a waiter also starts on SessionStart
    // (ClaudeHooks.Sync's `startWaiter`), the same start runs two hooks side by side: the task script's, which lands here,
    // and the waiter's registration (ClaudeWait). They reach the pipe in either order. Retired first, nothing is lost: the
    // registration that follows writes a new generation. Retired AFTER, the retirement would take the fresh waiter of the
    // new process and leave the session waiterless again, the very bug the start waiter is for. So a waiter registered by
    // this session's own start within StartWaiterGrace is left alone: its registration already wrote a newer generation
    // than any orphan's, so every orphan has lost the inbox to it anyway.
    void OrphanedWaiterRetired(ClaudeHookEvent hook)
    {
        if (inbox is { } box && hook.Event == "SessionStart" && !hook.Headless && !hook.FromSubagent
            && hook.Source.Map(source => source is "startup" or "resume").GetValueOrDefault(true)
            && !(startWaiters.TryGetValue(hook.SessionId, out var registered) && HookNow - registered < StartWaiterGrace))
            box.Retire(hook.SessionId);
    }

    // When each session last registered a waiter from its SessionStart hook (ClaudeWait). Requests run on the UI thread
    // one at a time, so it needs no lock. An entry older than StartWaiterGrace means nothing, and is overwritten by the
    // session's next start.
    ImmutableDictionary<string, DateTimeOffset> startWaiters = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // How far apart one start's two hooks may reach Deskbar: both are started together, and the waiter's client asks a
    // silent Deskbar again for up to a minute (ControlClient.WaiterPatience), so the task script's call may come that late.
    // Two separate starts of one session inside this are not a worry: the later start's waiter registers a newer generation.
    static readonly TimeSpan StartWaiterGrace = TimeSpan.FromMinutes(2);

    DateTimeOffset HookNow => tasks?.Now ?? DateTimeOffset.UtcNow;

    // Whether a waiter registers for this hook (task 9884f7ec). Every Stop does, as before. A SessionStart does when it
    // means a new process (startup, resume, or no source named, OrphanedWaiterRetired's own set) or a new session id in a
    // running one (clear, fork: idle at the prompt until the user types). Not on compact: a compaction runs inside a turn
    // or right before one, and a waiter alive in a turn would hand over the inbox at its next step instead of leaving a
    // comment to the mid-turn file (ClaudeMail), which the waker counts on.
    // Whether this SessionStart is a keep-warm round's resume, or its fork (KeepWarmDesk.Starting, as KeptWarm asks it).
    bool RoundStarting(ClaudeHookEvent hook, string? from) =>
        hook.Event == "SessionStart" && taskSessions?.KeepWarm is { } desk
        && desk.Starting(hook.SessionId, hook.Source, Folder(from) ?? Folder(hook.Folder), (a, b) => FolderPath.Same(a, b, LongPath));

    static bool WaiterStarts(ClaudeHookEvent hook) =>
        hook.Event != "SessionStart" || hook.Source.Map(source => source is "startup" or "resume" or "clear" or "fork").GetValueOrDefault(true);

    // Every hook that is not a keep-warm round's, as before keep-warm existed.
    ControlReply Heard(ClaudeHookRequest request, ClaudeHookEvent hook) =>
        Result.Success((request, hook))
            .Tap(found => TurnBegan(found.hook))
            // The session's permission mode as this hook gives it (task 423db406), for the mode line on its task's page. A
            // subagent's hook is left out: it may run in a mode of its own (a plan agent), which is not the session's.
            .Tap(found => found.hook.Mode.Where(_ => !found.hook.FromSubagent).Tap(mode => tasks?.ModeHeard(found.hook.SessionId, mode)))
            // A dialog opening in the session (task 423db406): a mode switch under way stops pressing Shift+Tab, which in
            // a dialog would pick an answer. Claude's multiple-choice dialog by its PreToolUse, any question by its
            // Notification (the permission request has its own verb, RemoteControl.Permission.cs). A subagent's too: its
            // dialog is drawn in the same terminal.
            .Tap(found => { if (DialogOpens(found.hook)) tasks?.DialogOpened(found.hook.SessionId); })
            .Tap(found => QuestionsSettledBy(found.hook))
            // A dialog that opened is noted (its tool and command, or its MCP server's request), and a session that went
            // on settles the dialog question it left on its task (RemoteControl.SessionPrompts.cs, task b310a649).
            .Tap(found => PromptDetailNoted(found.request.Json!, found.hook))
            .Tap(found => PromptsSettledBy(found.hook))
            // A session that ended makes no retry: its refused calls and their marker go (task 686bc5c6, RefusalsEnded).
            .Tap(found => RefusalsEnded(found.hook))
            // The manager's turn ending may be its answer to the user, which then asks for the user's attention
            // (ManagerStopped). Beside the Stop arm below, not in place of it, so a Stop from the manager is answered as before.
            .Tap(found => ManagerStopped(found.hook, found.request.From))
            .Match(found => Answer(found.hook, found.request.From), ControlReply.Fail);

    // Whether this hook says a dialog opened in its session (task 423db406): Claude's multiple-choice dialog about to show
    // (PreToolUse of AskUserQuestion), or a Notification whose type is a question's (SessionPrompt.IsQuestion).
    static bool DialogOpens(ClaudeHookEvent hook) =>
        (hook.Event == "PreToolUse" && hook.ToolName == DialogQuestion.Tool)
        || (hook.Event == "Notification" && hook.NotificationType.Map(SessionPrompt.IsQuestion).GetValueOrDefault(false));

    // CLAUDE-WAIT: a session's comment waiter registering (plan docs/superpowers/plans/2026-11-24-comment-wakes-session.md,
    // Task 3). The waiting Stop hook (claude-wait-hook.cmd, ClaudeSkill) calls this once, its hook JSON on stdin like any
    // hook, and reads ONE line of ASCII back: the session id and its own generation (CommentInbox). It builds the inbox and
    // gen file paths itself from its own folder, claude-inbox under the shim's (the state folder): a path sent back
    // through the client would reach cmd garbled when it holds a letter outside ASCII, and the client's LF line endings
    // broke `set /p` (final review of the branch, C1 and I2, both measured). Nothing at all for a headless run (nobody would read a comment there), with the task events off, or
    // without an inbox: the script then exits 0 and the session simply has no waiter this turn.
    ControlReply ClaudeWait(IReadOnlyList<string> rest) =>
        ControlArguments.ParseClaudeHook(rest)
            .Bind(request => HookIn(request).Map(hook => (request, hook)))
            // The manager gets a waiter like any session: it has no task, so no comment is ever addressed to it, but
            // Deskbar's event wakes reach a running, idle manager through its inbox (ManagerWaker; design
            // docs/superpowers/specs/2026-11-25-manager-event-wakes-design.md). Step 1 left it out; step 2 needs it.
            // A keep-warm round that RESUMED its session gets no waiter (task c7626c04, KeepWarmDesk.HoldsWaiter): Deskbar
            // stops the session after its reply, and a waiter would first hand it what waits in its inbox, which is work
            // the cap holds. Such a message stays there for the session's next real turn, as before the round.
            // The waiter on SessionStart (task 9884f7ec) registers only for the starts WaiterStarts names, and is remembered so
            // the same start's task hook does not retire it (OrphanedWaiterRetired).
            .Match(found => inbox is { } box && !found.hook.Headless && manager.State.ClaudeTasksInEffect
                    && WaiterStarts(found.hook)
                    && !(taskSessions?.KeepWarm?.HoldsWaiter(found.hook.SessionId) ?? false)
                    // A keep-warm round's own start holds it back too (review of task 9884f7ec's branch): HoldsWaiter is
                    // set by the round's prompt, which comes AFTER its SessionStart, so without this the start waiter of a
                    // resumed round would hand it the inbox's held work, which the round's stop then loses.
                    && !RoundStarting(found.hook, found.request.From)
                    // The waiter's Claude process (task adccefa9) goes into its .claude file, so the waiter is retired once
                    // that process is gone (CommentInbox.Orphans) instead of polling for as long as the machine runs.
                    // A start's own waiter is never the replaced process's (atStart, task 26b050e2), so a retire by the same
                    // start's task hook, which can reach the pipe first, does not refuse it.
                    // An ask that reaches this only after its client stopped waiting for the answer (`sent`, Deskbar task
                    // 2a40fdf5) registers nothing and retires the session's old waiter (CommentInbox.Register has why).
                    ? box.Register(found.hook.SessionId, found.request.Asked, found.request.Claude, atStart: found.hook.Event == "SessionStart",
                            sent: found.request.Sent)
                        .Tap(_ => { if (found.hook.Event == "SessionStart") startWaiters = startWaiters.SetItem(found.hook.SessionId, HookNow); })
                        .Match(
                            waiter => Said($"{found.hook.SessionId} {waiter.Generation}\r\n"),
                            _ => Quiet)
                    : Quiet,
                ControlReply.Fail);

    // CLAUDE-MAIL: A COMMENT REACHES A WORKING SESSION AT ITS NEXT STEP (task 7bd78518). The comment waiter (ClaudeWait)
    // is started by a turn's Stop and hands over ONE message: once it has, the session has no waiter until the turn ends.
    // Measured on 2026-11-30 (task baf83d68's session 861ec06c): the user's "1a 2a" arrived 1 s after it was posted, mid-turn,
    // by the waiter of the turn before; the two comments posted 22 s and 78 s later sat in the inbox for 3:25 and 2:29
    // until the turn ended, and the session wrote four lines in between that could not answer them. The user read that
    // as the session ignoring him. In a terminal, a message typed while Claude works is handed over at the next step.
    //
    // So a comment for a session in the middle of a turn goes into a file of its own, <session id>.now.md
    // (CommentInbox.DeliverNow; CommentWaker decides from the turn hooks), and claude-mail-hook.cmd runs after every tool
    // call (a PostToolUse entry with no matcher, ClaudeHooks). It looks for that file itself (CLAUDE_CODE_SESSION_ID,
    // which Claude Code sets in a hook's environment, names it; measured with a throwaway session, about 12 ms a call when
    // nothing waits), CLAIMS it by moving it into a folder only it could make, and calls this with the folder's name
    // (--claimed). This only READS the claim and answers with it as the hook's additionalContext, which Claude Code gives
    // the model right after the tool's result (measured: the text reached a throwaway session at that point, word for
    // word). The script removes the claim once it has the answer and puts it back when the answer is empty;
    // CommentInbox's claim section says why Deskbar never deletes it (a reply lost on the way lost the comment, review of
    // the branch). The waiter never sees that file, so the two never compete for one message; when the turn ends before
    // another tool call, the next waiter's registration moves it into the inbox (CommentInbox.Register).
    //
    // Only comments (the user's, and the manager's to a task's session) go there, and only mid-turn, so nothing of an
    // earlier turn's, a keep-warm round or a Stop nudge, ever rides into a turn's work this way (the review's finding on
    // the first version, which read the waiter's inbox, where 68 such messages of earlier days sat on 2026-11-30).
    //
    // An EMPTY answer, so the script puts the message back for the next tool call or the waiter at the turn's end, when:
    //   * a SUBAGENT made the tool call (agent_id, of any shape): its context is not the session's, and the comment would
    //     be read by the helper and lost to the conversation the user is talking to. Claude Code gives a subagent's hook
    //     the parent's CLAUDE_CODE_SESSION_ID and no variable of its own (measured), so the script cannot tell; while a
    //     comment waits, each of a subagent's tool calls costs one call here, which answers at once;
    //   * the hook is headless, or sessions do not keep tasks: nobody delivers there (ClaudeWait's rule);
    //   * the session is the MANAGER: its page messages ask it to echo them before its first tool call
    //     (ManagerSession.EchoRequest), which only makes sense at the start of a turn of its own, so they wait for the
    //     manager's turn;
    //   * a keep-warm round touches the session (KeepWarmDesk.Touches): that turn is a ping, not work.
    // The JSON is written by System.Text.Json, which escapes every character outside ASCII, so the console's code page
    // cannot garble it on the way through cmd.
    ControlReply ClaudeMail(IReadOnlyList<string> rest) =>
        ControlArguments.ParseClaudeHook(rest)
            .Bind(request => HookIn(request).Map(hook => (request, hook)))
            .Match(found => inbox is { } box && found.request.Claimed is { } claim
                    && !found.hook.Headless && !found.hook.FromSubagent && manager.State.ClaudeTasksInEffect
                    && !IsManagerFolder(Folder(found.request.From) ?? Folder(found.hook.Folder))
                    && !(taskSessions?.KeepWarm?.Touches(found.hook.SessionId) ?? false)
                    && box.ReadClaim(found.hook.SessionId, claim) is { HasValue: true } mail
                    ? Said(MailContext(found.hook.Event, mail.Value))
                    : Quiet,
                ControlReply.Fail);

    /// <summary>The hook's JSON answer that adds <paramref name="text"/> to the session's context after the tool's result.</summary>
    public static string MailContext(string hookEvent, string text) =>
        System.Text.Json.JsonSerializer.Serialize(new { hookSpecificOutput = new { hookEventName = hookEvent, additionalContext = text.Trim() } });

    ControlReply Answer(ClaudeHookEvent hook, string? from) => hook.Event switch
    {
        // The reply of `attention` is JSON for a person running it by hand; a hook's session must not read it.
        // An empty --from (cmd passes an unset CLAUDE_PROJECT_DIR as "") is no folder at all (Folder).
        // The session's name, read from its transcript (SessionTitle), tells its window apart from others on the
        // same folder, so the right icon glows and not none of them.
        // A dialog left waiting six seconds (a permission, a plan, an MCP request, "Session paused", ...) also becomes the
        // session's task question (PromptAsked, task b310a649); the blink comes first, exactly as before.
        "Notification" => PromptAsked(hook, from, Quietly(Attention(Folder(from), SessionTitle.Read(hook.Transcript.GetValueOrDefault())))),
        // Stop blinks exactly as before, then may ask a parked session to say so (Parked, below).
        // A question Deskbar set aside while the session worked (SetAside, below) is asked about first, since it names the
        // question; otherwise a parked session is asked to say so (Parked).
        // A reply that closes on a question to the user while the task has none open (AskedInChat, task 3255bcf5) comes
        // next: it names the miss, so it goes before the parked nudge and takes that nudge's place.
        // Whatever the reply, the turn's end is noted for the cap on running sessions unless the reply blocks it (TurnOver).
        // A helper's session (Deskbar task 2cac9192, TaskItem.IsHelper) hears none of the three: Deskbar never writes into it.
        "Stop" => TurnOver(hook, Quietly(Attention(Folder(from), SessionTitle.Read(hook.Transcript.GetValueOrDefault()))) is var blinked
            && IsHelper(hook) ? blinked
            : SetAside(hook) is { HasValue: true } setAside ? Nudge(hook, SessionBriefing.SetAsideNudge(setAside.Value,
                tasks?.Board.TaskOf(hook.SessionId).Map(t => t.QuestionIsDeploy).GetValueOrDefault(false) ?? false), blinked, WakeReason.SetAside)
            : AskedInChat(hook) ? Nudge(hook, SessionBriefing.QuestionNudge, blinked, WakeReason.ClosingQuestion)
            // The parked nudge names the deploy step, so a task in a merge-is-enough repository hears it is skipped there
            // (Deskbar#1409); the line is empty for every other task.
            : Parked(hook) ? Nudge(hook, ParkedNudgeFor(hook), blinked, WakeReason.Parked) : blinked),
        // An interrupted turn ends here, as a Stop's would (TurnInterrupted). Claude Code ignores this hook's output.
        "Interrupt" => TurnInterrupted(hook),
        _ => tasks is { } service && !hook.Headless && manager.State.ClaudeTasksInEffect
            ? TaskEvent(service, hook, Folder(from) ?? Folder(hook.Folder))
            : Quiet,
    };

    // SessionStart and UserPromptSubmit reach here only when the hook is not headless, so they also tell the task
    // service a person is at the session (Ruling 17, TaskService.HeardAttended): an interactive session is adopted only
    // then. A running background session is adopted without it (task a1ebbf15, SessionKeeper.Adoptable).
    //
    // THE MANAGER SESSION IS LEFT OUT OF TASKS (manager session design, Task 6): a hook from the manager's own folder is
    // answered before Attended runs (HeardAttended is never called; the keeper's KeeperView leaves it out), SessionStart gets the
    // two-line SessionBriefing.Manager instead of the offer to join or create a task, and a prompt gets nothing, so it
    // costs no tokens per message, except one line naming the task open in the Inbox while one is (task fcdf47f1,
    // ManagerPrompted). SessionEnd stays as for any session (it marks nothing for a session with no task).
    // A prompt there is also read for one thing (task 61e4d143, ManagerQuestion.AfterPrompt): the user's reply to the
    // manager clears the manager's open question, so its line leaves "Waiting on you".
    // A status a hook moves is by its session (Deskbar task 7cbffc3d, TaskService.Because): a resumed session reopening its
    // closed task, a prompt taking a task out of Waiting on you. A session's end is Deskbar's own rule rather than the
    // session's doing, so it is named Deskbar, with why.
    // A prompt names no one: it is the user typing in the session's terminal or Deskbar delivering a comment, and the hook
    // cannot tell which.
    ControlReply TaskEvent(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        using var cause = HookCause(hook).Match(service.Because, () => System.Reactive.Disposables.Disposable.Empty);
        // A session another session started (Deskbar task 2cac9192, StartedSessions) goes on its helper task at the first
        // hook it sends after the starter's PostToolUse named it, before anything below reads its task. Its SessionStart
        // usually comes before that PostToolUse (measured), so in practice its first prompt is where it happens.
        if (hook.Event != "SessionEnd") service.TakeStarted(hook.SessionId, hook.Folder);
        return TaskEventNow(service, hook, folder);
    }

    static Maybe<StatusCause> HookCause(ClaudeHookEvent hook) => hook.Event switch
    {
        "SessionEnd" => new StatusCause(StatusActor.Deskbar) { Why = "when its session ended" },
        "SessionStart" when hook.Source.GetValueOrDefault("") == "resume" =>
            new StatusCause(StatusActor.Claude) { Session = hook.SessionId, Why = "when its session was resumed" },
        "UserPromptSubmit" => Maybe<StatusCause>.None,
        _ => new StatusCause(StatusActor.Claude) { Session = hook.SessionId },
    };

    ControlReply TaskEventNow(TaskService service, ClaudeHookEvent hook, string? folder) => hook.Event switch
    {
        "SessionStart" when IsManagerFolder(folder) => Said(SessionBriefing.Manager(hook.SessionId)),
        // The usage investigator (usage watch step 2) is started on its task by Deskbar and joined to it once found, so it
        // is offered no task; it gets its own session id, which its `task` and `usage alert` commands carry, and a resume
        // after Deskbar stopped it puts it back on its task first. Its prompts, stops and ends go the usual way: they are
        // its task's events.
        "SessionStart" when IsInvestigatorFolder(folder) => Said(InvestigatorStarted(service, hook, folder)),
        // The memory investigator is the same case with its own folder and its own line (MemoryInvestigator.SessionStartLine).
        "SessionStart" when IsMemoryInvestigatorFolder(folder) => Said(MemoryInvestigatorStarted(service, hook, folder)),
        "UserPromptSubmit" when IsManagerFolder(folder) => ManagerPrompted(hook, folder),
        // A throwaway's SessionStart is decided inside SessionStarted, after a /clear or a resume has had the chance to
        // put it back on its task (review of task 98a6378a's branch); its prompts are decided here.
        "UserPromptSubmit" when IsThrowaway(service, hook, folder) => Quiet,
        // A session the user started by hand, while only Deskbar's own sessions get a task (task 00cf2ab1, IsLeftOut): no
        // reminder line, not marked attended, Prompted does not run. Only the plan line stays, since it is a setting of its
        // own that does not touch tasks (PlanLine).
        "UserPromptSubmit" when IsLeftOut(service, hook) => Said(PlanLine(hook)),
        // A helper's session (Deskbar task 2cac9192) is told nothing at its start or with its prompts: Deskbar never writes
        // into it, and its starter, not the helper, answers for the work.
        "SessionStart" or "UserPromptSubmit" when IsHelper(hook) => Quiet,
        "SessionStart" => Said(SessionStarted(service, hook, folder)),
        "UserPromptSubmit" => Said(PromptReply(service, hook, folder)),
        "SessionEnd" => Ended(service, hook),
        "PreToolUse" => DialogAsked(service, hook, folder),
        // Auto mode refused a call: recorded so its retry asks the user (task 686bc5c6, RemoteControl.Refused.cs).
        "PermissionDenied" => Refused(service, hook, folder),
        "PostToolUse" when hook.ToolName == DialogQuestion.Tool => DialogAnswered(service, hook),
        "PostToolUse" => ToolRanOnce(hook) ? ToolRan(service, hook, manager.State.ClaudePlanChoiceInEffect) : Quiet,
        _ => Quiet,
    };

    // PRETOOLUSE, only for AskUserQuestion (the entry's matcher, ClaudeHooks; task 493b7ba9). The session is about to open
    // Claude Code's multiple-choice dialog, which blocks it on Petre exactly as `task ask` would, so its own open task
    // takes the dialog's questions as its question (DialogQuestion): Waiting on you, Petre's, at the top, and the
    // workspace asks for him as `task ask` makes it do. A session with no task, or a tool_input with no question,
    // changes nothing. Silent either way: whatever a PreToolUse hook prints could be read as a decision on the tool.
    //
    // Two tasks are left as they are (review of the branch): one ALREADY waiting on Petre keeps its question, since the
    // dialog's would replace a `task ask` (say, a pull request to merge, which PullRequestWatch settles by that very
    // text) and the dialog's answer would then settle it unseen; and a Done task stays Done, since a dialog in a finished
    // session is not the work resuming, the same reasoning as a prompt not reopening it. The workspace still blinks.
    //
    // WHICH LEAD (task 28fd8550, DialogQuestion's header): the page's when the card will draw this dialog, the terminal's
    // otherwise. PreToolUse comes a moment BEFORE the PermissionRequest that registers the card, so this cannot ask the
    // desk; it asks what the desk's own gate asks (Registered, RemoteControl.Permission.cs): a desk in this copy, the
    // setting in effect with the Inbox look on, an attended session, and a dialog the card can draw. The manager has no
    // task, so it never gets here. Should the card still not arrive, CardsGone rewords the question to the terminal's.
    ControlReply DialogAsked(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        if (hook.ToolName != DialogQuestion.Tool || hook.DialogQuestion.HasNoValue) return Quiet;
        var text = CardDraws(hook) ? hook.DialogQuestionOnPage.GetValueOrDefault(hook.DialogQuestion.Value) : hook.DialogQuestion.Value;
        service.Board.TaskOf(hook.SessionId)
            .Where(TakesDialogQuestion)
            .Tap(t => PlaceQuestion(service, t, text, hook));
        Attention(folder);
        return Quiet;
    }

    // Whether the card on the task's page will take this dialog (see DialogAsked).
    bool CardDraws(ClaudeHookEvent hook) =>
        permissions is not null
        && manager.State is { ClaudePermissionsInEffect: true, TasksInbox: true }
        && hook is { Headless: false }
        && hook.DialogQuestionOnPage.HasValue
        // A session on the paired server (remote sessions step 4, review V12) has a card here only when that server
        // relays its questions (plan 2026-12-11-hosted-permission-cards: connected, listing the feature, its own permission
        // setting on); otherwise the question says "answer in the terminal" from the start rather than pointing at a card
        // that never comes.
        && (!RunsElsewhere(hook.SessionId) || (taskSessions?.CardsRelayed(hook.SessionId) ?? false));

    // Whether a session runs on the paired server and reaches this PC only through its calls (TaskService.HostOf).
    bool RunsElsewhere(string sessionId) => tasks?.HostOf(sessionId).HasValue ?? false;

    // A dialog question either lead may have put on the task: the page's, or the terminal's (placed so, or reworded to it).
    // The hook carries the text as the session wrote it, and the board stores a question with any absolute picture path
    // made relative again (TaskService.CompactImages, task 98f5441f), so the hook's text is compacted the same way before
    // the comparison, or a question with a picture line would never match.
    static bool IsDialogQuestion(TaskService service, TaskItem task, ClaudeHookEvent hook) =>
        task.Question.HasValue
        && (hook.DialogQuestion.Map(service.CompactImages) == task.Question
            || hook.DialogQuestionOnPage.Map(service.CompactImages) == task.Question);

    // POSTTOOLUSE for AskUserQuestion: the dialog returned, so Petre answered it in the terminal, and the task goes back
    // to In progress as `task answered` takes it (Resolve). ONLY when the task still waits on the very question the
    // dialog put there: a question the session asked some other way is the session's to settle. A dialog dismissed with
    // Esc may not run this hook at all (Claude Code's docs do not say; PostToolUseFailure is documented not to fire for
    // an interruption). Since task b310a649 that no longer leaves the question up: DialogAsked placed it with a
    // transcript mark (PlaceQuestion), and the interruption's "user" line settles it on the next tick, as the session's
    // next Stop or the user's next prompt would (PromptsSettledBy).
    ControlReply DialogAnswered(TaskService service, ClaudeHookEvent hook)
    {
        // The dialog is closed, so its placement (and its transcript watch) goes, settling the question it placed, and not
        // another asker's, whose dialog may still wait (Deskbar task b6865c5d); the
        // older rule below still settles a dialog question placed before this Deskbar started (same text).
        Settle(service, prompts.Answered(hook.SessionId, hook.AgentId));
        // What was picked goes in the task's thread as Deskbar's line (task c047d0a0), whether it was answered in the
        // terminal or on the task's card, so the chat keeps the decision. A Deskbar line wakes no session (TaskService.Note).
        hook.DialogAnswers.Tap(summary => service.Board.TaskOf(hook.SessionId)
            .Tap(task => service.Note(task.Id, DialogAsk.ThreadLine(summary))));
        service.Board.TaskOf(hook.SessionId)
            .Where(t => t.Status == TaskStatus.WaitingOnYou && IsDialogQuestion(service, t, hook))
            .Tap(t => Resolve(service, t, hook.SessionId));
        return Quiet;
    }

    // PostToolUse (task e7aa49b1): the pull requests a `gh pr create` printed go on the session's own open task, or on the
    // task it was last on when that is closed (a session can open a pull request after Petre closed its task, and the
    // search must still find it there). A session with no task at all, or a command that is no `gh pr create`
    // (TaskPullRequests.Created checks again, since the hook's filter is best effort), changes nothing.
    //
    // The same entry hears `gh issue create` (task 4c1efc97): the issue it printed goes on the same task as the side that
    // FILED it (TaskIssues.Created checks the command again), and from then on the issue watch (IssueWatchPoll) tells the
    // session when the other side comments, so it needs no polling loop of its own.
    //
    // WHAT THE SESSION HEARS (task 17239085). It used to hear nothing, and learned that Deskbar watches only from its next
    // prompt line; in the turn that opened the pull request it followed its repository's CLAUDE.md and armed a Monitor,
    // which expired 30 minutes later, woke it for nothing and said "the watch timed out". Now, when the links went on the
    // session's OWN task and that task is in flight (RepoWatch.Flying: Claude's, open, not done, not between runs), the
    // reply is SessionBriefing.Opened as the hook's additionalContext (MailContext's shape, measured with claude-mail):
    // Deskbar watches, so start no loop. A pull request that goes on a Done task, or on the task an ended session was last
    // on (LastTaskOf, never the session's own live task), is not said to be watched, so the session hears nothing, as
    // before. A subagent's `gh pr create` carries its parent's session id, so the note reaches the subagent, not the
    // parent; the parent still gets WatchedHint on its next prompt line.
    //
    // AND `gh pr comment` (PR comment watch, spec docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "The flow"
    // step 3 and "Rules"): a session that comments on a pull request asked something there, so the pull request goes on
    // its task as ASKED (TaskBoard.AddIssue gives it Since = now), and the comment watch wakes the session with the reply.
    // Only when the task has no thread and no pull request under that key already: a session answering on its OWN pull
    // request (side Author, added with it by AddPullRequest) or on one it picked up must not gain an asked entry beside
    // it, and an own pull request's thread may have been dropped while the pull request stays (Done, deploy), which still
    // is no question asked. A `gh issue comment` is the same on an issue (task issue, spec
    // docs/superpowers/specs/2026-12-10-task-issue-design.md): another task's Briefing issue becomes Asked, while the
    // task's own Briefing issue is Known and adds nothing. The answer then names it with the marker its comments start with (SessionBriefing.Opened).
    Maybe<string> PullRequestsOpened(TaskService service, ClaudeHookEvent hook)
    {
        var links = TaskPullRequests.Created(hook.ToolCommand, hook.ToolOutput);
        var issues = TaskIssues.Created(hook.ToolCommand, hook.ToolOutput);
        // A `gh pr edit` (THE BUTTON SURVIVES A REWRITE, TaskPullRequests.Edited): the pull requests it printed that the task
        // lists already, offered to the button again below; one the same command just opened is announced by AddPullRequest.
        var edited = TaskPullRequests.Edited(hook.ToolCommand, hook.ToolOutput)
            .Where(edit => links.All(opened => opened.Key != edit.Key))
            .ToArray();
        var commented = TaskIssues.Commented(hook.ToolCommand, hook.ToolOutput);
        // Task a0b3ec76: every comment the command posted (`gh issue comment` or `gh pr comment`) is remembered as this
        // task's own, so the issue watch, which now counts an unmarked comment under the shared login as the other side's,
        // does not wake the session with what it wrote itself. Says nothing on its own.
        var posted = TaskIssues.Posted(hook.ToolCommand, hook.ToolOutput);
        if (links.Count == 0 && issues.Count == 0 && commented.Count == 0 && posted.Count == 0 && edited.Length == 0) return Maybe<string>.None;
        var own = service.Board.TaskOf(hook.SessionId);
        var target = own.Or(() => service.Board.LastTaskOf(hook.SessionId));
        // Decided against the task as it was BEFORE this command's own links went on, and before any of them: a comment's
        // pull request already there in any role is not asked, nor one the same command just opened (`gh pr create` and
        // `gh pr comment` in one line), which is the task's own.
        var asked = target
            .Map(task => commented.Where(link => !Known(task, link) && links.All(opened => opened.Key != link.Key)).ToArray())
            .GetValueOrDefault([]);
        target.Tap(task =>
            {
                links.ToList().ForEach(link => AddPullRequest(service, task.Id, link));
                // Only a pull request the task lists: a `gh pr edit` of anyone else's is none of the button's business.
                edited.Where(edit => task.PullRequests.Any(p => p.Key == edit.Key)).ToList()
                    .ForEach(edit => pullRequestRecorded?.Invoke(new IssueLink(edit.Owner, edit.Repo, edit.Number, IssueKind.PullRequest), task.Id));
                issues.ToList().ForEach(issue => service.AddIssue(task.Id, issue, IssueSide.Filed));
                asked.ToList().ForEach(link => service.AddIssue(task.Id, link, IssueSide.Asked));
                // After the threads went on, so a comment that just made its pull request an asked thread is kept too
                // (CommentsPosted keeps only comments on threads the task watches).
                service.CommentsPosted(task.Id, posted);
            });
        // Nothing to say when the only thing seen was a comment on a pull request already on the task (its own, or one
        // asked before): the prompt line names it already.
        return links.Count == 0 && issues.Count == 0 && asked.Length == 0
            ? Maybe<string>.None
            : own.Where(RepoWatch.Flying).Map(task => SessionBriefing.Opened(links, issues, asked, SessionBriefing.ColleagueIssues(task)));
    }

    // A pull request put on a task, and, when it is NEW there (not one the task already listed), the button's callback
    // (pullRequestRecorded): the hook sees a `gh pr create` once, but `task pr` may repeat, and a description already
    // carrying the button is never touched again (PullRequestButtons), so the repeat is cheap, yet it is not announced.
    Result AddPullRequest(TaskService service, Guid id, PullRequestLink link)
    {
        var known = service.Board.Tasks.Any(t => t.Id == id && t.PullRequests.Any(p => p.Key == link.Key));
        var added = service.AddPullRequest(id, link);
        if (added.IsSuccess && !known) pullRequestRecorded?.Invoke(new IssueLink(link.Owner, link.Repo, link.Number, IssueKind.PullRequest), id);
        return added;
    }

    // Whether a pull request is on a task already in any role: a watched thread (own, asked or picked up) or one of its
    // pull requests or deploy pull requests. Keys are the lower-cased owner/repo#n on every side.
    static bool Known(TaskItem task, IssueLink link) =>
        task.Issues.Any(i => i.Link.Key == link.Key)
        || task.PullRequests.Any(p => p.Key == link.Key)
        || task.DeployPullRequests.Any(p => p.Key == link.Key);

    // POSTTOOLUSE FOR A SHELL COMMAND OR A SKILL (the entries' `if` filters and the Skill matcher, ClaudeHooks): what a
    // `gh pr create` or `gh issue create` opened (PullRequestsOpened), whether the command asked the user (AskEndsTurn)
    // or commented on the task (CommentAnswersOnce), and for a writing-plans load that the session picks the plan's execution method itself (PlanChoice), said together
    // as one additionalContext when more than one applies, and nothing at all when none does.
    // ONE ANSWER PER TOOL CALL (Deskbar-reports #62). Deskbar registers one PostToolUse entry per command it listens for
    // (ClaudeHooks.CreatingCommands, each with its own `if` filter), all running the same script. Claude Code runs every
    // entry whose filter it cannot rule out, and for a command with a heredoc or a $VARIABLE that is every one of them:
    // measured on 2026-12-12 in this machine's transcripts, a plain `gh pr create ... --body-file "$CLAUDE_JOB_DIR/..."`
    // ran the script six times for one call (the number of Bash entries then), and other heredoc commands three or four
    // times, while 522 calls without either ran it once. Each run said "Deskbar now watches ..." again. So the first hook
    // for a call's tool_use_id is answered and its copies get nothing; what the first did (the pull request put on the
    // task) is all there is to do. A hook with no tool_use_id is answered as before. The ids of the last ToolCallMemory (ten minutes) are
    // kept, so the copies (which arrive within a second) are always caught and the list stays small.
    bool ToolRanOnce(ClaudeHookEvent hook)
    {
        if (hook.ToolUseId is not { HasValue: true } id) return true;
        var now = HookNow;
        var key = $"{hook.SessionId}\n{id.Value}";
        var fresh = toolCallsAnswered.Where(seen => now - seen.Value < ToolCallMemory).ToImmutableDictionary();
        var first = !fresh.ContainsKey(key);
        toolCallsAnswered = first ? fresh.SetItem(key, now) : fresh;
        return first;
    }

    // The tool calls a PostToolUse hook was answered for (ToolRanOnce), by session and tool_use_id, with when.
    ImmutableDictionary<string, DateTimeOffset> toolCallsAnswered = ImmutableDictionary<string, DateTimeOffset>.Empty;

    static readonly TimeSpan ToolCallMemory = TimeSpan.FromMinutes(10);

    ControlReply ToolRan(TaskService service, ClaudeHookEvent hook, bool planChoice)
    {
        // A `claude --bg` the session ran (Deskbar task 2cac9192): the sessions it started become its helpers once they
        // show up (TaskService.TakeStarted). Says nothing.
        service.SessionsStarted(hook.SessionId, StartedSessions.In(hook.ToolCommand, hook.ToolOutput));
        // A helper hears nothing here either (Deskbar task 2cac9192): not that Deskbar watches a pull request it opened,
        // not the ask's end-of-turn line. What the command did (a pull request put on its task) still happens.
        var reply = ToolReply(service, hook, planChoice);
        return IsHelper(hook) ? Quiet : reply;
    }

    ControlReply ToolReply(TaskService service, ClaudeHookEvent hook, bool planChoice)
    {
        var opened = PullRequestsOpened(service, hook);
        var ask = AskEndsTurn(service, hook);
        // Never both: the ask wants no closing reply, and the comment's words ask for one.
        var comment = ask.HasValue ? Maybe<string>.None : CommentAnswersOnce(service, hook);
        return new[] { opened, ask, comment, PlanChoice(hook, planChoice) }
            .Where(text => text.HasValue)
            .Select(text => text.Value)
            .ToArray() is { Length: > 0 } texts
            ? Said(MailContext(hook.Event, string.Join("\n\n", texts)))
            : Quiet;
    }

    // THE ANSWER GOES ONCE, IN THE CLOSING REPLY. A session posted its answer with `task comment` and then wrote it again
    // as its closing reply; the page draws both (ClaudeChatStream folds no reply, on purpose), so the user read it twice.
    // The reply is the fuller copy, so it is the one that stays: right after the command, the session hears to settle the
    // comment if it holds the answer. Only for a comment this session itself put on its own task just now (as AskEndsTurn
    // asks for a fresh question, so a grep that merely mentions `task comment` says nothing), and never to a subagent,
    // whose closing reply the user does not read. Silent too while the task waits on the user: the ask already said to end
    // the turn with no reply. And a session about to ask keeps its comment, or what it found would be folded away with no
    // reply coming to say it.
    static Maybe<string> CommentAnswersOnce(TaskService service, ClaudeHookEvent hook) =>
        !hook.FromSubagent && CommentAnswers.In(hook.ToolCommand)
            ? service.Board.TaskOf(hook.SessionId)
                .Where(t => !(t.Status == TaskStatus.WaitingOnYou && t.Question.HasValue))
                .Bind(t => CommentAnswers.JustWritten(t, hook.SessionId, service.Now))
                .Map(c => $"Your replies show in this task's chat beside your comments. If comment {c.Id} holds your answer or result, "
                    + $"the user should read that in your closing reply instead: run `{SessionBriefing.Shim} task comment-settle {c.Id} --session {hook.SessionId}` now, "
                    + "then write the full answer as your closing reply. If it is only a note beside your work, or you are about to ask the user something, leave it and do not say it again.")
            : Maybe<string>.None;

    // A SESSION PICKS HOW ITS PLAN RUNS (task 1d9b2ce5, PlanExecution): the writing-plans skill just loaded and the
    // setting is in effect (AppState.ClaudePlanChoiceInEffect, passed in by TaskEvent), so the session hears that it must
    // choose Subagent-driven or Native itself rather than ask. A subagent that loads the skill hears it too: a plan it
    // writes would otherwise end on the same question, asked of nobody.
    static Maybe<string> PlanChoice(ClaudeHookEvent hook, bool planChoice) =>
        planChoice && hook.ToolName == PlanExecution.Tool && PlanExecution.Writes(hook.ToolSkill)
            ? PlanExecution.Text
            : Maybe<string>.None;

    // THE ASK ENDS THE TURN, SAID BY THE HOOK (task 283c3505; EndTurnText has the story and the counts). Half the sessions
    // send `task ask`'s reply to /dev/null, so they never read its `endTurn` field and went on to write the report that
    // says the question again. The PostToolUse hook's additionalContext reaches the model right after the tool's result
    // whatever the command did with its output (measured for `gh pr create`, task 17239085), so the same words come
    // this way too.
    //
    // Said only right after a REAL ask (review of the branch). "The command mentions task ask" and "the task waits on the
    // user" are not enough together: a session that asked Q1 and kept working, then had Q2 refused (five options), or that
    // runs `grep -rn "task ask" src` or `git commit -m "... task ask ..."` while Q1 stands, would be told to stop mid-work
    // over the old question. So the question must also be FRESH: asked within AskJustNow of the hook (TaskAsks.Fresh). An
    // ask moves Raised to its time and writes its question bubble then (TaskBoard.Ask), and the hook runs the moment the
    // command ends, so a real ask is seconds old; a refused one changed nothing and its question is as old as before.
    // `task ask --again` puts a set-aside question back without moving either, so it hears nothing here; its reply still
    // carries `endTurn`.
    //
    // The ask's reply can carry a deployHint or handOverHint (one more command the session owes); a session that dropped
    // the reply would never see it, so the hook says them too, after the end-turn words.
    //
    // A subagent's ask carries the parent's session id but runs in the helper's context, where "end your turn" would stop
    // the helper, not the session the user talks to, so it says nothing there (the parent read the briefing's rule and
    // decides). The manager's `task ask` puts its question on its own line, not on a task (ManagerAsked), and the manager
    // holds no task, so it hears nothing.
    static Maybe<string> AskEndsTurn(TaskService service, ClaudeHookEvent hook) =>
        !hook.FromSubagent && TaskAsks.In(hook.ToolCommand)
            ? service.Board.TaskOf(hook.SessionId)
                .Where(t => t.Status == TaskStatus.WaitingOnYou && t.Question.HasValue && TaskAsks.Fresh(t, service.Now))
                .Map(t => string.Join("\n\n", new[] { Maybe.From(EndTurnText), DeployHint(service.Board, t), HandOverHint(t) }
                    .Where(text => text.HasValue).Select(text => text.Value)))
            : Maybe<string>.None;

    // A prompt reached the manager (see TaskEvent): when it is the user's message to the stored manager, its question and
    // any unread answer are cleared and the turn is marked as a reply to the user (task 2c5de076, ManagerStopped reads
    // that when it ends); a Deskbar wake marks the turn as no reply; another session in the folder changes nothing.
    //
    // The one thing the hook SAYS (task fcdf47f1): when the user's message arrives while a task's page is open in the
    // Inbox, a line naming that task (ManagerSession.OpenTaskLine), which Claude Code adds to the message, so "the current
    // task" means the task the user was looking at as they sent it. Nothing otherwise, so most messages still cost no tokens.
    // A page whose task is gone from the board names nothing. TaskEvent runs only with the task service, so `tasks` is set.
    // A project's assistant (step 2, AssistantOf) reads and writes its own record, the single manager the old one.
    ControlReply ManagerPrompted(ClaudeHookEvent hook, string? folder)
    {
        var assistant = AssistantOf(folder);
        // A removed project's assistant touches no record (RemoteControl.Assistants, OrphanedAssistant).
        if (OrphanedAssistant(folder)) return Quiet;
        ManagerQuestion.AfterPrompt(Maybe.From(ManagerRecordOf(assistant)), hook.SessionId, hook.Prompt)
            .Tap(record => StoreManagerRecord(assistant, record));
        var open = (taskSessions?.InboxPage() ?? Maybe<Guid>.None)
            .Bind(id => tasks is { } service ? service.Board.Tasks.TryFirst(t => t.Id == id) : Maybe<TaskItem>.None);
        return ManagerSession.OpenTaskLine(hook.Prompt, open).Match(Said, () => Quiet);
    }

    // The manager's turn ended (task 2c5de076): when the turn answered the user's message, the reply's first line goes on
    // the manager line, asking the user to come and read it (ManagerQuestion.AfterStop has the rules: only a turn that
    // began with the user's message, only today's manager). Any other hook, or a Stop from another folder, changes nothing.
    // Without the task service (the tasks feature never set up) there is no clock to stamp the answer with, and no manager.
    void ManagerStopped(ClaudeHookEvent hook, string? from)
    {
        var folder = Folder(from) ?? Folder(hook.Folder);
        if (hook.Event != "Stop" || tasks is not { } service || !IsManagerFolder(folder) || OrphanedAssistant(folder)) return;
        var assistant = AssistantOf(folder);
        ManagerQuestion.AfterStop(Maybe.From(ManagerRecordOf(assistant)), hook.SessionId, hook.LastMessage,
                taskSessions?.ManagerInFront(assistant) ?? false, service.Now)
            .Tap(record => StoreManagerRecord(assistant, record));
    }

    // The folder is already normalised (Folder), the same way the task forms read it (RemoteControl.Tasks).
    bool IsManagerFolder(string? folder) => ManagerSession.IsManager(folder, taskSessions?.ManagerFolder ?? "", LongPath);

    bool IsInvestigatorFolder(string? folder) => UsageInvestigator.IsInvestigator(folder, taskSessions?.InvestigatorFolder ?? "", LongPath);

    // The memory investigator's folder, told the same way (a copy with none configured matches nothing).
    bool IsMemoryInvestigatorFolder(string? folder) => MemoryInvestigator.IsInvestigator(folder, taskSessions?.MemoryInvestigatorFolder ?? "", LongPath);

    // A THROWAWAY SESSION IS LEFT OUT OF TASKS (task 98a6378a, ThrowawayFolder has the story): a session working in a temp
    // folder or a Claude job's tmp folder, that no task has ever held, is answered before Attended runs, as the manager is
    // above. So SessionStart offers it no task (it gets nothing at all, and makes none), a prompt gets no reminder line,
    // and it is never marked attended (HeardAttended is never called). The keeper never adopts it either: since task
    // a1ebbf15 it asks the folder itself (ClaudeSessions' throwaway, SessionKeeper.Adoptable), because a running background
    // session is adopted without being marked attended. With no task, nothing resumes or nudges it either.
    // "Ever held" counts closed tasks too: a throwaway that made a task of its own (`task new`, a deliberate test of the
    // board) or was put on one keeps every task event from then on, its resume on a closed task included.
    // Only these two events: Notification and Stop blink as for any session (they act on no task), and the task-bound
    // events, the permission card's included (it needs the session's task, Permission.cs), find no task to act on. So a
    // probe that means to test the card or the board from a temp folder runs `task new` itself first.
    bool IsThrowaway(TaskService service, ClaudeHookEvent hook, string? folder) =>
        (taskSessions?.Throwaway(folder) ?? false)
        && !service.Board.Tasks.Any(t => t.Sessions.Any(s => s.Id == hook.SessionId));

    // ONLY THE SESSIONS DESKBAR STARTED GET A TASK (task 00cf2ab1; a user, 2026-12-08: "ignore session which are started in
    // vs code, only show tasks which are started by deskbar"; AppState.ClaudeOwnSessionsOnly, off by default so the owner's
    // rule of task a1ebbf15, "every background claude goes on the tasks, whoever started it", is what everyone gets unless
    // they ask). A session is LEFT OUT, answered before Attended runs as a throwaway is (IsThrowaway), when all of these hold:
    //   * the setting is in effect;
    //   * the hook is not a background job's (ClaudeHookEvent.Background): Deskbar starts and resumes every task session as
    //     `claude --bg`, whose hooks carry their own job folder, so a session it started is never left out. A session the
    //     user opens in VS Code or types in a terminal is not a background job (measured 2026-12-08: entrypoint cli,
    //     attended 0, job folder named after the session's own short id, in a session Deskbar started);
    //   * the session is on no task NOW (TaskOf: an open task, a Done one included, with the session live on it). This is
    //     not IsThrowaway's "no task EVER held it", on purpose: once the user closes a hand-started session's task, the
    //     session is left out again and is not told to make a new task for new work. A task such a session already has, or
    //     took by itself with `task join` / `task new` (which nothing refuses it), stays its own until the user closes it;
    //   * the hook's prompt, if it has one, is not Deskbar's own: the one session of Deskbar's that is not a background job
    //     is the one it opens in a terminal when a folder is not trusted yet or Windows Terminal is missing (ClaudeStart.
    //     TrustWindow, TerminalJoin, the console fallback). It is told nothing at its SessionStart, so it is known by its
    //     first prompt: Deskbar's start prompt (ClaudeStart.IsStartPrompt), or one that names a task (SessionBriefing.
    //     TaskNamedIn). That prompt goes the usual way (PromptReply), and the start prompt also carries the start
    //     briefing the session missed.
    // What a left-out session gets: SessionStart nothing (SessionStarted), a prompt no reminder line, and it is never marked
    // attended, so the keeper does not adopt it either (SessionKeeper.Adoptable's ownOnly). A resume does not reopen the
    // task the user closed under it (Rejoined). Notification and Stop blink as for any session, and everything bound to a
    // task (the Stop nudges, the dialogs, SessionEnd) finds none.
    bool IsLeftOut(TaskService service, ClaudeHookEvent hook) =>
        HandStarted(service, hook)
        && !hook.Prompt.Map(p => ClaudeStart.IsStartPrompt(p) || SessionBriefing.TaskNamedIn(p).HasValue).GetValueOrDefault(false);

    // The first three conditions of IsLeftOut: a session the user started, on no task now, while the setting is in effect.
    bool HandStarted(TaskService service, ClaudeHookEvent hook) =>
        manager.State.ClaudeOwnSessionsOnlyInEffect && !hook.Background && service.Board.TaskOf(hook.SessionId).HasNoValue;

    static TaskService Attended(TaskService service, ClaudeHookEvent hook)
    {
        service.HeardAttended(hook.SessionId);
        return service;
    }

    // STOP ON A PARKED TASK (stalled tasks, spec docs/superpowers/specs/2026-11-23-stalled-claude-tasks-design.md, part 3).
    // Sessions often end a turn waiting on Petre without running `task ask`, so their task stays Claude's and off the bar.
    // Claude Code lets a Stop hook print {"decision":"block","reason":...}: the stop is refused and the reason becomes
    // Claude's next instruction. This does that when ALL hold:
    //   * sessions keep their tasks (ClaudeTasksInEffect) and there is a task service, as for the other task events;
    //   * the session is attended (a headless `claude -p` or SDK run has nobody to ask);
    //   * stop_hook_active is false, so a turn is nudged at most once (Claude Code also caps the loop at 8);
    //   * the session has no background work or scheduled wake-up of its own (it is waiting on that, not on Petre);
    //   * the session's task is open, In progress and Claude's (an ask or done already moved it, and a task Petre took
    //     is his).
    //   * the turn did not itself begin with a nudge (TaskService.TurnFromNudge, see Nudge below).
    // The cost: one short extra turn on most replies of a session with a task, delivered quietly where it can be (Nudge,
    // task 8710ac09). What this misses, StalledTasks catches after 15 quiet minutes: it asks the session again, and hands
    // the task back to Petre only if the session does not answer.
    /// <summary>What `task new` and `task join` answer a helper's session (Deskbar task 2cac9192).</summary>
    public const string HelperTakesNoTask =
        "This session was started by another Claude session, so Deskbar keeps it on a helper subtask of that session's task. "
        + "It needs no task of its own: do the work you were started for and leave the task commands to the session that started you.";

    // Whether the hook's session is on a helper task (Deskbar task 2cac9192, TaskItem.IsHelper): one another session
    // started, which Deskbar never writes into.
    bool IsHelper(ClaudeHookEvent hook) =>
        tasks?.Board.TaskOf(hook.SessionId).Map(task => task.IsHelper).GetValueOrDefault(false) ?? false;

    // The Stop hook's parked nudge, with the merge-is-enough line for the session's task (Deskbar#1409, MergeIsEnough).
    string ParkedNudgeFor(ClaudeHookEvent hook) =>
        tasks is { } service
        && service.Board.TaskOf(hook.SessionId) is { HasValue: true } own
        && MergeIsEnough.Line(service.MergeIsEnoughOf(own.Value, hook.Folder)) is { Length: > 0 } line
            ? $"{SessionBriefing.ParkedNudge} {line}"
            : SessionBriefing.ParkedNudge;

    bool Parked(ClaudeHookEvent hook) =>
        tasks is { } service
        && manager.State.ClaudeTasksInEffect
        && !hook.Headless
        && !hook.StopHookActive
        && !service.TurnFromNudge(hook.SessionId)
        && !hook.BackgroundWork
        && service.Board.TaskOf(hook.SessionId)
            // A parent waiting for its subtasks (Deskbar task a23a93e4, SubtaskWait.Waits; since task 9169f018 also one with a
            // subtask in flight) ended its turn on purpose: it is not parked, and the nudge would only send it to ask the user
            // about work its subtasks are doing.
            // An evergreen task (Deskbar task 8e5b3ab2, TaskItem.Evergreen) rests In progress between the user's messages on
            // purpose: its done is refused, so the nudge would only send it to ask or to try done again.
            .Map(t => t is { IsOpen: true, Status: TaskStatus.InProgress, Evergreen: false } && t.Assignee.IsClaude && !SubtaskWait.Waits(service.Board, t))
            .GetValueOrDefault(false);

    // STOP WITH A QUESTION SET ASIDE (task 8bd18246, RepliedTasks): Deskbar took the task out of "Waiting on you" while the
    // session worked after Petre's reply, and only the session can say whether the question still holds (Ruling 49). So
    // its turn ends with that question, once (stop_hook_active), when the session is attended, sessions keep their tasks,
    // and its task is open, In progress and carries a set-aside question. UNLIKE Parked, background work does not excuse
    // it: a session watching its pull request is exactly the one whose "merge it" question may still hold, and if nothing
    // asked it, the task would sit as Claude's until StalledTasks hands it back. Returns the question, or none.
    Maybe<string> SetAside(ClaudeHookEvent hook) =>
        tasks is { } service
        && manager.State.ClaudeTasksInEffect
        && !hook.Headless
        && !hook.StopHookActive
        && !service.TurnFromNudge(hook.SessionId)
            ? service.Board.TaskOf(hook.SessionId)
                .Where(t => t is { IsOpen: true, Status: TaskStatus.InProgress })
                .Bind(t => t.QuestionSetAside)
            : Maybe<string>.None;

    // STOP ON A QUESTION ASKED ONLY IN THE CHAT (Deskbar task 3255bcf5, ClosingQuestion has the measurements). A session that
    // ends its turn asking the user something without `task ask` leaves its task off Waiting on you, and the user never
    // learns it waits on them. This nudges once, with SessionBriefing.QuestionNudge, when ALL hold:
    //   * sessions keep their tasks, there is a task service, the session is attended, stop_hook_active is false and the
    //     turn did not begin with a nudge, as for Parked and SetAside. The last two are the loop guard: a session that
    //     answers the nudge by stopping quietly may leave the same last message behind, and must not be nudged again;
    //   * the turn's last assistant message closes on a question (ClosingQuestion.AsksUser);
    //   * the session's task is open, In progress and has no open question. An ask already put it under Waiting on you (a
    //     session restating that question in its reply is the commonest closing question measured). A Done task already
    //     shows under Waiting on you, and `task ask` would move it out of Done (review of the branch); a backlog task
    //     has not started.
    // UNLIKE Parked, background work does not excuse it, nor does the assignee, nor a parent waiting for its subtasks
    // (SubtaskWait): the miss that started this was a session whose subagent was still writing a plan, the one case the
    // parked nudge stands down for, and a question the session wrote itself is a real one whatever it waits on.
    // KNOWN GAP, accepted: a turn that answers a subagent's hand-back after a nudged turn keeps the nudge's mark
    // (TaskService.NudgedTurn), so its closing question goes unnudged. StalledTasks asks such a quiet task after 15
    // minutes. Guarding on "same text as last nudged" instead would close it, but a session that keeps asking in the chat
    // in new words would then be nudged without end.
    bool AskedInChat(ClaudeHookEvent hook) =>
        tasks is { } service
        && manager.State.ClaudeTasksInEffect
        && !hook.Headless
        && !hook.StopHookActive
        && !service.TurnFromNudge(hook.SessionId)
        && ClosingQuestion.AsksUser(hook.LastMessage.GetValueOrDefault())
        && service.Board.TaskOf(hook.SessionId)
            .Map(t => t is { IsOpen: true, Status: TaskStatus.InProgress } && t.Question.HasNoValue)
            .GetValueOrDefault(false);

    // HOW A STOP NUDGE REACHES THE SESSION (task 8710ac09). Two roads, the quiet one first:
    //   * INBOX: the session has a waiter that can still be alive (CommentInbox.Lapsed is false; this very Stop also
    //     starts a new one, which takes over the inbox). The nudge goes into its inbox, the Stop itself is let through,
    //     and the waiter wakes the session a moment later with the nudge as a new message. Claude Code shows that as ONE
    //     line, the waiter's summary ("Deskbar", ClaudeHooks.WaitEntry), then the session's short reply.
    //   * BLOCK: no waiter (a Claude Code without asyncRewake, a session just resumed whose waiter Deskbar retired, no
    //     inbox at all): {"decision":"block","reason":...}, as before. Claude Code shows every Stop hook that blocks as
    //     "Stop hook reported a problem" in yellow with the whole text under it, whatever the text says.
    // Measured 2026-11-26 on Claude Code 2.1.332, a throwaway session in a pseudo console with one hook of each kind: the
    // block rendered as "Ran 2 stop hooks / Stop hook reported a problem / <reason>", the waiter's wake as
    // "● Deskbar: probe summary" and the reply. Petre saw the yellow line twice and read it as a failure ("what's the
    // problem?"), so the quiet road is the one he asked to try.
    //
    // THE LOOP GUARD MOVES WITH IT. A block's next Stop carries stop_hook_active, which is what lets Parked and SetAside
    // nudge a turn once. A waiter's wake is a NEW turn, whose Stop does not carry it, so without a guard every nudged turn
    // would be nudged again. TaskService.TurnFromNudge says whether the session's current turn began with a nudge
    // (TurnBegan records it), and Parked and SetAside stand down for such a turn.
    // A nudge put in the inbox is told to the task service (NudgeSent), which counts the session busy until the waiter has
    // woken it, so the poll does not read the second of idleness in between as a quiet session (review of the branch).
    //
    // THE WAKE LEDGER (Deskbar task ec5efb52): either road records `reason` (set-aside or parked) for the session and its
    // task, stamped now. On the INBOX road the waiter's wake is a new turn that begins after this, so the ledger's rule
    // gives the entry to it. On the BLOCK road the nudge continues the CURRENT turn with no new prompt, so a reader that
    // splits turns on prompts alone gives this entry to the next one; whoever reads the ledger against a transcript should
    // start a new stretch at a blocked Stop's entry (the transcript shows the hook's reason there).
    //
    // INSIDE THE RESERVE NO NUDGE (usage pacing step 3, section 4 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md):
    // either road starts more model calls that no pace admitted, the inbox one a whole new turn. While Deskbar's own work is
    // stopped (automaticWorkStopped: the pace is 0) the Stop goes through as it is. Nothing is lost: a parked task gone
    // quiet comes to Petre by the stalled hand-back, and a set-aside question comes back to him by RepliedTasks' restore.
    // Above the reserve the session's own slot is the one it just used, so the nudge stays.
    ControlReply Nudge(ClaudeHookEvent hook, string nudge, ControlReply blinked, WakeReason reason)
    {
        var taskId = tasks?.Board.TaskOf(hook.SessionId).Map(t => t.Id) ?? Maybe<Guid>.None;
        // A priority task's session (Deskbar task 861bbb5a) is nudged even so: its mark lets its work past the pace.
        if (automaticWorkStopped?.Invoke() == true && !(taskId.HasValue && priorityRuns?.Invoke(taskId.Value) == true)) return blinked;
        recordWake?.Invoke(new WakeEntry(DateTimeOffset.UtcNow, hook.SessionId, taskId, reason));
        // The BLOCK road's reply names the wake too (ControlReply.Wake, report Deskbar-reports #166): for a hosted session this
        // Stop came from a server, whose own ledger records it when the answer arrives there, since the session's transcript
        // is there. Not the INBOX road's: a nudge left in this PC's inbox never reaches a session on a server (no waiter
        // there reads it), so naming it would charge the server's next typed turn to a wake that did not happen.
        return inbox is { } box && !box.Lapsed(hook.SessionId) && box.Deliver(hook.SessionId, nudge).IsSuccess
            ? Delivered(hook.SessionId, blinked)
            : Said(System.Text.Json.JsonSerializer.Serialize(new { decision = "block", reason = nudge })) with { Wake = reason };
    }

    // A STOP ENDS THE TURN (task 777a8519), and the task service hears so (TaskService.TurnEnded), which lets the cap on
    // running sessions see through a `claude agents` row that still says busy/working while the session only waits on a
    // background job of its own (ClaudeRunning's header). Not when Deskbar's own reply blocks the stop (Nudge's BLOCK
    // road): the turn then goes on with no new prompt, so no TurnStarted would ever undo the mark. A nudge put in the
    // inbox lets the stop through; the waiter's wake is a new prompt, which TurnStarted records as usual.
    // Nor while a subagent of its own runs on in the background (ClaudeHookEvent.BackgroundAgent): that one goes on calling
    // the model, so the session still spends and still holds its slot.
    ControlReply TurnOver(ClaudeHookEvent hook, ControlReply reply)
    {
        if (!hook.BackgroundAgent && !reply.Output.StartsWith(BlockedStop, StringComparison.Ordinal)) tasks?.TurnEnded(hook.SessionId);
        return reply;
    }

    // AN INTERRUPT ENDS THE TURN TOO (Deskbar task 5dd21d5c). A turn stopped by Esc, Ctrl+C, a stop request, a refused
    // permission or a rewind runs no Stop hook, so before Claude Code 2.1.335 Deskbar never heard it end: TurnRunning stayed
    // true until the session's next Stop (its old summary named "an Esc interrupt" as a known wrong answer), and the
    // working halo kept the session busy until the next session list. 2.1.335 added the Interrupt event for exactly this
    // turn; its `source` says who stopped it (user, session, system) and `reason` how (stop, permission_denied, rewind,
    // other). Every one of them ends the turn, so neither field is read. The same two exceptions as TurnOver's: a subagent
    // of the session's own still running in the background (if a later Claude Code sends background_tasks here), and a
    // subagent's own hook (agent_id set), which is not the session's turn. It ends the turn without counting as a reply
    // (TaskService.TurnEnded's `replied`): a turn stopped before Claude said anything answers no waiting question. A
    // keep-warm round's interrupt never gets here (KeptWarm). Nothing comes back: Claude Code ignores this hook's output
    // except terminalSequence.
    ControlReply TurnInterrupted(ClaudeHookEvent hook)
    {
        if (!hook.BackgroundAgent && !hook.FromSubagent) tasks?.TurnEnded(hook.SessionId, replied: false);
        return Quiet;
    }

    // EVERY PROMPT STARTS A TURN for the cap (task 777a8519, review of the branch). Prompted marks it too, but only for the
    // prompts that reach TaskEvent: a headless run, a throwaway session and the manager are answered before it, while
    // TurnOver marks every Stop. Without this mark such a session, once its first Stop was heard, would read as idle on
    // every later turn. Marked again by Prompted for the others, which only moves the time by the length of the call.
    //
    // THE NUDGE MARK IS DECIDED HERE TOO, just before the turn is marked (Deskbar task 72929f75): whether this prompt's turn
    // began with a Stop nudge the waiter delivered (Nudge), so that turn's Stop is not nudged again. It has to be read
    // before TurnStarted moves the turn's start, because a notice of Claude Code's own arriving while a turn still runs
    // (a subagent's hand-back queued mid-turn; SessionBriefing.HarnessNoticeOnly) keeps the running turn's mark
    // (TaskService.NudgedTurn). A subagent's own prompt hook (agent_id set) belongs to the session's running turn as well
    // and leaves the mark alone.
    void TurnBegan(ClaudeHookEvent hook)
    {
        if (hook.Event != "UserPromptSubmit" || tasks is not { } service) return;
        if (!hook.FromSubagent)
        {
            service.NudgedTurn(hook.SessionId, hook.Prompt.Map(SessionBriefing.OnlyStopNudge).GetValueOrDefault(false),
                hook.Prompt.Map(SessionBriefing.HarnessNoticeOnly).GetValueOrDefault(false));
            // New work ends what the session said about waiting on its own job (Deskbar task 94286255, StalledTasks). A
            // hook with no prompt field counts as work: the cost is one more ask. A prompt the session scheduled itself (a
            // cron that looks at a colleague's pull request every hour) is not new work: each firing would start the
            // asks' back-off over (Deskbar task 8d3eeb72).
            if (!Scheduled(hook) && hook.Prompt.Map(SessionBriefing.GivesWork).GetValueOrDefault(true)) service.WorkGiven(hook.SessionId);
        }
        service.TurnStarted(hook.SessionId);
    }

    // Whether a UserPromptSubmit is the user typing to the session: neither Deskbar nor Claude Code delivered it
    // (SessionBriefing.FromTheUser; a hook with no prompt field counts, as it always has), and no subagent fired it
    // (Deskbar-reports #34). Prompted, PromptsSettledBy and QuestionsSettledBy all read a prompt this one way.
    // A prompt one of the session's own scheduled wake-ups submitted (a cron, ScheduleWakeup, a /loop iteration) is not
    // the user either (Deskbar-reports #39, #44, #45; ScheduledPrompts has the reasons and the measurement).
    bool TheUserTyped(ClaudeHookEvent hook) =>
        !hook.FromSubagent
        && hook.Prompt.Map(SessionBriefing.FromTheUser).GetValueOrDefault(true)
        // A recurring task's run starts on its own: taken as a reply, its first message set the last run's open question
        // aside and the run's done then dropped it (Deskbar task 91dbb922).
        && !hook.Prompt.Map(ClaudeStart.IsScheduledRun).GetValueOrDefault(false)
        && !Scheduled(hook);

    // Whether this prompt is one the session's last Stop named among its scheduled wake-ups (ScheduledPrompts.Fired).
    bool Scheduled(ClaudeHookEvent hook) =>
        hook.Prompt.HasValue
        && scheduledPrompts.TryGetValue(hook.SessionId, out var scheduled)
        && ScheduledPrompts.Fired(scheduled, hook.Prompt.Value);

    // EACH SESSION'S SCHEDULED PROMPTS, as its last Stop named them (ClaudeHookEvent.ScheduledPrompts). Every Stop replaces
    // the list, so a cron the session deleted stops counting at its next turn's end, and a one-shot that fired is still
    // known while its own turn runs. A subagent's Stop is SubagentStop, never Stop, so it cannot empty the list. A session's
    // end forgets it. Kept in memory only: a cron that fires after Deskbar restarted and before the session's next Stop
    // still passes for the user, as every prompt did before. Requests run on the UI thread one at a time, so no lock.
    ImmutableDictionary<string, IReadOnlyList<string>> scheduledPrompts = ImmutableDictionary<string, IReadOnlyList<string>>.Empty;

    void ScheduledHeard(ClaudeHookEvent hook) =>
        scheduledPrompts = hook.Event switch
        {
            "Stop" when !hook.FromSubagent => hook.ScheduledPrompts.Count > 0
                ? scheduledPrompts.SetItem(hook.SessionId, hook.ScheduledPrompts)
                : scheduledPrompts.Remove(hook.SessionId),
            "SessionEnd" => scheduledPrompts.Remove(hook.SessionId),
            _ => scheduledPrompts,
        };

    // A KEEP-WARM ROUND (task c7626c04; KeepWarm and KeepWarmDesk in Core have the rules, the design's "Mechanics" the
    // reasons). Deskbar sent the session one tiny turn to keep its prompt cache alive while its task waits, and that turn
    // runs Deskbar's hooks like any other. True when this hook is the round's and has been handled here, so the caller
    // answers it with nothing and none of the other rules run:
    //   * SessionStart of the resumed session (or its fork): no briefing, so a round adds a prompt and an "OK" to the
    //     conversation, not the task's briefing again; nothing joined, reopened or marked attended.
    //   * UserPromptSubmit carrying only the keep-warm message: no reminder line, and none of what a prompt does here
    //     (not a reply for RepliedTasks, no turn started for the cap or the tasks panel, no question or dialog settled).
    //     A copy the resume started under a new id joins its task, as after the keeper's own resume (Prompted), so the
    //     task follows it and the next round goes to the copy.
    //   * Stop of a round's turn: no blink, no nudge (Parked, SetAside), no turn ended, nothing delivered; ClaudeSessions
    //     hears the reply (KeepWarmDesk.Replied) and stops a resumed session. ClaudeWait holds its waiter back.
    //   * Notification of a round's turn: no blink and no dialog question.
    // Any other prompt in the session ends its round's mark (RealTurn), so the user typing in it is heard as always.
    // Without a desk (no Claude sessions in this copy) nothing is a round.
    bool KeptWarm(ClaudeHookEvent hook, string? from)
    {
        if (taskSessions?.KeepWarm is not { } desk) return false;
        switch (hook.Event)
        {
            case "SessionStart":
                return desk.Starting(hook.SessionId, hook.Source, Folder(from) ?? Folder(hook.Folder), (a, b) => FolderPath.Same(a, b, LongPath));
            case "UserPromptSubmit" when hook.Prompt.Map(SessionBriefing.OnlyKeepWarm).GetValueOrDefault(false):
                desk.Prompted(hook.SessionId);
                if (tasks is { } service) JoinCopy(service, hook, Folder(from) ?? Folder(hook.Folder));
                return true;
            case "UserPromptSubmit":
                desk.RealTurn(hook.SessionId);
                return false;
            case "Stop" when desk.InTurn(hook.SessionId):
                desk.Stopped(hook.SessionId);
                return true;
            case "Notification" when desk.InTurn(hook.SessionId):
                return true;
            // A round stopped mid-turn (task 5dd21d5c, Claude Code 2.1.335's Interrupt) ends the round as its Stop would,
            // so the session's next real Stop is not eaten as the round's, and no rule takes it for a turn of work.
            case "Interrupt" when desk.InTurn(hook.SessionId):
                desk.Stopped(hook.SessionId);
                return true;
            default:
                return false;
        }
    }

    // How Nudge's BLOCK road begins: System.Text.Json writes the anonymous object's properties in declaration order.
    const string BlockedStop = "{\"decision\":\"block\"";

    ControlReply Delivered(string sessionId, ControlReply blinked)
    {
        tasks?.NudgeSent(sessionId);
        return blinked;
    }

    static readonly ControlReply Quiet = new(ControlReply.Ok, "");

    static ControlReply Said(string text) => new(ControlReply.Ok, text);

    // THE ASK'S REPLY TEACHES THE OPTIONS (the briefing has no room for them: SessionBriefingTests holds it under 10,000
    // characters). A session meets the feature at the moment it asks: an ask that gave no options answers with the task
    // as every form does plus one `hint` field, and an ask that gave some carries no `hint`, since it has learned (it still
    // carries `endTurn`, below). Only the session form: the manager's own ask answers through ManagerAsked and carries none.
    public const string OptionsHint = "A short question can offer up to 4 one-click answers: end the text with a line --options, then one answer per line (40 characters each).";

    /// <summary>Why `task ask --again` did nothing: the session's task has no question Deskbar set aside.</summary>
    public const string NothingSetAside =
        "Deskbar has set no question of yours aside, so there is nothing to ask again. To ask a question, give its text: task ask - with the text on stdin.";

    /// <summary>Why `task ask --again` with text was refused (see AskAgain).</summary>
    public const string AgainTakesNoText =
        "task ask --again takes no text: it puts back, word for word, the question Deskbar set aside. To ask something new, run task ask - without --again.";

    // THE ASK ENDS THE TURN WITHOUT A REPORT (task 102045ed, restored by task 283c3505). Claude Code's own prompt for a
    // background session says "End the job with a report the user can act on", so a session that has just put its question
    // on the board used to write a closing reply saying the question again, and the Chat tab drew both. Petre, 2026-12-04:
    // end with a report "unless there's a question that's already being asked". The briefing's rules against repeating
    // lost to that system-prompt line, because they sit far above the turn's end. This text is the last thing the session
    // reads before it writes its closing reply, so it lands where the choice is made, and it reaches every session, the
    // ones Deskbar starts and the ones opened by hand alike. Every session ask carries it, options or not, deploy hand-over
    // or not, --again or not: each one is the user's turn. The manager's ask (ManagerAsked) does not.
    //
    // It travels TWO ways, because one was not enough:
    //   * as the `endTurn` field of the ask's reply (AskedReply), as PR 922 first shipped it;
    //   * as the PostToolUse hook's additionalContext right after the command that asked (AskEndsTurn), because half the
    //     sessions never read the reply: of 883 asks in the transcripts of 2026-12-02..05, 427 sent it to /dev/null,
    //     Out-Null or $null, and one of those (task 83101afc, 2026-12-05) wrote the very report this text forbids.
    // PR 922's field was lost a few hours after it merged, in the conflict of PR 923 (task ask --again), with its tests,
    // and nobody noticed for a day; the tests that pin both ways now say why, so a conflict cannot drop them quietly again.
    // The Chat tab no longer folds a reply after an ask (PR 930, Petre: "get rid of folded responses for good"), so these
    // words are the only guard: fight the repeat here or in the briefing, never by hiding a message.
    //
    // NO CLOSING LINE AT ALL (Petre, 2026-12-05, on this task): "i don't want a report after a question", "let a question
    // be the last thing in the chat", and "if it's not a question and it's a report, then it's a report". PR 922 allowed
    // "at most one short line"; that line is gone, so the question is the last bubble. A turn that asked nothing still
    // ends with its report as before: this text only reaches a session right after an ask.
    //
    // THE SESSION IS TOLD WHERE THE USER IS (task 0bcd325a, 2026-12-06). The rule above did not hold: since PR 947, of 49
    // turns that ended right after an ask, none ended silent. 29 sessions read this text and still wrote a line, and 20
    // ended silent only for Claude Code to add "[Your previous response had no visible output. Please continue and produce
    // a user-visible response.]", a nudge built into Claude Code with no setting. The forced line then pointed at the
    // question ("I've put the question on the task board: which computer you mean, and why now"), written for someone
    // reading the terminal. Petre reads it on the task board, right under the question it points at: "the session doesn't
    // know it's being worked with from within the task board", "tell the session that it's being worked with from the task
    // board, so it doesn't have to say it". Hiding the line on the page was offered and turned down. So the text opens with
    // where the user is, says the replies land under the question, and says what a reply Claude Code insists on may hold.
    // "Task board" is Petre's own word for it.
    public const string EndTurnText =
        "The user works with you from Deskbar's task board, not from this terminal: your question is on their task there, where they read and answer it, "
        + "and your replies show on that task too, right under the question. So this turn needs no report and nothing about the question: "
        + "not that you asked it, where it is or what it says. "
        // "Once ... owe" and not "now": the ask's reply can carry a deployHint or handOverHint that asks for one more
        // command, and the briefing wants a deploy-check after a hand-over (review finding on PR 922).
        + "Once you have run any task command you still owe (one the ask's reply names, or a deploy-check after a hand-over), end your turn "
        + "with no closing reply at all: the question is the last thing the user sees, so do not sum up your work or add a line. "
        // Claude Code's own nudge after a silent turn (see above): the session cannot refuse it, so it is told what to write.
        + "If Claude Code then asks you for a visible response anyway, the user reads that on the task board under the question too: "
        + "keep it to a few words and leave the question out of it. "
        + "If the user needs something the question leaves out, ask again with a fuller question, not in a reply. "
        // A comment the mail hook hands over after the same tool call arrives beside these words (review of the branch):
        // it must not be dropped because the turn was told to end.
        + "A message from the user that arrives with this comes first: answer it before you end the turn.";

    // `TASK LATER`'S REPLY SAYS PICKUP WILL START IT (Deskbar task 54139aa1, Core's TaskPickup). A follow-up used to be a record
    // that waited for a click; now Deskbar starts a session on it once the filing task is no longer being worked on. In
    // the case behind that task (the operator-thread reports) the filing session went on to fix seven of the nine tasks
    // it had filed, and Petre: "a session that filed a new task and then fixed them all should record it on the task".
    // So the session hears it here, as it files, in a `pickup` field beside the task: the briefing had no room for it.
    public const string LaterPickupText =
        "Deskbar starts a session on this task by itself once your own task is no longer being worked on. If you do this work yourself meanwhile, say so on it (deskbar task comment <id> -) and finish it (deskbar task status <id> done), so no second session starts on finished work.";

    ControlReply LaterReply(TaskItem task)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToNode(Describe(task), Json)!.AsObject();
        json["pickup"] = LaterPickupText.Replace("<id>", task.Id.ToString("D"), StringComparison.Ordinal);
        return Success(json);
    }

    // A `task ask` not raised because it only waits for merges the user cannot make (task 4d890f8c, SessionTask's NotAsked):
    // the task as it stands, unchanged, and `notAsked` with why and what to do instead (AskedPullRequests.NotAskedText).
    ControlReply NotAskedReply(TaskItem task, string question)
    {
        var json = System.Text.Json.JsonSerializer.SerializeToNode(Describe(task), Json)!.AsObject();
        json["notAsked"] = AskedPullRequests.NotAskedText(AskedPullRequests.In(question));
        return Success(json);
    }

    ControlReply AskedReply(TaskBoard board, TaskItem task, bool gaveOptions)
    {
        var deploy = DeployHint(board, task);
        var handOver = HandOverHint(task);
        var json = System.Text.Json.JsonSerializer.SerializeToNode(Describe(task), Json)!.AsObject();
        json["endTurn"] = EndTurnText;
        if (!gaveOptions) json["hint"] = OptionsHint;
        if (deploy.HasValue) json["deployHint"] = deploy.Value;
        if (handOver.HasValue) json["handOverHint"] = handOver.Value;
        return Success(json);
    }

    // THE ASK'S REPLY ALSO TEACHES THE DEPLOY PULL REQUEST (task 1565789d), for the same reason as the options: the
    // briefing has no room. The case it is for: an iam.ge session asked Petre to merge personalized-health-stacks #309, a
    // pull request its release build had opened in the stacks repository, then to redeploy. Nothing had recorded #309 on
    // the task (the `gh pr create` hook only sees the session's own), so Deskbar never watched it and the session, which
    // set no check of its own, sat idle after the deploy. So when an ask links a GitHub pull request that is on neither of
    // the task's lists, and that no other task records as its own work ("merge #600 so I can rebase"), the reply says how
    // to register it. A registration is the session's call, never a guess from the question's text: a question can link
    // a pull request it only mentions.
    // THE ASK'S REPLY ALSO TEACHES THE HAND-OVER (task a87891ca), for the same reason: the briefing names `--deploy` in a
    // few words only. A plain ask that mentions a deploy is drawn as a question ("Waits for your answer"), which is what
    // Petre objected to on an iam.ge task that was merged, built and only waiting for his redeploy. The reply says how to
    // ask it as a hand-over instead. Only a hint: a question about a deploy ("deploy now or after the demo?") is a question.
    public const string HandOverHintText =
        "Your question mentions a deploy. If your change is merged and built and only the user's deploy is left, that is not a question: "
        + "ask it again with deskbar.cmd task ask - --deploy --session <your session id>, so the task shows as merged and waiting for the deploy; "
        + "your task deployed report then settles it. Deskbar does not wake you to check a deploy a plain question only mentions. "
        // Report #128 (task c10f6305, SessionBriefing.SelfRunningDeploy): a deploy nobody makes by hand is no hand-over.
        + "If the deploy runs by itself (a nightly or scheduled run, CI on merge), the user has nothing to do: run deskbar.cmd task answered --session <your session id>, "
        + "put the deploy and when it runs in your status line, wait for it, then check it and report deskbar.cmd task deployed. "
        + "If instead you cannot see whether it deployed (no access to its logs, health page or deploy output), "
        // Task 485ba96b (review finding): "did it deploy? I can't see the logs" is not a hand-over either, and the hint
        // used to send it there, drawing the amber "waiting for your deploy" for a deploy nobody had to make.
        + "do not ask: run deskbar.cmd task answered --session <your session id>, then deskbar.cmd task deployed - --unknown --session <your session id> with what you lack.";

    // A hand-over asked after `task deployed - --unknown` gets no scheduled check (DeployWaits, ONLY A HAND-OVER), though
    // the briefing says a hand-over is checked, so the ask's reply says that this one is not.
    public const string UncheckedHandOverText =
        "Your task says you cannot see whether it deployed (task deployed - --unknown), so Deskbar will not wake you to check this deploy: the user's answer brings you back. "
        + "If a page shows the running commit, hand it to Deskbar with deskbar.cmd task deploy-check - --session <your session id>, the URL on stdin.";

    static Maybe<string> HandOverHint(TaskItem task) =>
        task.AwaitsDeploy && task.DeployUnknown.HasValue && !task.HasLiveRecipe ? UncheckedHandOverText :
        !task.QuestionIsDeploy && task.Question.GetValueOrDefault("").Contains("deploy", StringComparison.OrdinalIgnoreCase)
            ? HandOverHintText
            : Maybe<string>.None;

    static Maybe<string> DeployHint(TaskBoard board, TaskItem task)
    {
        var unrecorded = AskedPullRequests.In(task.Question.GetValueOrDefault(""))
            .Where(l => task.PullRequests.All(p => p.Key != l.Key) && task.DeployPullRequests.All(p => p.Key != l.Key)
                && !board.Tasks.Any(t => t.Id != task.Id && AskedPullRequests.Records(t, l)))
            .ToArray();
        return unrecorded.Length == 0
            ? Maybe<string>.None
            : $"Your question links {string.Join(", ", unrecorded.Select(l => l.Url))}, which your task does not record. "
              + "If one is a pull request you did not open whose merge comes before a deploy (a release's pull request in a stacks repository), "
              + "run deskbar.cmd task pr <url> --deploy --session <your session id>: Deskbar then tells you when it is merged, even if it already is. "
              + "One that is your own work: deskbar.cmd task pr <url> --session <your session id>. "
              // Deskbar-reports #217: a reminder that lists other sessions' pull requests owes nothing here.
              + "One you only list for the user, such as another session's, needs neither.";
    }

    // Whatever the ask answered, the session hears nothing. A refusal from RequestAttention is the app's concern (it
    // means a COM call failed), not the session's, and the hook would print it into the conversation for nothing.
    // The exit code is kept (review of Task 7, M-4), so the app's trace line (`ctl ... -> <code>`) still says an ask
    // failed; the output goes, and the hook still exits 0, because the script ends `@exit /b 0` and the client prints
    // nothing for an empty hook answer (ControlConsole.Silent).
    static ControlReply Quietly(ControlReply reply) => reply with { Output = "" };

    // SessionStart. TaskOf finds the task a still-live session is on (compact, clear, or a second SessionStart);
    // LastTaskOf finds the one a resumed session was on before its SessionEnd, and Rejoin makes it live there again (the
    // same id replaces its old entry) WITHOUT touching the task's status (Ruling 34): resuming a session to look at it
    // is not continuing the work, so a Done or waiting task stays as it is until the session itself moves it (`task join`
    // or `task answered`; a prompt no longer does, see Prompted).
    // Only a session with no open task at all is offered a choice.
    //
    // /clear (Ruling 19): a session /clear marked replaced that starts again under the SAME id (unmeasured whether /clear
    // keeps it) rejoins as a fresh entry, which drops the mark, so the keeper may resume it again later. A session with
    // no task at all that starts with source "clear" takes the place of the session cleared in its folder within the
    // last minute (TaskService.JoinAfterClear), so the task Petre was working on follows him into the fresh conversation.
    //
    // A RESUME ON A CLOSED TASK REOPENS IT (task 327e3cd0, Petre's call, and the one exception to Ruling 34). A closed
    // task has left the list, so a session resumed on it had no task at all: the briefing said there was nothing to join
    // and its first prompt said new work needed a new task, and the session made a duplicate of the task Petre had just
    // resumed it to carry on with. So when a session with no open task resumes (source "resume") and the task it was on
    // LAST is closed (TaskBoard.ClosedLastTaskOf), it joins it, which reopens it (TaskBoard.Join): In progress, Claude's,
    // back at the top of its quadrant, and the briefing says so. Only "resume": a compact or a /clear is the same session
    // carrying on, and a session started fresh has a new id. Deskbar's own resumes never land here by accident: the keeper
    // resumes open tasks only, and a comment that resumes a closed task's session is Petre talking to it. Except for a
    // session the user started while only Deskbar's own get a task (task 00cf2ab1): it stays off the list, see Rejoined.
    string SessionStarted(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        var reopened = Rejoined(service, hook, folder);
        if (service.Board.LastTaskOf(hook.SessionId).HasNoValue && hook.Source.Map(s => s == "clear").GetValueOrDefault(false) && folder is not null)
            service.JoinAfterClear(hook.SessionId, folder, stored => FolderPath.Same(stored, folder, LongPath));
        var own = service.Board.TaskOf(hook.SessionId);
        // A THROWAWAY STILL WITH NO TASK (task 98a6378a, IsThrowaway) hears nothing and is not marked attended, so it is
        // never adopted. Checked only now, after the steps above: a /clear in a temp folder starts a NEW id that holds no
        // task yet, and JoinAfterClear is what moves the cleared task over to it; checked earlier, the task was left
        // behind on the replaced id (review of the branch).
        if (own.HasNoValue && IsThrowaway(service, hook, folder)) return "";
        // A SESSION THE USER STARTED, while only Deskbar's own get a task (task 00cf2ab1, IsLeftOut), is told nothing and
        // marked attended never, so it is not adopted either. Checked here for the throwaway's reason: after a resume or a
        // /clear has had the chance to put the session back on its task (Rejoined, JoinAfterClear), since only a session
        // still on no task is left out.
        if (own.HasNoValue && IsLeftOut(service, hook)) return "";
        Attended(service, hook);
        return StartBriefing(service, hook, folder, reopened);
    }

    // Whether the session's live entry on its free task was made from the sort-out folder (StartBriefing, final review I1).
    bool OwnSortOutSession(TaskItem task, string sessionId) =>
        task.WorkspaceId.HasNoValue
        && task.Sessions.Any(s => s.Id == sessionId && s.IsLive && SortOutSession.InFolder(taskSessions?.SortOutFolder ?? "", s.Folder));

    // What SessionStarted answers a session that is not left out: its own task, or the tasks it is offered and how to join
    // one or create its own (SessionBriefing.Start). Also the briefing a session Deskbar opened in a terminal gets with its
    // first prompt, having been left out at its SessionStart (PromptReply). Start reads only the hook's session id, so it
    // does not matter that the event is then a UserPromptSubmit.
    string StartBriefing(TaskService service, ClaudeHookEvent hook, string? folder, bool reopened)
    {
        var own = service.Board.TaskOf(hook.SessionId);
        // A SORT-OUT SESSION ON ITS TASK (sort-out session design, step 6) reads the sort-out briefing instead: the start
        // briefing says "Keep working on it", and this session must never do the work, only file the task and hand it off.
        // Given when the task is flagged, AND when this session's own entry was made from the sort-out folder on a task with
        // no workspace (final review, I1: the folder is a sort-out session's identity, the flag only the board's view of it).
        // The second is the sort-out session resumed by the user's answer after a reboot's two missed polls cleared the
        // flag: it must still be told to file the task, not to work on it. A task the hand-off filed has a workspace, so its
        // next session is briefed as any task's. A fresh sort-out session is not on its task yet at SessionStart; its first
        // prompt briefs it (SortOutStart).
        if (own.HasValue && (own.Value.SortingOut || OwnSortOutSession(own.Value, hook.SessionId)))
            return SessionBriefing.SortOut(hook, own.Value, expand: service.ExpandImages);
        // The workspace whose tasks are offered is found the way `task new` finds one (SessionWorkspace): the VS Code
        // window showing the folder, else the workspace of the latest task worked on in the session's repo. The window
        // alone left a session started in a terminal (no VS Code window on its folder) offered only the free Claude
        // tasks (task d8c152cf). No session is passed: a session offered a choice has no own task to ask.
        var offered = own.HasValue ? [] : service.Board.Offered(SessionWorkspace(service, folder, Maybe<string>.None));
        // A session coming back to a subtask (or a parent) reads its family again: siblings moved on while it was away.
        // Its linked tasks too (task links spec): what it duplicates and what is related, with their sessions.
        var family = own.Bind(t => AroundOf(service, t)).GetValueOrDefault("");
        // B3 of the limit-resume fix: a session with no task that starts as a FORK of an earlier one is a copy of a
        // conversation that was on a task. It is told not to create a task; its first message, when it is Deskbar's,
        // names the task, and Prompted joins it there (SessionBriefing.Continued). Only "fork": a plain "resume" of a
        // conversation that never had a task (the user's own `claude --resume`) gets the usual choice, as a fresh start does.
        var continued = own.HasNoValue && hook.Source.Map(s => s == "fork").GetValueOrDefault(false);
        // A plain resume whose conversation still holds this session's earlier briefing, no compaction since, is not sent
        // the commands again (task c1c79bff, BriefingInTranscript). Only "resume": a compact replaced the conversation, a
        // /clear emptied it, a fork has a new id, and a start has nothing yet.
        var held = own.HasValue && !reopened && hook.Source.Map(s => s == "resume").GetValueOrDefault(false)
            && BriefingInTranscript.StillHeld(hook.Transcript.GetValueOrDefault(), hook.SessionId);
        // The own task's description images are listed with absolute paths (images in tasks, TaskService.ExpandImages).
        return SessionBriefing.Start(hook, own, offered, service.ExpandImages, family, reopened, continued, held,
            // The task's merge-is-enough repositories (Deskbar#1409): those of its pull requests and of the folder it starts in.
            own.Map(t => service.MergeIsEnoughOf(t, hook.Folder)).GetValueOrDefault([]),
            // A session that runs on a server is told its Run blocks run there, not here (Deskbar task 54972e42). This
            // code runs on the PC that keeps the task list, so its machine name is the owner the line names.
            hostedFor: RunsElsewhere(hook.SessionId) ? Environment.MachineName : null);
    }

    // A session coming back puts itself back on its task: a resume of a session whose task was closed reopens that task
    // (true is returned then), and one whose session entry ended or was replaced rejoins its last task. The first steps of
    // SessionStarted, and all the usage investigator's SessionStart does besides its line: Deskbar stops the investigator
    // once its question is up, its SessionEnd ends its entry, and the resume Petre's answer brings must find it on the task
    // again, or its `task` commands are refused until the poll's claim (review of the usage investigator, risk 5).
    bool Rejoined(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        var current = service.Board.TaskOf(hook.SessionId);
        var resumed = hook.Source.Map(s => s == "resume").GetValueOrDefault(false);
        // NOT FOR A SESSION THE USER STARTED while only Deskbar's own get a task (task 00cf2ab1, IsLeftOut): closing its task
        // is how the user takes it off the list, and a VS Code window that comes back would put it right back. The other
        // half below stays: such a session is back on its last OPEN task. Deskbar's own resumes are background jobs.
        var reopened = current.HasNoValue && resumed && !HandStarted(service, hook)
            && service.Board.ClosedLastTaskOf(hook.SessionId)
                .Map(t => service.Join(t.Id, service.NewSession(hook.SessionId, folder ?? "")).IsSuccess)
                .GetValueOrDefault(false);
        if (!reopened && (current.HasNoValue || current.Value.Sessions.Any(s => s.Id == hook.SessionId && s.Replaced)))
            service.Board.LastTaskOf(hook.SessionId).Tap(t => service.Rejoin(t.Id, service.NewSession(hook.SessionId, folder ?? "")));
        return reopened;
    }

    // The usage investigator's SessionStart: back on its task if it is a resume (Rejoined), then its own session id.
    string InvestigatorStarted(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        Rejoined(service, hook, folder);
        return UsageInvestigator.SessionStartLine(hook.SessionId);
    }

    // The memory investigator's SessionStart: as the usage investigator's, back on its task if it is a resume, then its
    // own line, which tells it to pass --session to every task and memory command.
    string MemoryInvestigatorStarted(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        Rejoined(service, hook, folder);
        return MemoryInvestigator.SessionStartLine(hook.SessionId);
    }

    // A prompt's whole answer for a session that is not left out: the reminder line (Prompted) and the plan line. A prompt
    // that types the writing-plans skill as a slash command loads it with no Skill tool call, so the plan line comes with
    // the prompt's own text here (task 1d9b2ce5, PlanExecution.Typed).
    //
    // THE START BRIEFING A TERMINAL SESSION OF DESKBAR'S MISSED (task 00cf2ab1). While only Deskbar's own sessions get a
    // task, the one it opens in a terminal (a folder not trusted yet, no Windows Terminal) is a session the user could have
    // started, so its SessionStart was answered with nothing (IsLeftOut). Its first prompt is Deskbar's own, so it is not
    // left out, and it is where the session learns the `task` commands it needs to join its task. So that one answer carries
    // the start briefing too, before the reminder line. Whether the session was on no task is read BEFORE Prompted runs
    // (a prompt that names a task joins it, JoinCopy), and the briefing is built AFTER it, so it names that task; Prompted
    // itself runs once, as for any prompt. With the setting off nothing here differs from the reminder line alone.
    // ONLY THE START PROMPT (ClaudeStart.IsStartPrompt), not every prompt of Deskbar's that names a task (review of the
    // branch): a comment on a task the user CLOSED under a hand-started session names that task too, and the briefing
    // would offer that session the open tasks and `task new`, which a left-out session is never told. Such a prompt
    // still gets the reminder line, as with the setting off.
    string PromptReply(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        var missedStart = HandStarted(service, hook) && hook.Prompt.Map(ClaudeStart.IsStartPrompt).GetValueOrDefault(false);
        var reminder = Prompted(Attended(service, hook), hook, folder);
        // A sort-out session's first message names its task: the sort-out briefing comes with it (SortOutStart), ahead of
        // any start briefing, which would tell it to do the work.
        var briefing = SortOutStart(service, hook).GetValueOrDefault(() => missedStart ? StartBriefing(service, hook, folder, reopened: false) : "");
        return string.Join("\n\n", new[] { briefing, reminder, PlanLine(hook) }.Where(text => text.Length > 0));
    }

    // THE FRESH SORT-OUT SESSION'S BRIEFING (sort-out session design, step 6). ClaudeTaskActions.StartSortOut starts the
    // session with `claude --bg` and the task's start prompt (ClaudeStart.FirstMessage) as its first message. At its
    // SessionStart the session is on no task yet: ClaudeSessions joins it only once `claude --bg` has answered and the
    // list shows it, and the session joins itself when it reads that first message. So StartBriefing's sort-out branch
    // does not reach it, and it would act on the first message's "start on it". That message names the task by its full
    // id, so its UserPromptSubmit is where the sort-out briefing goes: a start prompt naming an open task flagged
    // SortingOut. Every `claude --bg` start of a task sends that same prompt, so ANY session started on a flagged task is
    // briefed as a sort-out session, whatever its folder. That is intended: the flag means the task is being sorted out,
    // and no session should work on it meanwhile. The hand-off clears the flag before it starts the repo session, so that
    // one is briefed as any task's. No folder check, then. None for any other prompt.
    static Maybe<string> SortOutStart(TaskService service, ClaudeHookEvent hook) =>
        hook.Prompt.Bind(ClaudeStart.StartPromptTask)
            .Bind(id => service.Board.Tasks.TryFirst(t => t.Id == id && t.IsOpen && t.SortingOut))
            .Map(task => SessionBriefing.SortOut(hook, task, expand: service.ExpandImages));

    string PlanLine(ClaudeHookEvent hook) =>
        manager.State.ClaudePlanChoiceInEffect && PlanExecution.Typed(hook.Prompt) ? PlanExecution.Text : "";

    // UserPromptSubmit (Ruling 49): a prompt NO LONGER settles a question. A task Waiting on the user stays waiting, and
    // its blink stays, until the session itself runs `task answered` (see SessionTask): the session knows best whether
    // its question is settled, and a prompt is not proof. A /loop check-in or a scheduled prompt arrives as a
    // UserPromptSubmit from the attended session, indistinguishable from the user's own message (Ruling 33's known
    // limitation, which this removes: such a prompt can no longer answer anything). Instead the reminder line says the
    // question is still open (SessionBriefing.Prompt).
    //
    // A DONE task stays Done on a prompt too (2026-11-23, Petre agreed): a message to a finished session is as often a
    // question about the work ("is it done?", a screenshot of the board) as more work, and the hook cannot tell the two
    // apart, so every such question used to reopen the task and leave it In progress on Petre's board. The session can
    // tell: the reminder for a Done task (SessionBriefing.Prompt) tells it to run `task join <id>` when the message does
    // give it more work, and Join already moves a Done task back to In progress. Same reasoning as Ruling 49 for a
    // waiting task: the session decides, a prompt proves nothing.
    //
    // A PROMPT IS REMEMBERED (task 8bd18246, RepliedTasks): a prompt after a task began waiting is Petre replying in the
    // terminal, and once the session then works, Deskbar sets the question aside. It settles nothing here (Ruling 49
    // stands). A prompt Deskbar itself put there (a delivered comment, the keeper's resume message) is not a reply, and
    // neither is one Claude Code put there (a subagent's hand-back, another session's message, a background job's notice,
    // task b846f5ad), so both are left out (SessionBriefing.FromTheUser). A hook with no prompt field still counts, as before.
    //
    // A COPY JOINS ITS ORIGINAL'S TASK (B2 of the limit-resume fix, 2026-11-28). `claude --bg --resume <id> <message>` often
    // brings a conversation up under a new session id, which no task knows. When a session with no task at all (neither
    // live on one, TaskOf, nor ever on an open one, LastTaskOf) gets a prompt Deskbar wrote that names a task (the keeper's
    // resume message, a comment, the stalled ask; SessionBriefing.TaskNamedIn), it joins that task here, before its first
    // turn, and the line below briefs it as that task's session. Rejoin, not Join: the task keeps its status (Ruling 34),
    // as for a resumed session coming back to its own task. A closed task, or a short id that is not unique, joins nothing.
    string Prompted(TaskService service, ClaudeHookEvent hook, string? folder = null)
    {
        var sessionId = hook.SessionId;
        JoinCopy(service, hook, folder);
        Relapsed(service, hook, folder);
        // EVERY prompt, whoever put it there, starts a turn: the tasks panel's working part takes it as proof the session
        // is working, past the resume grace (ClaudeActivity, task 10b49554).
        service.TurnStarted(sessionId);
        // Whether this turn began with a Stop nudge was already recorded by TurnBegan, which every prompt that reaches
        // here passed first (Heard): it has to read the turn's state before the prompt moves it.
        // A hook a SUBAGENT fired (it carries agent_id) is never the user replying either (Deskbar-reports #34): whatever
        // reaches a subagent comes from the session that runs it, under that session's id (TheUserTyped).
        if (TheUserTyped(hook)) service.Prompted(sessionId);
        // A prompt that hands the session one of his comments is his word reaching it (Deskbar task 85207bf6): kept apart,
        // for the Inbox's "whose word is last" only (TaskService.CommentTaken, ReplyTimes), never as a typed reply.
        if (!hook.FromSubagent && hook.Prompt.Map(SessionBriefing.CarriesUserComment).GetValueOrDefault(false))
            service.CommentTaken(sessionId);
        // The user's own words are kept for a hand-over (Deskbar task dc117467, TaskService.SaidIn): if this session goes
        // on to join a task another live session holds, they go to that session instead. Only while the session has no
        // task: words given to a session already on one are about that task, and must not reach another's holder (review
        // finding 8). A task Deskbar adopted for a taskless session (TaskItem.Adopted) is no task of its choosing, so words
        // given there are kept. Deskbar's start prompt is not the user's words, nor is anything FromTheUser leaves out, nor a
        // subagent's prompt hook (Deskbar-reports #34).
        if (!hook.FromSubagent && service.Board.TaskOf(sessionId) is not { HasValue: true, Value.Adopted: false })
            hook.Prompt.Where(p => SessionBriefing.FromTheUser(p) && !ClaudeStart.IsStartPrompt(p) && !Scheduled(hook)).Tap(p => service.SaidIn(sessionId, p));
        var own = service.Board.TaskOf(sessionId);
        // A session that stood down for a task's holder (Deskbar task dc117467) has no task, and the usual line would ask it
        // to join or create one: likely a duplicate of the very task it left, since the user typically goes on typing about
        // the same work (review of the branch). It hears where that work is instead.
        if (own.HasNoValue && service.Board.StoodDownOn(sessionId) is { HasValue: true } left)
            return SessionBriefing.StoodDown(sessionId, left.Value);
        return SessionBriefing.Prompt(sessionId, own, own.HasValue ? Maybe<TaskItem>.None : service.Board.ClosedTaskOf(sessionId), service.ExpandImages,
            // Deskbar task c8e6967d: the session hears that Deskbar watches its pull request (and stops its own loop).
            own.HasValue && service.IsWatched(own.Value));
    }

    // A PROMPT PROVES THE SESSION RUNS (Deskbar-reports #165). The usage investigator of task 29bcbee3 was stopped once its
    // question was up, and the user's answer resumed it with `claude --bg --resume`. Its SessionStart put it back on its
    // task (Rejoined), yet the prompt a moment later was told "this session has no task yet ... join or create one",
    // while `task show` listed the session on that very task. The poll's sweep is the likely cause: TaskBoard.Reconcile
    // applies a `claude agents` list read off the UI thread as it was when the read began, so a session that rejoins during
    // the read is unlisted there and ended again, and only the next poll, 15 seconds on, revives it (the flicker
    // TaskBoard.Reconcile and RemoteControl.Ended describe). A resume's first prompt lands inside that gap.
    // So a prompt from a session whose newest entry is ended, on an open task, by nothing that keeps it ended
    // (TaskBoard.LapsedTaskOf) rejoins that task here, before the line below is built: exactly what the next poll would do,
    // only sooner. Not for a session that stood down for another task's holder: it hears where that work is instead.
    // Rejoin, not Join: the task keeps its status (Ruling 34), as with the resume's own rejoin.
    static void Relapsed(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        var sessionId = hook.SessionId;
        if (service.Board.TaskOf(sessionId).HasValue || service.Board.StoodDownOn(sessionId).HasValue) return;
        service.Board.LapsedTaskOf(sessionId).Tap(task => service.Rejoin(task.Id, service.NewSession(sessionId,
            folder ?? task.Sessions.Where(s => s.Id == sessionId).MaxBy(s => s.Joined)?.Folder ?? "")));
    }

    // B2 (see Prompted): a session with no task at all that got a prompt Deskbar wrote naming a task joins that task,
    // keeping its status. Shared with a keep-warm round's copy (KeptWarm).
    static void JoinCopy(TaskService service, ClaudeHookEvent hook, string? folder)
    {
        var sessionId = hook.SessionId;
        if (service.Board.TaskOf(sessionId).HasNoValue && service.Board.LastTaskOf(sessionId).HasNoValue)
            hook.Prompt.Bind(SessionBriefing.TaskNamedIn)
                .Bind(id => service.Board.Find(id).Match(found => Maybe.From(found), _ => Maybe<TaskItem>.None))
                .Tap(task => service.Rejoin(task.Id, service.NewSession(sessionId, folder ?? task.Sessions.MaxBy(s => s.Joined)?.Folder ?? "")));
    }

    // SessionEnd. Three cases:
    //   * reason "clear" (Ruling 19): the session is marked replaced and ended, whatever kind it is, so the keeper never
    //     resumes the conversation Petre cleared, and the fresh session that follows can take its place (SessionStarted).
    //   * a BACKGROUND session's own hook (final review, item 13): it sends SessionEnd at the end of every turn while
    //     `claude agents --json` still lists it (Review Focus 1). This branch runs only while sessions keep their tasks
    //     (Answer checks ClaudeTasksInEffect), which is exactly when ClaudeSessions reads that list every 15 seconds,
    //     and the list is the truth: it ends the session when it really goes (TaskBoard.Reconcile). Ending it here only
    //     made the board flicker "ended" after every turn until the next poll revived it, so it is skipped.
    //   * anything else: the session is marked ended; its task stays open.
    ControlReply Ended(TaskService service, ClaudeHookEvent hook)
    {
        if (hook.Reason.Map(r => r == "clear").GetValueOrDefault(false)) service.SessionCleared(hook.SessionId);
        else if (!hook.Background) service.SessionEnded(hook.SessionId);
        // A comment wakes its session: an ended session's inbox and gen file go with it (its waiter, if any, then finds
        // no gen file of its number and exits). A comment for it later resumes it instead (CommentWake). NOT a background
        // session's, unless /clear ended it: it sends SessionEnd at the end of every turn while it lives on (the reason the
        // board ignores it above), and forgetting then would stop its waiter and delete a comment waiting for it (final
        // review of the branch, C2). Its files stay until it really goes; a comment for it then resumes it all the same.
        if (!hook.Background || hook.Reason.Map(r => r == "clear").GetValueOrDefault(false)) inbox?.Forget(hook.SessionId);
        return Quiet;
    }

    // --- the session's own `task` forms ------------------------------------------------------------
    //
    //   task join <id> --session <sid>          take up an offered task (one of the user's notes becomes Claude's work)
    //   task new <title> --session <sid>        create the session's task, on the workspace SessionWorkspace finds (the
    //                                           VS Code window showing the folder, else the repo's latest task's), or none
    //   task status-line <text> --session <sid> the short line under the title ("waiting for CI on #398")
    //   task ask <question> --session <sid>     waiting on the user with the question, and asks for them as `attention`
    //   task ask --again --session <sid>        the question Deskbar set aside goes back word for word (task bcbd8533)
    //   task answered --session <sid>           the session's question is settled: back to In progress, the blink stops
    //   task done --session <sid>               the session's clear finish; only the user closes
    //   task comment <markdown> --session <sid> a comment on the session's own task, signed by the session
    //   task comment-settle <id> --session <sid> settle one of the session's own comments (folds away; answered settles them since its ask)
    //   task later <title> --session <sid>      a Backlog note on the caller's workspace, a follow-up for later, related to
    //                                           the session's own task when it has one (task fa1e6a74)
    //   task add <title> [flags] --session <sid> `task add` with its flags, related to the session's own task the same way
    //   task subtask <title> [--no-start] [--model <model>] --session <sid>
    //                                           a subtask of the session's own task (a sibling when that is a subtask), with
    //                                           a Claude session started on it at once unless --no-start (task fa056b2f)
    //   task repeat <schedule>|off [--model <m>] [--folder <p>] --session <sid>
    //                                           the session's own task repeats (recurring tasks spec, task 0b78269e)
    //   task family --session <sid>             the family and linked tasks of the session's own task (subtasks spec)
//   task pr <url> --session <sid>           a pull request the session opened some other way than `gh pr create`, on its
//                                           own task (task e7aa49b1; the hook records `gh pr create` by itself)
//   task pr <url> --deploy --session <sid>  a DEPLOY pull request of the session's own task, one it did not open (CI's
//                                           release pull request in a stacks repository): watched for its merge, which is
//                                           told to the session once and settles no question (task 1565789d)
//   task pr <url> --remove --session <sid>  a pull request taken off the session's own task, one recorded by mistake
//                                           (Deskbar-reports #59: a colleague's, noted as a reference)
//   task issue <url> --session <sid>        a GitHub issue the session picked up, on its own task: Deskbar watches it and
//                                           wakes the session on the other side's comments (task 4c1efc97; the hook
//                                           records `gh issue create` by itself, as the filing side; `--filed` adds one
//                                           the session filed that the hook missed, task cee0092e). A pull request link
//                                           goes on as ASKED (PR comment watch; the hook records `gh pr comment` itself)
    //   task deployed <note> --session <sid>    the session's own task's change was seen running where its app is deployed,
    //                                           the note the evidence (task 8470d176, phase 2; TaskBoard.MarkDeployed)
    //   task deployed <reason> --unknown --session <sid>
    //                                           the session cannot tell whether its change was deployed, the reason what it
    //                                           has no access to (task 485ba96b; TaskBoard.MarkDeployUnknown)
    //   task deploy-check -|<url>... [--repo owner/name] --session <sid>   (the pages on stdin for -)
    //                                           Deskbar checks the session's own task's deploy itself from now on: each page
    //                                           must report a commit holding the task's merged pull requests (task 30a1e404,
    //                                           DeployRecipes; the client read every page before it sent this)
    //   task duplicate-of <id> --session <sid>  the session's own task closes as a duplicate of <id> (task links spec)
    //   task relate <id> --session <sid>        links the session's own task to <id> as related
    //   task unrelate <id> --session <sid>      removes that link
    //   task hand-off <workspace> --folder <path> --session <sid>
    //                                           a sort-out session files its task in the workspace, leaves it and starts its
    //                                           session in the folder (sort-out session design, step 7; SessionHandOff)
    //
    // Everything but join, new, later and add acts on the session's OWN task (TaskBoard.TaskOf), which is the spec's rule that
    // a session only settles tasks it is working on: there is no id to point at someone else's. A session with no open
    // task is refused, and nothing changes. `--session` is the hook's session_id, which the briefing hands the session.
    ControlReply SessionTask(TaskService service, string[] args, string session, string? from)
    {
        var folder = Folder(from);
        Result<TaskItem> Own() => service.Board.TaskOf(session)
            .ToResult($"Session {session} has no open task. Join one (task join <id> --session {session}) or create one (task new \"<title>\" --session {session}).");
        Maybe<Guid> Here() => SessionWorkspace(service, folder, session);
        // `task red-main share --pr 12,15` (Deskbar-reports #171): a word that is no number refuses the whole command, so a
        // typo never turns into asking every waiting task.
        ControlReply HandBack(Maybe<string> repository, string pulls)
        {
            var words = pulls.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(w => w.TrimStart('#')).ToArray();
            var numbers = words.Select(w => int.TryParse(w, out var n) && n > 0 ? n : 0).ToArray();
            return numbers.Length == 0 || numbers.Contains(0)
                ? ControlReply.Fail($"--pr takes pull request numbers, comma separated (--pr 12,15), not \"{pulls}\"")
                : Own().Bind(t => service.TakeRedMain(t.Id, repository, share: true, pulls: numbers)).Match(Said, ControlReply.Fail);
        }
        // status-line and done answer with only what they can change (Progress, Deskbar-reports #189).
        ControlReply Progressed(Result<TaskItem> task) =>
            task.Map(t => service.Board.Tasks.First(x => x.Id == t.Id)).Match(t => Success(Progress(t)), ControlReply.Fail);
        ControlReply Changed(Result<TaskItem> task) =>
            task.Map(t => service.Board.Tasks.First(x => x.Id == t.Id)).Match(t => Success(Describe(t)), ControlReply.Fail);
        // `task ask`, a question or (deploy) a deploy hand-over (task a87891ca): the options are split off the text before
        // the task is looked up, so a bad list refuses the whole ask and stores nothing.
        // A question that gave no options but lists lettered choices ("A: ...", "B (my pick): ...") gets a button per letter
        // (AnswerOptions.Lettered, task bd2642d9); a deploy hand-over is no choice and never does. `Gave` stays the
        // session's own list, so the reply still teaches --options to a session that leaned on the letters.
        // A MERGE THE USER CANNOT MAKE IS NEVER ASKED (task 4d890f8c; AskedPullRequests.WaitsOnOthersMerge holds the rule).
        // When Deskbar already knows that the question only waits for the task's own open pull requests in repositories
        // where GitHub gives the user no push access, the question is not raised at all: no "Waits for your answer", no
        // chime, no blink. The reply's `notAsked` tells the session why and what to do instead. Only that exact rule skips
        // the ask, and only on a task in progress with no question set aside (one already waiting on another question asks
        // the normal way and the poll takes it back), so an ask about anything else, a "?" or a button among them, is
        // raised as before. With a question set aside the ask goes through service.Ask as before: the same text puts the
        // old question back (the watch leaves a question that came back alone, AskedPullRequests.WaitsOnOthersMerge),
        // another text replaces it and the watch may take that one back. Answering notAsked there would leave the
        // set-aside question to come back at the end of the turn.
        Maybe<ControlReply> NotAsked(string text, bool deploy) =>
            AnswerOptions.Split(text) is { IsSuccess: true } split && Own() is { IsSuccess: true } own
            && own.Value is { IsOpen: true, Status: TaskStatus.InProgress, QuestionSetAside.HasNoValue: true }
            && DialogQuestion.WithoutLead(split.Value.Question) is var question
            && AskedPullRequests.WaitsOnOthersMerge(question,
                split.Value.Options.Count > 0 || deploy ? split.Value.Options.Count : AnswerOptions.Lettered(question).Count,
                deploy, own.Value.PullRequests, service.StateOf, service.CanMerge)
                ? Maybe.From(NotAskedReply(own.Value, question))
                : Maybe<ControlReply>.None;
        // NO HAND-OVER WHERE THE MERGE IS ENOUGH (report #128, task c10f6305): a `--deploy` ask on a task whose whole change
        // lives in merge-is-enough repositories (MergeIsEnough.EndsAtMerge) is refused, storing nothing. Such a repository
        // has no deploy for the user to make (gepha-geo/stock ships itself every night), yet a stock session, steered by
        // the stalled ask's deploy bullet, put "Redeploy" on the board. The refusal says what to do instead.
        Maybe<ControlReply> NoHandOver(bool deploy) =>
            deploy && Own() is { IsSuccess: true } own && service.EndsAtMerge(own.Value, folder ?? "")
                ? Maybe.From(ControlReply.Fail(MergeIsEnough.NoHandOverText(service.MergeIsEnoughOf(own.Value, folder ?? ""))))
                : Maybe<ControlReply>.None;
        // NO MERGE ASK BEFORE ITS TESTS ARE GREEN (Deskbar-reports #194, RepoWatch.TestsHold.cs), in the repositories that
        // require a check: refused, storing nothing, when the watch knows the check is not green. A choice with buttons and
        // a deploy hand-over ask for something else and go through, as AskedPullRequests.AsksMerge has it.
        Maybe<ControlReply> NotGreenYet(string text, bool deploy) =>
            !deploy && AnswerOptions.Split(text) is { IsSuccess: true } split && split.Value.Options.Count == 0
            && DialogQuestion.WithoutLead(split.Value.Question) is var question && AnswerOptions.Lettered(question).Count == 0
                ? HeldMerge(question)
                : Maybe<ControlReply>.None;
        // The refusal, told with what is true of this task: the watch wakes only the tasks that record the pull request, and
        // a question set aside comes back on its own unless the session settles it (review findings).
        Maybe<ControlReply> HeldMerge(string question) =>
            RepoWatch.AskHeldByTests(question, service.Watch, service.Now, Own().Match(t => t.PullRequests, _ => []))
                .Map(why => ControlReply.Fail(why + (Own().Match(t => t.QuestionSetAside.HasValue, _ => false)
                    ? " Your earlier question is still set aside and would come back to the user: run task answered to settle it."
                    : "")));
        ControlReply Ask(string text, bool deploy) =>
            NoHandOver(deploy) is { HasValue: true } refused ? refused.Value
            : NotGreenYet(text, deploy) is { HasValue: true } notGreen ? notGreen.Value
            : NotAsked(text, deploy) is { HasValue: true } notAsked ? notAsked.Value : AnswerOptions.Split(text)
            // A dialog's lead copied into the ask is dropped (task 28fd8550, DialogQuestion.WithoutLead).
            .Map(asked => (Question: DialogQuestion.WithoutLead(asked.Question), asked.Options))
            .Bind(asked => Own().Bind(t => service.Ask(t.Id, asked.Question, session,
                    asked.Options.Count > 0 || deploy ? asked.Options : AnswerOptions.Lettered(asked.Question), deploy)
                .Map(() => (t.Id, Gave: asked.Options.Count > 0))))
            .Tap(_ => Attention(folder))
            .Match(asked => AskedReply(service.Board, service.Board.Tasks.First(x => x.Id == asked.Id), asked.Gave), ControlReply.Fail);
        // `task ask --again` (Deskbar task bcbd8533): the question Deskbar set aside (RepliedTasks) goes back word for word.
        // WHY: any prompt typed in the session's terminal counts as the user's reply, because the hook cannot tell a reply
        // from other words. On 2026-12-03 the user typed "initialize serena" into a session whose task waited on a choice,
        // the question was set aside, and the Stop nudge then told the session to write it afresh, so the user got the
        // same question back reworded while still reading it. The session can tell whether the words were about its
        // question; when they were not, this puts the question back as it stood, through the same road as asking the
        // identical text again (TaskBoard.Ask's Restored: its place in the block, WaitingSince, no new bubble while its
        // own bubble is still unsettled), with the deploy mark it had. Its answer buttons do not come back: the set-aside
        // took them (TaskBoard.OptionsKept, TaskItem.QuestionOptions), as it does for every restored question.
        // A question already back in Waiting on you (RestoreQuestion beat this call) is what the session asked for, so it
        // succeeds and changes nothing. Nothing set aside and nothing waiting: refused, so a session that misread its state
        // hears so instead of asking an empty question.
        ControlReply AskAgain() => Own().Bind(t =>
            t is { Status: TaskStatus.WaitingOnYou, Question.HasValue: true } ? Result.Success(t.Id)
            // A set-aside merge ask is held like a new one: the change the user asked for may have started the tests again.
            : t is { Status: TaskStatus.InProgress, QuestionSetAside.HasValue: true } && !t.QuestionIsDeploy
                && HeldMerge(t.QuestionSetAside.Value) is { HasValue: true } held
                ? Result.Failure<Guid>(held.Value.Output)
            : t is { Status: TaskStatus.InProgress, QuestionSetAside.HasValue: true }
                ? service.Ask(t.Id, t.QuestionSetAside.Value, session, deploy: t.QuestionIsDeploy).Tap(() => Attention(folder)).Map(() => t.Id)
            : Result.Failure<Guid>(NothingSetAside))
            // No options hint: nothing new was asked, so there is nothing to offer answers for.
            .Match(id => AskedReply(service.Board, service.Board.Tasks.First(x => x.Id == id), gaveOptions: true), ControlReply.Fail);

        // A SESSION ANOTHER SESSION STARTED (Deskbar task 2cac9192) is its starter's helper, so it takes no task of its own.
        // Its SessionStart came before the starter's PostToolUse named it (measured), so it was briefed as a session with no
        // task and may well run `task new` or `task join`; either would move it off the helper (TaskBoard.Create's
        // WithoutSessionElsewhere) and bring back the keep-warm, the stalled ask and the hand-back. Made a helper here if it
        // is not one yet, then refused.
        if (args is ["new", _] or ["join", _]
            && (service.TakeStarted(session, folder ?? "").HasValue || service.Board.TaskOf(session).Map(t => t.IsHelper).GetValueOrDefault(false)))
            return ControlReply.Fail(HelperTakesNoTask);

        return args switch
        {
            // The join reply carries the task's family (subtasks spec): a session started on a subtask reads it here,
            // since its SessionStart briefing ran before it had a task.
            // A task another live session already holds is not joined (Deskbar task dc117467, TaskService.JoinOrHandOver):
            // the session's words go to the holder, and the reply tells it to stand down instead of the task's JSON.
            ["join", var id] => JoinReply(service, id, session, folder),
            ["family"] => Own().Match(t => Said(AroundOf(service, t).GetValueOrDefault(NoFamily)), ControlReply.Fail),
            // TASK LINKS (docs/superpowers/specs/2026-11-25-task-links-design.md). Petre, 2026-11-25: a session that finds
            // its task is work already done or under way elsewhere closes it as a duplicate itself (he reopens it when it
            // is wrong). It is the one way a session closes a task, and narrow: only its own, only as a duplicate of a
            // task that exists. Past Claude-still-working (stoppingClaude), since the session asking is the one working.
            // The reply is the task read back, now closed; the target is looked up first, so a bad id changes nothing.
            // Not when the user pinned the task (Deskbar task 5fb35a17, TaskBoard.PinnedCloseRefusal): a pin is theirs to
            // close, so the session asks instead (a `task relate` still links the two).
            ["duplicate-of", var of] => Changed(Own()
                .Ensure(t => !(t.IsOpen && t.PinnedOnTop), TaskBoard.PinnedCloseRefusal)
                .Bind(t => service.Board.Find(of)
                .Bind(o => service.MarkDuplicate(t.Id, o.Id, stoppingClaude: true)).Map(() => t))),
            ["relate", var other] => Changed(Own().Bind(t => service.Board.Find(other)
                // The session made the link, so only the other task's session is told (TaskService.Relate).
                .Bind(o => service.Relate(t.Id, o.Id, actor: Maybe.From(t.Id))).Map(() => t))),
            ["unrelate", var other] => Changed(Own().Bind(t => service.Board.Find(other)
                .Bind(o => service.Unrelate(t.Id, o.Id)).Map(() => t))),
            // FIXED BY (Deskbar task 29187cc1). From the fixing side, the session whose work fixed another task says so
            // (`task fixes <id>`); from the fixed side, a session finds its task already fixed by another (`task fixed-by
            // <id>`). Both make the same link (TaskService.MarkFixedBy) with a line in both chats; once the fixer is
            // reported deployed the fixed task closes. The other task is looked up first, so a bad id changes nothing.
            ["fixes", var other] => Changed(Own().Bind(t => service.Board.Find(other)
                .Bind(o => service.MarkFixedBy(o.Id, t.Id)).Map(() => t))),
            ["fixed-by", var other] => Changed(Own().Bind(t => service.Board.Find(other)
                .Bind(o => service.MarkFixedBy(t.Id, o.Id)).Map(() => t))),
            // A RED RUN THAT CARRIED SEVERAL MERGES (Deskbar-reports #135, RepoWatch.TakeRedMain): the session whose merge
            // changed the failing test takes main's fix from the task Deskbar named, which is told to leave it. Own task
            // only; --repo picks the repository when main is red in more than one of the task's.
            ["red-main", "take"] => Own().Bind(t => service.TakeRedMain(t.Id, Maybe<string>.None)).Match(Said, ControlReply.Fail),
            ["red-main", "take", "--repo", var repository] => Own().Bind(t => service.TakeRedMain(t.Id, repository)).Match(Said, ControlReply.Fail),
            // A RED RUN WITH MORE THAN ONE CAUSE (Deskbar-reports #139): the session whose merge broke a PART of what fails
            // fixes that part alongside the owner, which keeps the rest; neither is told to drop its fix.
            ["red-main", "share"] => Own().Bind(t => service.TakeRedMain(t.Id, Maybe<string>.None, share: true)).Match(Said, ControlReply.Fail),
            ["red-main", "share", "--repo", var repository] => Own().Bind(t => service.TakeRedMain(t.Id, repository, share: true)).Match(Said, ControlReply.Fail),
            // From the owner of the fix, share asks the tasks whose merges are on main to fix what they broke (Deskbar-reports
            // #171); --pr asks only the tasks of the pull requests it names.
            ["red-main", "share", "--pr", var pulls] => HandBack(Maybe<string>.None, pulls),
            ["red-main", "share", "--repo", var repository, "--pr", var pulls] => HandBack(repository, pulls),
            ["red-main", "share", "--pr", var pulls, "--repo", var repository] => HandBack(repository, pulls),
            // A session splits its work: a subtask of its own task, or a sibling when its task is already a subtask, and
            // a Claude session starts on it at once unless --no-start says not to (SessionSubtask, task fa056b2f).
            ["subtask", .. var rest] => SessionSubtask(service, session, folder, rest),
            // A BATCH (TaskItem.Batch, Deskbar task efab8102): the session makes its own task one, so the subtasks it gathers
            // under it (`task parent <id> <its task>`) or adds (`task subtask`) hand their sessions over to it and get none
            // of their own; --off makes it a plain parent again. Own task only, as `repeat`; `task batch <id>` is the by-id twin.
            ["batch"] => Changed(Own().Bind(t => BatchOn(service, t).Map(() => t))),
            ["batch", "--off"] => Changed(Own().Bind(t => service.SetBatch(t.Id, on: false).Map(() => t))),
            // A session makes its own task recurring (recurring tasks spec, task 0b78269e): `task repeat <schedule>|off
            // [--model <m>] [--folder <p>]`. Own task only, there is no id to point at another. The folder defaults to the
            // REPO of the folder the session was started in (CallerFolder, as `subtask` reads it), else it is refused.
            ["repeat", .. var rest] => TaskRepeatReply(service, Own(), rest,
                t => CallerFolder(service, session, folder) is { } here ? Result.Success(here) : Result.Failure<string>("No folder is known for this session; pass --folder <path>"),
                taskSessions?.FolderExists ?? (_ => true)),
            // B4 of the limit-resume fix (2026-11-28): seven tasks that day were titled with Deskbar's own resume message, made
            // by copies of resumed sessions that had no task, and other copies made a second task for their original's work.
            // So a title that is one of Deskbar's prompts is refused, pointing at the task it names, and so is a new task
            // for a session already live on an open one: more work there is a follow-up note or a subtask, not a new task.
            ["new", var title] when SessionBriefing.IsDeskbarPrompt(title) => ControlReply.Fail(
                "That title is one of Deskbar's own messages, not the name of your work. Do not create a task for it: "
                + SessionBriefing.TaskNamedIn(title).Map(id => $"join the task it names with task join {id} --session {session}.")
                    .GetValueOrDefault($"join the task you continue with task join <id> --session {session}, an id from task list.")),
            // THE PLACEHOLDER DESKBAR MADE BECOMES THE TASK (Deskbar-reports #42). The hooks told a taskless session to create
            // its task, and by the time it knew its work the keeper had adopted it (SessionKeeper, TaskItem.Adopted) as a task
            // named after the workspace with an empty description; `task new` was then refused as a second task, and the
            // session had to find `task rename` and `task describe` on its own. An adopted task nobody has touched since
            // (every edit clears Adopted) is no task of the session's choosing, so `task new` names it instead: the same split
            // and the same title limit as a new task, the title by rename, the brief by describe, which clears the mark.
            ["new", var title] when service.Board.TaskOf(session) is { HasValue: true, Value.Adopted: true } adopted
                && adopted.Value.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou => Changed(TaskText.ForSession(title)
                    .Bind(text => service.Rename(adopted.Value.Id, text.Title)
                        .Bind(() => text.Description.Length > 0 ? service.Describe(adopted.Value.Id, text.Description) : Result.Success()))
                    .Map(() => adopted.Value)),
            // Only while that task is still under way (Backlog, In progress, Waiting on you): a session whose task is Done
            // may go on to new work, and its new task is how it says so.
            ["new", _] when service.Board.TaskOf(session) is { HasValue: true } current
                && current.Value.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou => ControlReply.Fail(
                $"Session {session} already works on task {current.Value.Id.ToString()[..8]} \"{current.Value.Title}\". "
                + $"Do not create a second task: for a follow-up run task later - --session {session}, and to split off part of the work run task subtask - --session {session} (each with a short title on stdin, the brief below a blank line)."),
            // The text's first line is the title and the lines below it the description (TaskText, Deskbar task b329f56a),
            // and a title over TaskText.SessionTitleLimit is refused before anything is made. `later` and `subtask` too.
            // Answered with the keep-warm seal too (Created, Deskbar-reports #63): this session was on no task at its start.
            ["new", var title] => TaskText.ForSession(title)
                .Bind(text => service.Create(text.Title, Here(), service.NewSession(session, folder ?? ""), text.Description))
                .Map(t => service.Board.Tasks.First(x => x.Id == t.Id))
                .Match(t => Success(Created(t)), ControlReply.Fail),
            ["status-line", var text] => Progressed(Own().Bind(t => service.SetSessionLine(t.Id, text).Map(() => t))),
            // THE SORT-OUT SESSION HANDS ITS TASK OFF (sort-out session design, step 7; SessionHandOff in
            // RemoteControl.Tasks.cs): files the task in the workspace, detaches this session and starts the repo session in
            // the folder. Refused, changing nothing, for any session but the live sort-out session of a task being sorted out.
            // The flag may come either side of the workspace.
            ["hand-off", var workspace, "--folder", var path] => WithSessions(c => SessionHandOff(service, c, session, workspace, path)),
            ["hand-off", "--folder", var path, var workspace] => WithSessions(c => SessionHandOff(service, c, session, workspace, path)),
            ["hand-off", ..] => ControlReply.Fail($"task hand-off <workspace> --folder <path> --session {session}"),
            // `task brief <text>|-` (spec docs/superpowers/specs/2026-12-10-task-issue-design.md): the session rewrites its
            // task's "Context and decisions", a short current summary that replaces the last one. Own task only. Free text,
            // so it goes on stdin (ControlArguments.TextVerbs). Empty and over-long text are refused by the board.
            ["brief", var text] => Changed(Own().Bind(t => service.SetBrief(t.Id, text).Map(() => t))),
            // The text may end in a `--options` line and the options, one per line (AnswerOptions): split here, checked before
            // the task is looked up, so a bad list refuses the whole ask and stores nothing.
            // The reply is the task as every form answers, plus `endTurn` always and a `hint` field when the ask gave no
            // options (AskedReply).
            // `--deploy` (task a87891ca): the ask is a deploy hand-over, merged and built with only the user's deploy left,
            // drawn as the merged ring rather than a question (TaskItem.QuestionIsDeploy). Either order of `-` and the flag.
            // `task ask --deploy` with no text (the `-` forgotten) would otherwise store "--deploy" as a plain question.
            // `--again` (see AskAgain) takes no text; with text it would be a new question, which plain `task ask` is for.
            ["ask", "--again"] => AskAgain(),
            ["ask", "--again", _] or ["ask", _, "--again"] => ControlReply.Fail(AgainTakesNoText),
            ["ask", "--deploy"] => ControlReply.Fail("task ask --deploy needs the text, or - to read it from stdin"),
            ["ask", var text, "--deploy"] => Ask(text, deploy: true),
            ["ask", "--deploy", var flagFirst] => Ask(flagFirst, deploy: true),
            ["ask", var text] => Ask(text, deploy: false),
            ["done"] => Progressed(Own().Bind(t => service.MarkDone(t.Id).Map(() => t))),
            // Deskbar-reports #137: the session's own side is finished and a colleague has the next move on a thread with
            // someone at its other end. The text (what they have to do) becomes the status line; TaskBoard.WaitOnOthers
            // refuses a task with no such open thread, or with a question still open.
            ["waiting", var text] => Changed(Own().Bind(t => service.WaitOnOthers(t.Id, text).Map(() => t))),
            // Ruling 49: the session says its question is settled (the user's reply answered it, or the session settled it
            // itself). Waiting on you goes back to In progress, the question goes and the workspace's blink and glow stop.
            // A task that is not waiting is left alone and the command still succeeds: a session may run it needlessly.
            ["answered"] => Changed(Own().Tap(t => Resolve(service, t, session))),
            ["comment", var markdown] => Changed(Own().Bind(t => service.Comment(t.Id, session, markdown).Map(() => t))),
            // Ruling 62: the session settles one of its OWN comments by id (answered settles the ones since its ask); the board
            // refuses another session's or Petre's.
            ["comment-settle", var comment] => Changed(service.Board.FindComment(comment)
                .Bind(c => service.SettleComment(c.Id, true, session).Map(() => service.Board.Tasks.First(t => t.Comments.Any(x => x.Id == c.Id))))),
            // The follow-up is linked as related to the session's own task, when it has one (task fa1e6a74), so the note
            // says where it came from and the task lists what it left behind.
            // Its reply says Deskbar starts it, and what to do with one the session then does itself (LaterReply).
            // --on <where> pins where its sessions start (FiledPin, Deskbar-reports #101), before pickup can start one.
            // NO WORKSPACE AND NO TASK IS REFUSED (Deskbar task 017f912b). On 2026-12-19 a background subagent filed 25 report
            // tasks with `task later --session <id>` from a Python script: it mistyped one digit of its caller's session id,
            // and the script ran in %TEMP%. So no VS Code window, no own task and no repo answered SessionWorkspace, and every
            // task landed on no workspace without a word, out of sight of the workspace it belonged to. A session that has an
            // open task still files on that task's workspace, none included (a follow-up of a free task is free too); only a
            // session Deskbar knows no open task of, with nothing else to go on, is refused, the way `task add` refuses, and
            // the reply names both things to check.
            ["later", .. var words] when words.Length > 0 => FiledPin(words)
                .Ensure(p => p.Others.Length == 1, "task later takes one title, and --on <where> at most")
                .Bind(p => TaskText.ForSession(p.Others[0])
                    .Ensure(_ => Here().HasValue || service.Board.TaskOf(session).HasValue, NoWorkspaceForLater(session, folder))
                    .Bind(text => service.AddNoteFrom(session, text.Title, Here(), description: text.Description))
                    .Bind(t => FiledPinned(service, t, p.On)))
                .Match(t => LaterReply(service.Board.Tasks.First(x => x.Id == t.Id)), ControlReply.Fail),
            // `task add` with --session: the script form with its flags, linked the same way as `later` (TaskAdd).
            ["add", .. var more] => TaskAdd(service, more, from, session),
            // A pull request by its URL (task e7aa49b1). Anything that is not one GitHub pull request link is refused
            // before the task is touched.
            ["pr", var url] => AskedPullRequests.In(url) is [var link]
                ? Changed(Own().Bind(t => AddPullRequest(service, t.Id, link).Map(() => t)))
                : ControlReply.Fail($"'{url}' is not a GitHub pull request link (https://github.com/<owner>/<repo>/pull/<n>)"),
            // A deploy pull request (task 1565789d, TaskItem.DeployPullRequests), checked the same way.
            ["pr", var url, "--deploy"] => AskedPullRequests.In(url) is [var link]
                ? Changed(Own().Bind(t => service.AddDeployPullRequest(t.Id, link).Map(() => t)))
                : ControlReply.Fail($"'{url}' is not a GitHub pull request link (https://github.com/<owner>/<repo>/pull/<n>)"),
            // A pull request taken off the session's own task (Deskbar-reports #59): one recorded by mistake, such as a
            // colleague's noted only as a reference, which the watch then kept asking about.
            ["pr", var url, "--remove"] => AskedPullRequests.In(url) is [var link]
                ? Changed(Own().Bind(t => service.RemovePullRequest(t.Id, link).Map(() => t)))
                : ControlReply.Fail($"'{url}' is not a GitHub pull request link (https://github.com/<owner>/<repo>/pull/<n>)"),
            // An issue the session PICKED UP (task 4c1efc97): one another side filed, which its task now works on. Deskbar
            // watches it from here on and wakes the session when the other side comments (IssueWatchPoll); the comments
            // already on it count as read. One the session filed itself with `gh issue create` is recorded by the hook.
            // A PULL REQUEST link (PR comment watch, spec "Rules") goes on as ASKED: a thread the session joined some other
            // way than its own `gh pr comment` (which the hook records), so the reply wakes it (ThreadSide).
            ["issue", var url] => TaskIssues.Thread(url) is [var thread]
                ? Changed(Own().Bind(t => AddThread(service, t, thread).Map(() => t)))
                : ControlReply.Fail(NotAThread(url)),
            // An issue the session FILED that the hook did not record (task cee0092e): filed before its Deskbar recorded
            // `gh issue create`, by another command, or in an earlier session. It goes on as the filing side, from comment
            // 0, so the other side's comments already on it are delivered as news, the way the hook's record would have.
            ["issue", var url, "--filed"] => TaskIssues.In(url) is [var issue]
                ? Changed(Own().Bind(t => service.AddIssue(t.Id, issue, IssueSide.Filed).Map(() => t)))
                : ControlReply.Fail($"'{url}' is not a GitHub issue link (https://github.com/<owner>/<repo>/issues/<n>)"),
            // A DEPLOY SEEN RUNNING (task 8470d176, phase 2; RunningChanges' header). The session checked the deployed
            // app's logs, health page or deploy output for the version carrying its merge, and the note is what it saw
            // ("2026.11.25.39-3749d21 in the portal logs"), usually on stdin. Every recorded pull request of its own task
            // not reported yet is recorded; a blank note, or a task with no recorded pull request, is refused.
            // CANNOT TELL WHETHER IT DEPLOYED (task 485ba96b, TaskItem.DeployUnknown). The session has no access to where
            // its change runs (no logs, health page or deploy output it can reach), and the reason says what it lacks, so
            // the task shows "Can't check the deploy" with it instead of a question. `--unknown` alone, the `-` forgotten,
            // is refused rather than stored as a deploy note "--unknown".
            ["deployed", "--unknown"] => ControlReply.Fail("task deployed --unknown needs the reason, or - to read it from stdin"),
            ["deployed", var reason, "--unknown"] => Changed(Own().Bind(t => service.MarkDeployUnknown(t.Id, reason).Map(() => t))),
            ["deployed", "--unknown", var reason] => Changed(Own().Bind(t => service.MarkDeployUnknown(t.Id, reason).Map(() => t))),
            ["deployed", var note] => Changed(Own().Bind(t => service.MarkDeployed(t.Id, note).Map(() => t))),
            // A DEPLOY RECIPE (Deskbar task 30a1e404, spec docs/superpowers/specs/2026-11-29-deploy-recipes-design.md): the
            // session names the pages its app reports its commit on and stops; Deskbar checks the deploy every 5 minutes
            // with no session (DeployRecipeWatch). The client has already read each page and refused one with no commit
            // (DeployPages.Precheck); here only the words, the URLs' syntax and the repository rules are checked
            // (DeployRecipes.Make). The reply is the task, which carries the recipe.
            [ControlArguments.DeployCheckVerb, .. var rest] => DeployRecipes.Words(rest)
                .Match(words => Changed(Own().Bind(t => service.SetDeployRecipe(t.Id, words.Urls, words.Repository, words.Commits).Map(() => t))), ControlReply.Fail),
            _ =>ControlReply.Fail($"Wrong arguments for a session's task form.\n{TaskUsage()}"),
        };
    }

    // A SESSION'S SUBTASK STARTS ITS OWN SESSION (task fa056b2f, Petre: "when agents are creating tasks for claude, start
    // them immediately unless asked not to explicitly"). `task subtask` is the one form that makes a task FOR Claude
    // (TaskBoard.AddSubtask assigns it to Claude, as `later` and `add --session` now do too, task 72358c2f, but neither
    // starts a session). It used to sit in the
    // Backlog until a session on the workspace was offered it, or the user clicked "Start Claude on this", so a split
    // piece of work waited on someone noticing it. Now the subtask is made, and then a background session starts on it
    // through the same path as `task start` and the menu's "Start Claude on this" (TaskSessionCommands.Start: the
    // `claude --bg` whose first message joins the task, so the new session reads its family and this session's work).
    //
    //   --no-start      the old behaviour: the subtask waits in the Backlog. The explicit "not now" the task asks for.
    //   --model <name>  the new session's model (ClaudeStart.Model), so a session can hand a mechanical piece to a cheaper
    //                   one; without it the start uses `claude-model`, as every start does. Refused with --no-start,
    //                   since nothing would use it.
    //
    // The folder is the REPO of the folder the calling session was started in (ClaudeStart.RepoOf), as its own task
    // records it (the SessionStart hook's folder), else of the shell folder the command came from: the piece is split
    // off the work in that repo. The recorded folder comes first because the shell's is wherever the session last
    // `cd`'d to (a subfolder, another repo). A worktree folder is left out because worktrees are deleted after their
    // merge (ClaudeStart.Folders says the same). With neither, the likeliest of the subtask's own candidates
    // (ClaudeStart.Folders leads with the parent's repo).
    //
    // QUIET (TaskSessionCommands.StartQuietly): nobody clicked for this start, so the app opens no window on the new
    // session and shows no message; it runs in the background and shows in the tasks panel's Claude block, where Open
    // Claude attaches to it.
    //
    // Parsing, the model's name and the subtask itself come first: a refusal there changes nothing. A start that cannot
    // happen (Claude sessions off, no folder, no session commands in this copy) does NOT undo the subtask, which is still
    // real work split off; the reply says it was not started and why, so the session can tell the user or run
    // `task start` itself. A failure after the start is under way (an untrusted folder) lands in the subtask's thread.
    //
    // The reply is the subtask as every task form answers it (Describe), plus `started` (true or false) and, when false
    // for a reason other than --no-start, `notStarted` with that reason.
    ControlReply SessionSubtask(TaskService service, string session, string? folder, string[] words) =>
        SubtaskWords.Parse(words)
            .Ensure(w => w.Start || w.Model is null, "--model names the started session's model; with --no-start no session starts")
            // The title and the brief below it (TaskText, Deskbar task b329f56a), a long title refused like the model's name.
            .Bind(w => TaskText.ForSession(w.Title!).Bind(text =>
                (w.Model is { } given ? ClaudeStart.Model(given).Map(Maybe.From) : Result.Success(Maybe<string>.None))
                .Bind(model => service.AddSubtask(session, text.Title, text.Description)
                    // --on (FiledPin, Deskbar-reports #101) is stored before the start below, so it already goes there.
                    .Bind(made => FiledPinned(service, made, w.On))
                    // --no-start is for a piece the user asked to wait (the briefing's rule; a step only the user can do
                    // starts too since Deskbar task edb076c3, and its session asks him), so pickup leaves it for a start by hand too (TaskItem.StartsByHand, Deskbar task 54139aa1).
                    .Check(made => w.Start ? Result.Success() : service.LeaveForStartByHand(made.Id))
                    // Under a batch (TaskItem.Batch, Deskbar task efab8102) nothing starts: the session that made it builds it.
                    .Map(made => (Task: made, Started: !w.Start ? Maybe<Result>.None
                        : service.Board.BatchOf(made.Id).HasValue ? Maybe.From(Result.Failure(BatchBuildsIt))
                        : StartSubtask(service, made, session, folder, model))))))
            .Match(made => SubtaskReply(service.Board.Tasks.First(t => t.Id == made.Task.Id), made.Started), ControlReply.Fail);

    // `task subtask`'s notStarted under a batch: why no session started, and how to change that.
    public const string BatchBuildsIt =
        "Your task is a batch, so no session starts on its subtasks: build it in your own work. task batch --off --session <id> makes them plain subtasks again.";

    // The start itself (see above): None when --no-start asked for none, else whether it got under way.
    Maybe<Result> StartSubtask(TaskService service, TaskItem subtask, string session, string? folder, Maybe<string> model) =>
        taskSessions is not { } commands
            ? Result.Failure("Claude sessions are not available in this copy of Deskbar")
            : (CallerFolder(service, session, folder) is { } here ? ClaudeStart.RepoOf(here) : commands.Folders(subtask).FirstOrDefault()) is { } where
                ? (commands.StartQuietly ?? commands.Start)(service.Board.Tasks.First(t => t.Id == subtask.Id), where, model)
                : Result.Failure($"No folder is known for it; run task start {subtask.Id} --folder <path>");

    // The folder the calling session was started in, as its own task records it, else the shell folder (see above).
    static string? CallerFolder(TaskService service, string session, string? shell) =>
        service.Board.TaskOf(session)
            .Bind(own => own.Sessions.TryFirst(s => s.Id == session && s.Folder != ""))
            .Map(s => (string?)s.Folder)
            .GetValueOrDefault(shell);

    // Describe's JSON with `started` and, for a start that was wanted and refused, `notStarted` (see above).
    ControlReply SubtaskReply(TaskItem subtask, Maybe<Result> started)
    {
        var reply = System.Text.Json.JsonSerializer.SerializeToNode(Describe(subtask), Json)!.AsObject();
        reply["started"] = started.Map(r => r.IsSuccess).GetValueOrDefault(false);
        started.Where(r => r.IsFailure).Tap(r => reply["notStarted"] = r.Error);
        return Success(reply);
    }

    // The words of `task subtask` after the verb (--session is already off): the title and, in any order, --no-start and
    // --model <name>. The first other word is the title, even one starting with "--" (free text from stdin is taken as
    // it is); a second one, or a missing title, is refused with the form's usage line.
    // --on <where> is read as `task start --on` reads it (StartOnPin): "auto" is no pin.
    sealed record SubtaskWords(string? Title, bool Start, string? Model)
    {
        public Maybe<string> On { get; init; }

        public static Result<SubtaskWords> Parse(string[] words) => Parse(words, new SubtaskWords(null, true, null));

        static Result<SubtaskWords> Parse(string[] words, SubtaskWords so) => words switch
        {
            [] => so.Title is null ? Result.Failure<SubtaskWords>($"A subtask needs a title.\n{Usage}") : Result.Success(so),
            ["--no-start", .. var rest] => Parse(rest, so with { Start = false }),
            ["--model", var model, .. var rest] => Parse(rest, so with { Model = model }),
            [var flag, var where, .. var rest] when flag.Equals("--on", StringComparison.OrdinalIgnoreCase) => SessionHosting.Parse(where)
                .Bind(word => Parse(rest, so with { On = word == SessionHosting.Auto ? Maybe<string>.None : Maybe.From(word) })),
            [var title, .. var rest] when so.Title is null =>
                Parse(rest, so with { Title = title }),
            [var other, ..] => Result.Failure<SubtaskWords>($"task subtask does not take '{other}'.\n{Usage}"),
        };

        const string Usage = "task subtask <title>|- [--no-start] [--model <model>] [--on <where>] --session <session>";
    }

    // The workspace a session's `task new` and `task later` go on (task f905b1a7: "tasks added to the deskbar by claude
    // sessions should be given proper workspaces, not none"). The first of these that answers wins:
    //   1. the workspace of the VS Code window that shows the session's folder (CallerOf), as before;
    //   2. the workspace of the session's own open task: a follow-up note belongs with the work it follows up;
    //   3. the workspace of the latest task worked on in the session's repo (RepoWorkspace.Latest).
    // Only when none answers does the task go on no workspace. The window used to be the only source, and since sessions
    // run in the Windows Terminal windows Deskbar opens there is often no VS Code window at all, so every task a
    // session made was on none.
    // A VS Code window broken out into a throwaway answers with the workspace the throwaway came from (TaskHomeOf, task
    // 81f2c1ae): the throwaway goes with the window, and a task filed there would be freed with it.
    Maybe<Guid> SessionWorkspace(TaskService service, string? folder, Maybe<string> session) =>
        CallerOf(folder).Workspace is { } w
            ? manager.TaskHomeOf(w.Id)
            : session.Bind(service.Board.TaskOf).Bind(t => t.WorkspaceId).Where(WorkspaceExists)
                .Or(() => folder is null ? Maybe<Guid>.None : RepoWorkspace.Latest(service.Board, folder, WorkspaceExists));

    bool WorkspaceExists(Guid id) => manager.State.Workspaces.Any(w => w.Id == id);

    // The refusal of `task later` when nothing says where the task belongs (see the `later` form). It names both causes
    // seen in Deskbar task 017f912b, a session id that is not the caller's own and a folder outside any repository, so
    // the filing session can fix whichever it got wrong and run it again.
    static string NoWorkspaceForLater(string session, string? folder) =>
        $"Not filed: nothing says which workspace it belongs on. Session {session} has no open task in Deskbar (check that "
        + "--session is your own session's id, character for character), and "
        + (folder is null ? "the command did not say which folder it ran in"
            : $"no VS Code window or earlier task in the repository of {folder} says which workspace it goes on")
        + ". Run it again with your own session id from your repository's folder, or name the workspace: "
        + $"task add - --workspace <name> --session {session}.";

    // `task answered`: only a WAITING task is touched (Answered would also resume a Done one, which is not a question).
    void Resolve(TaskService service, TaskItem task, string session)
    {
        // A question Deskbar SET ASIDE (task 8bd18246: In progress, QuestionSetAside) is settled by `task answered` too, as
        // TaskBoard.Answered allows. Leaving it out made the session's `task answered` a no-op on it, so the Stop hook
        // asked about the same question at the end of every turn after the reply (SetAside, SessionBriefing.SetAsideNudge).
        if (task.Status != TaskStatus.WaitingOnYou && !(task.Status == TaskStatus.InProgress && task.QuestionSetAside.HasValue)) return;
        service.Answered(session);
        task.WorkspaceId.Tap(w => manager.ClearAttention(w));
    }

    // `--session <id>` may stand anywhere among a `task` command's words (the client's --from is already off the end).
    static (string[] Args, string? Session) SplitSession(string[] args) =>
        Array.IndexOf(args, "--session") is var at && at >= 0 && at + 1 < args.Length
            ? ([.. args[..at], .. args[(at + 2)..]], args[at + 1])
            : (args, null);

    // The setting that lets Claude Code sessions keep their tasks (AppState.ClaudeTasks), the remote twin of Manage's
    // checkbox "Claude Code sessions keep their tasks in the task list". The reply says whether it is in effect, since
    // it is off while "Teach Claude Code about Deskbar" (claude-skill) is.
    ControlReply ClaudeTasks(string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetClaudeTasks(true), DescribeClaudeTasks),
            "off" or "false" or "no" => Reply(manager.SetClaudeTasks(false), DescribeClaudeTasks),
            _ => ControlReply.Fail(ControlUsage.LineFor("claude-tasks")),
        };

    object DescribeClaudeTasks() => new
    {
        claudeTasks = manager.State.ClaudeTasks ? "on" : "off",
        inEffect = manager.State.ClaudeTasksInEffect,
    };

    // Whether the sessions of open tasks are resumed when they stop running (AppState.ClaudeResume), the remote twin of
    // Manage's "Resume the sessions of open tasks after a restart or a crash". Like claude-tasks, the reply says whether it
    // is in effect, since it is off while sessions do not keep tasks at all.
    ControlReply ClaudeResume(string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetClaudeResume(true), DescribeClaudeResume),
            "off" or "false" or "no" => Reply(manager.SetClaudeResume(false), DescribeClaudeResume),
            _ => ControlReply.Fail(ControlUsage.LineFor("claude-resume")),
        };

    object DescribeClaudeResume() => new
    {
        claudeResume = manager.State.ClaudeResume ? "on" : "off",
        inEffect = manager.State.ClaudeResumeInEffect,
    };

    // Whether a session that writes a plan picks Subagent-driven or Native itself instead of asking (AppState.ClaudePlanChoice,
    // task 1d9b2ce5), the remote twin of Manage's box. Like claude-resume, the reply says whether it is in effect, since it
    // is off while sessions do not keep tasks.
    ControlReply ClaudePlanChoice(string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetClaudePlanChoice(true), DescribeClaudePlanChoice),
            "off" or "false" or "no" => Reply(manager.SetClaudePlanChoice(false), DescribeClaudePlanChoice),
            _ => ControlReply.Fail(ControlUsage.LineFor("claude-plan-choice")),
        };

    object DescribeClaudePlanChoice() => new
    {
        claudePlanChoice = manager.State.ClaudePlanChoice ? "on" : "off",
        inEffect = manager.State.ClaudePlanChoiceInEffect,
    };

    // Whether only the sessions Deskbar started get a task (AppState.ClaudeOwnSessionsOnly, task 00cf2ab1), the remote twin of
    // Manage's box. Like claude-tasks, the reply says whether it is in effect, since it is off while sessions do not keep tasks.
    ControlReply ClaudeOwnSessionsOnly(string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetClaudeOwnSessionsOnly(true), DescribeClaudeOwnSessionsOnly),
            "off" or "false" or "no" => Reply(manager.SetClaudeOwnSessionsOnly(false), DescribeClaudeOwnSessionsOnly),
            _ => ControlReply.Fail(ControlUsage.LineFor("claude-own-sessions-only")),
        };

    object DescribeClaudeOwnSessionsOnly() => new
    {
        claudeOwnSessionsOnly = manager.State.ClaudeOwnSessionsOnly ? "on" : "off",
        inEffect = manager.State.ClaudeOwnSessionsOnlyInEffect,
    };

    // Whether a long title the user typed may be asked to be shortened (AppState.ClaudeShortensTitles, Deskbar task
    // 07485e7f), the remote twin of Manage's box. `status` only reports. The reply says whether it is in effect, since it
    // is off while sessions do not keep tasks.
    ControlReply ClaudeShortensTitles(string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetClaudeShortensTitles(true), DescribeClaudeShortensTitles),
            "off" or "false" or "no" => Reply(manager.SetClaudeShortensTitles(false), DescribeClaudeShortensTitles),
            "status" => Reply(Result.Success(), DescribeClaudeShortensTitles),
            _ => ControlReply.Fail(ControlUsage.LineFor("claude-shorten-titles")),
        };

    object DescribeClaudeShortensTitles() => new
    {
        claudeShortensTitles = manager.State.ClaudeShortensTitles ? "on" : "off",
        inEffect = manager.State.ClaudeShortensTitlesInEffect,
    };

    // The model task sessions start on (AppState.ClaudeTaskModel; design
    // docs/superpowers/specs/2026-11-25-session-model-pick-design.md). With no name it only says what is set; the
    // setting has no box in Manage yet, so this is how it is read and changed.
    ControlReply ClaudeModel(Maybe<string> model) =>
        model.Match(name => Reply(manager.SetClaudeTaskModel(name), DescribeClaudeModel), () => Success(DescribeClaudeModel()));

    object DescribeClaudeModel() => new { claudeModel = manager.State.ClaudeTaskModelInEffect };

    // The cap on running task sessions (AppState.ClaudeMaxSessions; C1 of the limit-resume fix), the remote twin of
    // Manage's box. With no number it only says what is set; a word that is no whole number is refused with the usage line.
    ControlReply ClaudeMaxSessions(Maybe<string> max) =>
        max.Match(
            text => int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                ? Reply(manager.SetClaudeMaxSessions(n), DescribeClaudeMaxSessions)
                : ControlReply.Fail(ControlUsage.LineFor("claude-max-sessions")),
            () => Success(DescribeClaudeMaxSessions()));

    object DescribeClaudeMaxSessions() => new { claudeMaxSessions = manager.State.ClaudeMaxSessionsInEffect };

    // `keep-warm on|off|status` (task c7626c04): Manage's "Keep waiting sessions' caches warm" box (AppState.ClaudeKeepWarm),
    // or what ClaudeSessions keeps warm now (KeepWarmDesk.Status, as of its last scan): per session its task, its context,
    // when its next round is due, its rounds and their cost since it began waiting and why it waits; and what the rounds
    // wrote this five-hour window against the budget. Like claude-resume, the reply says whether the setting is in effect.
    ControlReply KeepWarmCommand(string word) =>
        word.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetClaudeKeepWarm(true), DescribeKeepWarm),
            "off" or "false" or "no" => Reply(manager.SetClaudeKeepWarm(false), DescribeKeepWarm),
            "status" => Success(DescribeKeepWarm()),
            _ => ControlReply.Fail(ControlUsage.LineFor("keep-warm")),
        };

    // `question-sound on|off|status` (Deskbar-reports #12): Manage's "Play a sound when a task asks you something" box
    // (AppState.QuestionSound). status, or no word, says what is set.
    ControlReply QuestionSoundCommand(string word) =>
        word.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetQuestionSound(true), DescribeQuestionSound),
            "off" or "false" or "no" => Reply(manager.SetQuestionSound(false), DescribeQuestionSound),
            "status" => Success(DescribeQuestionSound()),
            _ => ControlReply.Fail(ControlUsage.LineFor("question-sound")),
        };

    object DescribeQuestionSound() => new { questionSound = manager.State.QuestionSound ? "on" : "off" };

    // `intake list|add <owner/repo>|remove <owner/repo>` (PR comment watch part 2, AppState.TeamIntakeRepos): Manage's "Team
    // intake" box, the repositories whose labelled issues with no assignee the Claude inbox takes. No word lists, as list
    // does. Every change goes through WorkspaceManager, so the pipe and the box keep one normalised list (TeamIntake): an
    // add of a repository already there in another case is a success that changes nothing, a remove of one not there is a
    // failure that says so, and a word that is not owner/repo is refused by name.
    ControlReply IntakeCommand(string[] words) => words switch
    {
        [] or ["list"] => Success(DescribeIntake()),
        ["add", var repo] => Reply(manager.AddTeamIntakeRepo(repo), DescribeIntake),
        ["remove", var repo] => Reply(manager.RemoveTeamIntakeRepo(repo), DescribeIntake),
        _ => ControlReply.Fail(ControlUsage.LineFor("intake")),
    };

    object DescribeIntake() => new { teamIntake = manager.State.TeamIntakeRepos };

    // `duet-chat [<id or link> | off]` (AppState.DuetChatId, DuetChat): Manage's "Claude Duet chat" box. No word says what is
    // set. The project assistants send the user's questions to this address, so only the user sets it: a change from inside a
    // Claude session is refused, as `task remote-control` is (SessionRemoteControlRefusal); reading it is not.
    ControlReply DuetChatCommand(string[] words) => words switch
    {
        [] or ["status"] => Success(DescribeDuetChat()),
        [_] when caller is not null => ControlReply.Fail(SessionDuetChatRefusal),
        [var address] => Reply(manager.SetDuetChat(address), DescribeDuetChat),
        _ => ControlReply.Fail(ControlUsage.LineFor("duet-chat")),
    };

    /// <summary>What a Claude session is told when it tries to change the user's Claude Duet chat.</summary>
    public const string SessionDuetChatRefusal =
        "The Claude Duet chat's address is set by the user, not by a session: \"Claude Duet chat\" on Settings' Claude Code page, or this command in a terminal of their own.";

    object DescribeDuetChat() => new { duetChat = manager.State.DuetChatId ?? "off" };

    // `main-pc [status] | this` (Deskbar task 8875a256, MainPc in Core): status, or no word, says which PC this one last read
    // as the main one; `this` makes this PC the main one through the app (makeMainPc), answered once GitHub has the gist
    // (a Later reply, as the write takes a second or two), or refused on a PC that runs sessions for another one.
    ControlReply MainPcCommand(string[] words) => words switch
    {
        [] or ["status"] => Success(DescribeMainPc()),
        ["this"] when makeMainPc is null => ControlReply.Fail("This Deskbar cannot set the main PC."),
        ["this"] => Tasks.MainPc.CanBeMain(manager.State).Match(
            () => new ControlReply(ControlReply.Ok, "Making this PC the main one.") { Later = MainPcAnswered(makeMainPc()) },
            ControlReply.Fail),
        _ => ControlReply.Fail(ControlUsage.LineFor("main-pc")),
    };

    // Awaited without ConfigureAwait(false) on purpose: it starts on the UI thread (Execute runs there), so the state is read
    // there too.
    async Task<ControlReply> MainPcAnswered(Task<Result<string>> made) =>
        (await made).Match(_ => Success(DescribeMainPc()), ControlReply.Fail);

    // Reads the STORED id rather than WorkspaceManager.MachineId(), which makes and saves one on a profile without: `status`
    // is a read verb and writes nothing. A PC with no id yet is not the main one.
    object DescribeMainPc() => (manager.State.MachineId ?? Guid.Empty) switch
    {
        var me => new
        {
            mainPc = manager.State.MainPcName,
            mainPcId = manager.State.MainPcId,
            thisPc = manager.State.MainPcId == me,
            takesThreads = manager.State.ClaudeInboxInEffect(me),
            lastRead = manager.State.MainPcReadAt,
            line = Tasks.MainPc.Describe(manager.State, me),
        },
    };

    // `task-issues [list] | on|off|clear <owner|owner/repo>` (task-issue design, AppState.TaskIssueSwitches): which owners and
    // repositories get a GitHub issue per task. A top-level verb like `intake`. list, or no word, shows both maps; a key that
    // is neither "owner" nor "owner/repo" is refused by name, and clear takes a switch away so the default applies again.
    ControlReply TaskIssuesCommand(string[] words) => words switch
    {
        [] or ["list"] => Success(DescribeTaskIssues()),
        ["on", var key] => Reply(manager.SetTaskIssueSwitch(key, true), DescribeTaskIssues),
        ["off", var key] => Reply(manager.SetTaskIssueSwitch(key, false), DescribeTaskIssues),
        ["clear", var key] => Reply(manager.SetTaskIssueSwitch(key, Maybe<bool>.None), DescribeTaskIssues),
        _ => ControlReply.Fail(ControlUsage.LineFor("task-issues")),
    };

    // Plain lines of "on" or "off", one map per list, as the other describers show their settings.
    object DescribeTaskIssues() => new
    {
        owners = manager.State.TaskIssueSwitches.Owners.OrderBy(p => p.Key).Select(p => $"{p.Key} {(p.Value ? "on" : "off")}").ToArray(),
        repositories = manager.State.TaskIssueSwitches.Repos.OrderBy(p => p.Key).Select(p => $"{p.Key} {(p.Value ? "on" : "off")}").ToArray(),
    };

    // `repo [list] | set <owner/name> --merge-is-enough|--no-merge-is-enough` (Deskbar#1409, Tasks/MergeIsEnough.cs): the
    // repositories whose merged pull request ends the change with no deploy step. list, or no word, shows them; set takes
    // exactly one switch word, so a typo is refused by the usage line rather than read as "on".
    ControlReply RepoCommand(string[] words) => words switch
    {
        [] or ["list"] => Success(DescribeRepos()),
        ["set", var repo, "--merge-is-enough"] => Reply(manager.SetMergeIsEnough(repo, true), DescribeRepos),
        ["set", var repo, "--no-merge-is-enough"] => Reply(manager.SetMergeIsEnough(repo, false), DescribeRepos),
        _ => ControlReply.Fail(ControlUsage.LineFor("repo")),
    };

    object DescribeRepos() => new { mergeIsEnough = manager.State.MergeIsEnoughRepos };

    object DescribeKeepWarm()
    {
        var status = taskSessions?.KeepWarm?.Status ?? KeepWarmStatus.Empty;
        return new
        {
            keepWarm = manager.State.ClaudeKeepWarm ? "on" : "off",
            inEffect = manager.State.ClaudeKeepWarmInEffect,
            budgetPoints = KeepWarm.Budget,
            spentThisWindow = Math.Round(status.SpentThisWindow, 3),
            sessions = status.Sessions.Select(kept => new
            {
                task = kept.TaskId.ToString()[..8],
                title = kept.Title,
                session = kept.SessionId,
                context = kept.Context,
                nextAt = kept.NextAt.ToLocalTime(),
                rounds = kept.Rounds,
                spentPoints = Math.Round(kept.Spent, 3),
                why = kept.Why,
            }).ToList(),
        };
    }

    // The pace's settings (usage pacing step 3; AppState.UsagePaceOff, UsageReserve, UsageReserveWeek), the remote twins
    // of Manage's "Pace sessions to the usage limit" box and its two reserve boxes. Without a percent a reserve command
    // says what is set; a word that is no whole number is refused with the usage line.
    ControlReply UsagePaceSetting(string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(Result.Success().Tap(() => manager.SetUsagePace(true)), DescribeUsagePace),
            "off" or "false" or "no" => Reply(Result.Success().Tap(() => manager.SetUsagePace(false)), DescribeUsagePace),
            _ => ControlReply.Fail(ControlUsage.LineFor("usage-pace")),
        };

    ControlReply UsageReserve(string percent, bool week) =>
        int.TryParse(percent.TrimEnd('%'), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
            ? Reply(week ? manager.SetUsageReserveWeek(n) : manager.SetUsageReserve(n), DescribeUsagePace)
            : ControlReply.Fail(ControlUsage.LineFor(week ? "usage-reserve-week" : "usage-reserve"));

    object DescribeUsagePace() => new
    {
        usagePace = manager.State.UsagePaceOff ? "off" : "on",
        reserve = manager.State.UsageReserveInEffect,
        reserveWeek = manager.State.UsageReserveWeekInEffect,
    };

    // `usage` (step 1 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md): the usage meter's last reading as
    // state.json keeps it (AppState.Usage, UsageMeter), never a new request; ClaudeSessions reads the meter on its own
    // schedule (UsageMeter.Due). The summary is the bar's usage line in words with the reading's age; each window then
    // in full, null while it was never read. Step 2 adds the dead reckoning (UsageReckoning): the estimated share now, the
    // rate (dollars without cache reads a point) and where it came from, the burn and perBusy, in a line of words and in
    // full; null before the first sum. Step 3 adds the pace (UsagePace): the effective cap, the ceiling, why in words, the
    // sum's parts and how much of Deskbar's own work waits for a slot; null while ClaudeSessions is not running.
    ControlReply Usage()
    {
        var now = DateTimeOffset.Now;
        var reading = manager.State.Usage;
        var estimate = usageEstimate?.Invoke();
        var paced = usagePace?.Invoke();
        var attempt = usageAttempt?.Invoke();
        static double? Round(double? value) => value is { } v ? Math.Round(v, 1) : null;
        object? Window(Tasks.UsageWindow? window) => window is null ? null : new
        {
            percent = window.Percent,
            resetsAt = window.ResetsAt.ToLocalTime(),
            reset = window.ResetBy(now),
            status = window.Status,
            readAt = window.ReadAt.ToLocalTime(),
        };
        return Success(new
        {
            usage = Tasks.UsageMeter.Summary(reading, now, TimeZoneInfo.Local),
            // What the meter's last attempt came to (Deskbar-reports #31, UsageAttempt): with no reading, this says why.
            lastAttempt = attempt is null ? null : new
            {
                at = attempt.At.ToLocalTime(),
                reason = attempt.Reason,
                outcome = attempt.Outcome.ToString(),
                said = Tasks.UsageAttempts.Said(attempt.Outcome),
                claudeCodeVersion = attempt.Version,
                apiKeySource = attempt.KeySource,
                printed = attempt.Tail,
            },
            fiveHour = Window(reading?.FiveHour),
            week = Window(reading?.SevenDay),
            reckoning = estimate is null ? null : Tasks.UsageReckoning.Summary(estimate, now),
            pace = paced is not { } p ? null : Tasks.UsagePace.Summary(p.Pace),
            paced = paced is not { } q ? null : new
            {
                pace = q.Pace.Pace,
                max = q.Pace.Max,
                mode = q.Pace.Mode.ToString(),
                sum = q.Pace.Target,
                used = Round(q.Pace.Used),
                left = Round(q.Pace.Left),
                hours = Round(q.Pace.Hours),
                perBusy = Round(q.Pace.PerBusy),
                waiting = q.Waiting,
                runsOutAt = q.Pace.RunsOutAt?.ToLocalTime(),
                on = !manager.State.UsagePaceOff,
                reserve = manager.State.UsageReserveInEffect,
                reserveWeek = manager.State.UsageReserveWeekInEffect,
            },
            estimate = estimate is null ? null : new
            {
                percent = Round(estimate.Percent),
                dollarsPerPoint = Math.Round(estimate.Rate.DollarsPerPoint, 2),
                rate = estimate.Rate.Source,
                burnPerHour = Round(estimate.BurnPerHour),
                averageBusy = Round(estimate.AverageBusy),
                busyMinutes = (int)estimate.BusySpan.TotalMinutes,
                perBusy = Round(estimate.PerBusy),
                calls = estimate.Calls,
                sessions = estimate.Sessions.Count,
                summedAt = estimate.At.ToLocalTime(),
            },
        });
    }
}
