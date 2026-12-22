using System.Globalization;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE MODEL A SESSION RUNS ON, AS THE TASK'S PAGE SHOWS IT (Deskbar task 86347515; the owner, the day after Anthropic's 5.6
// models came out: "are we gonna use them automatically? let's print model at the bottom of the task, maybe changeable").
//
// USED AUTOMATICALLY: yes. Deskbar starts a session with an alias (ClaudeStart.DefaultModel, "opus"), Claude Code saves the
// alias in the job's options and resolves it at every start and resume. Measured 2026-12-22 on IT-PC094: sessions begun on
// claude-opus-5-5 carried on as claude-opus-5-6 at their first wake after the release, with nothing changed in Deskbar.
// Nothing on the page said so, which is what this is for. (A session moved to another machine is the exception: FirstResume
// names the exact model it ran on, to keep its cache. Its page shows the older version, and a pick puts it on the alias.)
//
// WHERE THE NAME COMES FROM: the session's transcript, which every page already reads, a hosted session's too (its mirror).
// Each reply carries its model's id; a `/model` in the session writes "Set model to `Sonnet 5.6` for this session only" as a
// local command's output before any reply on the new model (measured 2.1.355), so that line counts too. The later one wins.

/// <summary>
/// What a task's page shows of its session's model: the name ("Opus 5.6"), why it cannot be changed from the page (none: it
/// can, the pill opens the menu), and the model a switch under way is heading for (a <see cref="ModelChoice.Name"/>).
/// </summary>
public sealed record SessionModelView(string Name, Maybe<string> Blocked, Maybe<string> SwitchingTo)
{
    /// <summary>Whether a click on the pill opens the menu: nothing blocks a switch and none is under way.</summary>
    public bool Switchable => Blocked.HasNoValue && SwitchingTo.HasNoValue;
}

/// <summary>
/// One model of the menu: Claude Code's alias for the newest version of a family, the family's name as Claude Code writes it,
/// and a line on what it is for.
/// </summary>
public sealed record ModelChoice(string Alias, string Name, string What);

public static class SessionModels
{
    /// <summary>
    /// The models the menu offers. Families and not versions: a pick always means the newest one, so the list needs no change
    /// when a version comes out.
    /// </summary>
    public static IReadOnlyList<ModelChoice> Offered { get; } =
    [
        new("opus", "Opus", "for complex work and everyday tasks"),
        new("fable", "Fable", "for the hardest work, uses the limits fastest"),
        new("sonnet", "Sonnet", "for simpler tasks, uses less of the limits"),
        new("haiku", "Haiku", "quick answers, uses the least"),
    ];

    /// <summary>The offered model an alias or a family's name means ("opus", "Opus"), or none.</summary>
    public static Maybe<ModelChoice> FromName(string name) =>
        Offered.TryFirst(choice => choice.Alias.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether <paramref name="shown"/> ("Opus 5.5") is a version of <paramref name="choice"/>'s family.</summary>
    public static bool IsOf(ModelChoice choice, string shown) =>
        shown.Equals(choice.Name, StringComparison.OrdinalIgnoreCase) || shown.StartsWith(choice.Name + " ", StringComparison.OrdinalIgnoreCase);

    // "claude-opus-5-6", with or without a date ("-20251001") or a window suffix ("[1m]"): the family, then one or two numbers of
    // at most two digits, so a date is never read as a version.
    static readonly Regex Id = new(@"claude-(?<family>[a-z]+)-(?<major>\d{1,2})(?!\d)(?:-(?<minor>\d{1,2})(?!\d))?", RegexOptions.Compiled);

    /// <summary>
    /// A model's id as people say it: "claude-opus-5-6" is "Opus 5.6". An id of another shape is shown as it is, since a name
    /// nobody expected is still better than none; Claude Code's own "&lt;synthetic&gt;" and a blank are no model.
    /// </summary>
    public static Maybe<string> NameOf(string? id) =>
        string.IsNullOrWhiteSpace(id) || id.StartsWith('<') ? Maybe<string>.None
        : Id.Match(id) is { Success: true } m
            ? Capital(m.Groups["family"].Value) + " " + m.Groups["major"].Value + (m.Groups["minor"].Success ? "." + m.Groups["minor"].Value : "")
        : id;

    static string Capital(string word) => word[..1].ToUpper(CultureInfo.InvariantCulture) + word[1..];

    // The whole output of a `/model` in the transcript (see the header). Older versions wrote the id between the backticks.
    // Anchored at the command's own tag, so a message that quotes the words is not one.
    static readonly Regex SetTo = new(@"^\s*<local-command-stdout>Set model to `?(?<model>[^`\r\n<]+?)`?(?: for this session only| and saved as|\s*<|\s*$)", RegexOptions.Compiled);

    /// <summary>The model a `/model` run in the session put it on, from the command's output in the transcript, or none.</summary>
    public static Maybe<string> SetIn(string? words) =>
        words is not null && SetTo.Match(ResumeLanding.StripEscapes(words)) is { Success: true } m
            ? m.Groups["model"].Value.StartsWith("claude-", StringComparison.Ordinal) ? NameOf(m.Groups["model"].Value) : m.Groups["model"].Value
            : Maybe<string>.None;

    /// <summary>What the pill says: the model's name, or where a switch under way is heading ("Switching to Sonnet…").</summary>
    public static string Pill(SessionModelView view) => view.SwitchingTo.Match(to => $"Switching to {to}…", () => view.Name);
}
