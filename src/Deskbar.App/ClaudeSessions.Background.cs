using System.Collections.Immutable;
using System.IO;
using System.Reactive.Disposables;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// WHAT A WAITING SESSION STILL HAS RUNNING, the App's half (Deskbar task a4094a85; Core's BackgroundWork has the rule and
// the measurement). Once a poll, as the list is heard:
//
//   * The sessions read are the ones that wait: listed busy with a process, their turn over by the list (TurnOver) or by
//     their Stop hook (ClaudeRunning.TurnEndedByHook, as StalledTasks' ownJob). A session in a turn already reads working,
//     and one listed idle or without a process has nothing running, so those cost nothing.
//   * Each gets a ClaudeChatReader of its own, kept while it waits and dropped once it does not, that reads only what the
//     transcript gained since the last poll (a file-length check when nothing was added). Its first read looks at the
//     file's last InitialTail rather than the page's 8 MB: the launch is near the end while a session waits on it, and
//     one older than that is missed (the turn's word, idle, stands), or found through its SendMessage restart. It does not
//     follow the subagents' own files (the page's card reads their steps; this needs only which jobs run), so the only
//     other cost is one file time per running subagent, for BackgroundWork.StaleAfter.
//   * OFF THE UI THREAD. Heard runs on `scheduler`; the reads run on `background`, one at a time (backgroundReading), and
//     their answer comes back to `scheduler` as the snapshot BackgroundOf reads. ClaudeTaskActions steps its record with
//     the snapshot when the list arrives, so the answer is a poll behind: the record's hold (two quiet lists) already
//     covers the first poll after the Stop hook, and a report that ends the last subagent starts a turn anyway.
//   * THE SECOND SIGN (BackgroundWork.WroteSinceTurnEnded, the header there says why): where the transcript shows no agent
//     out, a subagent's file written after the session's Stop hook (tasks.TurnsEnded, taken on the UI thread and handed
//     to the read with the session) and within BackgroundWork.WroteWithin sets AgentsOut. Its cost is one listing of the
//     session's subagents folder per waiting session with no agent out, and nothing for a session with no Stop hook heard.
//   * A read that fails is nothing running: the turn's word stands.
public sealed partial class ClaudeSessions
{
    /// <summary>How much of a transcript's end a waiting session's first read looks at (see above).</summary>
    const long InitialTail = 2L * 1024 * 1024;

    // Touched only by the read off the UI thread, one at a time (backgroundReading).
    readonly Dictionary<string, ClaudeChatReader> backgroundReaders = new(StringComparer.Ordinal);
    readonly SerialDisposable backgroundRead = new();
    bool backgroundReading;

    // The latest answer, on `scheduler`: what each waiting session has running.
    ImmutableDictionary<string, SessionBackground> backgroundOf = ImmutableDictionary<string, SessionBackground>.Empty;

    /// <summary>
    /// What the session's transcript shows still running while it waits (BackgroundWork); SessionBackground.None for a
    /// session not waiting, not read yet, or with nothing running. On the UI thread.
    /// </summary>
    public SessionBackground BackgroundOf(string sessionId) =>
        backgroundOf.TryGetValue(sessionId, out var found) ? found : SessionBackground.None;

    // From Heard, on `scheduler`: reads the waiting sessions' transcripts off the thread (see above).
    void ReadBackground(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now)
    {
        if (backgroundReading) return;
        var started = tasks.TurnsStarted;
        var ended = tasks.TurnsEnded;
        var waiting = listed
            .Where(agent => agent.Busy && agent.HasProcess && (agent.TurnOver || ClaudeRunning.TurnEndedByHook(agent.SessionId, started, ended)))
            .Select(agent => agent.SessionId).Distinct()
            .SelectMany(id => tasks.Board.Tasks.SelectMany(task => task.Sessions).Where(session => session.Id == id).Take(1))
            .Select(session => (Session: session, TurnEnded: ended.TryGetValue(session.Id, out var at) ? Maybe.From(at) : Maybe<DateTimeOffset>.None))
            .ToList();
        if (waiting.Count == 0 && backgroundReaders.Count == 0)
        {
            backgroundOf = ImmutableDictionary<string, SessionBackground>.Empty;
            return;
        }
        backgroundReading = true;
        backgroundRead.Disposable = OffThread(() => Task.FromResult(ReadWaiting(waiting, now))).Subscribe(
            read =>
            {
                backgroundReading = false;
                backgroundOf = read;
            },
            error =>
            {
                backgroundReading = false;
                // No answer this poll: nothing running, rather than the last poll's answer kept for good (see above).
                backgroundOf = ImmutableDictionary<string, SessionBackground>.Empty;
                trace?.Invoke($"claude sessions: background jobs not read: {error.Message}");
            });
    }

    // Off the UI thread: each waiting session's running jobs, its reader kept for the next poll; the rest let go.
    // `waiting` pairs each session with the time its Stop hook was heard (tasks.TurnsEnded, read on the UI thread: this
    // runs off it and must not read the task service).
    ImmutableDictionary<string, SessionBackground> ReadWaiting(IReadOnlyList<(TaskSession Session, Maybe<DateTimeOffset> TurnEnded)> waiting, DateTimeOffset now)
    {
        var ids = waiting.Select(pair => pair.Session.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var gone in backgroundReaders.Keys.Where(id => !ids.Contains(id)).ToList()) backgroundReaders.Remove(gone);
        var found = ImmutableDictionary.CreateBuilder<string, SessionBackground>(StringComparer.Ordinal);
        foreach (var (session, turnEnded) in waiting)
        {
            if (TranscriptOf(session).GetValueOrDefault() is not { } transcript) continue;
            try
            {
                if (!backgroundReaders.TryGetValue(session.Id, out var reader))
                    backgroundReaders[session.Id] = reader = new ClaudeChatReader(maxItems: 1, initialTailBytes: InitialTail, followSubagents: false);
                var jobs = reader.Read(transcript).Progress.Background;
                var folder = Path.Combine(Path.GetDirectoryName(transcript) ?? "", session.Id, "subagents");
                var background = jobs.Count == 0 ? SessionBackground.None
                    : BackgroundWork.Of(jobs, agent => WrittenAt(Path.Combine(folder, "agent-" + agent + ".jsonl")), now);
                // The second sign, only where the first says nothing is out (see the header).
                if (!background.AgentsOut && turnEnded.HasValue && BackgroundWork.WroteSinceTurnEnded(SubagentWrites(folder), turnEnded, now))
                    background = background with { AgentsOut = true };
                if (background.AgentsOut || background.WaitWords is not null) found[session.Id] = background;
            }
            catch (Exception)
            {
                // Nothing running, as far as this poll can tell (see above). Any failure, not only a file error: a reader
                // that threw mid-read may hold a half-read state, so it is dropped and the next poll starts it afresh, and
                // the other sessions' answers still come back.
                backgroundReaders.Remove(session.Id);
            }
        }
        return found.ToImmutable();
    }

    // The last write time of each subagent file of the session, as SubagentsWroteWithin lists them (ReserveStop.cs). A missing
    // folder has none. Read errors reach ReadWaiting's catch: nothing running, as far as this poll can tell. The listing
    // carries each file's time, so there is no second look per file.
    static IEnumerable<DateTimeOffset> SubagentWrites(string folder) =>
        Directory.Exists(folder)
            ? new DirectoryInfo(folder).EnumerateFiles("*.jsonl").Select(file => new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero))
            : [];

    static Maybe<DateTimeOffset> WrittenAt(string file) =>
        File.Exists(file) ? Maybe.From(new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero)) : Maybe<DateTimeOffset>.None;
}
