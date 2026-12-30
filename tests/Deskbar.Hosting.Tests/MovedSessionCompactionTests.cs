using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Hosting.Tests;

// A session moved to this server is compacted, when the rule says so, between its transcript's placing and its resume
// (Deskbar task 7fa337d4), through RemoteHosting itself. The rule is the app's (ClaudeSessions.CompactMoved); here only the
// order, what a compaction cut short does, and that an ordinary start never asks. Git is faked: the clone is there.
public sealed class MovedSessionCompactionTests : IDisposable
{
    const string SessionId = "72d2d77c-4787-4038-811c-eed384015543";
    const string Origin = "https://github.com/owner/repo.git";
    readonly string temp = Path.Combine(Path.GetTempPath(), "deskbar-moved-test-" + Guid.NewGuid().ToString("N"));
    readonly Guid taskId = Guid.NewGuid();
    readonly FakeLink link = new();
    readonly List<string> steps = [];

    // Every git call succeeds; `remote get-url` style reads answer the origin, so the folder reads as the repo's clone.
    sealed class FakeGit : IGit
    {
        public Task<Result<string>> Run(string repoOrWorktree, params string[] arguments) =>
            Task.FromResult(Result.Success(arguments.Contains("remote") ? Origin : ""));

        public Task<Result<string>> Run(string repoOrWorktree, TimeSpan timeout, params string[] arguments) => Run(repoOrWorktree, arguments);
    }

    sealed class FakeClaude(List<string> steps) : IClaudeCli
    {
        public Task<Result<string>> Run(IReadOnlyList<string> arguments, string? workingDirectory, TimeSpan timeout)
        {
            steps.Add("claude");
            return Task.FromResult(Result.Success("backgrounded · 72d2d77c"));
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

    // The clone as HostedClones finds one: a folder with a .git\config naming the origin. The transcript is in place already.
    public MovedSessionCompactionTests()
    {
        Directory.CreateDirectory(Path.Combine(temp, "state"));
        Directory.CreateDirectory(Path.Combine(temp, "repo", ".git"));
        File.WriteAllText(Path.Combine(temp, "repo", ".git", "config"), $"[remote \"origin\"]\n\turl = {Origin}\n");
        File.WriteAllText(Path.Combine(temp, "placed.jsonl"), "{}");
    }

    RemoteHosting Host(Func<Guid, string, string, Task<Result<bool>>> compact) =>
        new(new Settings(temp), HostPaths.Current(path => path), link, new FakeClaude(steps), new FakeGit(), Path.Combine(temp, "state"),
            Observable.Never<AgentsRead>(), () => Maybe<string>.None, _ => { },
            transcriptPathFor: (_, _) => Path.Combine(temp, "placed.jsonl"),
            approveMoves: _ => steps.Add("approve"),
            trustFile: Path.Combine(temp, "claude.json"),
            compactMoved: compact);

    // Sends the start and answers the row it settles in, running or refused.
    async Task<HostedRow> Start(string? resume)
    {
        var settled = link.Sent.OfType<HostedRows>().SelectMany(rows => rows.Rows)
            .Where(row => row.TaskId == taskId && row.State != HostedState.Starting)
            .Timeout(TimeSpan.FromSeconds(30)).FirstAsync().GetAwaiter();
        link.Incoming.OnNext(new StartHosted(taskId, "a task", new HostedFolder(null, Origin, null), ["--bg", "--resume", SessionId, "moved"], "", "")
        {
            Resume = resume,
            Logins = ["login:one:two"],
        });
        return await settled;
    }

    public void Dispose() => Directory.Delete(temp, recursive: true);

    [Fact]
    public async Task A_moved_session_is_compacted_before_its_resume_and_its_account_approved_again()
    {
        using var host = Host((task, session, folder) =>
        {
            Assert.Equal((taskId, SessionId, Path.Combine(temp, "repo")), (task, session, folder));
            steps.Add("compact");
            return Task.FromResult(Result.Success(true));
        });

        var row = await Start(SessionId);

        Assert.True(row.State == HostedState.Running, row.Problem);
        Assert.Equal(["approve", "compact", "approve", "claude"], steps);
    }

    // Warm or small: nothing ran, so nothing could have put an older .claude.json back.
    [Fact]
    public async Task A_moved_session_that_needs_no_compaction_is_resumed_as_it_came()
    {
        using var host = Host((_, _, _) => Task.FromResult(Result.Success(false)));

        var row = await Start(SessionId);

        Assert.True(row.State == HostedState.Running, row.Problem);
        Assert.Equal(["approve", "claude"], steps);
    }

    // Deskbar closed during the compaction: its claude may still write the transcript, so nothing is launched on it, and the
    // refusal is one the client tries again. Until then the start holds a restart back.
    [Fact]
    public async Task A_compaction_cut_short_launches_nothing_and_is_tried_again()
    {
        var answer = new TaskCompletionSource<Result<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host((_, _, _) => { asked.SetResult(); return answer.Task; });

        var settled = Start(SessionId);
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(host.StartsUnderWay);
        answer.SetResult(Result.Failure<bool>(HostedBook.RestartedMidStart));
        var row = await settled;

        Assert.Equal(HostedState.Refused, row.State);
        Assert.True(StartRefusals.NotNow(row.Problem));
        Assert.False(host.StartsUnderWay);
        Assert.Equal(["approve"], steps);
    }

    [Fact]
    public async Task A_start_that_resumes_nothing_is_never_compacted()
    {
        using var host = Host((_, _, _) => throw new InvalidOperationException("asked for a fresh start"));

        var row = await Start(null);

        Assert.True(row.State == HostedState.Running, row.Problem);
        Assert.Equal(["approve", "claude"], steps);
    }
}
