using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// ALLOW / DENY FROM A TASK'S PAGE, THE BOARD'S HALF. The board hands the window two things and decides nothing else:
// the questions on show for a task (PermissionDesk.OfTask), which the page draws as cards and the Inbox's split reads for
// the "Asks permission" mark and section, and the click (PermissionDesk.Answer), the only way an answer is ever written.
// The desk raises Changed when a question comes or goes, and the board then redraws, so a card appears and leaves on its
// own (the page's redraw signature carries the questions' slots, TasksWindow.PermissionSignature).
public sealed partial class TasksBoard
{
    PermissionDesk? permissions;

    /// <summary>The app's permission desk (App.PermissionDesk); none in a copy without it, which shows no questions.</summary>
    internal PermissionDesk? Permissions
    {
        get => permissions;
        set
        {
            if (permissions is not null) permissions.Changed -= Refresh;
            permissions = value;
            if (value is not null) value.Changed += Refresh;
        }
    }

    // Whether a session of the task has a TOOL permission question on show: the Inbox's mark and section (InboxTabs.Split).
    // A multiple-choice dialog is not one (task c047d0a0), nor is a plan to approve (task 8dbbaa0b): its task already
    // waits on the dialog's own question (DialogQuestion, SessionPrompt), so it stays in Waiting on you rather than under
    // "Asks permission, a yes or a no".
    bool AsksPermission(TaskItem task) => permissions is { } desk && desk.OfTask(tasks.Board, task.Id).Any(p => !p.Request.IsDialog);

    // A task's questions, or the manager's for the manager's page (task 1e8c8b98): that page is keyed by
    // ManagerSession.PageId, which no task has, and its cards are the manager session's (PermissionDesk.OfManager).
    IReadOnlyList<PermissionDesk.Pending> PermissionsOf(Guid id) =>
        permissions is not { } desk ? []
        : id == ManagerSession.PageId ? AssistantPermissions(ShownRecord)
        : desk.OfTask(tasks.Board, id);

    // One assistant's own cards only (step 2 of the project assistant design, review finding): every assistant registers as
    // "the manager", so they are told apart by the session that asked.
    IReadOnlyList<PermissionDesk.Pending> AssistantPermissions(ManagerRecord? record) =>
        permissions is { } desk && record is not null ? desk.OfManager.Where(p => p.Request.SessionId == record.SessionId).ToList() : [];

    /// <summary>
    /// The mirror of a paired server's questions (Remote.HostedQuestionMirror, plan
    /// docs/superpowers/plans/2026-12-11-hosted-permission-cards.md): a click on a COPY of a hosted session's question goes
    /// to the server through it, checked by the desk's own rule for that kind of answer first, so a refusal keeps the card
    /// as a local one does. None in a copy without the link: then no copies exist either.
    /// </summary>
    internal Remote.HostedQuestionMirror? HostedQuestions { get; set; }

    // Whether a slot is a copy's (PermissionDesk.Pending.IsCopy).
    bool IsCopy(string slot) => permissions?.All.Any(p => p.Slot == slot && p.IsCopy) == true;

    // A copy's click: the mirror sends it, or says why it cannot.
    Result Relayed(string slot, Func<PermissionRequest, Result> check, bool onCard, Func<Guid, Core.Remote.HostedAnswer> answer) =>
        HostedQuestions?.Answer(slot, check, onCard, answer) ?? Result.Failure("This question has ended. Answer it in the terminal.");

    Result AnswerPermission(string slot, PermissionDecision decision) =>
        IsCopy(slot)
            ? Relayed(slot, request => PermissionDesk.DecisionFits(request, decision), onCard: false,
                id => new Core.Remote.HostedAnswer(id, Core.Remote.HostedAnswerKind.Decision, decision.ToString(), 0, [], ""))
            : permissions?.Answer(slot, decision) ?? Result.Failure("This question has ended. Answer it in the terminal.");

