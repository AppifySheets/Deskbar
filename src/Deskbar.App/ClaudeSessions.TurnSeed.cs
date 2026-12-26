using System.Collections.Immutable;
using System.IO;
using System.Reactive.Disposables;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A RESTART DOES NOT FORGET WHICH SESSIONS ENDED THEIR TURN (Deskbar task d9e8af73, "every slot is free").
//
// The cap on running sessions counts a session as running when `claude agents` lists it working, unless its Stop hook
// came after its last prompt (ClaudeRunning's header). A session that ends its turn with a Monitor or a background
// command still running stays listed busy/working until that job ends, often for hours (a watch on a portal redeploy),
// so only the hook's mark tells the cap it is idle. Those marks are kept in memory (TaskService.TurnsEnded) and a Deskbar
// restart, such as every release's install, empties them. On 2026-12-15 the restart at 10:31 brought back six such iam.ge
// sessions as running, 9 against a cap of 8, and the release-run nudges of six Deskbar tasks waited "for a free slot" for
// over an hour while nothing called the model. The panel filed them under "Waiting for a slot", every slot looking free.
//
// So once per Deskbar run, for each session the list shows working and the hooks have not spoken for since the start
// (neither TurnsStarted nor TurnsEnded knows it), its transcript's tail is read off the UI thread and, when it ends on a
// finished turn (ClaudeTranscript.TurnEndedAt, which has the rule and the measurement), that end is taken as the session's
// mark (TaskService.TurnEndedBeforeStart). From the next list on the cap, the working marks, the stalled rule and the busy
// pause all read the session as idle, as they did before the restart. A session whose turn really runs gets no mark and
// is counted as before; its own Stop hook marks it when the turn ends.
//
// Each session is read at most once per run once its tail had lines (`turnSeedRead`): after that its hooks are heard live, and a session whose
// transcript is not found yet (a hosted one, whose file is on the server, or one listed before its file appears) is tried
// again on a later list only while it stays unknown. One read at a time, like ReadBackground.
public sealed partial class ClaudeSessions
{
    // The sessions whose transcript was read for a turn end in this run, found or not. On `scheduler`.
    ImmutableHashSet<string> turnSeedRead = ImmutableHashSet<string>.Empty;
    readonly SerialDisposable turnSeedReading = new();
    bool turnSeedBusy;

    // From Heard, on `scheduler`: reads the unknown working sessions' transcripts off the thread (see above).
    void SeedTurnEnds(IReadOnlyCollection<ClaudeAgent> listed)
    {
        if (turnSeedBusy) return;
        var started = tasks.TurnsStarted;
        var ended = tasks.TurnsEnded;
        // Only the sessions the cap would count by the list alone: working by the list, and no hook heard for them.
        // TranscriptOf runs here, on the UI thread, as everywhere else: it caches and spaces its sweeps (its comment).
        // A session no task knows (one Petre started by hand) is looked for under its own folder's project only.
        var toRead = listed
            .Where(ClaudeRunning.Working)
            .DistinctBy(agent => agent.SessionId)
            .Where(agent => !turnSeedRead.Contains(agent.SessionId) && !started.ContainsKey(agent.SessionId) && !ended.ContainsKey(agent.SessionId))
            .Select(agent => (Id: agent.SessionId, Path: SessionById(agent.SessionId).Bind(TranscriptOf)
                .Or(() => Maybe.From(ClaudeTranscript.PathOf(claudeHome, agent.Folder, agent.SessionId)).Where(File.Exists))))
            .Where(item => item.Path.HasValue)
            .Select(item => (item.Id, Path: item.Path.Value))
            .ToList();
        if (toRead.Count == 0) return;
        turnSeedBusy = true;
        turnSeedReading.Disposable = OffThread(() => Task.FromResult(ReadTurnEnds(toRead))).Subscribe(
            read =>
            {
                turnSeedBusy = false;
                // Taken as read once its tail had lines, whatever they said: a session whose turn runs is not read again
                // on every list. A tail that came back empty (the file locked or unreadable for a moment, ReadTail) is
                // tried again on a later list (review of the branch), or that one session would stay counted as running.
                turnSeedRead = turnSeedRead.Union(read.Read);
                read.Ended.ToList().ForEach(pair =>
                {
                    // TurnEndedBeforeStart leaves a session alone that a hook spoke for while the file was read.
                    if (tasks.TurnEndedBeforeStart(pair.Key, pair.Value))
                        trace?.Invoke($"claude sessions: {pair.Key} counts as idle, its transcript ended its turn at {pair.Value.ToLocalTime():HH:mm:ss} before Deskbar started");
                });
            },
            error =>
            {
                turnSeedBusy = false;
                trace?.Invoke($"claude sessions: turn ends not read from transcripts: {error.Message}");
            });
    }

    /// <summary>
    /// Whether the session's transcript, for a hosted one this PC's mirror of it, ends on a finished turn with no subagent
    /// out (ClaudeTranscript.TurnEndedAt). False when there is none or it cannot be read. For a queued move
    /// (ClaudeTaskActions.InTurn, Deskbar-reports #205); one tail read on the caller's thread.
    /// </summary>
    public bool TranscriptTurnOver(TaskSession session) =>
        TranscriptToRead(session).Map(path => ClaudeTranscript.TurnEndedAt(ReadTail(path)).HasValue).GetValueOrDefault(false);

    // Off the UI thread: which sessions' tails had lines (Read), and the end of each one's last turn when it is over.
    static (IReadOnlyList<string> Read, ImmutableDictionary<string, DateTimeOffset> Ended) ReadTurnEnds(IReadOnlyList<(string Id, string Path)> sessions)
    {
        var tails = sessions.Select(item => (item.Id, Tail: ReadTail(item.Path))).Where(item => item.Tail.Count > 0).ToList();
        return (tails.Select(item => item.Id).ToList(),
            tails.Select(item => (item.Id, Ended: ClaudeTranscript.TurnEndedAt(item.Tail)))
                .Where(item => item.Ended.HasValue)
                .ToImmutableDictionary(item => item.Id, item => item.Ended.Value));
    }
}
