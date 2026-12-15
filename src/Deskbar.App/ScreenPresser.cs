using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// PRESSES AN ANSWER IN A DIALOG ONLY THE SCREEN SHOWS, in a background session of this PC (Deskbar task bf518019; what a
// dialog looks like on the screen is in Core's ScreenDialog). Taken out of ScreenQuestions for Deskbar task a1580e20, so
// the same press serves two callers:
//   * ScreenQuestions on this PC, for a session of its own (a person's click on the task's answer button), and
//   * HostedSessionActs on a server, for the ScreenPress act a client sends when its person clicks for a session the
//     server hosts. The server has no task for it; the client asked the question and settles it with the answer.
//
// The steps, all off the UI thread:
//   1. the screen is read again; a dialog with other options, or none, means it was answered or changed meanwhile: nothing
//      is pressed, and the failure is ScreenQuestion.Gone;
//   2. a hidden `claude attach` is opened and given AttachSettle (it replays the chat first, and a key sent before the
//      session takes input is lost, as ModeSwitch measured);
//   3. one arrow key at a time toward the option picked, the screen read after each (ScreenDialog.StepToward), at most
//      MaxPresses, and never two in a row that leave the cursor where it was (LostPresses); then Enter, only once two reads PressSettle apart agree the cursor rests on the option (Settled);
//   4. after AfterEnter the attach is closed and the screen read once more: the same dialog still up means the press did
//      not take (a failure); anything else is a success carrying that screen, where the caller looks for a dialog that
//      followed (the account picker's confirm).
public sealed class ScreenPresser(Func<string, Task<Result<string>>> readScreen, Func<string, string?, Result<IAttachedTerminal>> attach)
{
    /// <summary>How long after the attach before the first key: the chat's replay, then the session's input (ModeSwitch).</summary>
    public static readonly TimeSpan AttachSettle = TimeSpan.FromSeconds(4);

    /// <summary>How long after a key before the screen is read again.</summary>
    public static readonly TimeSpan PressSettle = TimeSpan.FromMilliseconds(800);

    /// <summary>How long after Enter before the attach is closed and the screen read: a confirm takes a moment to draw.</summary>
    public static readonly TimeSpan AfterEnter = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long a client waits for a server's press (HostedActSender.ScreenSeat): the attach, every key with the reads that
    /// settle it (each a `claude logs` of a few seconds), Enter and the read after it, with room for a loaded server. A press
    /// that outlives it is still refused a twin on the server (HostedSessionActs.ScreenPress).
    /// </summary>
    public static readonly TimeSpan Longest = TimeSpan.FromMinutes(4);

    /// <summary>The most arrow keys one answer may take: options plus a few lost presses.</summary>
    const int MaxPresses = 8;

    /// <summary>How long the cursor must stay on the answer before Enter (see Press).</summary>
    static readonly TimeSpan ConfirmWait = TimeSpan.FromSeconds(2);

    /// <summary>How many keys in a row may leave the cursor where it was before the press gives up (see Press).</summary>
    const int LostPresses = 1;

    /// <summary>
    /// Presses <paramref name="pick"/> in the dialog on the screen of the session <paramref name="shortId"/> (the steps of the
    /// header). Success: the dialog is gone, with the screen as it is after the press; failure: why not, ScreenQuestion.Gone
    /// when the dialog had changed before anything was pressed. Run it off the UI thread.
    /// </summary>
    public async Task<Result<string>> Press(string shortId, string folder, ScreenPick pick)
    {
        var before = await Dialog(shortId);
        if (!before.TryGetValue(out var first) || !pick.On(first)) return Result.Failure<string>(ScreenQuestion.Gone);
        var opened = attach(shortId, folder.Length > 0 ? folder : null);
        if (opened.IsFailure) return Result.Failure<string>($"the session could not be attached to ({opened.Error}).");
        using (var terminal = opened.Value)
        {
            await Task.Delay(AttachSettle);
            // Every decision below is taken on a screen read AFTER the attach (review of task bf518019's branch): the cursor
            // may have moved since the click (another client), and Enter must never go out on a cursor read before it.
            var presses = 0;
            // Presses in a row after which the cursor read did not move (Deskbar task b3d41bb0). One is a key the session
            // dropped and is pressed again; a second means the screen is not read the way it is drawn, and every further
            // key would move the real cursor somewhere nobody sees, so the press stops there.
            var still = 0;
            var last = Maybe<int>.None;
            while (true)
            {
                var read = await Settled(shortId, first);
                if (read.IsFailure) return Result.Failure<string>(read.Error);
                still = last.TryGetValue(out var was) && was == read.Value.Selected ? still + 1 : 0;
                if (still > LostPresses) return Result.Failure<string>("the cursor did not move on the screen as the keys were pressed.");
                if (read.Value.StepToward(pick.Target).TryGetValue(out var key))
                {
                    if (presses++ >= MaxPresses) return Result.Failure<string>("the cursor did not reach the answer.");
                    terminal.Send(key);
                    last = read.Value.Selected;
                    await Task.Delay(PressSettle);
                    continue;
                }
                // On the answer: read once more after ConfirmWait before Enter (review of task b3d41bb0's branch). A screen
                // read that lags a key behind, steady for both of Settled's reads, would otherwise let one key too many go
                // out and Enter land on the option after the one picked; the later read shows where the cursor really is,
                // and the loop goes on from there.
                await Task.Delay(ConfirmWait);
                var confirm = await Settled(shortId, first);
                if (confirm.IsFailure) return Result.Failure<string>(confirm.Error);
                if (confirm.Value.Selected == pick.Target) break;
                last = Maybe<int>.None;
            }
            terminal.Send(ScreenDialog.Enter);
            await Task.Delay(AfterEnter);
        }
        // A screen that cannot be read after Enter counts as one with no dialog on it, as it did before the press moved here:
        // the press went out, and the waiting watch reads the screen again if the session still waits.
        var after = (await readScreen(shortId)).GetValueOrDefault("");
        return ScreenDialog.Of(after).TryGetValue(out var shown) && shown.SameAs(first)
            ? Result.Failure<string>("Enter was pressed, but the question is still on the screen.")
            : Result.Success(after);
    }

    // The dialog where its cursor has come to rest: two reads PressSettle apart that agree on the cursor (review of task
    // bf518019's branch: a key slower than PressSettle would otherwise look lost and be pressed twice, and a cursor still
    // moving would take Enter onto the next option). A failure when the question is not the one asked any more, or never
    // settles.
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
}
