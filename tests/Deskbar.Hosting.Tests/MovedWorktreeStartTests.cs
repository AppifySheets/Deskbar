using System.Diagnostics;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting.Tests;

// A start on a branch whose shared worktree an earlier session moved to a branch of its own (Deskbar task 09fe9147),
// through RemoteHosting itself with real git. IT-PC094 refused every such start until the folder was removed by hand.
public sealed class MovedWorktreeStartTests : IDisposable
{
    const string Origin = "https://github.com/acme/thing.git";
    readonly string temp = Path.Combine(Path.GetTempPath(), "deskbar-moved-test-" + Guid.NewGuid().ToString("N"));
    readonly Guid taskId = Guid.Parse("08d8aebb-fc53-4b7a-a201-7df1dc83073c");
    readonly ProcessGit git = new();
    readonly FakeLink link = new();
    readonly RecordingClaude claude = new();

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

    // Refuses every launch, after writing down the folder it was asked to run in: the folder is what these tests are about.
    sealed class RecordingClaude : IClaudeCli
    {
        public readonly List<string?> Folders = [];

        public Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout)
        {
            Folders.Add(workingDirectory);
            return Task.FromResult(Result.Failure<string>("no claude in this test"));
        }
    }

    sealed class Settings(string root) : IHostSettings
    {
        public IObservable<Unit> Changed => Observable.Never<Unit>();
        public Guid MachineId() => Guid.Empty;
        public bool RemoteServer => true;
        public string? RemoteListenAddress => null;
        public int? RemotePort => null;
        public string? RemoteWorkRoot => root;
        public bool ClaudeTasksInEffect => true;
        public int ClaudeMaxSessions => 4;
    }

    sealed class FakeLink : IRemoteLink
    {
        public readonly Subject<LinkMessage> Incoming = new();
        public readonly Subject<LinkMessage> Sent = new();
        public LinkStatus Server { get; } = new(LinkState.Connected);
        public IReadOnlyList<ServerLink> Servers => [];
        public Maybe<string> PairingsProblem => Maybe<string>.None;
        public IObservable<Unit> Changed => Observable.Never<Unit>();
        public Maybe<PairAttempt> LastPair => Maybe<PairAttempt>.None;
        public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() => Result.Failure<(string, string, DateTimeOffset)>("no");
        public Result BeginPair(string endpoint, string code) => Result.Failure("no");
        public Result Unpair(string server) => Result.Failure("no");
        public Result Forget() => Result.Failure("no");
        public IObservable<LinkMessage> FromClient => Incoming;
        public IObservable<ServerMessage> FromServer => Observable.Never<ServerMessage>();
        public Task<Result> ToServer(Guid server, LinkMessage message) => Task.FromResult(Result.Failure("no"));

        public Task<Result> ToClient(LinkMessage message)
        {
            lock (Sent) Sent.OnNext(message);
            return Task.FromResult(Result.Success());
        }
    }

    string Clone => Path.Combine(temp, "thing");
    string Shared => Path.Combine(Clone, ".claude", "worktrees", "remote-feat+x");
    string Own => Shared + "-08d8aebb";

    // The clone's origin reads as a GitHub address, which is all the server takes, and git is told to find it in a folder.
    public MovedWorktreeStartTests()
    {
        Directory.CreateDirectory(Path.Combine(temp, "state"));
        Git(temp, "init", "--bare", "-b", "main", "origin.git");
        Git(temp, "clone", "origin.git", "thing");
        Git(Clone, "config", "user.email", "test@example.invalid");
        Git(Clone, "config", "user.name", "Test");
        Git(Clone, "commit", "--allow-empty", "-m", "base");
        Git(Clone, "push", "origin", "HEAD:main", "HEAD:feat/x");
        Git(Clone, "remote", "set-url", "origin", Origin);
        Git(Clone, "config", $"url.{new Uri(Path.Combine(temp, "origin.git")).AbsoluteUri}.insteadOf", Origin);
        Git(Clone, "fetch", "origin");
        Git(Clone, "worktree", "add", "--track", "-B", "feat/x", Shared, "origin/feat/x");
    }

    string Git(string folder, params string[] arguments)
    {
        var result = git.Run(folder, arguments).GetAwaiter().GetResult();
        Assert.True(result.IsSuccess, $"git {string.Join(" ", arguments)}: {(result.IsFailure ? result.Error : "")}");
        return result.Value.Trim();
    }

    RemoteHosting Host() =>
        new(new Settings(temp), HostPaths.Current(path => path), link, claude, git, Path.Combine(temp, "state"),
            Observable.Never<AgentsRead>(), () => Maybe<string>.None, _ => { }, trustFile: Path.Combine(temp, "claude.json"));

    // Sends the start and answers why it ended: always a refusal here, Claude's own when the folder was prepared.
    async Task<string?> Start()
    {
        var refused = link.Sent.OfType<HostedRows>().SelectMany(rows => rows.Rows)
            .Where(row => row.TaskId == taskId && row.State == HostedState.Refused).Timeout(TimeSpan.FromSeconds(60)).FirstAsync().GetAwaiter();
        link.Incoming.OnNext(new StartHosted(taskId, "a task", new HostedFolder("thing", Origin, "feat/x"), ["--bg", "hello"], "", ""));
        return (await refused).Problem;
    }

    public void Dispose()
    {
        // git marks its object files read-only, which Directory.Delete refuses.
        Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories).ToList().ForEach(file => File.SetAttributes(file, FileAttributes.Normal));
        Directory.Delete(temp, recursive: true);
    }

    [Fact]
    public async Task A_worktree_still_on_its_branch_is_used_again()
    {
        using var host = Host();

        Assert.Contains("no claude in this test", await Start());

        Assert.Equal([Shared], claude.Folders);
    }

    [Fact]
    public async Task A_worktree_moved_to_another_branch_is_left_alone_and_the_task_gets_its_own()
    {
        Git(Shared, "checkout", "-b", "feat/y");
        File.WriteAllText(Path.Combine(Shared, "work.txt"), "work");
        Git(Shared, "add", ".");
        using var host = Host();

        Assert.Contains("no claude in this test", await Start());

        Assert.Equal([Own], claude.Folders);
        Assert.Equal("feat/y", Git(Shared, "symbolic-ref", "--short", "HEAD"));
        Assert.Contains("work.txt", Git(Shared, "status", "--porcelain"));
        Assert.Equal(Git(Clone, "rev-parse", "origin/feat/x"), Git(Own, "rev-parse", "HEAD"));
        Assert.Equal("HEAD", Git(Own, "rev-parse", "--abbrev-ref", "HEAD"));
        // Recorded as the task's own folder, so it is removed with its record.
        Assert.Contains("\"fresh\":true", File.ReadAllText(Path.Combine(temp, "state", "hosted.json")).Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
    }

    // The task's session made a branch in its own folder too, and the shared folder is back on its branch: the next start of
    // the same task still goes to its own folder, where its work is.
    [Fact]
    public async Task The_tasks_own_folder_is_used_again_on_the_next_start()
    {
        Git(Shared, "checkout", "-b", "feat/y");
        using var host = Host();
        await Start();
        Git(Own, "checkout", "-b", "feat/z");
        Git(Shared, "checkout", "feat/x");

        // A new start first answers with the record as starting, so the refusal waited for is this start's own.
        Assert.Contains("no claude in this test", await Start());

        Assert.Equal([Own, Own], claude.Folders);
    }

    // The task's own earlier session moved the shared folder and left work there: the task goes back to it, work and all.
    [Fact]
    public async Task A_task_goes_back_to_the_shared_folder_its_own_session_moved()
    {
        using var host = Host();
        await Start();
        Git(Shared, "checkout", "-b", "feat/y");
        File.WriteAllText(Path.Combine(Shared, "work.txt"), "work");
        Git(Shared, "add", ".");

        Assert.Contains("no claude in this test", await Start());

        Assert.Equal([Shared, Shared], claude.Folders);
        Assert.Equal("feat/y", Git(Shared, "symbolic-ref", "--short", "HEAD"));
        Assert.Contains("work.txt", Git(Shared, "status", "--porcelain"));
    }
}
