using Deskbar.Core.Tasks;
using Xunit;

namespace Deskbar.Core.Tests.Tasks;

// The parts of git's output the worktree sweep reads (Deskbar task f3a15645), with literal output as git prints it.
public class GitOutputTests
{
    [Fact]
    public void Worktrees_reads_branch_detached_and_locked()
    {
        var porcelain =
            "worktree E:/repos/T\nHEAD 1111111111111111111111111111111111111111\nbranch refs/heads/main\n\n" +
            "worktree E:/repos/T/.claude/worktrees/a\nHEAD 2222222222222222222222222222222222222222\nbranch refs/heads/topic-a\nlocked in use by a session\n\n" +
            "worktree E:/repos/T/.claude/worktrees/b\nHEAD 3333333333333333333333333333333333333333\ndetached\n";

        var all = GitOutput.Worktrees(porcelain);

        Assert.Equal(3, all.Count);
        Assert.Equal("main", all[0].Branch.Value);
        Assert.False(all[0].Locked);
        Assert.Equal("topic-a", all[1].Branch.Value);
        Assert.True(all[1].Locked);
        Assert.Equal("E:/repos/T/.claude/worktrees/b", all[2].Path);
        Assert.True(all[2].Branch.HasNoValue);
        Assert.Equal("3333333333333333333333333333333333333333", all[2].Head);
        Assert.False(all[2].Locked);
    }

    [Fact]
    public void Worktrees_reads_a_bare_locked_line() =>
        Assert.True(Assert.Single(GitOutput.Worktrees("worktree E:/r/w\nHEAD abc\nbranch refs/heads/x\nlocked\n")).Locked);

    [Fact]
    public void Machine_written_paths_are_not_real_changes() =>
        Assert.Empty(GitOutput.RealChanges(
            "?? .claude-flow/neural/stats.json\n?? .serena/x\n M .claude/proven-config.json\n?? .claude/.proven-config-version\n?? .playwright-mcp/page.yml\n"));

    // Review focus 2: untracked source files alone are real changes.
    [Fact]
    public void Untracked_source_file_is_a_real_change() =>
        Assert.Equal(["src/New.cs"], GitOutput.RealChanges("?? src/New.cs\n?? .serena/x\n"));

    [Fact]
    public void Renamed_entry_gives_the_new_path() =>
        Assert.Equal(["b"], GitOutput.RealChanges("R  a -> b\n"));

    [Fact]
    public void Cherry_with_only_minus_lines_is_clean()
    {
        Assert.True(GitOutput.CherryClean("- abc123\n- def456\n"));
        Assert.False(GitOutput.CherryClean("- abc123\n+ def456\n"));
        Assert.True(GitOutput.CherryClean(""));
    }

    [Fact]
    public void Default_branch_comes_from_the_symbolic_ref()
    {
        Assert.Equal("main", GitOutput.DefaultBranch("refs/remotes/origin/main\n").Value);
        Assert.Equal("release/1", GitOutput.DefaultBranch("refs/remotes/origin/release/1").Value);
        Assert.True(GitOutput.DefaultBranch("fatal: not a ref").HasNoValue);
    }
}
