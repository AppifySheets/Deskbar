using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Which prompts a session's own scheduled wake-ups submitted (ScheduledPrompts; Deskbar-reports #39, #44, #45).
public sealed class ScheduledPromptsTests
{
    [Fact]
    public void A_crons_exact_prompt_is_scheduled() =>
        Assert.True(ScheduledPrompts.Fired(["check the build", "watch PR 12"], "watch PR 12"));

    [Fact]
    public void Other_words_are_not() =>
        Assert.False(ScheduledPrompts.Fired(["check the build"], "check the build please"));

    [Fact]
    public void No_crons_means_nothing_is_scheduled() =>
        Assert.False(ScheduledPrompts.Fired([], "check the build"));

    // The hook's copy of a prompt over 1000 characters is cut there and ends "… [+N chars]" (Claude Code's hooks reference).
    [Fact]
    public void A_cut_prompt_matches_the_whole_one_it_starts()
    {
        var whole = new string('a', 1000) + "the tail";

        Assert.True(ScheduledPrompts.Fired([new string('a', 1000) + "… [+8 chars]"], whole));
        Assert.False(ScheduledPrompts.Fired([new string('b', 1000) + "… [+8 chars]"], whole));
    }

    [Fact]
    public void An_empty_entry_matches_nothing() =>
        Assert.False(ScheduledPrompts.Fired(["", "  "], ""));
}
