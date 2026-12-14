using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE MCP SERVERS' QUESTION, ASKED ON THE TASK (Deskbar task e0324eb0; why and where the answer goes: McpApproval).
//
// When a session of the task waits at its start on Claude Code's approval of the project's MCP servers, Deskbar asks the
// question itself, as Deskbar (TaskComment.DeskbarAuthor), with two answer buttons:
//
//   Use them             the servers are approved for the folder, as the dialog's "Use this MCP server" would;
//   Start without them   they are refused, as its "Continue without using this MCP server" would.
//
// Either way the answer is written to the folder's .claude/settings.local.json and the waiting session is respawned
// (`claude respawn`), so it starts with the same id and prompt. For a session on a paired server the click crosses the
// link (HostedActKind.AnswerStart) and that server writes and respawns in its own folder.
//
// SERVER BY SERVER (Deskbar task 8495fd3e). The two buttons answer for every server at once. Under the question, the task's
// page docks a card with a checkbox per waiting server (TasksWindow.McpCard), as Claude Code's own dialog lets the person
// pick per server; its "Start with the ticked" saves the ticked ones as approved and the others as refused (McpAnswer.Only).
// The card needs the names: for a session here they come from the folder (McpApprovalFile.Pending), for a hosted one from
// the server's waiting row (HostedRow.McpPending), and only a server that carries out a pick (LinkFeatures.AnswerStartPick)
// gets the card. Without names the two buttons stay the only answer, as before.
//
// As with StartAgainQuestion, the click is caught before it becomes a comment (TasksBoard's deskbarAnswer), and the
// question is known by its own opening and buttons, not by a stored mark, so a restart of Deskbar still recognises it.
public static class McpQuestion
{
    /// <summary>The first button: approve the servers.</summary>
    public const string UseOption = "Use them";

    /// <summary>The second button: start without them.</summary>
    public const string WithoutOption = "Start without them";

    /// <summary>Both buttons, approval first.</summary>
    public static IReadOnlyList<string> Options => [UseOption, WithoutOption];

    // How the question opens, wherever the session runs; Asks checks it.
    const string Opening = "Claude waits to start until you answer its question about this project's MCP servers";

    /// <summary>
    /// The question for a session on this PC: the folder and the servers its .mcp.json names that no settings file decides
    /// yet (McpApproval.Pending).
    /// </summary>
    public static string Text(string folder, IReadOnlyList<string> servers) =>
        $"{Opening} ({string.Join(", ", servers)}, from {folder}\\.mcp.json). MCP servers run programs on this PC. "
        + "Use them, or start without them? Deskbar saves the answer in the folder's .claude\\settings.local.json, where "
        + "Claude Code's own question saves it, and starts the session again.";

    /// <summary>
    /// The question for a session on a paired server, whose files this PC cannot read: the server answers for every
    /// server of the folder's .mcp.json that is not decided there yet.
    /// </summary>
    public static string HostedText(string machine) =>
        $"{Opening} on {machine} (the servers in its folder's .mcp.json). MCP servers run programs on {machine}. "
        + $"Use them, or start without them? {machine} saves the answer in the folder's .claude\\settings.local.json, where "
        + "Claude Code's own question saves it, and starts the session again.";

    /// <summary>Whether the question the task waits on now is this one, with its two buttons.</summary>
    public static bool Asks(TaskItem task) =>
        task is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true }
        && task.Question.Value.StartsWith(Opening, StringComparison.Ordinal)
        && task.QuestionOptions is [UseOption, WithoutOption];

    /// <summary>
    /// What a click on <paramref name="option"/> chose (Everything or Nothing), when the task waits on this question; none for
    /// any other question or words, which go on as the person's comment.
    /// </summary>
    public static Maybe<McpAnswer> Chosen(TaskItem task, string option) =>
        !Asks(task) ? Maybe<McpAnswer>.None
        : option == UseOption ? McpAnswer.Everything
        : option == WithoutOption ? McpAnswer.Nothing
        : Maybe<McpAnswer>.None;

    /// <summary>Deskbar's line in the thread once the answer is saved here and the session started again.</summary>
    public static string Settled(McpAnswer answer) =>
        answer.Picks.TryGetValue(out var picked)
            ? picked.Count == 0
                ? "You ticked none of the project's MCP servers. The session started again without them."
                : $"You ticked {string.Join(", ", picked)} of the project's MCP servers. The session started again with those, and without the others."
        : answer == McpAnswer.Everything
            ? "You approved the project's MCP servers. The session started again with them."
            : "You chose to start without the project's MCP servers. The session started again without them.";

    /// <summary>
    /// Deskbar's line when the answer went to the paired server that runs the session; the server's reply follows in the
    /// thread (HostedActSender: what it saved, or why it could not).
    /// </summary>
    public static string SentTo(McpAnswer answer, string machine) =>
        $"Your answer ({Words(answer)}) went to {machine}, which saves it and starts the session again.";

    /// <summary>The answer in a few words: a button's own words, or the ticked servers.</summary>
    public static string Words(McpAnswer answer) =>
        answer.Picks.TryGetValue(out var picked)
            ? picked.Count == 0 ? "none of the servers" : $"only {string.Join(", ", picked)}"
            : answer == McpAnswer.Everything ? UseOption : WithoutOption;

    /// <summary>Deskbar's line when the session no longer waits on the question (answered in a terminal, ended).</summary>
    public const string NoLongerWaits = "The session no longer waits on this question, so nothing was changed.";
}
