using System.IO;
using System.Reactive.Concurrency;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Claude;
using Xunit;
using Xunit.Abstractions;

namespace Deskbar.Windows.Tests;

// THE WORKTREE SWEEP AGAINST REAL GIT (Deskbar task f3a15645, plan Task 7 step 6). Everything that is not git is a fake: the
// board is real but in memory, there are no transcripts, no live agents, the UI marshal runs inline and the process scan
// finds nothing. The repos live in a unique folder under the temp folder and are deleted at the end. It opens no window and
// touches no real repo or worktree, so it is safe to run on a desktop in use:
//   dotnet test tests/Deskbar.Windows.Tests --filter "FullyQualifiedName~WorktreeCleanupGitTests"
// Without git on the machine the test returns at once (xunit 2.9 cannot skip at run time).
public class WorktreeCleanupGitTests(ITestOutputHelper output)
{
    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // Runs git and throws with its message when it fails: this is test set-up, a failure here is the test's own problem.
    static async Task<string> G(IGit git, string folder, params string[] arguments)
    {
        var result = await git.Run(folder, ["-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", .. arguments]);
        return result.IsSuccess ? result.Value : throw new InvalidOperationException($"git {string.Join(' ', arguments)} in {folder}: {result.Error}");
    }

    // Deletes a folder git has made read-only files in (packs, objects); best effort, a leftover temp folder is harmless.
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

