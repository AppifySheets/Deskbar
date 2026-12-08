using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// A SESSION'S PERMISSION MODE, AS CLAUDE CODE SHOWS IT (Deskbar task 423db406; the owner: "print session mode as with
// terminal/vscode and allow switching, auto, manual, bypass, etc."; look A picked on 2026-12-07: the terminal's footer line
// under the page's comment box, opening a menu; task afeee4ef, 2026-12-08, made it a pill: see Label and Pill).
//
// Claude Code's terminal prints the mode under its prompt, and this file holds the one list of modes and their words, so
// the page's pill, its menu and the switch that reads the terminal agree. Measured on 2026-12-06 with Claude Code 2.1.337,
// throwaway background sessions on haiku:
//
//   * THE FOOTER. `claude attach <short id>` redraws the whole footer line on every change, escape codes around it:
//       "⏸ manual mode on", "⏵⏵ accept edits on (shift+tab to cycle)", "⏸ plan mode on (shift+tab to cycle)",
//       "⏵⏵ auto mode on (shift+tab to cycle)", "⏵⏵ bypass permissions on (shift+tab to cycle)".
//     Read with the escape codes taken out (FooterIn), the last such line is the mode the session is in.
//   * THE SETTING'S NAMES. Hooks carry it as permission_mode and the transcript as {"type":"permission-mode",
//     "permissionMode":...}: default (manual), acceptEdits, plan, auto, bypassPermissions, dontAsk (FromSetting).
//   * THE CYCLE. Shift+Tab steps auto, manual, accept edits, plan, then bypass permissions only when the session was started
//     with --allow-dangerously-skip-permissions (ClaudeStart.BypassInCycle), then auto again. "Don't ask" is never in it: it
//     is shown when a session runs in it, and offered nowhere.
//
// A MODE IS A SHAPE AND A WORD (the owner is colourblind; the Inbox's rule): a picture of its own on the page's pill and in
// its menu (TasksWindow.ModeIcon in the app; the terminal's own two marks, ⏸ and ⏵⏵, are Glyph) and its words, never colour
// alone.
public enum SessionMode
{
    Manual,
    AcceptEdits,
    Plan,
    Auto,
    Bypass,
    DontAsk,
}

/// <summary>
/// What a task's page shows of its running session's mode (ClaudeTaskActions.ModeOf in the app): the mode, why it cannot
/// be switched from the page (none: it can, the pill opens the menu), and the mode a switch under way is heading for.
/// </summary>
public sealed record SessionModeView(SessionMode Mode, Maybe<string> Blocked, Maybe<SessionMode> SwitchingTo)
{
    /// <summary>Whether a click on the pill opens the menu: nothing blocks a switch and none is under way.</summary>
    public bool Switchable => Blocked.HasNoValue && SwitchingTo.HasNoValue;
}

public static class SessionModes
{
    /// <summary>The modes the page's menu offers, in the order Shift+Tab steps through them from manual.</summary>
    public static IReadOnlyList<SessionMode> Offered { get; } =
        [SessionMode.Manual, SessionMode.AcceptEdits, SessionMode.Plan, SessionMode.Auto, SessionMode.Bypass];

    /// <summary>
    /// A hook's permission_mode or a transcript's permissionMode as a mode, or none for a value this Deskbar does not know
    /// (a later Claude Code may add one; it is then not shown rather than shown wrong). "manual" is taken too, in case a
    /// later Claude Code writes the name its footer uses.
    /// </summary>
    public static Maybe<SessionMode> FromSetting(string? value) => value switch
    {
        "default" or "manual" => SessionMode.Manual,
        "acceptEdits" => SessionMode.AcceptEdits,
        "plan" => SessionMode.Plan,
        "auto" => SessionMode.Auto,
        "bypassPermissions" => SessionMode.Bypass,
        "dontAsk" => SessionMode.DontAsk,
        _ => Maybe<SessionMode>.None,
    };

    /// <summary>
    /// A mode as `task mode` takes it: the setting's own names (FromSetting), "bypass" for short, and the menu's names
    /// with their spaces and case left out ("accept edits", "Accept Edits").
    /// </summary>
    public static Maybe<SessionMode> FromName(string name) =>
        FromSetting(name).Or(() => name.Replace(" ", "").Replace("-", "").ToLowerInvariant() switch
        {
            "bypass" or "bypasspermissions" => SessionMode.Bypass,
            "acceptedits" => SessionMode.AcceptEdits,
            "manual" or "default" => SessionMode.Manual,
            "plan" => SessionMode.Plan,
            "auto" => SessionMode.Auto,
            _ => Maybe<SessionMode>.None,
        });

