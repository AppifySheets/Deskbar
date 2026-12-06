using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A SESSION PICKS HOW ITS PLAN RUNS (task 1d9b2ce5; PlanExecution has the story). When a session loads the writing-plans
// skill, the PostToolUse hook on the Skill tool tells it to choose Subagent-driven or Native itself instead of asking the
// user, while the setting (AppState.ClaudePlanChoice, on by default) is in effect. These run the hook through the pipe end
// to end, as Claude Code calls it, with the JSON shape measured on Claude Code 2.1.337 (2026-12-06).
public sealed class PlanExecutionHookTests
{
    readonly TaskService tasks = new(new MemoryTaskStore(), () => new DateTimeOffset(2026, 12, 6, 10, 0, 0, TimeSpan.Zero));

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // The PostToolUse JSON for a Skill call, as the 2026-12-06 probe recorded it; agent_id only for a subagent.
    static string SkillLoaded(string skill, string? agent = null) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session_id"] = "s1",
            ["cwd"] = @"C:\site",
            ["hook_event_name"] = "PostToolUse",
            ["tool_name"] = "Skill",
            ["tool_input"] = new { skill },
            ["tool_response"] = new { success = true, commandName = skill },
            ["agent_id"] = agent,
        }.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Key, pair => pair.Value));

    WorkspaceManager Started(AppState? state = null)
    {
        var manager = new WorkspaceManager(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore { Stored = state ?? AppState.Empty }, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    ControlReply Ran(WorkspaceManager manager, params string[] args) => new RemoteControl(manager, tasks: tasks).Execute(args);

    ControlReply Hooked(WorkspaceManager manager, string json) =>
        Ran(manager, "claude-hook", "--entry", "claude-vscode", "--attended", "1", "--from", @"C:\site", "--json", json);

    static string ContextOf(ControlReply reply)
    {
        using var json = System.Text.Json.JsonDocument.Parse(reply.Output);
        return json.RootElement.GetProperty("hookSpecificOutput").GetProperty("additionalContext").GetString()!;
    }

    // The case asked for: on by default, so loading the skill tells the session to pick the method itself.
    [Fact]
    public void Loading_writing_plans_tells_the_session_to_pick_the_method_itself()
    {
        var manager = Started();

        var reply = Hooked(manager, SkillLoaded("superpowers:writing-plans"));

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal(PlanExecution.Text, ContextOf(reply));
        Assert.True(AppState.Empty.ClaudePlanChoice);
    }

    // The words the skill's own handoff keys on: both options by the skill's names, and the pick as a method supplied.
    [Fact]
    public void The_line_names_both_options_and_supplies_the_method()
    {
        Assert.Contains("do not ask", PlanExecution.Text);
        Assert.Contains("superpowers:subagent-driven-development", PlanExecution.Text);
        Assert.Contains("superpowers:executing-plans", PlanExecution.Text);
        Assert.Contains("execution method already supplied", PlanExecution.Text);
    }

    // A copy of the skill outside the plugin has no prefix; another skill, or a lookalike name, says nothing.
    [Theory]
    [InlineData("writing-plans", true)]
    [InlineData("superpowers:writing-plans", true)]
    [InlineData("Superpowers:Writing-Plans", true)]
    [InlineData("superpowers:executing-plans", false)]
    [InlineData("superpowers:writing-plans-extra", false)]
    [InlineData("brainstorming", false)]
    public void Only_the_writing_plans_skill_counts(string skill, bool counts) =>
        Assert.Equal(counts, PlanExecution.Writes(skill));

    [Fact]
    public void Another_skill_hears_nothing() =>
        Assert.Equal("", Hooked(Started(), SkillLoaded("superpowers:brainstorming")).Output);

    // The setting off, by the pipe as by Manage's box: the hook stays in settings.json but the session hears nothing, and
    // turning it back on brings the line back.
    [Fact]
    public void The_setting_off_says_nothing_and_on_again_brings_it_back()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Ok, Ran(manager, "claude-plan-choice", "off").ExitCode);
        Assert.False(manager.State.ClaudePlanChoice);
        Assert.Equal("", Hooked(manager, SkillLoaded("superpowers:writing-plans")).Output);

        Assert.Equal(ControlReply.Ok, Ran(manager, "claude-plan-choice", "on").ExitCode);
        Assert.Equal(PlanExecution.Text, ContextOf(Hooked(manager, SkillLoaded("superpowers:writing-plans"))));
    }

    // Stored as its negation, so every existing state.json, which lacks the key, reads on.
    [Fact]
    public void A_stored_off_reads_off_and_the_reply_says_whether_it_is_in_effect()
    {
        var manager = Started(AppState.Empty with { NoClaudePlanChoice = true });
        Assert.False(manager.State.ClaudePlanChoiceInEffect);
        Assert.Equal("", Hooked(manager, SkillLoaded("writing-plans")).Output);

        var reply = Ran(manager, "claude-plan-choice", "on");
        using var json = System.Text.Json.JsonDocument.Parse(reply.Output);
        Assert.Equal("on", json.RootElement.GetProperty("claudePlanChoice").GetString());
        Assert.True(json.RootElement.GetProperty("inEffect").GetBoolean());
    }

    [Fact]
    public void A_word_that_is_not_on_or_off_is_refused() =>
        Assert.NotEqual(ControlReply.Ok, Ran(Started(), "claude-plan-choice", "maybe").ExitCode);

    // A subagent that writes a plan would end on the same question, so it hears the line too.
    [Fact]
    public void A_subagent_that_loads_the_skill_hears_it_too() =>
        Assert.Equal(PlanExecution.Text, ContextOf(Hooked(Started(), SkillLoaded("superpowers:writing-plans", agent: "a1"))));

    // TYPED AS A SLASH COMMAND the skill loads with no Skill tool call (measured 2026-12-06), so the prompt hook says the
    // line, after whatever the prompt itself has to say. Only a prompt whose command is the skill counts.
    static string PromptSubmitted(string prompt) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["session_id"] = "s1",
            ["cwd"] = @"C:\site",
            ["hook_event_name"] = "UserPromptSubmit",
            ["prompt"] = prompt,
        });

    [Theory]
    [InlineData("/superpowers:writing-plans add a box", true)]
    [InlineData("  /writing-plans", true)]
    [InlineData("/superpowers:writing-plans\nadd a box", true)]
    [InlineData("/superpowers:brainstorming writing-plans", false)]
    [InlineData("use writing-plans for this", false)]
    [InlineData("/", false)]
    public void Only_a_prompt_whose_command_is_the_skill_counts(string prompt, bool counts) =>
        Assert.Equal(counts, PlanExecution.Typed(prompt));

    [Fact]
    public void A_typed_slash_command_hears_the_line_with_the_prompt_and_not_with_the_setting_off()
    {
        var manager = Started();

        Assert.Contains(PlanExecution.Text, Hooked(manager, PromptSubmitted("/superpowers:writing-plans add a box")).Output);
        Assert.DoesNotContain(PlanExecution.Text, Hooked(manager, PromptSubmitted("add a box")).Output);

        Ran(manager, "claude-plan-choice", "off");
        Assert.DoesNotContain(PlanExecution.Text, Hooked(manager, PromptSubmitted("/superpowers:writing-plans add a box")).Output);
    }

    // The skill's name is read from the Skill tool's input only; a "skill" field in another tool's input means nothing.
    [Fact]
    public void Only_the_skill_tools_input_names_a_skill()
    {
        var other = ClaudeHookEvent.Parse(
            """{"session_id":"s1","hook_event_name":"PostToolUse","tool_name":"Bash","tool_input":{"command":"ls","skill":"writing-plans"}}""",
            "claude-vscode", "1").Value;
        var skill = ClaudeHookEvent.Parse(SkillLoaded("superpowers:writing-plans"), "claude-vscode", "1").Value;

        Assert.True(other.ToolSkill.HasNoValue);
        Assert.Equal("superpowers:writing-plans", skill.ToolSkill.Value);
    }
}
