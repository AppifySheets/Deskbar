using System.IO;
using System.Threading;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// CommentWaker.WaitForSession (Deskbar task 5f6b6e46): the watch remembers its news as seen before it sends the nudge, so a
// nudge planned Nothing (no session of the task can be resumed) used to be lost without a word. Now it waits, the thread
// says so once, and the next session that joins the task gets it. The board, the inbox and the waker are real; the resume
// is recorded instead of running `claude --bg --resume`, and `claude agents` lists nothing.
public sealed class SessionlessNudgeTests : IDisposable
{
    const string Old = "4f1d2c3b-0000-4000-8000-000000000001";
    const string New = "4f1d2c3b-0000-4000-8000-000000000002";
    const string Folder = @"C:\repos\Deskbar";

    readonly string inboxFolder = Directory.CreateTempSubdirectory("deskbar-sessionless-").FullName;
    readonly TaskService tasks = new(new MemoryStore(), () => DateTimeOffset.UtcNow, zone: TimeZoneInfo.Utc);
    readonly CommentInbox inbox;
    readonly List<(Guid Task, string Session, string Message, WakeReason Reason)> resumes = [];
    readonly ReplaySubject<IReadOnlyCollection<ClaudeAgent>> live = new(1);

    public SessionlessNudgeTests() => inbox = new CommentInbox(inboxFolder, () => DateTimeOffset.UtcNow);

    public void Dispose() => Directory.Delete(inboxFolder, recursive: true);

    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    [Fact]
    public void A_nudge_no_session_can_take_waits_and_goes_to_the_next_session_that_joins()
    {
        // The old session's transcript is gone: only the new one, once it joins, can be resumed.
        var task = tasks.Create("Review the pull request", Maybe<Guid>.None, new TaskSession(Old, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;
        using var waker = Waker(session => session.Id == New);

        tasks.SendWatchNudge(new WatchNudge(task.Id, "The reviewer replied on GitHub."));

        Assert.True(SpinWait.SpinUntil(() => Thread(task.Id).Contains(CommentWaker.NoSessionForNudgeLine), TimeSpan.FromSeconds(10)));
        Assert.Empty(resumes);

        // A list with the task's sessions unchanged lets nothing go.
        live.OnNext([]);
        Assert.False(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromMilliseconds(500)));

        Assert.True(tasks.Join(task.Id, new TaskSession(New, Folder, DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None)).IsSuccess);
        live.OnNext([]);

        Assert.True(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromSeconds(10)));
        var resume = Assert.Single(resumes);
        Assert.Equal((task.Id, New, WakeReason.WatchNudge), (resume.Task, resume.Session, resume.Reason));
        Assert.Contains("The reviewer replied on GitHub.", resume.Message);
        // Said once, not again when it went.
        Assert.Single(Thread(task.Id), line => line == CommentWaker.NoSessionForNudgeLine);
    }

    [Fact]
    public void The_same_news_waits_once_per_task()
    {
        var task = tasks.Create("Review the pull request", Maybe<Guid>.None, new TaskSession(Old, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;
        using var waker = Waker(session => session.Id == New);

        tasks.SendWatchNudge(new WatchNudge(task.Id, "The reviewer replied on GitHub."));
        tasks.SendWatchNudge(new WatchNudge(task.Id, "The reviewer replied on GitHub."));
        Assert.True(SpinWait.SpinUntil(() => Thread(task.Id).Contains(CommentWaker.NoSessionForNudgeLine), TimeSpan.FromSeconds(10)));

        Assert.True(tasks.Join(task.Id, new TaskSession(New, Folder, DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None)).IsSuccess);
        live.OnNext([]);

        Assert.True(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromSeconds(10)));
        Assert.False(SpinWait.SpinUntil(() => resumes.Count > 1, TimeSpan.FromMilliseconds(500)));
    }

    // Review of the branch: a change that still leaves no session to take it parks the nudge again, without a second line.
    [Fact]
    public void Parked_again_after_a_change_that_brings_no_session_it_is_not_said_twice()
    {
        const string Other = "4f1d2c3b-0000-4000-8000-000000000003";
        var task = tasks.Create("Review the pull request", Maybe<Guid>.None, new TaskSession(Old, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;
        using var waker = Waker(session => session.Id == New);

        tasks.SendWatchNudge(new WatchNudge(task.Id, "The reviewer replied on GitHub."));
        Assert.True(SpinWait.SpinUntil(() => Thread(task.Id).Contains(CommentWaker.NoSessionForNudgeLine), TimeSpan.FromSeconds(10)));

        // A session with no transcript either joins: the nudge is planned again, finds nobody, and waits again.
        Assert.True(tasks.Join(task.Id, new TaskSession(Other, Folder, DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None)).IsSuccess);
        live.OnNext([]);
        Assert.False(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromMilliseconds(500)));

        Assert.True(tasks.Join(task.Id, new TaskSession(New, Folder, DateTimeOffset.UtcNow, Maybe<DateTimeOffset>.None)).IsSuccess);
        live.OnNext([]);

        Assert.True(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromSeconds(10)));
        Assert.Equal(New, Assert.Single(resumes).Session);
        Assert.Single(Thread(task.Id), line => line == CommentWaker.NoSessionForNudgeLine);
    }

    IReadOnlyList<string> Thread(Guid taskId) =>
        tasks.Board.Tasks.Single(t => t.Id == taskId).Comments.Select(c => c.Markdown).ToList();

    // A real CommentWaker over an empty list of sessions, whose resumes are recorded.
    CommentWaker Waker(Func<TaskSession, bool> hasTranscript)
    {
        live.OnNext([]);
        return new CommentWaker(tasks, () => true, live, hasTranscript, _ => false, inbox,
            (taskId, session, message, _, reason) =>
            {
                resumes.Add((taskId, session.Id, message, reason));
                return System.Threading.Tasks.Task.FromResult(Result.Success());
            },
            _ => System.Threading.Tasks.Task.FromResult(Result.Success()));
    }
}
