using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// SWITCHING A RUNNING SESSION'S MODEL FROM THE TASK'S PAGE (Deskbar task 86347515), through the hidden `claude attach` the mode
// switch uses (ModeSwitch, IAttachedTerminal). Measured 2026-12-22 on IT-PC094 with Claude Code 2.1.355 on throwaway background
// sessions:
//
//   * `/model sonnet` switches the session, but it also writes "model": "sonnet" into the user's settings.json ("saved as your
//     default for new sessions"). A pick on one task must not change what every new session of the person runs on, so the
//     alias form is never typed.
//   * `/model` alone opens a picker whose footer offers "s to use this session only". That switches this session, leaves
//     settings.json alone, AND puts the alias in the job's saved options (respawnFlags "--model haiku"), so the session
//     keeps the model when it is stopped and woken, and follows the alias to later versions.
//   * When the conversation is cached, "Switch model?" follows, with "Yes, switch to …" under the cursor and "enter to confirm".
//     The whole conversation is read again by the new model; the menu's tooltip says so before the click.
//   * In the middle of a turn it works the same: the turn goes on, its next call on the new model. Picking the model the
//     session is on already is harmless, and moves one on an older version to the newest.
//   * A background session repaints its whole screen at every key, so the last frame (ScreenText.Rows) is the screen.
//
// THE LOOP READS, IT DOES NOT COUNT, as ModeSwitch has it: the rows differ between plans and versions, so the row is found by its
// name and the cursor is read again after every arrow. "s" is pressed only while the footer offers it for this session only: a
// Claude Code without that key would have to save the pick as the default, and then nothing is changed.
//
// NEVER INTO SOMEONE ELSE'S DIALOG. A permission question can come up while a turn runs. `questionUp` (the hooks' word) is asked
// before every key, and each key also needs its own picture on the last frame: arrows and "s" the picker, Enter the
// confirmation that names the model picked. Leaving early closes what this opened with Esc, and only while it is on the
// screen, because an Esc with nothing open would stop Claude's turn.
public static class ModelSwitch
{
    const string Command = "/model";
    const string Enter = "\r";
    const string Escape = "\u001b";
    const string Up = "\u001b[A";
    const string Down = "\u001b[B";
    const char Backspace = '\u007f';
    const string ThisSessionOnly = "s";

    // The words this reads on the screen (see the header).
    const string PickerTitle = "Select model";
    const string ThisSessionFooter = "s to use this session only";
    const string PickerFooter = "to navigate";
    const string ConfirmTitle = "Switch model?";

    /// <summary>After the attach, before the first key: a key sent before the session takes input is lost (ModeSwitch).</summary>
    public static readonly TimeSpan AttachSettle = TimeSpan.FromSeconds(4);

    /// <summary>Between the command and its Enter, so the command menu has drawn the match Enter picks.</summary>
    public static readonly TimeSpan TypeSettle = TimeSpan.FromMilliseconds(700);

    /// <summary>How long one key gets to show on the screen.</summary>
    public static readonly TimeSpan KeyWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a caller waits for the whole of it: the settle, the keys, and a server's `claude agents` read on top for a
    /// hosted session (HostedActSender).
    /// </summary>
    public static readonly TimeSpan Longest = TimeSpan.FromSeconds(120);

    static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(200);

    // Arrow presses at most: twice the rows the longest picker is likely to have. Bounded, so a screen drawn another way never
    // has Deskbar pressing for ever.
    const int MaxPresses = 20;

    // Arrows in a row that moved nothing before this gives up.
    const int MaxLost = 2;

    // The picker can take longer than a key: a busy session draws it when it gets to it. One that came after this gave up would
    // stay open in the session.
    static readonly TimeSpan PickerWait = TimeSpan.FromSeconds(15);

    /// <summary>The refusal when a question waits in the session: no key goes in, since a key would answer it.</summary>
    public const string QuestionWaits = "a question waits in the session: answer it first";

    /// <summary>One row of the picker: the model's name as it stands there, and whether the cursor is on it.</summary>
    public sealed record Row(string Name, bool Cursor);

    // "  ❯ 4.  Sonnet 5.6 ✔           Most efficient for simpler tasks": the cursor, the number, the name, the tick of the model
    // in force, then two blanks or more before the description.
    static readonly Regex RowLine = new(@"^\s*(?<cursor>❯)?\s*\d+\.\s+(?<name>\S.*?)(?:\s+✔)?(?:\s{2,}.*)?$", RegexOptions.Compiled);

