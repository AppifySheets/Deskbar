using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// SESSIONS PICK HOW A PLAN RUNS (task 1d9b2ce5). The superpowers writing-plans skill ends every plan with a question for
// the user: run it Subagent-driven (a fresh subagent and reviewer per task) or Native (the session builds it itself)?
// Petre asked (2026-11-28, from iam.ge task 74bedbab) that the session decide this itself, because most users cannot
// tell which to pick, and that the behaviour be a Deskbar setting that is on by default (AppState.ClaudePlanChoice).
//
// HOW IT REACHES THE SESSION. The skill itself already has the branch this needs: "When an execution method has already
// been supplied" it asks only whether the plan captures what the user wants and then uses that method. So Deskbar does
// not edit the skill (it is the plugin's, and an update would undo the edit); it supplies the method's RULE at the moment
// the skill loads. A PostToolUse entry matched to the Skill tool runs the task script (ClaudeHooks.SkillEntry), the
// server sees tool_input.skill (ClaudeHookEvent.ToolSkill), and for this skill only it answers with additionalContext
// (RemoteControl.ToolRan), which the session reads right after the skill's text.
//
// Measured 2026-12-06 on Claude Code 2.1.337 with headless probes in a scratch folder: a PostToolUse entry with matcher
// "Skill" ran when the session loaded superpowers:writing-plans, its JSON carried tool_input {"skill":
// "superpowers:writing-plans"}, and the additionalContext it printed reached the model (it repeated the probe's word).
// The same entry with the `if` filter "Skill(superpowers:writing-plans)" did NOT run, so the entry has no `if` and the
// skill's name is checked here instead. A skill loads a few times a session at most, so the extra hook runs cost little.
//
// Why a hook and not a line in the session briefing (SessionBriefing): the briefing goes into every session and is near
// its cap; this costs nothing for the many sessions that never write a plan, and it arrives exactly when it applies.
//
// Headless sessions (`claude -p`, SDK runs) never hear it, on purpose: RemoteControl.Answer drops every task event from a
// headless hook, and such a run has no task and no user at the prompt in the first place.
public static class PlanExecution
{
    /// <summary>The tool whose PostToolUse hook carries the skill's name: the entry's matcher.</summary>
    public const string Tool = "Skill";

    /// <summary>The skill's own name, without the plugin's prefix.</summary>
    const string SkillName = "writing-plans";

    /// <summary>
    /// Whether a loaded skill is writing-plans: "superpowers:writing-plans" from the plugin, or a bare "writing-plans" from
    /// a copy in ~/.claude/skills or a project's .claude/skills. Any other plugin's skill of the same name counts too,
    /// which is the point: the question this answers is the same wherever the skill came from.
    /// </summary>
    public static bool Writes(Maybe<string> skill) =>
        skill.Map(name => name.Trim()).Map(name => name.Equals(SkillName, StringComparison.OrdinalIgnoreCase)
                                                   || name.EndsWith(":" + SkillName, StringComparison.OrdinalIgnoreCase))
            .GetValueOrDefault(false);

    /// <summary>
    /// Whether a submitted prompt calls the skill as a slash command ("/superpowers:writing-plans add a box", or
    /// "/writing-plans"). Typed that way the skill loads WITHOUT the Skill tool, so no PostToolUse runs: measured
    /// 2026-12-06 on Claude Code 2.1.337, a headless prompt starting "/superpowers:writing-plans" ran the UserPromptSubmit
    /// hook with the typed text in "prompt" and no Skill hook at all. So the prompt hook says the line instead
    /// (RemoteControl.TaskEvent). Only the command's first word counts: a prompt that merely mentions the skill is not one.
    /// </summary>
    public static bool Typed(Maybe<string> prompt) =>
        prompt.Map(text => text.TrimStart())
            .Where(text => text.StartsWith('/'))
            .Map(text => text[1..].Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "")
            .Map(command => Writes(command))
            .GetValueOrDefault(false);

    /// <summary>
    /// What the session hears once the skill has loaded. It names the skill's own two options by the names the skill uses,
    /// gives the same yardstick the skill's recommendation sentence asks for, and turns the pick into "an execution method
    /// already supplied", so the skill's own handoff takes the branch that does not ask. The review of the plan itself stays:
    /// the user still reads what will be built, only the question they cannot answer goes.
    /// </summary>
    // Reviewed before the PR: an earlier wording sent "depend on each other's interfaces" to Subagent-driven and "closely
    // linked" to Native, the same signal both ways, so the yardstick is now the skill's own recommendation sentence. And the
    // skill's branch is for a method the USER supplied explicitly, so the line says the user did, through this setting,
    // and keeps the skill's "wait for that review before implementation" instead of a bare "then use it".
    public const string Text =
        "Deskbar: the user has supplied the execution method for this plan through a Deskbar setting: the session picks it. "
        + "So when the plan this skill writes is ready, do not ask which execution approach to use. Pick Subagent-driven "
        + "(superpowers:subagent-driven-development) or Native (superpowers:executing-plans) yourself, on the skill's own "
        + "measure: how much the tasks depend on each other's interfaces, how many there are, and what a shipped mistake "
        + "would cost. Say in one sentence which you picked and why, then give the skill's handoff for an execution method "
        + "already supplied: ask the user to review the plan, wait for that review, and then carry it out the way you picked.";
}
