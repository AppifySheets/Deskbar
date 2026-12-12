using System.IO;
using System.Threading;
using System.Reactive.Subjects;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// CommentWaker.Orphaned (Deskbar task 9beb03dc): a waiter retired because its Claude process had gone used to leave what
// its inbox held for nobody, so task 861bbb5a sat a day with a deploy settle, a stalled ask and the manager's comment
// unread. Now the sweep hands the session to Orphaned, which resumes it with the inbox. The board, the inbox and the
// waker are real; the resume is recorded instead of running `claude --bg --resume`, and `claude agents` lists nothing,
// as it does once the session's process has gone.
public sealed class OrphanedInboxTests : IDisposable
{
    const string Session = "4f1d2c3b-0000-4000-8000-000000000001";
    const string Folder = @"C:\repos\Deskbar";

    readonly string inboxFolder = Directory.CreateTempSubdirectory("deskbar-orphaned-").FullName;
    readonly TaskService tasks = new(new MemoryStore(), () => DateTimeOffset.UtcNow, zone: TimeZoneInfo.Utc);
    readonly CommentInbox inbox;
    readonly List<(Guid Task, string Session, string Message, WakeReason Reason)> resumes = [];

    public OrphanedInboxTests() => inbox = new CommentInbox(inboxFolder, () => DateTimeOffset.UtcNow);

    public void Dispose() => Directory.Delete(inboxFolder, recursive: true);

    sealed class MemoryStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    [Fact]
    public void A_retired_waiter_with_messages_in_its_inbox_resumes_the_session_with_them()
    {
        var task = tasks.Create("Priority tasks", Maybe<Guid>.None, new TaskSession(Session, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None)).Value;
        using var waker = Waker();
        Assert.True(inbox.Register(Session).IsSuccess);
        Assert.True(inbox.Deliver(Session, "Your question is settled: report the deploy").IsSuccess);
        inbox.Retire(Session);

        waker.Orphaned(Session);

        // The delivery goes through the waker's queue, which may finish on another thread.
        Assert.True(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromSeconds(10)));
        var resume = Assert.Single(resumes);
        Assert.Equal((task.Id, Session, WakeReason.LeftInInbox), (resume.Task, resume.Session, resume.Reason));
        Assert.Contains("Your question is settled", resume.Message);
        Assert.False(inbox.Waiting(Session));
    }

    [Fact]
    public void An_empty_inbox_resumes_nothing()
    {
        tasks.Create("Priority tasks", Maybe<Guid>.None, new TaskSession(Session, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        using var waker = Waker();
        Assert.True(inbox.Register(Session).IsSuccess);
        inbox.Retire(Session);

        waker.Orphaned(Session);

        Assert.False(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public void A_session_no_open_task_has_is_left_alone()
    {
        using var waker = Waker();
        Assert.True(inbox.Register(Session).IsSuccess);
        Assert.True(inbox.Deliver(Session, "a nudge").IsSuccess);
        inbox.Retire(Session);

        waker.Orphaned(Session);

        Assert.False(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromMilliseconds(500)));
        Assert.True(inbox.Waiting(Session));
    }

    // Review of the branch: the words are taken before the delivery can be held for a slot, so a held one must still carry
    // them when a slot frees, together with anything that arrived meanwhile.
    [Fact]
    public void Held_for_a_slot_it_still_carries_the_words_when_one_frees()
    {
        tasks.Create("Priority tasks", Maybe<Guid>.None, new TaskSession(Session, Folder, DateTimeOffset.UnixEpoch, Maybe<DateTimeOffset>.None));
        using var waker = Waker(() => slots);
        Assert.True(inbox.Register(Session).IsSuccess);
        Assert.True(inbox.Deliver(Session, "Your question is settled").IsSuccess);
        inbox.Retire(Session);

        waker.Orphaned(Session);
        Assert.False(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromMilliseconds(500)));
        Assert.True(inbox.Deliver(Session, "the manager commented").IsSuccess);

        slots = 1;
        live.OnNext([]);

        Assert.True(SpinWait.SpinUntil(() => resumes.Count > 0, TimeSpan.FromSeconds(10)));
        var resume = Assert.Single(resumes);
        Assert.Contains("Your question is settled", resume.Message);
        Assert.Contains("the manager commented", resume.Message);
    }

    int slots;
    readonly ReplaySubject<IReadOnlyCollection<ClaudeAgent>> live = new(1);

    // A real CommentWaker over an empty list of sessions, whose resumes are recorded.
    CommentWaker Waker(Func<int>? freeSlots = null)
    {
        live.OnNext([]);
        return new CommentWaker(tasks, () => true, live, _ => true, _ => false, inbox,
            (taskId, session, message, _, reason) =>
            {
                resumes.Add((taskId, session.Id, message, reason));
                return System.Threading.Tasks.Task.FromResult(Result.Success());
            },
            _ => System.Threading.Tasks.Task.FromResult(Result.Success()), freeSlots: freeSlots);
    }
}