    // A card's "Yes, and ..." built from one of Claude Code's suggestions (task bd55bd54, PermissionChoices).
    Result AnswerSuggestion(string slot, int index) =>
        IsCopy(slot)
            ? Relayed(slot, request => PermissionDesk.SuggestionLine(request, index).Bind(_ => Result.Success()), onCard: false,
                id => new Core.Remote.HostedAnswer(id, Core.Remote.HostedAnswerKind.Suggestion, "", index, [], ""))
            : permissions?.AnswerSuggestion(slot, index) ?? Result.Failure("This question has ended. Answer it in the terminal.");

    Result AnswerDialog(string slot, IReadOnlyDictionary<string, string> answers) =>
        IsCopy(slot)
            ? Relayed(slot, request => PermissionDesk.DialogLine(request, answers).Bind(_ => Result.Success()), onCard: true,
                id => new Core.Remote.HostedAnswer(id, Core.Remote.HostedAnswerKind.Dialog, "", 0,
                    Core.Domain.ValueList.ToValueList(answers.Select(a => new Core.Remote.HostedPick(a.Key, a.Value))), ""))
            : permissions?.AnswerDialog(slot, answers) ?? Result.Failure("This question has ended. Answer it in the terminal.");

    // A plan card's click (task 8dbbaa0b). What was decided goes into the task's thread as Deskbar's line, so the chat
    // keeps it after the card has gone: nothing else would say a plan was approved from here, or what the note was.
    Result AnswerPlan(string slot, PlanDecision decision, string note)
    {
        if (permissions is not { } desk) return Result.Failure("This question has ended. Answer it in the terminal.");
        var task = desk.All.FirstOrDefault(p => p.Slot == slot) is { } pending ? tasks.Board.TaskOf(pending.Request.SessionId) : default;
        var answered = IsCopy(slot)
            ? Relayed(slot, request => PermissionDesk.PlanLine(request, decision, note).Bind(_ => Result.Success()), onCard: true,
                id => new Core.Remote.HostedAnswer(id, Core.Remote.HostedAnswerKind.Plan, decision.ToString(), 0, [], note))
            : desk.AnswerPlan(slot, decision, note);
        return answered.Tap(() => task.Tap(t => tasks.Note(t.Id, PlanAsk.ThreadLine(decision, note))));
    }
}

internal sealed partial record TasksWindowActions
{
    /// <summary>The questions on show for a task, the oldest first (TasksBoard.PermissionsOf). None: no cards.</summary>
    public Func<Guid, IReadOnlyList<PermissionDesk.Pending>>? PermissionsOf { get; init; }

    /// <summary>A card's click (TasksBoard.AnswerPermission): the one way an answer is written. No pipe command does it.</summary>
    public Func<string, PermissionDecision, Result>? AnswerPermission { get; init; }

    /// <summary>
    /// A card's click on a "Yes, and ..." built from Claude Code's suggestion at that index (TasksBoard.AnswerSuggestion,
    /// task bd55bd54). No pipe command does it.
    /// </summary>
    public Func<string, int, Result>? AnswerSuggestion { get; init; }

    /// <summary>A dialog card's Send (TasksBoard.AnswerDialog, task c047d0a0): the picks by question text. No pipe command does it.</summary>
    public Func<string, IReadOnlyDictionary<string, string>, Result>? AnswerDialog { get; init; }

    /// <summary>A plan card's click (TasksBoard.AnswerPlan, task 8dbbaa0b): the decision and the note. No pipe command does it.</summary>
    public Func<string, PlanDecision, string, Result>? AnswerPlan { get; init; }

    /// <summary>
    /// The MCP servers the task's checkbox card offers under Deskbar's start question (Deskbar task 8495fd3e,
    /// TasksWindow.McpCard). None: no card.
    /// </summary>
    public Func<Guid, IReadOnlyList<string>>? McpServersOf { get; init; }

    /// <summary>The card's "Start with the ticked": the task and the ticked servers (McpQuestions.Pick). No pipe command does it.</summary>
    public Func<Guid, IReadOnlyList<string>, Result>? PickMcp { get; init; }
}
