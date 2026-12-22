using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// A fetch that lost to another fetch in the same clone is run again (Deskbar task ab9a080b, GitFetch).
public sealed class GitFetchTests
{
    // What IT-PC094 answered, shortened: the pruned branches come first, the error after them.
    const string Moved = "git.exe exited with code 1.\n - [deleted]  (none)  -> origin/feat/x\n"
        + "error: cannot lock ref 'refs/remotes/origin/main': is at a41c55d5 but expected b8236426\n"
        + " ! b8236426..a41c55d5  main -> origin/main  (unable to update local ref)";
    const string Held = "error: Unable to create 'D:/repos/x/.git/packed-refs.lock': File exists.";
    const string Replaced = "fatal: couldn't read .git/packed-refs: Permission denied";
    const string NoAccess = "git@github.com: Permission denied (publickey).";
    const string Offline = "fatal: unable to access 'https://github.com/x/y/': Could not resolve host: github.com";

    // Answers the runs in order, the last answer again once they are used up, and keeps what it was asked.
    sealed class ScriptedGit(params Result<string>[] answers) : IGit
    {
        public List<string> Asked { get; } = [];

        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments) =>
            Run(repoOrWorktree, TimeSpan.FromSeconds(60), arguments);

        public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments)
        {
            Asked.Add($"{repoOrWorktree}|{timeout.TotalSeconds}|{string.Join(' ', arguments)}");
            return Task.FromResult(answers[Math.Min(Asked.Count, answers.Length) - 1]);
        }
    }

    static Task<Result<string>> Fetch(IGit git, Action<string>? trace = null) =>
        git.Fetch("clone", TimeSpan.FromMinutes(3), ["--prune", "origin"], trace, TimeSpan.Zero);

    [Theory]
    [InlineData(Moved)]
    [InlineData(Held)]
    [InlineData(Replaced)]
    public async Task A_fetch_that_lost_the_race_is_run_again_the_same_way(string error)
    {
        var git = new ScriptedGit(Result.Failure<string>(error), "");
        var traced = new List<string>();

        Assert.True((await Fetch(git, traced.Add)).IsSuccess);

        Assert.Equal(["clone|180|fetch --prune origin", "clone|180|fetch --prune origin"], git.Asked);
        Assert.Contains(error, Assert.Single(traced));
    }

    [Theory]
    [InlineData(Offline)]
    [InlineData(NoAccess)]
    public async Task Any_other_failure_is_returned_at_once(string error)
    {
        var git = new ScriptedGit(Result.Failure<string>(error), "");

        Assert.Equal(error, (await Fetch(git)).Error);
        Assert.Single(git.Asked);
    }

    [Fact]
    public async Task A_lock_that_never_goes_away_fails_with_gits_message_after_four_runs()
    {
        var git = new ScriptedGit(Result.Failure<string>(Held));

        Assert.Equal(Held, (await Fetch(git)).Error);
        Assert.Equal(4, git.Asked.Count);
    }
}
