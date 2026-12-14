using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The MCP servers' answer picked server by server on the task's checkbox card (Deskbar task 8495fd3e): which servers each
// form approves and refuses, and its text on the link to a server.
public class McpAnswerTests
{
    static readonly IReadOnlyList<string> Pending = ["grafana", "graylog", "context7"];

    [Fact]
    public void Everything_approves_every_waiting_server()
    {
        var (use, without) = McpAnswer.Everything.Split(Pending);
        Assert.Equal(Pending, use);
        Assert.Empty(without);
    }

    [Fact]
    public void Nothing_refuses_every_waiting_server()
    {
        var (use, without) = McpAnswer.Nothing.Split(Pending);
        Assert.Empty(use);
        Assert.Equal(Pending, without);
    }

    // The ticked ones approved, the rest refused, in the pending order; a ticked name that no longer waits (decided in a
    // terminal meanwhile) is in neither list, so the write leaves it alone.
    [Fact]
    public void A_pick_approves_the_ticked_and_refuses_the_rest()
    {
        var (use, without) = McpAnswer.Only(["context7", "grafana", "playwright"]).Split(Pending);
        Assert.Equal(["grafana", "context7"], use);
        Assert.Equal(["graylog"], without);
    }

    [Fact]
    public void A_pick_of_none_refuses_every_waiting_server()
    {
        var (use, without) = McpAnswer.Only([]).Split(Pending);
        Assert.Empty(use);
        Assert.Equal(Pending, without);
    }

    [Theory]
    [InlineData("use")]
    [InlineData("without")]
    public void The_buttons_keep_the_words_older_servers_know(string words)
    {
        var answer = words == "use" ? McpAnswer.Everything : McpAnswer.Nothing;
        Assert.Equal(words, answer.ActText("use", "without"));
        Assert.Equal(answer, McpAnswer.FromActText(words, "use", "without").Value);
    }

    [Fact]
    public void A_pick_crosses_the_link_and_back()
    {
        var text = McpAnswer.Only(["grafana", "context7"]).ActText("use", "without");
        Assert.Equal("pick\ngrafana\ncontext7", text);
        Assert.Equal(["grafana", "context7"], McpAnswer.FromActText(text, "use", "without").Value.Picks.Value);
    }

    [Fact]
    public void A_pick_of_none_crosses_the_link_as_an_empty_pick() =>
        Assert.Empty(McpAnswer.FromActText(McpAnswer.Only([]).ActText("use", "without"), "use", "without").Value.Picks.Value);

    [Fact]
    public void Other_text_is_no_answer() => Assert.True(McpAnswer.FromActText("maybe", "use", "without").HasNoValue);

    [Fact]
    public void The_thread_names_the_ticked_servers()
    {
        Assert.Contains("grafana, context7", McpQuestion.Settled(McpAnswer.Only(["grafana", "context7"])));
        Assert.Equal("only grafana", McpQuestion.Words(McpAnswer.Only(["grafana"])));
        Assert.Equal(McpQuestion.UseOption, McpQuestion.Words(McpAnswer.Everything));
    }
}
