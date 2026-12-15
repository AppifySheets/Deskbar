using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A DIALOG ONLY THE SCREEN SHOWS, ASKED ON THE TASK AND ANSWERED BY A CLICK (Deskbar task bf518019; what a dialog looks
// like on the screen and why this exists are in Core's ScreenDialog, the question's words in ScreenQuestion).
//
// ASKED from ClaudeSessions (ScreenAsk), which reads a session's screen in two cases:
//   * a message that started no turn in time (the landing check of tasks 9a55bc0f and 02a17107), and
//   * a background session the list shows waiting (status "waiting", a dialog or a permission prompt) for WaitingWatch on
//     end, that no permission card of Deskbar's explains: the case no message ever reaches, so nothing else would look.
// Only for a session of this PC with a short id (a background one): `claude logs` and `claude attach` take it, and an
// interactive session in a terminal or VS Code has neither. Not when the task already waits on another question (a
// session's `task ask` must not be replaced; the caller then says the one line it said before), and not while a Deskbar
// terminal window is open on the session: the person is at it, and a hidden attach would close that window (one attach per
// session, ModeSwitch's header).
//
// ANSWERED by a click (TasksBoard's deskbarAnswer, before it would become a comment): the press is the seat's
// (ScreenSeat), off the UI thread. For a session of this PC that is ScreenPresser here (its header has the steps: the screen
// read again, a hidden attach, one arrow key at a time, Enter once the cursor rests on the answer, the screen read after).
// For a session a paired server hosts (Deskbar task a1580e20) it is the ScreenPress act, which runs the same ScreenPresser
// there (HostedActSender.ScreenSeat, HostedSessionActs.ScreenPress). Either way the outcome is the same: the dialog had
// changed before anything was pressed (ScreenQuestion.Gone, settled, nothing pressed); the press failed (said, settled, and
// the waiting watch told to look again, NotAnswered); or it went through, the question is settled with
// ScreenQuestion.Pressed, and ANOTHER dialog on the screen after it (the account picker's confirm) is asked at once as a
// new question. One click is carried out at a time per task (`carrying`).
//
// In memory only: after a restart of Deskbar a click on an old question finds nothing remembered and goes on as a comment;
// the waiting watch then asks again.
public sealed class ScreenQuestions(TaskService tasks, ScreenPresser presser, Func<TaskItem, bool> windowOpen, Action<string> trace)
{
    // Where a task's question came from: the session, where it runs (ScreenSeat), and the dialog as it was read.
    sealed record Asked(string SessionId, ScreenSeat Seat, ScreenDialog Dialog);

    ImmutableDictionary<Guid, Asked> asked = ImmutableDictionary<Guid, Asked>.Empty;

    ImmutableHashSet<Guid> carrying = ImmutableHashSet<Guid>.Empty;

    /// <summary>
    /// Asks the task about the dialog on the screen of its session of this PC (<paramref name="shortId"/>, run in
    /// <paramref name="folder"/>). False when it was not asked (see AskOn), so the caller can say its own line instead.
    /// UI thread only.
    /// </summary>
    public bool Ask(Guid taskId, string sessionId, string shortId, string folder, ScreenDialog dialog) =>
        // The press reads and waits for seconds, so it runs on the pool.
        AskOn(taskId, sessionId, new ScreenSeat(shortId, Maybe<string>.None, pick => Task.Run(() => presser.Press(shortId, folder, pick))), dialog);

    /// <summary>
    /// Asks the task about the dialog on the screen of a session a paired server hosts (Deskbar task a1580e20): the seat
    /// presses the answer there (HostedActSender.ScreenSeat) and names the server in the question. UI thread only.
    /// </summary>
    public bool AskOn(Guid taskId, string sessionId, ScreenSeat seat, ScreenDialog dialog)
    {
        // False when the task is gone or closed, waits on another question, or has a Deskbar window open on it. The same
        // dialog already asked for the same session counts as asked.
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is not { HasValue: true } found || !found.Value.IsOpen) return false;
        var task = found.Value;
        if (asked.TryGetValue(taskId, out var was) && was.SessionId == sessionId && was.Dialog.SameAs(dialog) && ScreenQuestion.Asks(task)) return true;
        if (task.Question.HasValue || windowOpen(task)) return false;
        // Remembered before the ask: Ask redraws the page synchronously, and a click can only come after it anyway.
        asked = asked.SetItem(taskId, new Asked(sessionId, seat, dialog));
        return tasks.Ask(taskId, ScreenQuestion.Text(dialog, seat.Machine), TaskComment.DeskbarAuthor, ScreenQuestion.Labels(dialog))
            .TapError(_ => asked = asked.Remove(taskId))
            .Tap(() => trace($"screen question: {taskId} asks about the dialog on {seat}: {string.Join(" / ", dialog.Options)}"))
            .TapError(e => trace($"screen question: {taskId} not asked about {seat}: {e}"))
            .IsSuccess;
    }

    /// <summary>
    /// The session's question was settled without its dialog being answered (a press that failed), so the waiting watch
    /// may look at its screen again (ClaudeSessions.LookAgain). Set by the App; none, nothing is told.
    /// </summary>
    public Action<string>? NotAnswered { get; set; }

    /// <summary>Whether Deskbar has the task's screen question up for this session now (the waiting watch asks only once).</summary>
    public bool Asking(Guid taskId, string sessionId) =>
        asked.TryGetValue(taskId, out var was) && was.SessionId == sessionId
        && tasks.Board.Tasks.TryFirst(t => t.Id == taskId).Map(ScreenQuestion.Asks).GetValueOrDefault(false);

    /// <summary>
    /// A click on an answer button: a value when it is one of this question's buttons (Deskbar presses it), none for any
    /// other question or words, which go on as the person's comment.
    /// </summary>
    public Maybe<Result> Answer(Guid taskId, string option)
    {
        if (!asked.TryGetValue(taskId, out var where)) return Maybe<Result>.None;
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is not { HasValue: true } task || !ScreenQuestion.Asks(task.Value)) return Maybe<Result>.None;
        if (ScreenQuestion.Chosen(where.Dialog, option) is not { HasValue: true } chosen) return Maybe<Result>.None;
        if (carrying.Contains(taskId)) return Result.Success();
        // A Deskbar window opened on the session since the ask (review of task bf518019's branch): the hidden attach would
        // take the session from it, so the answer is the person's to give there.
        if (windowOpen(task.Value)) return Result.Failure("A Deskbar window is open on this session: answer the question there.");
        carrying = carrying.Add(taskId);
        trace($"screen question: {taskId} picked \"{where.Dialog.Options[chosen.Value]}\" on {where.Seat}");
        _ = Carry(taskId, where, chosen.Value);
        return Result.Success();
    }

    async Task Carry(Guid taskId, Asked where, int target)
    {
        var option = where.Dialog.Options[target];
        try
        {
            // Called on the UI thread: a hosted seat sends its act from here (HostedActSender.Ask is the UI thread's), and a
            // seat of this PC moves its press to the pool itself.
            var outcome = await where.Seat.Press(new ScreenPick(target, where.Dialog.Options));
            // Back on the UI thread (the click's synchronization context), where TaskService is used.
            asked = asked.Remove(taskId);
            if (outcome.IsSuccess)
            {
                var following = ScreenDialog.Of(outcome.Value);
                Settle(taskId, ScreenQuestion.Pressed(option));
                trace($"screen question: {taskId} pressed \"{option}\" on {where.Seat}{(following.HasValue ? ", and another dialog came up" : "")}");
                // The account picker's confirm, or any dialog that follows: asked at once, as its own question.
                if (following.TryGetValue(out var next)) AskOn(taskId, where.SessionId, where.Seat, next);
            }
            else
            {
                trace($"screen question: {taskId} not pressed on {where.Seat}: {outcome.Error}");
                Settle(taskId, outcome.Error == ScreenQuestion.Gone ? ScreenQuestion.Gone : ScreenQuestion.NotPressed(outcome.Error));
                NotAnswered?.Invoke(where.SessionId);
            }
        }
        catch (Exception e)
        {
            asked = asked.Remove(taskId);
            trace($"screen question: {taskId} not pressed on {where.Seat}: {e.Message}");
            Settle(taskId, ScreenQuestion.NotPressed(e.Message));
            NotAnswered?.Invoke(where.SessionId);
        }
        finally
        {
            carrying = carrying.Remove(taskId);
        }
    }

    void Settle(Guid taskId, string line)
    {
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } found && ScreenQuestion.Asks(found.Value))
            tasks.SettleQuestion(new Settlement(taskId, found.Value.Question.Value, line, []));
        else tasks.Note(taskId, line);
    }
}

/// <summary>
/// Where a session with a screen question runs, and how an answer is pressed there (Deskbar task a1580e20): its short id
/// (for the trace), the server's machine name (none for this PC; the question names it), and the press, which answers the
/// screen after it or why it was not pressed (ScreenPresser.Press, here or on the server). Press is called on the UI thread
/// and must not block it.
/// </summary>
public sealed record ScreenSeat(string ShortId, Maybe<string> Machine, Func<ScreenPick, Task<Result<string>>> Press)
{
    public override string ToString() => Machine.TryGetValue(out var server) ? $"{ShortId} on {server}" : ShortId;
}
