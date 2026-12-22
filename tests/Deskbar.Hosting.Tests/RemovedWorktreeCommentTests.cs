using System.Diagnostics;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting.Tests;

// A comment for a hosted session whose worktree is gone (Deskbar task 16693cca), through RemoteHosting itself: the act comes
// over the link, the worktree is made again with real git, and only then is the comment carried out.
public sealed class RemovedWorktreeCommentTests : IDisposable
{
    const string SessionId = "28d9ef74-4787-4038-811c-eed384015543";
    readonly string temp = Path.Combine(Path.GetTempPath(), "deskbar-wake-test-" + Guid.NewGuid().ToString("N"));
    readonly Guid taskId = Guid.NewGuid();
    readonly ProcessGit git = new();
    readonly FakeLink link = new();
    readonly List<(string Text, bool FolderThere)> carried = [];
    Result<HostedActOutcome> outcome = new HostedActOutcome(HostedActRoad.Resumed);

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

    sealed class NoClaude : IClaudeCli
    {
        public Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout) =>
            Task.FromResult(Result.Failure<string>("no claude in this test"));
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
        public readonly ReplaySubject<LinkMessage> Sent = new();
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

    string Clone => Path.Combine(temp, "clone");
    string Folder => Path.Combine(Clone, ".claude", "worktrees", "remote-main-a9475f99");

    public RemovedWorktreeCommentTests()
    {
        Directory.CreateDirectory(Path.Combine(temp, "state"));
        Git(temp, "init", "--bare", "-b", "main", "origin.git");
        Git(temp, "clone", "origin.git", "clone");
        File.WriteAllText(Path.Combine(Clone, "base.txt"), "base");
        Git(Clone, "add", ".");
        Git(Clone, "-c", "user.email=test@example.invalid", "-c", "user.name=Test", "commit", "-m", "base");
        Git(Clone, "push", "origin", "HEAD:main");
        var session = new HostedSession(taskId, HostedState.Ended, SessionId[..8], SessionId, Folder, "a task", null, DateTimeOffset.Now);
        File.WriteAllText(Path.Combine(temp, "state", "hosted.json"),
            JsonSerializer.Serialize(new { sessions = new[] { session } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
    }

    void Git(string folder, params string[] arguments)
    {
        var result = git.Run(folder, arguments).GetAwaiter().GetResult();
        Assert.True(result.IsSuccess, $"git {string.Join(" ", arguments)}: {(result.IsFailure ? result.Error : "")}");
    }

    RemoteHosting Host() =>
        new(new Settings(temp), HostPaths.Current(path => path), link, new NoClaude(), git, Path.Combine(temp, "state"),
            Observable.Never<AgentsRead>(), () => Maybe<string>.None, _ => { },
            act: request =>
            {
                carried.Add((request.Text, File.Exists(Path.Combine(request.Folder, "base.txt"))));
                return Task.FromResult(outcome);
            },
            trustFile: Path.Combine(temp, "claude.json"));

    async Task<HostedActDone> Comment(string text)
    {
        var act = new HostedAct(Guid.NewGuid(), taskId, SessionId, HostedActKind.Comment, text);
        var answer = link.Sent.OfType<HostedActDone>().Where(done => done.Id == act.Id).Timeout(TimeSpan.FromSeconds(60)).FirstAsync().GetAwaiter();
        link.Incoming.OnNext(act);
        return await answer;
    }

    public void Dispose()
    {
        // git marks its object files read-only, which Directory.Delete refuses.
        Directory.EnumerateFiles(temp, "*", SearchOption.AllDirectories).ToList().ForEach(file => File.SetAttributes(file, FileAttributes.Normal));
        Directory.Delete(temp, recursive: true);
    }

    // The line that tells the session is owed until a comment went through, and then said no more.
    [Fact]
    public async Task A_comment_makes_the_removed_worktree_again_and_tells_the_session_once()
    {
        using var host = Host();
        outcome = Result.Failure<HostedActOutcome>("refused");
        Assert.Equal("refused", (await Comment("one")).Error);
        outcome = new HostedActOutcome(HostedActRoad.Resumed);
        Assert.Null((await Comment("two")).Error);
        await Comment("three");

        Assert.All(carried, c => Assert.True(c.FolderThere));
        Assert.Contains("detached at origin/main", carried[0].Text);
        Assert.StartsWith("two", carried[1].Text);
        Assert.Contains("detached at origin/main", carried[1].Text);
        Assert.Equal("three", carried[2].Text);
    }

    // What a removal that failed half way leaves: git there would find the main checkout, so nothing is resumed in it.
    [Fact]
    public async Task A_leftover_folder_that_is_no_worktree_is_refused_and_kept()
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "left.txt"), "left");
        using var host = Host();

        Assert.Contains("is not a git worktree", (await Comment("one")).Error);

        Assert.Empty(carried);
        Assert.True(File.Exists(Path.Combine(Folder, "left.txt")));
    }
}
