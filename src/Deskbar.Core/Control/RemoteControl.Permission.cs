using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// `claude-permission`: A PERMISSION HOOK REGISTERING ITS QUESTION (Allow / Deny from a task's page; plan
// notes/tasks-inbox-permission-plan.md in the PM's workspace, built on the live spike of 2026-11-26).
//
//   claude-permission [--entry <value>] [--attended <value>] [--job <value>] [--from <folder>] --slot <req-n-n> --json <text>
//
// The hook script (claude-permission-hook.cmd, written by the app) makes its slot folder, calls this ONCE with the
// hook's JSON on stdin, and reads one line back: the code its answer must carry (PermissionDesk). Then it polls its slot
// and never calls Deskbar again, so the one-client pipe is held for a moment only.
//
// THE REPLY IS THE CODE OR NOTHING. Nothing is the safe answer: the script then prints nothing, and a PermissionRequest
// hook that prints nothing leaves Claude Code's own terminal dialog (the dialog is drawn while the hook waits, and stays
// when it gives up: the spike's run B5 and the probe for Q1 for a background session, the probe of 2026-11-27 for an
// interactive one, TranscriptMark). So every case that is not a question Deskbar can show on a page answers nothing, in
// the same order the plan lists them:
//
//   * no desk or no task service in this copy, the setting off (AppState.ClaudePermissionsInEffect, which needs the
//     task hooks too), or the Inbox look off (TasksPanelState.Inbox: no page to put the card on);
//   * a headless run (`claude -p`, the SDK: nobody to ask, and -p's own rule applies). A session in a terminal or in
//     VS Code IS shown since task 6306d261 (Petre, 2026-11-27: "Yes, all sessions"). That overturns the PM's ruling Q3,
//     which kept the card to background sessions because the others have their own dialog in front of the user; the
//     point is not having to leave the chat. A terminal session's dialog stays drawn beside the card the whole time
//     (measured 2026-11-27). For VS Code that is the hooks reference's word, not a measurement: a call that reaches the
//     SDK's canUseTool runs the hooks "alongside your host, and whichever decides first applies" (manual step PA3). As
//     `claude agents` lists only background sessions, such a card is watched through the session's transcript instead
//     (TranscriptMark, PermissionDesk.Settle);
//   * an AskUserQuestion or an ExitPlanMode its card cannot draw (ruling Q8 kept both off the Allow / Deny card: their
//     answer needs the user's choice). A well-formed AskUserQuestion goes on a card of its own since task c047d0a0
//     (Petre: "model this in the task so i don't have to open claude code"), which sends the user's picks back
//     (DialogAsk); a plan goes on the plan card since task 8dbbaa0b (PlanAsk); the reply says "dialog" for both;
//   * a session with no open task (unknown, or its task closed). The manager session has no task either, but its
//     questions ARE shown, on the manager's page (task 1e8c8b98, Petre: "when auto blocks a permission, change the
//     session to manual or whatever else is needed for the user to get the permission request and approve"). It ran in
//     dontAsk until then and every command off its allow list was refused without a word (ManagerSession.StartArguments);
//   * JSON that is not a PermissionRequest, a missing or refused slot (PermissionDesk.Register).
//
// THERE IS NO VERB THAT ANSWERS. An answer is a click in Deskbar's own window and nothing else, a deliberate exception
// to "every menu command has a remote twin": a twin on the pipe would let any process of the user, another Claude
// session included, approve what Claude runs. `claude-permissions on|off` is the setting's twin, which is allowed.
//
// NOTHING OF THE QUESTION IS TRACED: the verb is a hook verb (ControlArguments.IsClaudeHook), so the app's `ctl` trace
// line holds the event, the session and the JSON's length only (ControlArguments.ForTrace).
public sealed partial class RemoteControl
{
    ControlReply ClaudePermission(IReadOnlyList<string> rest) =>
        ControlArguments.ParseClaudeHook(rest).Match(request => request.Fetch ? Fetched(request) : Asked(request), _ => Quiet);

    // A SCRIPT FETCHING ITS ANSWER (a dialog's, task c047d0a0; a plan's; a picked suggestion's, task bd55bd54):
    // `claude-permission --fetch --slot <name>`, the code it was handed on stdin. The reply is the answer line the user's
    // click left for that slot (PermissionDesk.AnswerDialog, AnswerPlan, AnswerSuggestion), once,
    // and the script lets it straight through as the hook's output; anything else is nothing, and the terminal asks. The
    // client checks this verb's server is Deskbar's own executable (PipeTrust), which is why the line comes this way and
    // not as a file in the slot.
    ControlReply Fetched(ClaudeHookRequest request) =>
        permissions is { } desk && request.Slot is { Length: > 0 } slot
            ? desk.Fetch(slot, request.Json!.Trim()).Match(line => Said(line + "\r\n"), _ => Quiet)
            : Quiet;

    ControlReply Asked(ClaudeHookRequest request) =>
        ClaudeHookEvent.Parse(request.Json!, request.Entrypoint, request.Attended, request.Job)
            .Bind(hook => PermissionRequest.Parse(request.Json!).Map(asked => (Hook: hook, Asked: asked)))
            .Map(found => Registered(request, found.Hook, found.Asked))
            .GetValueOrDefault(Quiet);

