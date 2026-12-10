using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// AUTO MODE'S REFUSAL GOES TO THE USER (task 686bc5c6; RefusedCalls has the why and the measurement). Two halves:
//
//   PermissionDenied (claude-task-hook.cmd, `claude-hook`; TaskEvent sends it here as Refused): auto mode refused a call.
//     When the user could answer the question that call would raise (RefusalAsks), the call is recorded and the hook
//     answers `retry: true`, so the session is told it may make the call again. Otherwise nothing, and the refusal stands
//     as it always did.
//
//   PreToolUse (claude-retry-hook.cmd, `claude-retry`; ClaudeRetry below): the script reaches Deskbar only while the
//     session has a record (its marker file). When this call is the refused one, the record is taken and the answer is
//     `permissionDecision: "ask"`: Claude Code sends the call to its permission dialog instead of the classifier, Deskbar's
//     PermissionRequest hook puts that dialog on the task's card (RemoteControl.Permission.cs), and the user approves or
//     denies it there or in the terminal. The session's mode never changes, so it is still in auto mode afterwards.
//
// A refusal the user then denies is not recorded again: Claude Code runs no PermissionDenied hook for a dialog's "No"
// (hooks reference). A retry Deskbar does not answer (it is not running, or the record lapsed) goes to the classifier
// as before, and a second refusal is recorded like the first, so a session and Deskbar cannot loop on one call: each
// refusal is followed by at most one retry that asks.
public sealed partial class RemoteControl
{
    // Made on first use, in the comment inbox's folder, which the retry script finds beside the shim (claude-inbox).
    RefusedCalls? refusedCalls;

    RefusedCalls? Refusals => refusedCalls ??= inbox is { } box ? new RefusedCalls(box.Folder, () => HookNow) : null;

    // The words Claude Code shows with the dialog, and the model reads if the user says no.
    internal const string RetryAskReason = "Auto mode refused this call; Deskbar asks you instead.";

    /// <summary>The PermissionDenied hook's answer that tells the model it may make the refused call again.</summary>
    public static string RetryAnswer =>
        JsonSerializer.Serialize(new { hookSpecificOutput = new { hookEventName = "PermissionDenied", retry = true } });

    /// <summary>The PreToolUse hook's answer that sends the call to the permission dialog instead of auto mode's classifier.</summary>
    public static string AskAnswer =>
        JsonSerializer.Serialize(new
        {
            hookSpecificOutput = new { hookEventName = "PreToolUse", permissionDecision = "ask", permissionDecisionReason = RetryAskReason },
        });

    // A REFUSAL IS RECORDED only where its question would reach the user, the same gate the permission card's hook keeps
    // (Registered): Deskbar's card is on (ClaudePermissionsInEffect, which needs the task hooks) with the Inbox look, the
    // session is not headless (`claude -p` cannot show a dialog, so an "ask" there is a refusal again), and it is a task's
    // session or the manager, whose page has cards of its own. A session with no task would show its dialog only in a
    // terminal nobody may be watching, and wait there; it keeps the refusal instead.
    ControlReply Refused(TaskService service, ClaudeHookEvent hook, string? folder) =>
        RefusalAsks(service, hook, folder) && hook.ToolCall.HasValue && Refusals is { } refusals
        && refusals.Record(hook.SessionId, hook.ToolCall.Value)
            ? Said(RetryAnswer)
            : Quiet;

    bool RefusalAsks(TaskService service, ClaudeHookEvent hook, string? folder) =>
        permissions is not null
        && manager.State is { ClaudePermissionsInEffect: true, TasksInbox: true }
        && hook is { Headless: false }
        && (IsManagerFolder(folder) || service.Board.TaskOf(hook.SessionId).HasValue)
        // Not a session on the paired server (remote sessions step 4, review V12): the marker this writes is read by the
        // session's claude-retry script, which runs on the server and never sees this PC's inbox.
        && !RunsElsewhere(hook.SessionId);

    // A SESSION THAT ENDED makes no retry, so its records and marker go; otherwise nothing takes a marker away once the
    // session stops making tool calls (review of the branch). Not a headless run's end: a `claude -p --resume` of the same
    // id may run beside the live process (OrphanedWaiterRetired keeps that rule), and must not drop the live one's record.
    // A background session ends after every turn, which is fine: a retry comes in the same turn as its refusal.
    void RefusalsEnded(ClaudeHookEvent hook)
    {
        if (hook.Event == "SessionEnd" && !hook.Headless && !hook.FromSubagent) Refusals?.Forget(hook.SessionId);
    }

    // CLAUDE-RETRY: the PreToolUse half. Silent for anything but the refused call itself, since whatever a PreToolUse hook
    // prints could be read as a decision on the tool; a lapsed or unknown record also rewrites the marker (RefusedCalls.Take),
    // so a marker left by a restart costs one call. A headless run never gets "ask" (it would read it as a refusal) and
    // never takes the live session's record (review of the branch).
    ControlReply ClaudeRetry(IReadOnlyList<string> rest) =>
        ControlArguments.ParseClaudeHook(rest)
            .Bind(request => ClaudeHookEvent.Parse(request.Json!, request.Entrypoint, request.Attended, request.Job))
            .Match(hook => hook.Event == "PreToolUse" && !hook.Headless && hook.ToolCall.HasValue && Refusals is { } refusals
                    && refusals.Take(hook.SessionId, hook.ToolCall.Value)
                    ? Said(AskAnswer)
                    : Quiet,
                ControlReply.Fail);
}
