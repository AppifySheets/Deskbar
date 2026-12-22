using System.Collections.Immutable;
using System.IO;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.App.Remote;

// THIS PC KEEPS A COPY OF EVERY HOSTED SESSION'S TRANSCRIPT (remote sessions step 6; the wire and the file rules are Core's
// TranscriptMirror, the server's half is RemoteHosting.Share).
//
// Where: %LOCALAPPDATA%\Deskbar\remote\<server id>\projects, in the server's own layout. Local, not roaming, because
// transcripts are big and can always be fetched again while the server keeps them (AppPaths.LocalRoot). Not under
// ~\.claude\projects, on purpose: what sits there is this PC's own spend, and the usage reckoning and the limit alarm sum
// every file there; a hosted session's calls are the server's.
//
// When it asks, every Tick, for each hosted session of the board whose server is connected and offers the mirror:
//   * a live session (not ended on its task): every round, so its page follows it within seconds;
//   * an ended one: until an answer to an ask sent after it ended says there is nothing more, so its last turn arrives, and
//     after a restart of this PC's Deskbar once more each (the files' lengths on disk are what it holds, so that costs one
//     small ask);
//   * at most one ask in flight per session, so two answers never write one file at once; a lost one is asked again after
//     InFlightFor. While an answer says More, the next ask goes as soon as it is written, so a long transcript catches up in
//     a run of asks instead of one a round.
// A refusal (the server has no record of the session, a file it could not read) counts as caught up for an ended session,
// and holds a live one off for Backoff, so a server that cannot answer is not asked every few seconds.
//
// Who reads it: PathOf is ClaudeSessions.HostedTranscript, which TranscriptToRead answers for a hosted session. The page's
// chat and Terminal tab, the task's cost, the usage investigation and the family text read through it; everything that ACTS
// on a session (keep-warm, the keeper, the reserve stop, compaction) keeps reading TranscriptOf, which still answers none for
// a hosted session, because those are decided on the server (design, "Session state on this PC").
//
// Threads: the rounds and the bookkeeping run on the UI thread (`ui`), where the board is; the files are written on the pool;
// PathOf may be called from any thread.
public sealed class HostedTranscripts : IDisposable
{
    static readonly TimeSpan Tick = TimeSpan.FromSeconds(3);
    static readonly TimeSpan InFlightFor = TimeSpan.FromSeconds(30);
    static readonly TimeSpan Backoff = TimeSpan.FromMinutes(1);
    // An ended session is caught up this long after it ended at the most; older ones are left as they are.
    static readonly TimeSpan EndedFor = TimeSpan.FromDays(2);
    // Mirror files no one wrote to in this long are deleted at start, as Claude Code drops its own transcripts after 30 days.
    static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    readonly TaskService tasks;
    readonly IRemoteLink link;
    readonly string root;
    readonly IScheduler ui;
    readonly Action<string> trace;
    readonly CompositeDisposable subscriptions = new();

    // UI thread only: the ask in flight per session (its id and when it went), when an ended session was last found caught up (the
    // moment the ask that found it went), and until when a refused session is left alone.
    ImmutableDictionary<string, (Guid Ask, DateTimeOffset At)> inFlight = ImmutableDictionary<string, (Guid Ask, DateTimeOffset At)>.Empty;
    ImmutableDictionary<string, DateTimeOffset> caughtUp = ImmutableDictionary<string, DateTimeOffset>.Empty;
    ImmutableDictionary<string, DateTimeOffset> heldOff = ImmutableDictionary<string, DateTimeOffset>.Empty;

    /// <param name="root">The client's remote folder, %LOCALAPPDATA%\Deskbar\remote; each server's mirror is under it.</param>
    public HostedTranscripts(TaskService tasks, IRemoteLink link, string root, IScheduler ui, Action<string> trace)
    {
        this.tasks = tasks;
        this.link = link;
        this.root = root;
        this.ui = ui;
        this.trace = trace;
        _ = Task.Run(Sweep);
        subscriptions.Add(link.FromServer.Of<TranscriptParts>().ObserveOn(ui).Subscribe(m => Answered(m.Server, m.Message)));
        subscriptions.Add(Observable.Interval(Tick, ui).Subscribe(_ => Round()));
    }

    // One server's mirror: <root>\<server id>\projects.
    string ProjectsOf(Guid server) => Path.Combine(root, server.ToString("N"), "projects");

    /// <summary>
    /// The mirrored main transcript of a hosted session, none for a session of this PC and until its first bytes arrived.
    /// Looked for on every call, not remembered: a session that went on into a worktree on the server gets a second project
    /// folder, and the newest file must win (review of step 6, finding 4). Cheap enough for every row of every repaint: it
    /// lists one server's few project folders and checks one file in each.
    /// </summary>
    public Maybe<string> PathOf(TaskSession session) =>
        session.Host.HasValue ? TranscriptMirror.MainIn(ProjectsOf(session.Host.Value), session.Id) : Maybe<string>.None;