    ControlReply Registered(ClaudeHookRequest request, ClaudeHookEvent hook, PermissionRequest asked)
    {
        // What the dialog is about is noted whatever happens to the card: the task question the dialog's Notification makes
        // six seconds later names the tool and command from it (task b310a649, RemoteControl.SessionPrompts.cs).
        NotePermission(asked, hook.Transcript);
        // A permission request carries the session's mode too (task 423db406): one asked mid-turn updates the page's mode
        // line between the turn's own hooks. Not a subagent's, whose mode may be its own.
        if (!hook.FromSubagent) hook.Mode.Tap(mode => tasks?.ModeHeard(hook.SessionId, mode));
        // A permission dialog is about to show (task 423db406): a mode switch under way stops pressing Shift+Tab.
        tasks?.DialogOpened(hook.SessionId);
        if (permissions is not { } desk || tasks is not { } service) return Quiet;
        // Housekeeping first, so a question held past its time is not counted as on show.
        desk.Expire();
        // A newer question from the session settles its older ones (the review's L5: answered in the terminal, or given
        // up), whether or not this one goes on a card: an AskUserQuestion dialog or a refused question means the session
        // no longer waits on the old one either. Their slots go, so a click can never reach a hook that stopped waiting.
        desk.Forget(asked.SessionId);
        var fromManager = IsManagerFolder(Folder(request.From) ?? Folder(hook.Folder));
        return manager.State is { ClaudePermissionsInEffect: true, TasksInbox: true }
            && hook is { Headless: false }
            // AskUserQuestion and ExitPlanMode each go on a card of their own when the card can draw them (DialogAsk,
            // task c047d0a0; PlanAsk, task 8dbbaa0b); one it cannot draw stays in the terminal.
            && (!asked.IsDialog || DialogAsk.Of(asked).HasValue || PlanAsk.Of(asked).HasValue)
            && request.Slot is { Length: > 0 } slot
            // A task's session, or the manager, whose questions go on its own page (PermissionDesk.OfManager).
            && (fromManager || service.Board.TaskOf(asked.SessionId).HasValue)
                // A background session is watched through `claude agents` (listed); any other through where its
                // transcript stands now, which grows only once the question is answered (TranscriptMark). A dialog's mark
                // names its tool, so the asking line written a moment late does not take the card off (task 0978f3f4).
                ? desk.Register(slot, asked, listed: hook.Background,
                        mark: hook.Background ? null : TranscriptMark.Take(TranscriptMark.For(hook.Transcript, asked.AgentId),
                            asked.IsDialog ? Maybe.From(asked.Tool) : Maybe<string>.None).GetValueOrDefault(),
                        manager: fromManager)
                    // A dialog's slot is told so ("<code> dialog"): its script then fetches and prints the line Deskbar
                    // holds for the dialog word and nothing else (PermissionAnswer.LineFor).
                    .Match(code => Said(asked.IsDialog ? $"{code} {PermissionAnswer.DialogKind}\r\n" : code + "\r\n"), _ => Quiet)
                : Quiet;
    }

    // A SESSION THAT MOVED ON SETTLED ITS QUESTIONS. Its turn ended (Stop, and a background session's SessionEnd at the end
    // of every turn), a new prompt started one (UserPromptSubmit), or it ended: no permission prompt of it can still be
    // waiting, so a question still on its page was answered in the terminal. It is taken off and its slot deleted, which
    // ends the hook script without a word (PermissionDesk). Notification is NOT one of these: Claude Code sends the
    // permission prompt's own Notification about six seconds into the wait (the hooks reference).
    // A prompt counts only when it is the user typing (TheUserTyped, the rule PromptsSettledBy applies to the dialog
    // question; Deskbar task 72929f75). A subagent's hand-back or a background job's notice can be queued while the
    // permission prompt still waits, and a subagent's own prompt hook comes under the session's id: none of them means the
    // prompt was answered. Taking the card off for them left a background session's prompt with nothing to answer it on
    // (a terminal still shows its own dialog, but the card is where Petre answers a background one).
    //
    // A RESUMED SESSION too (SessionStart with source "resume", task 9c9dcdb0). The process that asked is gone (its
    // terminal or VS Code closed, or it was killed, without a SessionEnd), and the resumed process never asks the
    // undecided question again, so with a day's hold the old card would stay with buttons that reach nothing. Its hook
    // script can outlive the process and keep beating, so Quiet does not cover it. Only "resume": a "compact" can come
    // while a background subagent's dialog still waits (the main thread compacts on its own), and "startup", "clear" and
    // "fork" start a session id that has no questions yet. Not a headless one: a `claude -p --resume <id>` can run beside
    // a live process of the same id whose dialog still waits (the rule OrphanedWaiterRetired keeps for the same reason).
    void QuestionsSettledBy(ClaudeHookEvent hook)
    {
        var wentOn = hook.Event switch
        {
            "Stop" or "SessionEnd" => true,
            "SessionStart" => !hook.Headless && hook.Source.Map(source => source == "resume").GetValueOrDefault(false),
            "UserPromptSubmit" => TheUserTyped(hook),
            _ => false,
        };
        if (wentOn) permissions?.Forget(hook.SessionId);
    }

    // The setting (AppState.ClaudePermissions), the remote twin of Manage's box. Like claude-tasks, the reply says
    // whether it is in effect, since it is off while sessions do not keep tasks, and whether the Inbox look is on, since
    // only that look draws the card.
    ControlReply ClaudePermissions(string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(manager.SetClaudePermissions(true), DescribeClaudePermissions),
            "off" or "false" or "no" => Reply(manager.SetClaudePermissions(false), DescribeClaudePermissions),
            _ => ControlReply.Fail(ControlUsage.LineFor("claude-permissions")),
        };

    object DescribeClaudePermissions() => new
    {
        claudePermissions = manager.State.ClaudePermissions ? "on" : "off",
        inEffect = manager.State.ClaudePermissionsInEffect,
        inbox = manager.State.TasksInbox,
    };
}