    /// <summary>
    /// Whether Claude stops in the mode, to ask or to plan (manual, plan) and does not go ahead. The rule behind the
    /// terminal's glyph (<see cref="Glyph"/>).
    /// </summary>
    public static bool Stops(SessionMode mode) => mode is SessionMode.Manual or SessionMode.Plan;

    /// <summary>The terminal's glyph for the mode: ⏸ where Claude stops (to ask, or to plan), ⏵⏵ where it goes ahead.</summary>
    public static string Glyph(SessionMode mode) => Stops(mode) ? "⏸" : "⏵⏵";

    /// <summary>The footer's words for the mode, as the terminal prints them ("auto mode on").</summary>
    public static string Footer(SessionMode mode) => mode switch
    {
        SessionMode.Manual => "manual mode on",
        SessionMode.AcceptEdits => "accept edits on",
        SessionMode.Plan => "plan mode on",
        SessionMode.Auto => "auto mode on",
        SessionMode.Bypass => "bypass permissions on",
        _ => "don't ask mode on",
    };

    /// <summary>The mode's name in the menu ("Accept edits").</summary>
    public static string Name(SessionMode mode) => mode switch
    {
        SessionMode.Manual => "Manual",
        SessionMode.AcceptEdits => "Accept edits",
        SessionMode.Plan => "Plan",
        SessionMode.Auto => "Auto",
        SessionMode.Bypass => "Bypass permissions",
        _ => "Don't ask",
    };

    /// <summary>What the mode lets Claude do, one short line under its name in the menu.</summary>
    public static string What(SessionMode mode) => mode switch
    {
        SessionMode.Manual => "asks before edits and commands",
        SessionMode.AcceptEdits => "edits files freely, asks for commands",
        SessionMode.Plan => "reads and plans, changes nothing",
        SessionMode.Auto => "a classifier decides, asks only for risky steps",
        SessionMode.Bypass => "runs everything, asks nothing",
        _ => "refuses what is not allowed already, asks nothing",
    };

    // The escape codes a terminal draws with: CSI sequences (cursor moves, colours, ESC [ ? 25 l), OSC sequences (a title,
    // ended by BEL or ESC \), and the two-character ones (ESC =, ESC >). Taken out before the footer is looked for.
    static readonly Regex Escapes = new(@"\x1B\[[0-?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)|\x1B[@-Z\\-_=>]", RegexOptions.Compiled);

    // The footer itself: a glyph, a space, then the mode's words. The words are the whole tell; the glyph only anchors it.
    static readonly Regex FooterLine = new(
        @"(?:⏸|⏵⏵)\s+(manual mode|accept edits|plan mode|auto mode|bypass permissions|don't ask mode) on", RegexOptions.Compiled);

    /// <summary>
    /// The mode's words on the page's pill: the footer's words without " on", the first letter in upper case ("Auto mode",
    /// "Accept edits", "Bypass permissions"). Taken from <see cref="Footer"/>, so the file keeps one list of words.
    /// </summary>
    public static string Label(SessionMode mode)
    {
        var words = Footer(mode)[..^" on".Length];
        return char.ToUpperInvariant(words[0]) + words[1..];
    }

    /// <summary>
    /// What the page's pill says (task afeee4ef): the mode's <see cref="Label"/>, or, while a switch is under way, where it is
    /// heading ("Switching to plan…"). Why a mode cannot be switched is not in these words: it is the pill's tooltip.
    /// </summary>
    public static string Pill(SessionModeView view) =>
        view.SwitchingTo.Match(to => $"Switching to {Name(to).ToLowerInvariant()}…", () => Label(view.Mode));

    /// <summary>
    /// The last footer in what an attached terminal printed, escape codes and all, or none when there is none yet.
    /// </summary>
    public static Maybe<SessionMode> FooterIn(string terminal) =>
        FooterLine.Matches(Escapes.Replace(terminal, "")).LastOrDefault() is { } last
            ? last.Groups[1].Value switch
            {
                "manual mode" => SessionMode.Manual,
                "accept edits" => SessionMode.AcceptEdits,
                "plan mode" => SessionMode.Plan,
                "auto mode" => SessionMode.Auto,
                "bypass permissions" => SessionMode.Bypass,
                _ => SessionMode.DontAsk,
            }
            : Maybe<SessionMode>.None;
}