    [Fact]
    public async Task Merged_worktree_goes_and_unmerged_or_dirty_ones_stay()
    {
        if (GitCli.Find().HasNoValue) return;
        var git = new GitCli();
        var root = Path.Combine(Path.GetTempPath(), $"deskbar-wtcleanup-{Guid.NewGuid():N}");
        try
        {
            var origin = Path.Combine(root, "origin.git");
            var repo = Path.Combine(root, "clone");
            Directory.CreateDirectory(root);
            await G(git, root, "init", "--bare", "-b", "main", origin);
            await G(git, root, "clone", origin, repo);
            await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "first\n");
            // .env is an ignored file that may matter (finding 10), bin/ is regenerable build output.
            await File.WriteAllTextAsync(Path.Combine(repo, ".gitignore"), ".env\nbin/\n");
            await G(git, repo, "add", ".");
            await G(git, repo, "commit", "-m", "first");
            await G(git, repo, "branch", "-M", "main");
            await G(git, repo, "push", "-u", "origin", "main");

            var folders = new[] { "a", "b", "c", "d", "e" }.ToDictionary(n => n, n => Path.Combine(repo, ".claude", "worktrees", n));
            // One after the other: git locks the repo while it adds a worktree.
            await G(git, repo, "worktree", "add", "-b", "a", folders["a"]);
            await G(git, repo, "worktree", "add", "-b", "b", folders["b"]);
            await G(git, repo, "worktree", "add", "-b", "c", folders["c"]);
            await G(git, repo, "worktree", "add", "-b", "d", folders["d"]);
            await G(git, repo, "worktree", "add", "-b", "e", folders["e"]);

            // (a) merged: a commit of its own that is also on origin/main.
            await File.WriteAllTextAsync(Path.Combine(folders["a"], "a.txt"), "a\n");
            await G(git, folders["a"], "add", ".");
            await G(git, folders["a"], "commit", "-m", "a");
            await G(git, folders["a"], "push", "origin", "HEAD:main");
            // (b) a commit that is nowhere else.
            await File.WriteAllTextAsync(Path.Combine(folders["b"], "b.txt"), "b\n");
            await G(git, folders["b"], "add", ".");
            await G(git, folders["b"], "commit", "-m", "b");
            // (c) nothing of its own, but an untracked source file nobody committed.
            Directory.CreateDirectory(Path.Combine(folders["c"], "src"));
            await File.WriteAllTextAsync(Path.Combine(folders["c"], "src", "New.cs"), "class New {}\n");

            // (d) merged and clean, but with an ignored .env nobody committed. (e) the same with only ignored build output.
            await File.WriteAllTextAsync(Path.Combine(folders["d"], ".env"), "SECRET=1\n");
            Directory.CreateDirectory(Path.Combine(folders["e"], "bin"));
            await File.WriteAllTextAsync(Path.Combine(folders["e"], "bin", "x.dll"), "x");

            // One Closed task owning all five through the folders its sessions recorded.
            var tasks = new TaskService(new MemoryStore(), () => DateTimeOffset.UtcNow);
            var task = tasks.Create("Finished work", Maybe<Guid>.None, new TaskSession("s-a", folders["a"], DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None)).Value;
            tasks.Join(task.Id, new TaskSession("s-b", folders["b"], DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None));
            tasks.Join(task.Id, new TaskSession("s-c", folders["c"], DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None));
            tasks.Join(task.Id, new TaskSession("s-d", folders["d"], DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None));
            tasks.Join(task.Id, new TaskSession("s-e", folders["e"], DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None));
            var closed = tasks.Close(task.Id, stoppingClaude: true, anyway: true);
            output.WriteLine($"close: {(closed.IsSuccess ? "ok" : closed.Error)}");
            Assert.True(closed.IsSuccess);

            var traces = new List<string>();
            using var cleanup = new WorktreeCleanup(tasks, () => true, git, _ => Maybe<string>.None, () => [],
                ImmediateScheduler.Instance, Path.Combine(root, "claude-home"), line => { traces.Add(line); output.WriteLine(line); },
                background: new NeverScheduler(), processesIn: _ => [], endProcesses: _ => 0, deskbarFolders: []);

            // `cleanup` starts the sweep and returns at once; the report is read once it has finished (finding 1).
            var started = cleanup.Start(dryRun: true);
            Assert.True(started.IsSuccess);
            Assert.Contains("started a cleanup (dry run)", started.Value);
            var dry = await Finished(cleanup);
            output.WriteLine(dry);
            Assert.StartsWith("Dry run finished", dry);
            Assert.True(Directory.Exists(folders["a"]), "a dry run removes nothing");

            Assert.True(cleanup.Start(dryRun: false).IsSuccess);
            var real = await Finished(cleanup);
            output.WriteLine(real);

            // (a) is gone, with its branch.
            Assert.False(Directory.Exists(folders["a"]));
            Assert.DoesNotContain("a", (await G(git, repo, "branch", "--format=%(refname:short)")).Split('\n').Select(l => l.Trim()));
            // (b) and (c) stay, each with its reason.
            Assert.True(Directory.Exists(folders["b"]));
            Assert.True(Directory.Exists(folders["c"]));
            Assert.Contains("not on main", real);
            Assert.Contains("New.cs", real);
            // (d) stays for its ignored .env, (e) goes: only its ignored bin/ folder was there.
            Assert.True(Directory.Exists(folders["d"]));
            Assert.False(Directory.Exists(folders["e"]));
            Assert.Contains("ignored files that may matter, such as .env", real);

            // The closed task got one line, for the removed one only, and its session moved to the repo.
            var after = tasks.Board.Tasks.Single();
            Assert.Contains(after.Comments, c => c.Markdown.StartsWith("Removed its worktree `a` and branch `a` ("));
            Assert.DoesNotContain(after.Comments, c => c.Markdown.Contains("`b`") || c.Markdown.Contains("`c`") || c.Markdown.Contains("`d`"));
            Assert.Equal(Path.GetFullPath(repo), Path.GetFullPath(after.Sessions.Single(s => s.Id == "s-a").Folder));
            Assert.Contains(traces, t => t.StartsWith("worktree sweep: removed 2"));
        }
        finally
        {
            Delete(root);
        }
    }

    // Waits for the sweep `Start` began (Report says "a sweep is running" until it is done) and returns its report.
    static async Task<string> Finished(WorktreeCleanup cleanup)
    {
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (cleanup.Report().StartsWith("a sweep is running") && DateTime.UtcNow < deadline)
            await Task.Delay(50);
        return cleanup.Report();
    }

    // A scheduler that never runs anything, so the sweep's 10-minute timer cannot fire during a test.
    sealed class NeverScheduler : IScheduler
    {
        public DateTimeOffset Now => DateTimeOffset.UtcNow;

        public IDisposable Schedule<TState>(TState state, Func<IScheduler, TState, IDisposable> action) => System.Reactive.Disposables.Disposable.Empty;

        public IDisposable Schedule<TState>(TState state, TimeSpan dueTime, Func<IScheduler, TState, IDisposable> action) => System.Reactive.Disposables.Disposable.Empty;

        public IDisposable Schedule<TState>(TState state, DateTimeOffset dueTime, Func<IScheduler, TState, IDisposable> action) => System.Reactive.Disposables.Disposable.Empty;
    }
}
