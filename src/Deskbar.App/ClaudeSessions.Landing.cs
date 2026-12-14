using System.Collections.Immutable;
using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A RESUME THAT NEVER BECOMES A TURN (Deskbar task 9a55bc0f; the night that asked for it and the rules are in Core's
// ResumeLanding).
//
// This half does the bookkeeping:
//   * ExpectLanding, from ResumeRecorded: a successful resume that carried a prompt (a click's cut-off continue, a
//     message, the keeper's limit or cut-off continue: ResumeRecorded's `prompted`) is remembered with its task and the
//     moment it was ISSUED. A bare resume starts no turn by design and is not watched; nor is keep-warm's round, which
//     never comes through here and is kept out of the list anyway (KeepWarmView).
//   * CheckLanding, from every good list (Heard), judged as of when the list was READ (askedAt; a list can reach the UI
//     thread minutes late, see AgentsRead): a remembered resume is forgotten as landed once any of its task's sessions has
//     started or ended a turn since it was issued (tasks.TurnsStarted, TurnsEnded; any session, because a resume often
//     comes up as a copy under a new id). Past ResumeLanding.Wait, it is forgotten either way: when the rows of the
//     task's sessions show none working and one running but idle or on a dialog (ResumeLanding.Stuck), that row's screen
//     is read off the UI thread with `claude logs <short id>` and the task gets ResumeLanding.Note; otherwise (ended, or
//     working with its hook lost) without a word.
// In memory only: a Deskbar restart forgets what it was waiting for, as it forgets the keeper's grace.
public sealed partial class ClaudeSessions
{
    // The resumes with a prompt not seen to start a turn yet: the resumed session's id to its task and when the resume was
    // issued. UI thread only.
    ImmutableDictionary<string, (Guid TaskId, DateTimeOffset At)> landing = ImmutableDictionary<string, (Guid TaskId, DateTimeOffset At)>.Empty;

    // Remembers a resume that carried a prompt, so CheckLanding can tell whether its turn started.
    void ExpectLanding(Guid taskId, string sessionId, DateTimeOffset issuedAt) =>
        landing = landing.SetItem(sessionId, (taskId, issuedAt));

    // From Heard, on the UI thread, with the list just read and when it was read (see the header).
    void CheckLanding(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset readAt)
    {
        if (landing.IsEmpty) return;
        var started = tasks.TurnsStarted;
        var ended = tasks.TurnsEnded;
        var judged = landing
            .Select(pair => (SessionId: pair.Key, pair.Value.TaskId, pair.Value.At, Sessions: SessionsOf(pair.Value.TaskId, pair.Key)))
            .Select(item => (item.SessionId, item.TaskId, item.At, item.Sessions,
                Landed: ResumeLanding.Landed(item.At, item.Sessions.SelectMany(id =>
                    (started.TryGetValue(id, out var s) ? new[] { s } : []).Concat(ended.TryGetValue(id, out var e) ? new[] { e } : [])))))
            .Where(item => item.Landed || ResumeLanding.Due(item.At, readAt))
            .ToList();
        landing = landing.RemoveRange(judged.Select(item => item.SessionId));
        judged.Where(item => !item.Landed)
            .Select(item => (item.TaskId, item.SessionId, Row: ResumeLanding.Stuck(listed.Where(agent => item.Sessions.Contains(agent.SessionId)).ToList())))
            .Where(item => item.Row.HasValue)
            .ToList()
            .ForEach(item => ReportNotLanded(item.TaskId, item.SessionId, item.Row.Value));
    }

    // The ids of the task's sessions on the board now, with the resumed one (a copy the resume started is joined to the
    // task by the poll after it, NoteCopy, so within ResumeLanding.Wait it is among them).
    IReadOnlySet<string> SessionsOf(Guid taskId, string resumedId) =>
        tasks.Board.Tasks.Where(task => task.Id == taskId).SelectMany(task => task.Sessions).Select(session => session.Id)
            .Append(resumedId).ToHashSet(StringComparer.Ordinal);

    // Reads the stuck row's screen off the UI thread and says on the task what it waits on. A screen that cannot be read
    // still gets the general line: the point is that the user hears the message has not arrived.
    void ReportNotLanded(Guid taskId, string resumedId, ClaudeAgent row)
    {
        var shortId = row.ShortId.GetValueOrDefault(row.SessionId[..Math.Min(8, row.SessionId.Length)]);
        OffThread(() => cli.Run(["logs", shortId], null, ReadTimeout))
            .TakeUntil(stopping)
            .Subscribe(
                screen =>
                {
                    var wait = screen.IsSuccess ? ResumeLanding.ScreenQuestion(screen.Value) : ScreenWait.Unknown;
                    trace?.Invoke($"claude sessions: resume of {resumedId} (task {taskId}) started no turn in {ResumeLanding.Wait.TotalMinutes:0} min; {row.SessionId} listed {(row.Waiting ? "waiting" : "idle")}, screen: {wait}{(screen.IsFailure ? $" (not read: {screen.Error})" : "")}");
                    Say(taskId, ResumeLanding.Note(wait));
                },
                error =>
                {
                    trace?.Invoke($"claude sessions: resume of {resumedId} (task {taskId}) started no turn; screen not read: {error.Message}");
                    Say(taskId, ResumeLanding.Note(ScreenWait.Unknown));
                });
    }
}
