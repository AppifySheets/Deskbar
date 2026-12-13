using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Remote;

/// <summary>Where the person chose to start a task again after its hosted session ended without a word.</summary>
public enum StartAgainWhere
{
    /// <summary>This PC: the task's StartOn becomes "here", so this start and the later ones stay here.</summary>
    Here,

    /// <summary>The server the session ran on: the task's StartOn names it, as the session menu's Move to does.</summary>
    Server,
}

// THE QUESTION DESKBAR ASKS WHEN A HOSTED SESSION ENDS WITHOUT A WORD (Deskbar task 6841a606, after task 16e20e78 put the
// reason on the status line). A task whose session ran on a paired server and ended without a status line, a question or
// a comment of its own used to stay In progress with nothing running on it. HostedStarts now asks this question on it, as
// Deskbar (TaskComment.DeskbarAuthor), with two answer buttons, so the task waits on the person and says what it needs:
//
//   Start again on this PC       pins the task here (TaskItem.StartOn "here") and starts it;
//   Start again on <server>      pins it to that server (SessionMove.PinFor, the word Move to uses) and starts it.
//
// An answer button only posts its words as the person's comment (TasksBoard.AnswerWithOption), and a comment on a task whose
// last session was hosted goes to that server or starts a session where placement says. Neither is what the button says, so
// the click is caught before it becomes a comment: TasksBoard asks HostedStarts.AnswerStartAgain first, which uses Chosen
// below to know the click is one of these buttons, and only an answer to some other question goes on as a comment.
//
// The question is recognised by its own words and buttons, not by a stored mark: the opening sentence and the first
// button are fixed, and the second button starts with "Start again on ". A session cannot ask it by accident with the
// same words, and a restart of Deskbar keeps recognising it, since the question and its options are saved with the task.
public static class StartAgainQuestion
{
    /// <summary>The first button: start the task again on this PC.</summary>
    public const string HereOption = "Start again on this PC";

    // The second button's words before the server's name, and the words used when the name makes the button longer than
    // AnswerOptions allows (40 characters).
    const string ServerLead = "Start again on ";
    const string ServerFallback = "Start again on the server";

    // How the question opens, whatever the server and the reason; Asks checks it.
    const string Opening = "This task's Claude session on ";

    /// <summary>
    /// The question: which server the session ran on, why it ended when the server said (HostedOutcome.Reason, in
    /// brackets), and the choice. <paramref name="reason"/> none or empty leaves the brackets out.
    /// </summary>
    public static string Text(string machine, Maybe<string> reason) =>
        $"{Opening}{machine} ended without a status line, question or comment of its own"
        + reason.Where(r => r.Trim().Length > 0).Map(r => $" ({r.Trim().TrimEnd('.')})").GetValueOrDefault("")
        + $". Start it again on this PC or on {machine}?";

    /// <summary>The two buttons, this PC first. Both obey AnswerOptions' limits.</summary>
    public static IReadOnlyList<string> Options(string machine) =>
        [HereOption, ServerLead + machine is { Length: <= AnswerOptions.MaxLength } named ? named : ServerFallback];

    /// <summary>Whether the question the task waits on now is this one, with its two buttons.</summary>
    public static bool Asks(TaskItem task) =>
        task is { IsOpen: true, Status: TaskStatus.WaitingOnYou, Question.HasValue: true }
        && task.Question.Value.StartsWith(Opening, StringComparison.Ordinal)
        && task.QuestionOptions is [HereOption, var server]
        && server.StartsWith(ServerLead, StringComparison.Ordinal);

    /// <summary>
    /// What a click on <paramref name="option"/> chose, when the task waits on this question and the option is one of its
    /// two buttons; none for any other question or words, which go on as the person's comment.
    /// </summary>
    public static Maybe<StartAgainWhere> Chosen(TaskItem task, string option) =>
        !Asks(task) ? Maybe<StartAgainWhere>.None
        : option == HereOption ? StartAgainWhere.Here
        : option == task.QuestionOptions[1] ? StartAgainWhere.Server
        : Maybe<StartAgainWhere>.None;

    /// <summary>Deskbar's line in the thread when the question is settled by the click.</summary>
    public static string Settled(StartAgainWhere where, string machine) =>
        where == StartAgainWhere.Here
            ? "You chose to start it again on this PC. Its later sessions start here too."
            : $"You chose to start it again on {machine}. Its later sessions start there too.";

    /// <summary>Deskbar's line when another start of the task came first, so the question no longer applies.</summary>
    public const string StartedOtherwise = "The task was started again, so this question no longer applies.";
}
