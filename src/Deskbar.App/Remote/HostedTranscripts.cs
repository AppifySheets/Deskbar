using System.Collections.Concurrent;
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

    // UI thread only: the ask in flight per session (when it went), when an ended session was last found caught up (the
    // moment the ask that found it went), and until when a refused session is left alone.
    ImmutableDictionary<string, DateTimeOffset> inFlight = ImmutableDictionary<string, DateTimeOffset>.Empty;
    ImmutableDictionary<string, DateTimeOffset> caughtUp = ImmutableDictionary<string, DateTimeOffset>.Empty;
    ImmutableDictionary<string, DateTimeOffset> heldOff = ImmutableDictionary<string, DateTimeOffset>.Empty;

    // Any thread: a session's main transcript once found, checked on each use (PathOf).
    readonly ConcurrentDictionary<string, string> found = new();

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
    /// Cheap enough for every row of every repaint: a found path is remembered, and a miss lists one server's few project
    /// folders.
    /// </summary>
    public Maybe<string> PathOf(TaskSession session)
    {
        if (session.Host.HasNoValue) return Maybe<string>.None;
        var server = session.Host.Value;
        if (found.TryGetValue(session.Id, out var known) && File.Exists(known)) return known;
        var main = TranscriptMirror.MainIn(ProjectsOf(server), session.Id);
        if (main.HasValue) found[session.Id] = main.Value;
        return main;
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
        && !(inFlight.TryGetValue(session.Id, out var sent) && now - sent < InFlightFor)
        && !(heldOff.TryGetValue(session.Id, out var until) && now < until)
        && session.Ended.Match(
            ended => now - ended < EndedFor && !(caughtUp.TryGetValue(session.Id, out var at) && at >= ended),
            () => true);

    bool Offers(Guid server) => link.Servers.Find(server).Map(s => s.Offers(LinkFeatures.TranscriptMirror)).GetValueOrDefault(false);

    void Ask(Guid taskId, TaskSession session, DateTimeOffset now)
    {
        var server = session.Host.Value;
        inFlight = inFlight.SetItem(session.Id, now);
        _ = Task.Run(async () =>
        {
            // What this PC holds is read from the disk, off the UI thread: the files' lengths are the whole record.
            var have = TranscriptMirror.HaveIn(ProjectsOf(server), session.Id);
            var sent = await link.ToServer(server, new TranscriptWant(taskId, session.Id, have.ToValueList())).ConfigureAwait(false);
            if (sent.IsFailure)
            {
                trace($"hosted transcripts: ask for {session.Id} not sent: {sent.Error}");
                ui.Schedule(() => inFlight = inFlight.Remove(session.Id));
            }
        });
    }

    // An answer, on the UI thread. Taken only for an ask in flight to that server for that session: a server writes nothing
    // here that this PC did not ask it for.
    void Answered(Guid server, TranscriptParts answer)
    {
        if (!inFlight.TryGetValue(answer.SessionId, out var sent)) return;
        var session = tasks.Board.Tasks.SelectMany(t => t.Sessions).FirstOrDefault(s => s.Id == answer.SessionId && s.Host.HasValue && s.Host.Value == server);
        if (session is null) return;
        if (answer.Error is { } error)
        {
            inFlight = inFlight.Remove(answer.SessionId);
            trace($"hosted transcripts: {answer.SessionId} refused: {error}");
            heldOff = heldOff.SetItem(answer.SessionId, ui.Now + Backoff);
            caughtUp = caughtUp.SetItem(answer.SessionId, sent);
            return;
        }
        var folder = ProjectsOf(server);
        // Written off the UI thread; the ask stays in flight until then, so no second answer writes the same files.
        _ = Task.Run(() => Write(folder, answer)).ContinueWith(written => ui.Schedule(() =>
        {
            inFlight = inFlight.Remove(answer.SessionId);
            if (written.IsFaulted || !written.Result)
            {
                heldOff = heldOff.SetItem(answer.SessionId, ui.Now + Backoff);
                return;
            }
            if (answer.More) Ask(answer.TaskId, session, ui.Now);
            else caughtUp = caughtUp.SetItem(answer.SessionId, sent);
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
                .SelectMany(projects => Directory.EnumerateFiles(projects, "*.jsonl", SearchOption.AllDirectories))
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