    /// <summary>
    /// The picker's rows on the last frame of <paramref name="output"/>, top to bottom, or none while the picker is not (or not
    /// fully) drawn: its title, a cursor and its footer must all be there.
    /// </summary>
    public static Maybe<IReadOnlyList<Row>> PickerIn(string output)
    {
        var screen = ScreenText.Rows(output);
        var title = screen.ToList().FindLastIndex(row => row.Trim() == PickerTitle);
        if (title < 0) return Maybe<IReadOnlyList<Row>>.None;
        var picker = screen.Skip(title + 1).ToList();
        if (!picker.Any(row => row.Contains(PickerFooter, StringComparison.Ordinal))) return Maybe<IReadOnlyList<Row>>.None;
        var rows = picker.Select(row => RowLine.Match(row)).Where(m => m.Success)
            .Select(m => new Row(m.Groups["name"].Value, m.Groups["cursor"].Success)).ToList();
        return rows.Any(row => row.Cursor) ? rows : Maybe<IReadOnlyList<Row>>.None;
    }

    /// <summary>
    /// Puts the attached session on the newest model of <paramref name="wanted"/>'s family, for this session only, and answers
    /// its name ("Sonnet 5.6"). A failure says why in words for the task's thread. Run it off the UI thread; the caller
    /// disposes the terminal. <paramref name="delay"/> waits (Task.Delay in the app, nothing in the tests).
    /// </summary>
    public static async Task<Result<string>> To(IAttachedTerminal terminal, ModelChoice wanted, Func<TimeSpan, Task> delay, Func<bool>? questionUp = null)
    {
        bool Question() => questionUp?.Invoke() == true;
        var screen = new Screen(terminal, delay);
        await delay(AttachSettle);
        if (Question() || SessionRemoteControl.DialogAtEnd(terminal.Output)) return Result.Failure<string>(QuestionWaits);
        terminal.Send(Command);
        await delay(TypeSettle);
        // Enter only with "/model" itself highlighted in the command menu. A permission question that came up meanwhile, or
        // words somebody had left in the prompt, show no such row, and an Enter there would answer or send them.
        var typed = await screen.Until(Typed, KeyWait);
        if (typed.HasNoValue || Question())
        {
            // The command does not stay behind in the prompt, where it would run into the next comment. Backspace answers
            // no question, so it is safe whatever is on the screen now.
            terminal.Send(new string(Backspace, Command.Length));
            return Result.Failure<string>(Question() ? QuestionWaits : "the session did not take the /model command");
        }
        terminal.Send(Enter);

        var switched = await Pick(terminal, screen, wanted, Question);
        if (switched.IsFailure) await Close(terminal, screen, Question);
        return switched;
    }

    // What this opened is closed again. The second Esc only when the first led from the confirmation back to the picker: with
    // nothing open, an Esc stops Claude's turn, and a slow first one must not be followed by another.
    static async Task Close(IAttachedTerminal terminal, Screen screen, Func<bool> question)
    {
        if (!(await screen.Until(Ours, KeyWait)).TryGetValue(out var open) || question()) return;
        terminal.Send(Escape);
        if (!Titled(open, ConfirmTitle)) return;
        if ((await screen.Until(output => !Titled(output, ConfirmTitle), KeyWait)).TryGetValue(out var after) && Ours(after) && !question())
            terminal.Send(Escape);
    }

