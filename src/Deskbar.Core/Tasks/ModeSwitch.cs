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
// too, so "a new footer" alone would read a stale one), then lets the drawing settle and takes the last footer. A press
// that changes nothing in PressWait is pressed again, at most twice: the first measured attach sent its key before the
// session took input and nothing happened. Back at the mode it started from, the mode picked is not in the cycle: the
// session was started without bypass, or the mode is one Shift+Tab never reaches.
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

public static class ModeSwitch
{
    /// <summary>Shift+Tab as a terminal sends it (CSI Z, "back tab").</summary>
    public const string ShiftTab = "\u001b[Z";

    /// <summary>How long the session gets to draw its first footer after the attach: it prints the whole chat first.</summary>
    public static readonly TimeSpan FirstFooterWait = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long after the first footer before the first press. The measured attach that pressed at once changed nothing; one
    /// that waited 4 s from the start did. The footer comes about 2 s in, so a further second covers the rest.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(1);

    /// <summary>How long one press gets to show a new footer before it is taken as lost and pressed again.</summary>
    public static readonly TimeSpan PressWait = TimeSpan.FromSeconds(3);

    /// <summary>How quiet the output must stay after a new footer before it is read as the mode (one redraw takes ~10 ms).</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    // How often the output is looked at while waiting.
    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(100);

    // Presses at most: five modes in the longest cycle measured, plus a lost press or two. Bounded, so a session that draws
    // something unexpected never has Deskbar pressing for ever.
    const int MaxPresses = 9;

    // A press that showed nothing is pressed again this many times in a row, then the switch gives up.
    const int LostPresses = 2;

    /// <summary>
    /// Presses Shift+Tab in the attached session until its footer shows <paramref name="wanted"/>, and answers the mode it
    /// ends in. A failure says why in words for the task's thread. <paramref name="delay"/> waits (Task.Delay in the app, a
    /// fake clock in the tests).
    /// </summary>
    public static async Task<Result<SessionMode>> To(IAttachedTerminal terminal, SessionMode wanted, Func<TimeSpan, Task> delay)
    {
        var first = await FooterWithin(terminal, 0, Maybe<SessionMode>.None, FirstFooterWait, delay);
        if (first.HasNoValue)
            return Result.Failure<SessionMode>("the session drew no mode line within "
                                               + $"{FirstFooterWait.TotalSeconds:0} s of attaching, so Deskbar could not tell its mode");
        var start = first.Value;
        if (start == wanted) return start;
        await delay(Settle);

        var current = start;
        var presses = 0;
        var lost = 0;
        while (presses < MaxPresses)
        {
            var mark = terminal.Output.Length;
            terminal.Send(ShiftTab);
            presses++;
            var next = await FooterWithin(terminal, mark, current, PressWait, delay);
            if (next.HasNoValue)
            {
                if (++lost > LostPresses)
                    return Result.Failure<SessionMode>($"the session did not answer Shift+Tab; it is still in {SessionModes.Name(current).ToLowerInvariant()} mode");
                continue;
            }
            lost = 0;
            current = next.Value;
            if (current == wanted) return current;
            // All the way round: what was picked is not in this session's cycle.
            if (current == start)
                return Result.Failure<SessionMode>(wanted == SessionMode.Bypass
                    ? "bypass permissions is not in this session's Shift+Tab cycle: it was started before Deskbar offered it. "
                      + "A session Deskbar starts from now on has it"
                    : $"{SessionModes.Name(wanted).ToLowerInvariant()} is not in this session's Shift+Tab cycle");
        }
        return Result.Failure<SessionMode>($"Shift+Tab was pressed {MaxPresses} times without reaching {SessionModes.Name(wanted).ToLowerInvariant()}; "
                                           + $"the session is in {SessionModes.Name(current).ToLowerInvariant()} mode");
    }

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
