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

    // Claude Code's own per-folder settings file is not work (156 of 272 worktrees were kept for it in the first dry run).
    [Fact]
    public void Local_claude_settings_are_not_a_real_change() =>
        Assert.Empty(GitOutput.RealChanges("?? .claude/settings.local.json\n"));

    // Redirect leftovers: an empty untracked file does not count, a tracked file emptied still does.
    [Fact]
    public void Empty_untracked_file_is_not_a_real_change_but_an_emptied_tracked_one_is()
    {
        var empty = new HashSet<string> { "From", "$L", "src/Emptied.cs" };
        Assert.Equal(["src/Emptied.cs", "src/New.cs"],
            GitOutput.RealChanges("?? From\n?? $L\n M src/Emptied.cs\n?? src/New.cs\n", empty.Contains));
    }

    [Fact]
    public void Without_the_empty_check_every_untracked_file_counts() =>
        Assert.Equal(["From"], GitOutput.RealChanges("?? From\n"));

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

    // Review finding 10: only ignored entries that are not build output or caches matter.
    [Fact]
    public void Ignored_build_output_does_not_matter() =>
        Assert.Empty(GitOutput.IgnoredThatMatter(
            "!! bin/\n!! src/Foo/obj/\n!! NODE_MODULES/\n!! .vs/\n!! TestResults/\n!! .serena/cache/x\n!! .claude/proven-config.json\n!! .claude/.proven-config-version\n!! .playwright-mcp/\n!! dist/\n!! .claude/settings.local.json\n!! src/Deskbar.App/Deskbar.App_eo2qlxet_wpftmp.csproj\n"));

    [Fact]
    public void Ignored_env_file_matters_and_is_named_first()
    {
        var found = GitOutput.IgnoredThatMatter("!! bin/\n!! .env\n?? src/New.cs\n M a.cs\n!! binary.txt\n!! .claude/settings.json\n!! .superpowers/\n");
        Assert.Equal([".env", "binary.txt", ".claude/settings.json", ".superpowers/"], found);
    }

    // Review finding 4: the default branch (and main or master) is never deleted.
    [Theory]
    [InlineData("main", "main", true)]
    [InlineData("master", "trunk", true)]
    [InlineData("trunk", "trunk", true)]
    [InlineData("TRUNK", "trunk", true)]
    [InlineData("topic", "main", false)]
    public void Default_branch_is_never_deleted(string branch, string defaultBranch, bool kept) =>
        Assert.Equal(kept, GitOutput.IsProtectedBranch(branch, defaultBranch));

    [Fact]
    public void Default_branch_comes_from_the_symbolic_ref()
    {
        Assert.Equal("main", GitOutput.DefaultBranch("refs/remotes/origin/main\n").Value);
        Assert.Equal("release/1", GitOutput.DefaultBranch("refs/remotes/origin/release/1").Value);
        Assert.True(GitOutput.DefaultBranch("fatal: not a ref").HasNoValue);
    }
}
