using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// "@" MENTIONS IN A COMMENT (task 3c321bab; Petre: "let @browser and maybe other @ commands be available in the chat",
// then, offered browser, files and subagents, "i think a subagent is good"). Typing "@" in a comment box lists what a
// comment can mention: @browser and the subagents Claude Code lists where the task's session works (@agent-Explore,
// @agent-Plan, a repo's own .claude/agents). The list is SkillCompletion's, the same popup as the "/" list of skills.
//
// WHY DESKBAR DOES THE MENTION'S JOB ITSELF. Measured 2026-11-29 on claude 2.1.332: a comment reaches its session as
// text, through the Stop hook's waiter or as the message a session is resumed with, and is never typed into Claude
// Code's prompt, so Claude Code expands no "@" in it. So each mention is turned into words the session acts on
// (Notes, appended by SessionBriefing.Commented), and @browser also changes how the session is woken:
//
//   * @agent-<name>: the session is told to hand that part to the named subagent (its Agent tool's subagent_type), which
//     is what Claude Code's own "@agent-<name>" does in its prompt (code.claude.com/docs/en/sub-agents.md).
//   * @browser: Claude Code documents "@browser" only in its VS Code extension; the terminal CLI ignores it. What it
//     stands for, Claude in Chrome driving the user's own logged-in Chrome, reaches a CLI session only when that session
//     starts with --chrome (measured: the init line then lists mcp__claude-in-chrome__* tools; without it, none). Deskbar's
//     sessions start without it, so a comment with @browser restarts an idle background session with --chrome
//     (CommentWake.Plan's `chrome`, ClaudeSessions.ResumeWith), and the session is told to use those tools, falling back
//     to the Playwright browser every session has when it could not be restarted (busy, or a terminal session).
//
// Files ("@src/a.cs") were offered and left out: Petre picked subagents.
//
// Everything here is pure; the popup is the App's SkillCompletion, the agents come from SkillCatalog's init lines.
public static class ClaudeMentions
{
    /// <summary>The mention that asks for the user's own Chrome (Claude in Chrome).</summary>
    public const string Browser = "browser";

    /// <summary>What precedes a subagent's name in a mention, as in Claude Code's own "@agent-Explore".</summary>
    public const string AgentPrefix = "agent-";

    // What the box holds before the caret while a mention is typed: "@" at the start or after white space, then the start
    // of a name. A "@" inside a word (an e-mail address) is not a mention.
    static readonly Regex Typing = new(@"(?:^|(?<=\s))@([A-Za-z0-9_.:\-]*)\z", RegexOptions.Compiled);

    /// <summary>
    /// What is being looked up: the part of a mention typed after its "@", while the caret is at its end (nothing typed
    /// right after it on that line). None for any other text, so the list closes once a space follows the name.
    /// </summary>
    public static Maybe<string> Query(string text, int caret) =>
        caret >= 1 && caret <= text.Length
        && (caret == text.Length || char.IsWhiteSpace(text[caret]))
        && Typing.Match(text[..caret]) is { Success: true } typed
            ? typed.Groups[1].Value
            : Maybe<string>.None;

    /// <summary>
    /// The text after a pick: the typed "@part" becomes "@name " and whatever followed the caret stays, with the caret
    /// after the space. Text that holds no mention at the caret is handed back as it is.
    /// </summary>
    public static (string Text, int Caret) Complete(string text, int caret, string name)
    {
        caret = Math.Clamp(caret, 0, text.Length);
        if (Typing.Match(text[..caret]) is not { Success: true } typed) return (text, caret);
        var head = text[..typed.Index] + $"@{name} ";
        return (head + text[caret..].TrimStart(' '), head.Length);
    }

    /// <summary>
    /// What a comment box lists after "@": @browser, then a mention for each subagent Claude Code lists, each once, in
    /// Claude Code's order. The choices carry no folders: a subagent of one session's repo is the only one asked.
    /// </summary>
    public static IReadOnlyList<SkillChoice> Choices(IReadOnlyList<string> agents) =>
        new[] { Browser }
            .Concat(agents.Where(IsName).Select(agent => AgentPrefix + agent))
            .Distinct(StringComparer.Ordinal)
            .Select(name => new SkillChoice(name, []))
            .ToList();

    /// <summary>
    /// The choices that match what is typed, as ClaudeSkills.Match ranks them, but with @browser first whenever it
    /// matches, so "@" then Enter picks it rather than the alphabetically first subagent.
    /// </summary>
    public static IReadOnlyList<SkillChoice> Match(IEnumerable<SkillChoice> choices, string query) =>
        ClaudeSkills.Match(choices, query).OrderBy(c => c.Name == Browser ? 0 : 1).ToList();

    static readonly Regex Name = new(@"^[A-Za-z0-9][A-Za-z0-9_.:\-]*\z", RegexOptions.Compiled);

    static bool IsName(string name) => Name.IsMatch(name);

    // A mention in posted text: "@" at the start or after white space or an opening bracket, then browser or agent-<name>,
    // ended by anything that cannot be part of a name. A trailing '.' or ':' is the sentence's, not the name's.
    static readonly Regex Mention = new(@"(?:^|(?<=[\s(\[]))@(browser|agent-[A-Za-z0-9_.:\-]*[A-Za-z0-9_\-])(?![A-Za-z0-9_\-])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>What a posted comment mentions: whether @browser, and which subagents, each once, in order.</summary>
    public static Mentioned Of(string markdown)
    {
        var names = Mention.Matches(markdown).Select(m => m.Groups[1].Value).ToList();
        return new Mentioned(
            names.Any(n => n.Equals(Browser, StringComparison.OrdinalIgnoreCase)),
            names.Where(n => n.StartsWith(AgentPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(n => n[AgentPrefix.Length..])
                .Distinct(StringComparer.Ordinal)
                .ToList());
    }

    /// <summary>Whether a comment asks for the user's Chrome, so its session is woken with --chrome (CommentWake.Plan).</summary>
    public static bool WantsBrowser(string markdown) => Of(markdown).Browser;

    /// <summary>
    /// The lines the session reads under the comment, one per kind of mention; empty when it mentions nothing. They say
    /// what Claude Code's own prompt would have done with the mention, since nothing expanded it (the header says why).
    /// </summary>
    public static string Notes(string markdown) => NotesFor(Of(markdown));

    static string NotesFor(Mentioned mentioned) =>
        (mentioned.Browser
            ? "\nThe comment mentions @browser: do what it asks in the user's own Chrome, with your Claude in Chrome tools "
              + "(mcp__claude-in-chrome__*). If you have none (this session could not be restarted with --chrome), use your "
              + "Playwright browser tools instead and say so in your reply.\n"
            : "")
        + string.Concat(mentioned.Agents.Select(agent =>
            $"\nThe comment mentions @{AgentPrefix}{agent}: hand that part of the work to the {agent} subagent "
            + $"(your Agent tool, subagent_type \"{agent}\"), as if the user had picked it in your terminal.\n"));
}

/// <summary>What a comment mentions (ClaudeMentions.Of): @browser, and the subagents' names without "agent-".</summary>
public sealed record Mentioned(bool Browser, IReadOnlyList<string> Agents);
