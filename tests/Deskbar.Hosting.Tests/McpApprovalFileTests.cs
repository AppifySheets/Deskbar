using CSharpFunctionalExtensions;
using System.Text.Json.Nodes;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting.Tests;

// A per-server pick written to disk (Deskbar task 8495fd3e): the ticked servers approved and the others refused in the task
// worktree's settings.local.json, and the same pick kept in its main checkout's, for the next worktree to inherit.
public sealed class McpApprovalFileTests : IDisposable
{
    // Names no user's own settings decide, so the user's ~/.claude/settings.json cannot take them out of Pending.
    const string Mcp = """{ "mcpServers": { "deskbar-test-a": {}, "deskbar-test-b": {}, "deskbar-test-c": {} } }""";

    readonly string main = Path.Combine(Path.GetTempPath(), $"deskbar-mcp-{Guid.NewGuid():N}");
    readonly string worktree;

    public McpApprovalFileTests()
    {
        worktree = Path.Combine(main, ".claude", "worktrees", "remote-main-1");
        Directory.CreateDirectory(worktree);
        File.WriteAllText(McpApprovalFile.McpPath(main), Mcp);
        File.WriteAllText(McpApprovalFile.McpPath(worktree), Mcp);
    }

    public void Dispose() => Directory.Delete(main, recursive: true);

    static (string[] Enabled, string[] Disabled) Lists(string folder)
    {
        var root = JsonNode.Parse(File.ReadAllText(McpApprovalFile.LocalPath(folder)))!.AsObject();
        string[] Of(string key) => root[key] is JsonArray list ? list.Select(n => n!.GetValue<string>()).ToArray() : [];
        return (Of(McpApproval.EnabledKey), Of(McpApproval.DisabledKey));
    }

    [Fact]
    public void A_pick_approves_the_ticked_and_refuses_the_rest_in_the_worktree_and_its_main_checkout()
    {
        var answered = McpApprovalFile.Answer(worktree, McpAnswer.Only(["deskbar-test-b"]));

        Assert.True(answered.IsSuccess, answered.IsFailure ? answered.Error : "");
        Assert.Equal(["deskbar-test-a", "deskbar-test-b", "deskbar-test-c"], answered.Value);
        foreach (var folder in new[] { worktree, main })
        {
            var (enabled, disabled) = Lists(folder);
            Assert.Equal(["deskbar-test-b"], enabled);
            Assert.Equal(["deskbar-test-a", "deskbar-test-c"], disabled);
        }
        Assert.Empty(McpApprovalFile.Pending(worktree));
    }

    // The main checkout's own answer is never moved by a worktree's pick: only servers it has not decided are added there.
    [Fact]
    public void A_pick_leaves_what_the_main_checkout_already_decided()
    {
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(main, ".claude")).FullName, "settings.local.json"),
            """{ "enabledMcpjsonServers": ["deskbar-test-a"] }""");

        McpApprovalFile.Answer(worktree, McpAnswer.Only([]));

        var (enabled, disabled) = Lists(main);
        Assert.Equal(["deskbar-test-a"], enabled);
        Assert.Equal(["deskbar-test-b", "deskbar-test-c"], disabled);
        Assert.Equal(["deskbar-test-a", "deskbar-test-b", "deskbar-test-c"], Lists(worktree).Disabled);
    }

    [Fact]
    public void The_buttons_still_answer_for_every_server() =>
        Assert.Equal(["deskbar-test-a", "deskbar-test-b", "deskbar-test-c"],
            McpApprovalFile.Answer(worktree, McpAnswer.Everything).Map(_ => Lists(worktree).Enabled).Value);
}