    static async Task<Result<string>> Pick(IAttachedTerminal terminal, Screen screen, ModelChoice wanted, Func<bool> question)
    {
        var shown = await screen.Until(output => PickerIn(output).HasValue, PickerWait);
        var target = "";
        var lost = 0;
        for (var presses = 0; ; presses++)
        {
            if (!shown.TryGetValue(out var picker) || !PickerIn(picker).TryGetValue(out var rows))
                return Result.Failure<string>("the session did not show Claude Code's list of models");
            // The family's newest version: a session on an older one can have a row of its own beside it.
            var best = rows.Select((row, at) => (row.Name, At: at)).Where(row => SessionModels.IsOf(wanted, row.Name))
                .OrderByDescending(row => VersionOf(row.Name)).ToList();
            if (best.Count == 0) return Result.Failure<string>($"Claude Code does not offer {wanted.Name} in this session");
            target = best[0].Name;
            var cursor = CursorOf(rows);
            if (cursor == best[0].At)
            {
                // Not offered: an older Claude Code, where the only pick is one that becomes the person's default (see the header).
                if (!ScreenText.Rows(picker).Any(row => row.Contains(ThisSessionFooter, StringComparison.Ordinal)))
                    return Result.Failure<string>("this version of Claude Code can only change the default model for every new session, so nothing was changed");
                break;
            }
            if (presses >= MaxPresses || lost >= MaxLost) return Result.Failure<string>($"the cursor did not reach {target}");
            if (question()) return Result.Failure<string>(QuestionWaits);
            terminal.Send(best[0].At > cursor ? Down : Up);
            var moved = await screen.Until(output => PickerIn(output).TryGetValue(out var now) && CursorOf(now) != cursor, KeyWait);
            // A key that moved nothing was lost: it is pressed again, twice in a row at most (MaxLost).
            lost = moved.HasValue ? 0 : lost + 1;
            shown = moved.HasValue ? moved : await screen.Until(output => PickerIn(output).HasValue, KeyWait);
        }

        if (question()) return Result.Failure<string>(QuestionWaits);
        terminal.Send(ThisSessionOnly);
        var unsaid = Result.Failure<string>($"the session did not say it switched to {target}");
        // One screen decides: Enter goes in only on the very screen that shows the confirmation, never because the switch
        // has "not landed yet". On the picker an Enter would save the pick as the person's default.
        if (!(await screen.Until(output => Confirming(output, target) || Landed(output, target), KeyWait)).TryGetValue(out var answer)) return unsaid;
        if (!Confirming(answer, target)) return target;
        if (question()) return Result.Failure<string>(QuestionWaits);
        terminal.Send(Enter);
        return (await screen.Until(output => Landed(output, target), KeyWait)).HasValue ? target : unsaid;
    }

    static int CursorOf(IReadOnlyList<Row> rows) => rows.ToList().FindIndex(row => row.Cursor);

    // "  ❯ /model        Switch model (currently Haiku 5.5)": the command menu's highlighted row, which is what Enter runs. An
    // earlier /model in the chat ("❯ /model") has no description behind it.
    static readonly Regex TypedRow = new(@"^\s*❯\s+/model\s{2,}\S", RegexOptions.Compiled);

    static bool Typed(string output) => ScreenText.Rows(output).Any(row => TypedRow.IsMatch(row));

    // The confirmation, asking about the model picked, with the cursor on its Yes.
    static bool Confirming(string output, string target) =>
        Titled(output, ConfirmTitle)
        && ScreenText.Rows(output).Any(row => row.Contains($"❯ 1. Yes, switch to {target}", StringComparison.Ordinal));

    // Nothing of this open any more, and the newest "Set model to" in the chat names the model picked.
    static bool Landed(string output, string target) =>
        !Ours(output)
        && ScreenText.Rows(output).LastOrDefault(row => row.Contains("Set model to ", StringComparison.Ordinal)) is { } said
        && said.Contains($"Set model to {target}", StringComparison.Ordinal);

    // The picker or its confirmation is on the screen.
    static bool Ours(string output) => Titled(output, PickerTitle) || Titled(output, ConfirmTitle);

    // A dialog of this title is on the screen, with a dialog's footer under it.
    static bool Titled(string output, string title) =>
        ScreenText.Rows(output) is var rows
        && rows.ToList().FindLastIndex(row => row.Trim() == title) is >= 0 and var at
        && rows.Skip(at).Any(row => row.Contains("esc to cancel", StringComparison.OrdinalIgnoreCase));

    static Version VersionOf(string name) =>
        Version.TryParse(name.Split(' ').ElementAtOrDefault(1) is { } number ? number.Contains('.') ? number : number + ".0" : "0.0", out var version)
            ? version
            : new Version(0, 0);

    // THE SCREEN, ONLY EVER A WHOLE ONE. The attach's output arrives in chunks, so a read can end in the middle of a repaint, and
    // a frame cut short looks like a screen where the dialog is gone. A turn under way repaints by itself all the time, so
    // waiting for the output to go quiet could wait for ever. So: output that did not grow since the last poll is read to its
    // end, and output that did is read up to where its last repaint begins, which leaves the finished one before it.
    sealed class Screen(IAttachedTerminal terminal, Func<TimeSpan, Task> delay)
    {
        const string Home = "\u001b[H";
        int length = -1;

        /// <summary>The first whole screen within <paramref name="wait"/> that shows what is asked, or none.</summary>
        public async Task<Maybe<string>> Until(Func<string, bool> shows, TimeSpan wait)
        {
            for (var waited = TimeSpan.Zero; waited < wait; waited += Poll)
            {
                await delay(Poll);
                var output = terminal.Output;
                var whole = output.Length == length ? output : output[..Math.Max(0, output.LastIndexOf(Home, StringComparison.Ordinal))];
                length = output.Length;
                if (shows(whole)) return whole;
            }
            return Maybe<string>.None;
        }
    }
}