    // ---- caught up on purpose, for a move (server-first placement PR 3b, SessionMover) ----

    // The moves waiting for a session's mirror to be complete, by session id: when the wait began (only an ask sent after it
    // counts, since the session ended just before) and what to complete. UI thread only.
    // Each with its time limit, disposed when the wait ends any other way (review of PR 3b), so a later wait for the same
    // session is never ended by an earlier one's timer.
    ImmutableDictionary<string, (DateTimeOffset Since, TaskCompletionSource<Result<string>> Done, IDisposable Timeout)> catchUps =
        ImmutableDictionary<string, (DateTimeOffset Since, TaskCompletionSource<Result<string>> Done, IDisposable Timeout)>.Empty;

    /// <summary>
    /// The mirror of a hosted session made complete now and its main file's path, for a move off its server: asked at once
    /// (or right after the ask in flight), again while the answers say More, and answered once an answer to an ask sent
    /// after this call says there is nothing more. A failure when the server cannot be asked, refuses, the files cannot be
    /// written, or <paramref name="within"/> passes. Called on the UI thread; completes there.
    /// </summary>
    /// <summary>CatchUp's failure when the server has no transcript of the session at all (SessionMover.HereAnyway).</summary>
    public const string NoTranscript = "the server had no transcript of it";

    public Task<Result<string>> CatchUp(Guid taskId, TaskSession session, TimeSpan within)
    {
        if (!session.Host.HasValue || !Offers(session.Host.Value))
            return Task.FromResult(Result.Failure<string>("its server is not connected, or cannot share transcripts, so its transcript cannot be fetched"));
        // An older wait for the same session (a move begun again) ends first, so it does not hang.
        Finish(session.Id, Result.Failure<string>("a newer wait for its transcript began"));
        var done = new TaskCompletionSource<Result<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = new SingleAssignmentDisposable();
        catchUps = catchUps.SetItem(session.Id, (ui.Now, done, timeout));
        // An ask in flight was sent before the wait began; its answer asks again (Answered), so none goes beside it.
        if (!inFlight.ContainsKey(session.Id)) Ask(taskId, session, ui.Now);
        if (!done.Task.IsCompleted)
            timeout.Disposable = Observable.Timer(within, ui).Subscribe(_ =>
                Finish(session.Id, Result.Failure<string>($"its transcript did not all arrive within {within.TotalSeconds:0} seconds"), only: done));
        return done.Task;
    }

    // The wait for this session ends with this answer, if one waits.
    // `only`: the wait a timer belongs to, so it ends that wait and no later one.
    void Finish(string sessionId, Result<string> outcome, TaskCompletionSource<Result<string>>? only = null)
    {
        if (!catchUps.TryGetValue(sessionId, out var waiting) || only is not null && !ReferenceEquals(waiting.Done, only)) return;
        catchUps = catchUps.Remove(sessionId);
        waiting.Timeout.Dispose();
        waiting.Done.TrySetResult(outcome);
    }

    // An ask that found nothing more: the wait ends with the mirrored file when the ask went after the wait began, else the
    // session is asked once more (its last bytes may have come after that older ask).
    void CaughtUpFor(Guid taskId, TaskSession session, DateTimeOffset askedAt)
    {
        if (!catchUps.TryGetValue(session.Id, out var waiting)) return;
        if (askedAt < waiting.Since)
        {
            Ask(taskId, session, ui.Now);
            return;
        }
        Finish(session.Id, PathOf(session).ToResult(NoTranscript));
    }

    // ---- the rounds (UI thread) ----

    void Round()
    {
        var now = ui.Now;
        var due = tasks.Board.Tasks
            .SelectMany(task => task.Sessions.Where(s => s.Host.HasValue && !s.Replaced).Select(s => (Task: task.Id, Session: s)))
            .Where(x => Wanted(x.Session, now))
            .DistinctBy(x => x.Session.Id)
            .ToList();
        due.ForEach(x => Ask(x.Task, x.Session, now));
    }

    bool Wanted(TaskSession session, DateTimeOffset now) =>
        Offers(session.Host.Value)
        && !(inFlight.TryGetValue(session.Id, out var sent) && now - sent.At < InFlightFor)
        && !(heldOff.TryGetValue(session.Id, out var until) && now < until)
        && session.Ended.Match(
            ended => now - ended < EndedFor && !(caughtUp.TryGetValue(session.Id, out var at) && at >= ended),
            () => true);

    bool Offers(Guid server) => link.Servers.Find(server).Map(s => s.Offers(LinkFeatures.TranscriptMirror)).GetValueOrDefault(false);

