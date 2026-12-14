using System.Text.Json.Nodes;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The MCP servers' question answered from the task (Deskbar task e0324eb0): which servers wait for an answer, and the
// answer written into the folder's settings.local.json without touching anything else in it.
public class McpApprovalTests
{
    const string Mcp = """
        {
          "mcpServers": {
            "serena": { "command": "uvx" },
            "sequential-thinking": { "command": "npx" },
            "grafana": { "type": "http", "url": "http://localhost" }
          }
        }
        """;

    [Fact]
    public void The_servers_are_the_keys_of_mcpServers_in_order() =>
        Assert.Equal(["serena", "sequential-thinking", "grafana"], McpApproval.Servers(Mcp));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{ "other": 1 }""")]
    public void No_readable_mcpServers_means_no_servers(string? text) => Assert.Empty(McpApproval.Servers(text));

    [Fact]
    public void Every_server_waits_when_no_settings_decide_any() =>
        Assert.Equal(["serena", "sequential-thinking", "grafana"], McpApproval.Pending(Mcp, [null, "", "{}"]));

    [Fact]
    public void A_server_listed_in_any_settings_file_as_enabled_or_disabled_is_decided() =>
        Assert.Equal(["sequential-thinking"], McpApproval.Pending(Mcp,
            ["""{ "disabledMcpjsonServers": ["serena"] }""", null, """{ "enabledMcpjsonServers": ["grafana"] }"""]));

    // Deskbar-reports #32: a session waited on the question with this set, so it is not taken for an answer.
    [Fact]
    public void Enabling_all_project_servers_is_not_an_answer() =>
        Assert.Equal(3, McpApproval.Pending(Mcp, ["""{ "enableAllProjectMcpServers": true }"""]).Count);

    [Fact]
    public void A_file_with_comments_is_read_but_never_rewritten()
    {
        const string commented = """
            {
              // mine
              "enabledMcpjsonServers": ["serena"]
            }
            """;
        Assert.Equal(["sequential-thinking", "grafana"], McpApproval.Pending(Mcp, [commented]));
        Assert.True(McpApproval.Answered(commented, ["grafana"], use: true).IsFailure);
    }

    [Fact]
    public void An_unreadable_settings_file_decides_nothing() =>
        Assert.Equal(3, McpApproval.Pending(Mcp, ["{ broken"]).Count);

    [Fact]
    public void Using_them_adds_them_to_the_enabled_list_and_keeps_everything_else()
    {
        const string before = """
            {
              "permissions": { "allow": ["Bash(git status)"] },
              "enabledMcpjsonServers": ["context7"]
            }
            """;
        var after = JsonNode.Parse(McpApproval.Answered(before, ["serena", "context7"], use: true).Value)!.AsObject();
        Assert.Equal(["context7", "serena"], Strings(after["enabledMcpjsonServers"]));
        Assert.Equal("Bash(git status)", after["permissions"]!["allow"]![0]!.GetValue<string>());
        Assert.False(after.ContainsKey("disabledMcpjsonServers"));
    }

    [Fact]
    public void Starting_without_them_moves_them_from_enabled_to_disabled()
    {
        const string before = """{ "enabledMcpjsonServers": ["serena", "grafana"] }""";
        var after = JsonNode.Parse(McpApproval.Answered(before, ["serena"], use: false).Value)!.AsObject();
        Assert.Equal(["serena"], Strings(after["disabledMcpjsonServers"]));
        Assert.Equal(["grafana"], Strings(after["enabledMcpjsonServers"]));
    }

    [Fact]
    public void An_emptied_other_list_leaves_the_file()
    {
        var after = JsonNode.Parse(McpApproval.Answered("""{ "disabledMcpjsonServers": ["serena"] }""", ["serena"], use: true).Value)!.AsObject();
        Assert.False(after.ContainsKey("disabledMcpjsonServers"));
        Assert.Equal(["serena"], Strings(after["enabledMcpjsonServers"]));
    }

    [Fact]
    public void A_missing_file_becomes_one_holding_only_the_answer_with_unix_line_ends()
    {
        var text = McpApproval.Answered(null, ["serena"], use: true).Value;
        Assert.DoesNotContain("\r", text);
        Assert.Equal(["serena"], Strings(JsonNode.Parse(text)!["enabledMcpjsonServers"]));
    }

    [Fact]
    public void A_file_that_is_not_an_object_is_left_alone() =>
        Assert.True(McpApproval.Answered("[1, 2]", ["serena"], use: true).IsFailure);

    [Fact]
    public void No_names_is_no_answer() =>
        Assert.True(McpApproval.Answered("{}", [], use: true).IsFailure);

    // Deskbar task 534e52bb: a task worktree's main checkout, where the repository's answer is kept.
    [Theory]
    [InlineData(@"D:\users\x\remote-work\stock\.claude\worktrees\remote-main-67e606e2", @"D:\users\x\remote-work\stock")]
    [InlineData(@"D:\repos\a\.Claude\Worktrees\topic\", @"D:\repos\a")]
    [InlineData("/home/x/stock/.claude/worktrees/remote-main-1", "/home/x/stock")]
    public void A_task_worktree_belongs_to_the_folder_above_its_claude_worktrees(string folder, string main) =>
        Assert.Equal(main, McpApproval.MainCheckoutOf(folder).Value);

    [Theory]
    [InlineData(@"D:\repos\a")]
    [InlineData(@"D:\repos\a\.claude\worktrees")]
    [InlineData(@"D:\repos\a\worktrees\topic")]
    [InlineData(@"D:\repos\a\.claude\worktrees\topic\src")]
    public void Any_other_folder_has_no_main_checkout(string folder) =>
        Assert.True(McpApproval.MainCheckoutOf(folder).HasNoValue);

    [Fact]
    public void The_main_checkout_carries_its_answers_for_pending_servers_only()
    {
        var (use, without) = McpApproval.Carried(["serena", "grafana", "youtrack"],
            """{ "enabledMcpjsonServers": ["grafana", "playwright", "serena"], "disabledMcpjsonServers": ["serena"] }""");
        Assert.Equal(["grafana"], use);
        // In both lists: refused, the safer reading.
        Assert.Equal(["serena"], without);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    public void A_main_checkout_without_readable_answers_carries_nothing(string? text)
    {
        var (use, without) = McpApproval.Carried(["serena"], text);
        Assert.Empty(use);
        Assert.Empty(without);
    }

    static IReadOnlyList<string> Strings(JsonNode? node) => node!.AsArray().Select(item => item!.GetValue<string>()).ToList();
}
