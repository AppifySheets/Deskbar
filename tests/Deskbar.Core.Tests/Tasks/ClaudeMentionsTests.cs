using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// "@" mentions in a comment (task 3c321bab, ClaudeMentions): what the comment box's "@" list looks up and fills in, what
// a posted comment mentions, the words its session reads, and that @browser restarts an idle background session.
public sealed class ClaudeMentionsTests
{
    [Theory]
    [InlineData("@", 1, "")]
    [InlineData("@bro", 4, "bro")]
    [InlineData("look at this @agent-Ex", 22, "agent-Ex")]
    [InlineData("line one\n@br", 12, "br")]
    // The caret before a space that ends the name still looks up what precedes it.
    [InlineData("@br rest", 3, "br")]
    public void A_mention_being_typed_is_looked_up(string text, int caret, string expected) =>
        Assert.Equal(expected, ClaudeMentions.Query(text, caret).Value);

    [Theory]
    // An e-mail address is no mention.
    [InlineData("mail me at petre@exa", 20)]
    // A space after the name ends it.
    [InlineData("@browser ", 9)]
    // The caret in the middle of a name.
    [InlineData("@browser", 3)]
    [InlineData("no mention", 10)]
    [InlineData("", 0)]
    public void Anything_else_looks_up_nothing(string text, int caret) =>
        Assert.True(ClaudeMentions.Query(text, caret).HasNoValue);

    [Fact]
    public void A_pick_replaces_what_was_typed_and_keeps_the_rest()
    {
        var (text, caret) = ClaudeMentions.Complete("check it in @bro and tell me", 16, "browser");

        Assert.Equal("check it in @browser and tell me", text);
        Assert.Equal("check it in @browser ".Length, caret);
    }

    [Fact]
    public void The_list_is_browser_then_each_subagent_once() =>
        Assert.Equal(["browser", "agent-Explore", "agent-Plan"],
            ClaudeMentions.Choices(["Explore", "Plan", "Explore", "not a name"]).Select(c => c.Name));

    [Fact]
    public void Browser_comes_first_whenever_it_matches()
    {
        var choices = ClaudeMentions.Choices(["claude", "Explore"]);

        Assert.Equal(["browser", "agent-claude", "agent-Explore"], ClaudeMentions.Match(choices, "").Select(c => c.Name));
        Assert.Equal(["agent-Explore"], ClaudeMentions.Match(choices, "agent-E").Select(c => c.Name));
    }

    [Fact]
    public void A_comment_names_its_mentions_once_each()
    {
        var mentioned = ClaudeMentions.Of("@browser open the page. Then @agent-Explore: find it, and ask @agent-Explore again.\nmail a@browser.com");

        Assert.True(mentioned.Browser);
        Assert.Equal(["Explore"], mentioned.Agents);
    }

    [Fact]
    public void An_address_or_a_longer_word_is_no_mention()
    {
        var mentioned = ClaudeMentions.Of("write to me@browser.com about @browsers");

        Assert.False(mentioned.Browser);
        Assert.Empty(mentioned.Agents);
    }

    [Fact]
    public void The_session_is_told_what_each_mention_asks_for()
    {
        var notes = ClaudeMentions.Notes("(@browser) check the login, then @agent-Plan the fix");

        Assert.Contains("mcp__claude-in-chrome__", notes);
        Assert.Contains("Playwright", notes);
        Assert.Contains("subagent_type \"Plan\"", notes);
        Assert.Equal("", ClaudeMentions.Notes("nothing mentioned here"));
    }

    [Fact]
    public void A_comment_with_mentions_carries_their_notes()
    {
        var task = new TaskItem(Guid.NewGuid(), "mentions", Guid.NewGuid(), TaskStatus.InProgress, "", Maybe<string>.None,
            DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, [], []);

        Assert.Contains("subagent_type \"Explore\"", SessionBriefing.Commented(task, "@agent-Explore look around"));
    }

    [Fact]
    public void The_init_line_lists_the_subagents() =>
        Assert.Equal(["claude", "Explore", "general-purpose"],
            ClaudeSkills.FromInit("""{"type":"system","subtype":"init","skills":[],"agents":["claude","Explore","general-purpose"]}""").Value.Agents);

    [Fact]
    public void An_init_line_without_subagents_lists_none() =>
        Assert.Empty(ClaudeSkills.FromInit("""{"type":"system","subtype":"init","skills":[]}""").Value.Agents);

    static readonly DateTimeOffset At = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

    static TaskItem WithSession(TaskSession session) =>
        new(Guid.NewGuid(), "browser", Guid.NewGuid(), TaskStatus.InProgress, "", Maybe<string>.None, At, At, At, [session], []);

    static TaskSession Session => new("aaaaaaaa-1", @"E:\repos\TaskSpaces", At, Maybe<DateTimeOffset>.None);

    static ClaudeAgent Listed(bool background = true, bool busy = false) =>
        new("aaaaaaaa-1", background ? "aaaaaaaa" : Maybe<string>.None, @"E:\repos\TaskSpaces", background, busy, "");

    // @browser needs --chrome, which only a restart gives: an idle background session is stopped and resumed even with its
    // waiter alive.
    [Fact]
    public void A_browser_comment_restarts_an_idle_background_session() =>
        Assert.Equal(new WakePlan.StopThenResume(Session, "aaaaaaaa"),
            CommentWake.Plan(WithSession(Session), [Listed()], _ => true, _ => false, chrome: true));

    [Fact]
    public void A_browser_comment_never_stops_a_busy_or_terminal_session()
    {
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(WithSession(Session), [Listed(busy: true)], _ => true, _ => false, chrome: true));
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(WithSession(Session), [Listed(background: false)], _ => true, _ => false, chrome: true));
    }

    [Fact]
    public void Without_browser_a_live_waiter_still_gets_the_comment() =>
        Assert.Equal(new WakePlan.Inbox("aaaaaaaa-1"), CommentWake.Plan(WithSession(Session), [Listed()], _ => true, _ => false));
}
