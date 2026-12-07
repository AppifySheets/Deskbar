using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// SWITCHING A RUNNING SESSION'S PERMISSION MODE FROM THE TASK'S PAGE (Deskbar task 423db406). Claude Code has no command
// that changes a live session's mode: `claude --bg --resume <id> --permission-mode plan` on a running background session
// starts a COPY of it under a new id (measured 2026-12-06, Claude Code 2.1.337), and the mode is not a setting a file holds.
// What does work is what a person does in the terminal: Shift+Tab. So Deskbar attaches to the session out of sight
// (`claude attach <short id>`, its input a pipe, no window; the app's ClaudeAttach), presses Shift+Tab, reads the footer the
// session draws, and presses again until the footer shows the mode picked. Measured the same day on throwaway background
// sessions: the switch takes at once, mid-turn too, and the session's process stays the same (same pid, no restart).
//
// THE LOOP READS, IT DOES NOT COUNT. The cycle's length depends on how the session was started (bypass is in it only with
// --allow-dangerously-skip-permissions) and a later Claude Code may change its order, so no number of presses is worked
// out in advance. Each press waits for a footer that differs from the one before (a turn in flight redraws the old footer
// too, so "a new footer" alone would read a stale one), then lets the drawing settle and takes the last footer. Back at
// the mode it started from, the mode picked is not in the cycle: the session was started without bypass, or the mode is
// one Shift+Tab never reaches.
//
// A PRESS THAT SHOWED NOTHING (review of the branch). The first measured attach sent its key before the session took input
// and nothing happened, so a press with no new footer in PressWait is pressed again, at most LostPresses times in a row.
// But it may only have been slow, and then both presses land: the session goes one mode further than the footer the loop
// read. So once any press was pressed again, reaching the mode picked is checked once more after PressWait, and the loop
// goes on from whatever the session shows then; and "back at the start" is not taken as "not in the cycle", since a double
// step can skip past the mode picked.
//
// THE FIRST FOOTER (review of the branch). Attach replays the session's chat before it draws its prompt and footer, and a
// chat can hold the very words of a footer (a session working on this code prints them). The first footer is read only
// once FirstLook has passed since the attach and the output has gone quiet, and it is the LAST footer of that output, which
// is the one drawn under the prompt. Text a turn streams later can still hold such words; the session's next hook puts
// the right mode on the page again (TaskService.ModeHeard).
//
// NEVER INTO A DIALOG (review of the branch). Shift+Tab in a permission dialog picks one of its answers. The app refuses to
// start a switch while a question waits (ClaudeTaskActions.ModeQuestionWaits), and a question can still come up while the
// loop presses, mid-turn: `questionUp` (the session's hooks said a dialog opened since the switch began) is asked before
// every press, and the loop stops at once when it says yes.
//
// ONE WINDOW PER SESSION. Claude Code lets one terminal attach at a time, and a second attach closes the first window
// ("Session opened in another window", measured). The owner chose on 2026-12-07 ("A, and leave an open window alone"):
// while a Deskbar terminal window is open on the session the page does not switch, and says to press Shift+Tab there
// (ClaudeTaskActions.ModeOf). This loop is never started then.
public interface IAttachedTerminal : IDisposable
{
    /// <summary>Everything the attached session has printed so far, escape codes included.</summary>
    string Output { get; }

    /// <summary>Sends keys to the session, as typed.</summary>
    void Send(string keys);
}

/// <summary>
/// How a switch ended: the mode it reached, or why not; and in both cases the last mode the session's footer showed, none
/// when it showed none. A failure after some presses took leaves the session in that last mode, which the page then shows.
/// </summary>
public sealed record ModeSwitchEnd(Result<SessionMode> Outcome, Maybe<SessionMode> Last);

public static class ModeSwitch
{
    /// <summary>Shift+Tab as a terminal sends it (CSI Z, "back tab").</summary>
    public const string ShiftTab = "\u001b[Z";

    /// <summary>How long the session gets to draw its first footer after the attach: it prints the whole chat first.</summary>
    public static readonly TimeSpan FirstFooterWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long after the attach before the first footer is read: the footer comes about 2 s in, after the chat's replay
    /// (measured), and a footer's words inside that chat must not be taken for it (see the header).
    /// </summary>
    public static readonly TimeSpan FirstLook = TimeSpan.FromSeconds(3);

    /// <summary>
    /// How long after the first footer before the first press. The measured attach that pressed at once changed nothing; one
    /// that waited 4 s from the start did, so FirstLook and this together wait that long.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

    /// <summary>How long one press gets to show a new footer before it is taken as lost and pressed again.</summary>
    public static readonly TimeSpan PressWait = TimeSpan.FromSeconds(3);

