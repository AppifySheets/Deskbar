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
// ANSWERED by a click (TasksBoard's deskbarAnswer, before it would become a comment). Off the UI thread:
//   1. the screen is read again; a dialog with other options, or none, means it was answered or changed meanwhile: the
//      question is settled with ScreenQuestion.Gone and nothing is pressed;
//   2. a hidden `claude attach` is opened and given AttachSettle (it replays the chat first, and a key sent before the
//      session takes input is lost, as ModeSwitch measured);
//   3. one arrow key at a time toward the option picked, the screen read after each (ScreenDialog.StepToward), at most
//      MaxPresses; then Enter, only once two reads PressSettle apart agree the cursor rests on the option (Settled);
//   4. after AfterEnter the attach is closed and the screen read once more: the same dialog still up means the press did
//      not take (said, question settled, and the waiting watch told to look again, NotAnswered); ANOTHER dialog (the account picker's
//      confirm) is asked at once as a new question; none, the question is settled with ScreenQuestion.Pressed.
// One click is carried out at a time per task (`carrying`).
//
// In memory only: after a restart of Deskbar a click on an old question finds nothing remembered and goes on as a comment;
// the waiting watch then asks again.
public sealed class ScreenQuestions(TaskService tasks, Func<string, Task<Result<string>>> readScreen,
    Func<string, string?, Result<IAttachedTerminal>> attach, Func<TaskItem, bool> windowOpen, Action<string> trace)
{
    /// <summary>How long after the attach before the first key: the chat's replay, then the session's input (ModeSwitch).</summary>
    public static readonly TimeSpan AttachSettle = TimeSpan.FromSeconds(4);

    /// <summary>How long after a key before the screen is read again.</summary>
    public static readonly TimeSpan PressSettle = TimeSpan.FromMilliseconds(800);

    /// <summary>How long after Enter before the attach is closed and the screen read: a confirm takes a moment to draw.</summary>
    public static readonly TimeSpan AfterEnter = TimeSpan.FromSeconds(3);

    /// <summary>The most arrow keys one answer may take: options plus a few lost presses.</summary>
    const int MaxPresses = 8;

    // Where a task's question came from: the session, its short id and folder, and the dialog as it was read.
    sealed record Asked(string SessionId, string ShortId, string Folder, ScreenDialog Dialog);

    ImmutableDictionary<Guid, Asked> asked = ImmutableDictionary<Guid, Asked>.Empty;

    ImmutableHashSet<Guid> carrying = ImmutableHashSet<Guid>.Empty;

    /// <summary>
    /// Asks the task about the dialog on its session's screen. False when it was not asked (the task is gone or closed,
    /// waits on another question, or has a Deskbar window open on it), so the caller can say its own line instead. The same
    /// dialog already asked for the same session counts as asked. UI thread only.
    /// </summary>
    public bool Ask(Guid taskId, string sessionId, string shortId, string folder, ScreenDialog dialog)
    {
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is not { HasValue: true } found || !found.Value.IsOpen) return false;
        var task = found.Value;
        if (asked.TryGetValue(taskId, out var was) && was.SessionId == sessionId && was.Dialog.SameAs(dialog) && ScreenQuestion.Asks(task)) return true;
        if (task.Question.HasValue || windowOpen(task)) return false;
        // Remembered before the ask: Ask redraws the page synchronously, and a click can only come after it anyway.
        asked = asked.SetItem(taskId, new Asked(sessionId, shortId, folder, dialog));
        return tasks.Ask(taskId, ScreenQuestion.Text(dialog, Maybe<string>.None), TaskComment.DeskbarAuthor, ScreenQuestion.Labels(dialog))
            .TapError(_ => asked = asked.Remove(taskId))
            .Tap(() => trace($"screen question: {taskId} asks about the dialog on {shortId}: {string.Join(" / ", dialog.Options)}"))
            .TapError(e => trace($"screen question: {taskId} not asked about {shortId}: {e}"))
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
        // A Deskbar window opened on the session since the ask (review of the branch): the hidden attach would take the
        // session from it, so the answer is the person's to give there.
        if (windowOpen(task.Value)) return Result.Failure("A Deskbar window is open on this session: answer the question there.");
        carrying = carrying.Add(taskId);
        trace($"screen question: {taskId} picked \"{where.Dialog.Options[chosen.Value]}\" on {where.ShortId}");
        _ = Carry(taskId, where, chosen.Value);
        return Result.Success();
    }

    async Task Carry(Guid taskId, Asked where, int target)
    {
        try
        {
            var outcome = await Task.Run(() => Press(where, target));
            // Back on the UI thread (the click's synchronization context), where TaskService is used.
            asked = asked.Remove(taskId);
            if (outcome.IsSuccess)
            {
                Settle(taskId, ScreenQuestion.Pressed(where.Dialog.Options[target]));
                trace($"screen question: {taskId} pressed \"{where.Dialog.Options[target]}\" on {where.ShortId}{(outcome.Value.HasValue ? ", and another dialog came up" : "")}");
                // The account picker's confirm, or any dialog that follows: asked at once, as its own question.
                if (outcome.Value.TryGetValue(out var following)) Ask(taskId, where.SessionId, where.ShortId, where.Folder, following);
            }
            else
            {
                trace($"screen question: {taskId} not pressed on {where.ShortId}: {outcome.Error}");
                Settle(taskId, outcome.Error == ScreenQuestion.Gone ? ScreenQuestion.Gone : ScreenQuestion.NotPressed(outcome.Error));
                NotAnswered?.Invoke(where.SessionId);
            }
        }
        catch (Exception e)
        {
            asked = asked.Remove(taskId);
            trace($"screen question: {taskId} not pressed on {where.ShortId}: {e.Message}");
            Settle(taskId, ScreenQuestion.NotPressed(e.Message));
            NotAnswered?.Invoke(where.SessionId);
        }
        finally
        {
            carrying = carrying.Remove(taskId);
        }
    }

    // Off the UI thread: the steps of the header. Success: the dialog is gone, with the next dialog on the screen if one came
    // up; failure: why not (ScreenQuestion.Gone when the dialog had changed before anything was pressed).
    async Task<Result<Maybe<ScreenDialog>>> Press(Asked where, int target)
    {
        var before = await Dialog(where.ShortId);
        if (!before.TryGetValue(out var first) || !first.SameAs(where.Dialog)) return Result.Failure<Maybe<ScreenDialog>>(ScreenQuestion.Gone);
        var opened = attach(where.ShortId, where.Folder.Length > 0 ? where.Folder : null);
        if (opened.IsFailure) return Result.Failure<Maybe<ScreenDialog>>($"the session could not be attached to ({opened.Error}).");
        using (var terminal = opened.Value)
        {
            await Task.Delay(AttachSettle);
            // Every decision below is taken on a screen read AFTER the attach (review of the branch): the cursor may have
            // moved since the click (another client), and Enter must never go out on a cursor read before it.
            var presses = 0;
            while (true)
            {
                var read = await Settled(where.ShortId, first);
                if (read.IsFailure) return Result.Failure<Maybe<ScreenDialog>>(read.Error);
                if (read.Value.StepToward(target).TryGetValue(out var key))
                {
                    if (presses++ >= MaxPresses) return Result.Failure<Maybe<ScreenDialog>>("the cursor did not reach the answer.");
                    terminal.Send(key);
                    await Task.Delay(PressSettle);
                    continue;
                }
                break;
            }
            terminal.Send(ScreenDialog.Enter);
            await Task.Delay(AfterEnter);
        }
        var after = await Dialog(where.ShortId);
        return after.TryGetValue(out var shown) && shown.SameAs(first)
            ? Result.Failure<Maybe<ScreenDialog>>("Enter was pressed, but the question is still on the screen.")
            : Result.Success(after);
    }

    // The dialog where its cursor has come to rest: two reads PressSettle apart that agree on the cursor (review of the
    // branch: a key slower than PressSettle would otherwise look lost and be pressed twice, and a cursor still moving would
    // take Enter onto the next option). A failure when the question is not the one asked any more, or never settles.
    async Task<Result<ScreenDialog>> Settled(string shortId, ScreenDialog asked)
    {
        var last = Maybe<ScreenDialog>.None;
        for (var reads = 0; reads < MaxPresses; reads++)
        {
            if (!(await Dialog(shortId)).TryGetValue(out var now) || !now.SameAs(asked))
                return Result.Failure<ScreenDialog>("the question changed on the screen while the cursor moved.");
            if (last.TryGetValue(out var before) && before.Selected == now.Selected) return now;
            last = now;
            await Task.Delay(PressSettle);
        }
        return Result.Failure<ScreenDialog>("the cursor did not come to rest.");
    }

    async Task<Maybe<ScreenDialog>> Dialog(string shortId)
    {
        var screen = await readScreen(shortId);
        return screen.IsSuccess ? ScreenDialog.Of(screen.Value) : Maybe<ScreenDialog>.None;
    }

    void Settle(Guid taskId, string line)
    {
        if (tasks.Board.Tasks.TryFirst(t => t.Id == taskId) is { HasValue: true } found && ScreenQuestion.Asks(found.Value))
            tasks.SettleQuestion(new Settlement(taskId, found.Value.Question.Value, line, []));
        else tasks.Note(taskId, line);
    }
}
