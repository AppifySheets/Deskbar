using System.IO;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;
using Xunit;

namespace Deskbar.Windows.Tests;

// WHAT A MOVE COUNTS AS UNPUSHED, AGAINST REAL GIT (Deskbar task 36b6e5e1). A pull request merged with "Rebase and merge"
// lands on main as copies of its commits with new ids, and its branch is deleted; the worktree it was made in still holds
// the originals. SessionMove.ReadWork must not count those as work that would stay behind (IT-PC094 refused a move over
// exactly that), and must still count a commit whose change is on no branch of origin. The repos live in a unique folder
// under the temp folder and are deleted at the end; no window, no real repo, safe on a desktop in use:
//   dotnet test tests/Deskbar.Windows.Tests --filter "FullyQualifiedName~SessionMoveGitTests"
// Without git on the machine the test returns at once (xunit 2.9 cannot skip at run time).
public class SessionMoveGitTests
{
    // Runs git as person "t" and throws with its message when it fails: this is set-up, a failure is the test's own problem.
    static async Task<string> G(IGit git, string folder, params string[] arguments) =>
        await git.Run(folder, ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. arguments]) is var result
        && result.IsSuccess
            ? result.Value
            : throw new InvalidOperationException($"git {string.Join(' ', arguments)} in {folder}: {result.Error}");

    // Best effort: git makes read-only files (packs, objects), and a leftover temp folder is harmless.
    static void Delete(string folder)
    {
        try
        {
            new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).ToList().ForEach(f => f.Attributes = FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    static async Task Commit(IGit git, string folder, string file)
    {
        await File.WriteAllTextAsync(Path.Combine(folder, file), file + "\n");
        await G(git, folder, "add", ".");
        await G(git, folder, "commit", "-m", file);
    }

    [Fact]
    public async Task A_commit_rebase_merged_into_main_is_not_unpushed_work_and_one_on_no_branch_still_is()
    {
        if (GitCli.Find().HasNoValue) return;
        var git = new GitCli();
        var root = Path.Combine(Path.GetTempPath(), $"deskbar-movegit-{Guid.NewGuid():N}");
        try
        {
            var origin = Path.Combine(root, "origin.git");
            var repo = Path.Combine(root, "clone");
            var merger = Path.Combine(root, "merger");
            var worktree = Path.Combine(repo, ".claude", "worktrees", "topic");
            Directory.CreateDirectory(root);
            await G(git, root, "init", "--bare", "-b", "main", origin);
            await G(git, root, "clone", origin, repo);
            await Commit(git, repo, "first.txt");
            await G(git, repo, "branch", "-M", "main");
            await G(git, repo, "push", "-u", "origin", "main");
            // origin/HEAD, as `git clone` of a non-empty origin sets it (the clone above was of an empty one).
            await G(git, repo, "remote", "set-head", "origin", "main");

            // The task's worktree: a commit on its own branch, pushed, as a pull request's branch is.
            await G(git, repo, "worktree", "add", "-b", "topic", worktree, "origin/main");
            await Commit(git, worktree, "topic.txt");
            await G(git, worktree, "push", "-u", "origin", "topic");

            // "Rebase and merge" elsewhere: main moves on, the topic commit is copied on top with a new id, the branch goes.
            await G(git, root, "clone", origin, merger);
            await Commit(git, merger, "other.txt");
            await G(git, merger, "fetch", "origin", "topic");
            await G(git, merger, "cherry-pick", "FETCH_HEAD");
            await G(git, merger, "push", "origin", "main", ":topic");
            await G(git, worktree, "fetch", "--prune", "origin");

            var merged = await SessionMove.ReadWork(git, worktree);
            Assert.Equal(0, merged.NotOnOrigin.Value);
            Assert.True(SessionMove.NotPushed(worktree, merged).HasNoValue);

            // A commit made after the merge is on no branch of origin, by id or by patch: it still holds the move.
            await Commit(git, worktree, "later.txt");
            var later = await SessionMove.ReadWork(git, worktree);
            Assert.Equal(1, later.NotOnOrigin.Value);
            Assert.Contains("1 commit that no branch on origin has", SessionMove.NotPushed(worktree, later).Value);
        }
        finally
        {
            Delete(root);
        }
    }
}