    /// <summary>How quiet the output must stay after a new footer before it is read as the mode (one redraw takes ~10 ms).</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    // How often the output is looked at while waiting.
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    // Presses at most: five modes in the longest cycle measured, twice round with room for lost presses. Bounded, so a
    // session that draws something unexpected never has Deskbar pressing for ever.
    const int MaxPresses = 12;

    // A press that showed nothing is pressed again this many times in a row, then the switch gives up.
    const int LostPresses = 2;

    /// <summary>
    /// Presses Shift+Tab in the attached session until its footer shows <paramref name="wanted"/>. A failure says why in
    /// words for the task's thread. <paramref name="delay"/> waits (Task.Delay in the app, nothing in the tests);
    /// <paramref name="questionUp"/> says a dialog came up in the session since the switch began (see the header).
    /// </summary>
    public static async Task<ModeSwitchEnd> To(IAttachedTerminal terminal, SessionMode wanted, Func<TimeSpan, Task> delay,
        Func<bool>? questionUp = null)
    {
        await delay(FirstLook);
        var first = await FooterWithin(terminal, 0, Maybe<SessionMode>.None, FirstFooterWait, delay);
        if (first.HasNoValue)
            return Failed($"the session drew no mode line within {(FirstLook + FirstFooterWait).TotalSeconds:0} s of attaching, "
                          + "so Deskbar could not tell its mode", Maybe<SessionMode>.None);
        var start = first.Value;
        if (start == wanted) return new ModeSwitchEnd(start, start);
        await delay(Settle);

        var current = start;
        var presses = 0;
        var lost = 0;
        var pressedAgain = false;
        while (presses < MaxPresses)
        {
            if (questionUp?.Invoke() == true)
                return Failed($"a question came up in the session, so Deskbar stopped pressing Shift+Tab; it is in {Lower(current)} mode", current);
            var mark = terminal.Output.Length;
            terminal.Send(ShiftTab);
            presses++;
            var next = await FooterWithin(terminal, mark, current, PressWait, delay);
            if (next.HasNoValue)
            {
                if (++lost > LostPresses)
                    return Failed($"the session did not answer Shift+Tab; it is in {Lower(current)} mode", current);
                pressedAgain = true;
                continue;
            }
            lost = 0;
            current = next.Value;
            if (current == wanted)
            {
                if (!pressedAgain) return new ModeSwitchEnd(current, current);
                // A press taken as lost may land late: look again once it has had its time, and go on from there.
                var mark2 = terminal.Output.Length;
                var late = await FooterWithin(terminal, mark2, current, PressWait, delay);
                if (late.HasNoValue) return new ModeSwitchEnd(current, current);
                current = late.Value;
                pressedAgain = false;
                continue;
            }
            // All the way round, every press taken: what was picked is not in this session's cycle.
            if (current == start && !pressedAgain)
                return Failed(wanted == SessionMode.Bypass
                    ? "bypass permissions is not in this session's Shift+Tab cycle: it was started before Deskbar offered it. "
                      + "A session Deskbar starts from now on has it"
                    : $"{Lower(wanted)} is not in this session's Shift+Tab cycle", current);
        }
        return Failed($"Shift+Tab was pressed {MaxPresses} times without reaching {Lower(wanted)}; the session is in {Lower(current)} mode", current);
    }

    static ModeSwitchEnd Failed(string why, Maybe<SessionMode> last) => new(Result.Failure<SessionMode>(why), last);

    static string Lower(SessionMode mode) => SessionModes.Name(mode).ToLowerInvariant();

    // The mode of a footer printed after `from` that is not `other`, once the output has stayed quiet for Quiet, or none
    // when no such footer came within `within`. The LAST footer of the settled output is read, not the first new one: a
    // redraw of the old footer can come before the key's.
    static async Task<Maybe<SessionMode>> FooterWithin(IAttachedTerminal terminal, int from, Maybe<SessionMode> other, TimeSpan within,
        Func<TimeSpan, Task> delay)
    {
        var waited = TimeSpan.Zero;
        while (waited <= within)
        {
            if (NewFooter(terminal, from, other).HasValue)
            {
                // Seen: wait until the drawing stops, then read the last footer.
                var length = terminal.Output.Length;
                await delay(Quiet);
                while (terminal.Output.Length != length && waited <= within + within)
                {
                    length = terminal.Output.Length;
                    await delay(Quiet);
                    waited += Quiet;
                }
                return NewFooter(terminal, from, other);
            }
            await delay(Poll);
            waited += Poll;
        }
        return Maybe<SessionMode>.None;
    }

    static Maybe<SessionMode> NewFooter(IAttachedTerminal terminal, int from, Maybe<SessionMode> other)
    {
        var output = terminal.Output;
        return SessionModes.FooterIn(output[Math.Min(from, output.Length)..]).Where(mode => other.HasNoValue || mode != other.Value);
    }
}
