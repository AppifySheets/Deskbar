using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE FOLDER TRUST QUESTION, ASKED ON THE TASK (Deskbar task 9b507251; it follows the MCP servers' question, McpQuestion,
// Deskbar task e0324eb0, and is asked and carried out beside it by McpQuestions in the App).
//
// A session can stop at its start on Claude Code's "Do you trust the files in this folder?" before anything else, the MCP
// servers' approval included: Claude Code asks for the trust first. The MCP question used to leave that case to the
// terminal (a folder with no MCP server waiting got no question at all), so such a task sat with a status line saying a
// question waits and nothing on the task to answer it. Now Deskbar asks it, as Deskbar (TaskComment.DeskbarAuthor), with
// the terminal's own two choices:
//
//   Yes, I trust this folder   the folder is marked trusted in Claude Code's .claude.json (ClaudeTrustFile.Accept, the
//                              write a picked folder already gets, task 50b61120) and the session is respawned with the
//                              same id and prompt (`claude respawn`), as the MCP answer does;
//   No, exit                   the session is ended, as the terminal's "No, exit" ends Claude there (ClaudeSessions.
//                              EndSession, which also ends a hosted one over the link and marks it ended by the user).
//
// For a session on a paired server, the server says on its waiting row that the folder is not trusted there
// (HostedRow.TrustPending), and only a server that carries out the yes (LinkFeatures.AnswerTrust) gets the question; the yes
// crosses the link as HostedActKind.AnswerStart with Text AnswerTrust, and that server trusts its own folder and respawns.
//
// As with McpQuestion, the click is caught before it becomes a comment (TasksBoard's deskbarAnswer), and the question is
// known by its own opening and buttons, not by a stored mark, so a restart of Deskbar still recognises it.
public static class TrustQuestion
{
    /// <summary>The first button: trust the folder, Claude Code's own words for it.</summary>
    public const string TrustOption = "Yes, I trust this folder";

    /// <summary>The second button: do not, and end the session, as the terminal's choice exits Claude.</summary>
    public const string ExitOption = "No, exit";

    /// <summary>Both buttons, the yes first, as the terminal lists them.</summary>
    public static IReadOnlyList<string> Options => [TrustOption, ExitOption];

    // How the question opens, wherever the session runs; Asks checks it.
    const string Opening = "Claude waits to start until you answer whether you trust the files in its folder";

    /// <summary>The question for a session on this PC, naming the folder.</summary>
    public static string Text(string folder) =>
        $"{Opening} ({folder}). Claude Code may read, edit and run files there. Trust it? Deskbar marks it trusted in "
        + "Claude Code's .claude.json, where the terminal's own question saves it, and starts the session again. "
        + "No, exit ends the session, as it does in the terminal.";

    /// <summary>The question for a session on a paired server, whose folder that server trusts if the answer is yes.</summary>
    public static string HostedText(string machine) =>
        $"{Opening} on {machine}. Claude Code may read, edit and run files there. Trust it? {machine} marks the folder "
        + "trusted in its Claude Code's .claude.json, where the terminal's own question saves it, and starts the session "
        + "again. No, exit ends the session, as it does in the terminal.";

    /// <summary>Whether the question the task waits on now is this one, with its two buttons.</summary>
    public static bool Asks(TaskItem task) =>
        task is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true }
        && task.Question.Value.StartsWith(Opening, StringComparison.Ordinal)
        && task.QuestionOptions is [TrustOption, ExitOption];

    /// <summary>
    /// What a click on <paramref name="option"/> chose (true: trust, false: exit), when the task waits on this question;
    /// none for any other question or words, which go on as the person's comment.
    /// </summary>
    public static Maybe<bool> Chosen(TaskItem task, string option) =>
        !Asks(task) ? Maybe<bool>.None
        : option == TrustOption ? true
        : option == ExitOption ? false
        : Maybe<bool>.None;

    /// <summary>Deskbar's line once the folder is trusted here and the session started again.</summary>
    public const string Trusted = "You trusted the folder. The session started again.";

    /// <summary>Deskbar's line once the session is being ended for a "No, exit".</summary>
    public const string Exited = "You chose not to trust the folder, so the session was ended, as No, exit does in the terminal.";

    /// <summary>Deskbar's line when the yes went to the paired server that runs the session; its reply follows.</summary>
    public static string SentTo(string machine) =>
        $"Your answer ({TrustOption}) went to {machine}, which marks the folder trusted and starts the session again.";
}