    void Ask(Guid taskId, TaskSession session, DateTimeOffset now)
    {
        var server = session.Host.Value;
        var ask = Guid.NewGuid();
        inFlight = inFlight.SetItem(session.Id, (ask, now));
        _ = Task.Run(async () =>
        {
            // What this PC holds is read from the disk, off the UI thread: the files' lengths are the whole record.
            var have = TranscriptMirror.HaveIn(ProjectsOf(server), session.Id);
            var sent = await link.ToServer(server, new TranscriptWant(ask, taskId, session.Id, have.ToValueList()) { Workflows = true, ModelCalls = true }).ConfigureAwait(false);
            if (sent.IsFailure)
            {
                trace($"hosted transcripts: ask for {session.Id} not sent: {sent.Error}");
                ui.Schedule(() =>
                {
                    Settle(session.Id, ask);
                    Finish(session.Id, Result.Failure<string>($"the ask for its transcript was not sent: {sent.Error}"));
                });
            }
        });
    }

    // The ask is over, unless a newer one has taken its place meanwhile.
    void Settle(string sessionId, Guid ask)
    {
        if (inFlight.TryGetValue(sessionId, out var now) && now.Ask == ask) inFlight = inFlight.Remove(sessionId);
    }

    // An answer, on the UI thread. Taken only for THE ask in flight for that session, by its id: a server writes nothing here
    // that this PC did not ask it for, and a late answer to an older ask (one InFlightFor gave up on) can neither mark an
    // ended session caught up for the newer ask nor write a file while the newer answer writes it (review of step 6,
    // finding 2).
    void Answered(Guid server, TranscriptParts answer)
    {
        if (!inFlight.TryGetValue(answer.SessionId, out var asked) || asked.Ask != answer.Ask) return;
        var sent = asked.At;
        var session = tasks.Board.Tasks.SelectMany(t => t.Sessions).FirstOrDefault(s => s.Id == answer.SessionId && s.Host.HasValue && s.Host.Value == server);
        if (session is null) return;
        if (answer.Error is { } error)
        {
            Settle(answer.SessionId, answer.Ask);
            trace($"hosted transcripts: {answer.SessionId} refused: {error}");
            heldOff = heldOff.SetItem(answer.SessionId, ui.Now + Backoff);
            caughtUp = caughtUp.SetItem(answer.SessionId, sent);
            Finish(answer.SessionId, Result.Failure<string>($"its server would not send it: {error}"));
            return;
        }
        var folder = ProjectsOf(server);
        // Written off the UI thread; the ask stays in flight until then, so no second answer writes the same files.
        _ = Task.Run(() => Write(folder, answer)).ContinueWith(written => ui.Schedule(() =>
        {
            Settle(answer.SessionId, answer.Ask);
            if (written.IsFaulted || !written.Result)
            {
                heldOff = heldOff.SetItem(answer.SessionId, ui.Now + Backoff);
                Finish(answer.SessionId, Result.Failure<string>("its transcript could not be written on this PC"));
                return;
            }
            if (answer.More) Ask(answer.TaskId, session, ui.Now);
            else
            {
                caughtUp = caughtUp.SetItem(answer.SessionId, sent);
                CaughtUpFor(answer.TaskId, session, sent);
            }
        }), TaskScheduler.Default);
    }

    // Writes every part; false when one could not be (a refused name, a disk error), which holds the session off.
    bool Write(string folder, TranscriptParts answer)
    {
        try
        {
            var results = answer.Parts.Select(part => TranscriptMirror.Apply(folder, answer.SessionId, part)).ToList();
            results.Where(r => r.IsFailure).ToList().ForEach(r => trace($"hosted transcripts: {answer.SessionId}: {r.Error}"));
            return results.All(r => r.IsSuccess);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted transcripts: {answer.SessionId} not written: {e.Message}");
            return false;
        }
    }

    // At start: the mirror files no one wrote to in KeepFor go. The empty folders they leave are a few bytes and stay.
    void Sweep()
    {
        try
        {
            if (!Directory.Exists(root)) return;
            var cut = DateTime.UtcNow - KeepFor;
            Directory.EnumerateDirectories(root).Select(server => Path.Combine(server, "projects")).Where(Directory.Exists)
                .SelectMany(projects => Directory.EnumerateFiles(projects, Core.Tasks.SubagentFiles.Pattern, SearchOption.AllDirectories))
                .Where(Core.Tasks.SubagentFiles.Holds)
                .Where(file => File.GetLastWriteTimeUtc(file) < cut)
                .ToList()
                .ForEach(File.Delete);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            trace($"hosted transcripts: sweep stopped: {e.Message}");
        }
    }

    public void Dispose() => subscriptions.Dispose();
}
