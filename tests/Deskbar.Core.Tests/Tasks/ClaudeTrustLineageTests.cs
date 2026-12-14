using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Whether Claude Code counts a folder as trusted (Deskbar task 9b507251): the folder or any folder above it, in either
// drive-letter spelling. Deskbar asks the folder trust question only when this says no, so a task worktree inside a
// trusted clone must read as trusted, or its MCP question would be replaced by a trust question nobody needs.
public class ClaudeTrustLineageTests
{
    static string Trusting(params string[] keys) =>
        "{\"projects\":{" + string.Join(",", keys.Select(key => $"\"{key}\":{{\"hasTrustDialogAccepted\":true}}")) + "}}";

    [Fact]
    public void A_worktree_inside_a_trusted_clone_is_trusted() =>
        Assert.True(ClaudeTrust.IsTrusted(Trusting("D:/repos/X"), @"D:\repos\X\.claude\worktrees\remote-main-1234"));

    [Fact]
    public void The_folder_itself_is_trusted() =>
        Assert.True(ClaudeTrust.IsTrusted(Trusting("D:/repos/X"), @"D:\repos\X\"));

    [Fact]
    public void Either_drive_letter_spelling_counts() =>
        Assert.True(ClaudeTrust.IsTrusted(Trusting("d:/repos/X"), @"D:\repos\X\sub"));

    [Fact]
    public void A_sibling_is_not_trusted() =>
        Assert.False(ClaudeTrust.IsTrusted(Trusting("D:/repos/X"), @"D:\repos\XY"));

    [Fact]
    public void A_no_answer_is_not_trust() =>
        Assert.False(ClaudeTrust.IsTrusted("{\"projects\":{\"D:/repos/X\":{\"hasTrustDialogAccepted\":false}}}", @"D:\repos\X"));

    [Fact]
    public void An_empty_file_trusts_nothing() =>
        Assert.False(ClaudeTrust.IsTrusted("", @"D:\repos\X"));

    [Fact]
    public void A_trusted_drive_root_covers_the_drive() =>
        Assert.True(ClaudeTrust.IsTrusted(Trusting("E:/"), @"E:\repos\X"));

    [Fact]
    public void A_path_with_no_drive_letter_walks_up_too() =>
        Assert.True(ClaudeTrust.IsTrusted(Trusting("/home/me/repos"), "/home/me/repos/X/.claude/worktrees/a"));

    [Fact]
    public void Text_that_is_not_json_is_not_readable() =>
        Assert.False(ClaudeTrust.Readable("{\"projects\":"));
}
