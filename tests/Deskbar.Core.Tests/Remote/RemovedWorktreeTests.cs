using System.Diagnostics;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// A hosted session's removed worktree made again (Deskbar task 16693cca), with real git in a temporary folder: what matters
// is what `git worktree add` accepts after the folder went, by the sweep or by hand.
public sealed class RemovedWorktreeTests : IDisposable
{
    readonly string temp = Path.Combine(Path.GetTempPath(), "deskbar-worktree-test-" + Guid.NewGuid().ToString("N"));
    readonly ProcessGit git = new();

    sealed class ProcessGit : IGit
    {
        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments) => Run(repoOrWorktree, TimeSpan.FromSeconds(60), arguments);

        public async Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments)
        {
            var info = new ProcessStartInfo("git") { WorkingDirectory = repoOrWorktree, RedirectStandardOutput = true, RedirectStandardError = true };
            arguments.ToList().ForEach(info.ArgumentList.Add);
            using var process = Process.Start(info)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return process.ExitCode == 0 ? Result.Success(await output) : Result.Failure<string>(await error is { Length: > 0 } said ? said : $"exit {process.ExitCode}");
        }
    }

    public RemovedWorktreeTests()
    {
        Directory.CreateDirectory(temp);
        Git(temp, "init", "--bare", "-b", "main", "origin.git");
        Git(temp, "clone", "origin.git", "clone");
        Git(Clone, "config", "user.email", "test@example.invalid");
        Git(Clone, "config", "user.name", "Test");
        Commit("base.txt", "HEAD:main");
        Commit("feature.txt", "HEAD:feat/x");
        Git(Clone, "fetch", "origin");
    }

    string Clone => Path.Combine(temp, "clone");
    string Worktree(string name) => Path.Combine(Clone, ".claude", "worktrees", name);

    void Commit(string file, string push)
    {
        File.WriteAllText(Path.Combine(Clone, file), file);
        Git(Clone, "add", file);
        Git(Clone, "commit", "-m", file);
        Git(Clone, "push", "origin", push);
    }

    string Git(string folder, params string[] arguments)
    {
        var result = git.Run(folder, arguments).GetAwaiter().GetResult();
        Assert.True(result.IsSuccess, $"git {string.Join(" ", arguments)}: {(result.IsFailure ? result.Error : "")}");
        return result.Value.Trim();
    }

    // git marks its object files read-only, which Directory.Delete refuses.
    static void Delete(string folder)
    {
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).ToList().ForEach(file => File.SetAttributes(file, FileAttributes.Normal));
        Directory.Delete(folder, recursive: true);
    }

    public void Dispose() => Delete(temp);

    Task<Result<string>> MakeAgain(string folder) => RemovedWorktree.MakeAgain(git, Clone, folder, TimeSpan.FromMinutes(1));

    // The report's folder: a task's own, "remote-main-<short id>", deleted by hand so git still has it registered.
    [Fact]
    public async Task A_tasks_own_worktree_comes_back_at_origins_default_branch()
    {
        var folder = Worktree("remote-main-a9475f99");
        Git(Clone, "worktree", "add", "--detach", folder, "origin/main");
        Delete(folder);

        var made = await MakeAgain(folder);

        Assert.Equal("origin/main", made.Value);
        Assert.Equal(Git(Clone, "rev-parse", "origin/main"), Git(folder, "rev-parse", "HEAD"));
        Assert.True(File.Exists(Path.Combine(folder, "base.txt")));
    }

    // Another task's branch is not taken by it, even when this clone has that branch checked out elsewhere.
    [Fact]
    public async Task A_branchs_worktree_comes_back_at_that_branch_detached()
    {
        var folder = Worktree("remote-feat+x");

        var made = await MakeAgain(folder);

        Assert.Equal("origin/feat/x", made.Value);
        Assert.True(File.Exists(Path.Combine(folder, "feature.txt")));
        Assert.Equal("HEAD", Git(folder, "rev-parse", "--abbrev-ref", "HEAD"));
    }

    // Deskbar task 09fe9147: a task's own folder may stand on any branch, so its name without the task's id says which.
    [Fact]
    public async Task A_tasks_own_worktree_on_another_branch_comes_back_at_that_branch() =>
        Assert.Equal("origin/feat/x", (await MakeAgain(Worktree("remote-feat+x-a9475f99"))).Value);

    [Fact]
    public async Task Origin_out_of_reach_does_not_keep_it_from_coming_back()
    {
        Git(Clone, "remote", "set-url", "origin", Path.Combine(temp, "nowhere.git"));

        Assert.Equal("origin/main", (await MakeAgain(Worktree("remote-main-a9475f99"))).Value);
    }

    [Fact]
    public void Only_a_folder_under_the_clones_worktrees_has_a_clone()
    {
        Assert.Equal(Clone, RemovedWorktree.CloneOf(Worktree("remote-main-a9475f99")).Value);
        Assert.True(RemovedWorktree.CloneOf(Clone).HasNoValue);
        Assert.True(RemovedWorktree.CloneOf(Path.Combine(Worktree("one"), "src")).HasNoValue);
        Assert.True(RemovedWorktree.CloneOf("").HasNoValue);
    }
}
