using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// CLAUDE'S RED LINES ON TASK SESSIONS (task c4e6d782; the kinds and Petre's pick of what to do in Core's TurnErrorKinds).
//
// Every poll, after the keeper and the limit and login notes, ActOnTurnErrors looks at the latest session of each open
// task of Claude's whose last turn ended on an API error that is neither a limit nor a login (those stay with SessionKeeper
// and ClaudeLogin), and takes TurnErrorKinds.StepFor's step once per error entry (keyed on the session and the entry's
// timestamp, so the same red line is acted on once and a new one after a retry is acted on again):
//   Retry  a carry-on nudge through the comment waker, the road the wrap_up note wakes ride (WakeNoteStops), counted
//          against the cap's free slots. Only for a session listed in the background: an unlisted one is the keeper's,
//          which already resumes a cut-off turn (SessionKeeper.StepFor), and a VS Code or terminal one cannot be woken
//          from outside, so StepFor asks instead.
//   Clear  a thread note saying why, then the session line's Clear (ClaudeTaskActions.ClearSession, through the seam
//          ClearForTurnError the App sets): every session of the task stopped and a fresh one started in its folder,
//          under the cap like any start Deskbar chose, and counted against the free slots here. A Clear refused at once
//          (the list still holds the session working) is tried again on the next polls, MaxClearRefusals times; a
//          refusal after that, or a failure of the stop or the start later on, is put to Petre as a question.
//   Ask    a question on the task quoting Claude's line, unless the task already waits on a question.
// Retries and clears are Deskbar's own work, so they wait while the usage pace stops it, as the keeper's resumes do.
// SessionKeeper's plain cut-off resume leaves ContextFull and Other errors alone (KeeperCutOff): resuming those with
// "continue" would only hit the same wall, three times, and then give up with a question that does not quote the line.
public sealed partial class ClaudeSessions
{
    /// <summary>
    /// The session line's Clear (ClaudeTaskActions.ClearSession), set by the App once the actions exist: how a session whose
    /// conversation no longer fits is replaced by a fresh one (task c4e6d782). Null until then, and nothing is cleared.
    /// </summary>
    /// The third argument is called when the clear fails after it was accepted (the stop, or the fresh start).
    public Func<TaskItem, string, Action<string>, Result>? ClearForTurnError { get; set; }

    // The error entries already acted on, by session and the entry's timestamp (see the header). In memory: after a
    // Deskbar restart an error still standing is acted on once more, which for a question asked already is a no-op
    // (the task waits on it) and for a retry is one more try.
    ImmutableHashSet<(string SessionId, DateTimeOffset At)> turnErrorsActed = ImmutableHashSet<(string SessionId, DateTimeOffset At)>.Empty;

    // When each session was resumed past a transient error, kept for TurnErrorKinds.RetryWindow: the retries counted
    // against MaxRetries are those within the window (see RetryWindow for why not "since the last good turn").
    ImmutableDictionary<string, ImmutableList<DateTimeOffset>> turnErrorRetries = ImmutableDictionary<string, ImmutableList<DateTimeOffset>>.Empty;

    // How many times a Clear was refused at once for an error entry, by session and the entry's timestamp.
    ImmutableDictionary<(string SessionId, DateTimeOffset At), int> clearRefusals = ImmutableDictionary<(string SessionId, DateTimeOffset At), int>.Empty;

    // The keeper's cut-off rule with the errors acted on here taken out (see the header).
    bool KeeperCutOff(TaskSession session) =>
        LastTurnCutOff(session) && !LastTurnError(session).Map(TurnErrorKinds.ActedOnHere).GetValueOrDefault(false);

    void ActOnTurnErrors(IReadOnlyCollection<ClaudeAgent> listed, DateTimeOffset now, bool resuming)
    {
        if (!resuming) return;
        var stopped = StopsAutomaticWork();
        var errors = tasks.Board.Tasks
            .Where(task => task.IsClaudes && task.IsOpen && task.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou)
            .Where(task => !SessionKeeper.LeftAlone(task) && !LeftForReserve(task.Id))
            .Select(task => (Task: task, Session: LatestSession(task)))
            .Where(pair => pair.Session is { HasValue: true, Value.Replaced: false, Value.EndedByUser: false })
            .Select(pair => (pair.Task, Session: pair.Session.Value, Error: LastTurnError(pair.Session.Value)))
            .Where(item => item.Error is { HasValue: true, Value.At.HasValue: true })
            .Select(item => (item.Task, item.Session, Error: item.Error.Value))
            .ToList();
        // Retries older than the window no longer count.
        turnErrorRetries = turnErrorRetries
            .Select(pair => (pair.Key, Kept: pair.Value.Where(at => now - at < TurnErrorKinds.RetryWindow).ToImmutableList()))
            .Where(pair => pair.Kept.Count > 0)
            .ToImmutableDictionary(pair => pair.Key, pair => pair.Kept);
        var free = FreeSlots();
        errors
            .Where(item => !turnErrorsActed.Contains((item.Session.Id, item.Error.At.Value)))
            .Select(item =>
            {
                var agent = listed.TryFirst(a => a.SessionId == item.Session.Id);
                var retries = turnErrorRetries.GetValueOrDefault(item.Session.Id)?.Count ?? 0;
                // Unlisted: the keeper's (see the header), except for the errors it now leaves alone.
                var background = agent.Map(a => a.Background).GetValueOrDefault(true);
                return (item.Task, item.Session, item.Error, Listed: agent.HasValue, retries,
                    Step: TurnErrorKinds.StepFor(item.Error, retries, background, now));
            })
            .Where(item => item.Step != TurnErrorStep.None && item.Step != TurnErrorStep.Wait)
            .Where(item => item.Step != TurnErrorStep.Retry || item.Listed)
            .ToList()
            .ForEach(item =>
            {
                var key = (item.Session.Id, item.Error.At.Value);
                switch (item.Step)
                {
                    case TurnErrorStep.Retry:
                        if (stopped || free <= 0) return;
                        free--;
                        turnErrorsActed = turnErrorsActed.Add(key);
                        turnErrorRetries = turnErrorRetries.SetItem(item.Session.Id,
                            turnErrorRetries.GetValueOrDefault(item.Session.Id, ImmutableList<DateTimeOffset>.Empty).Add(now));
                        Woke(item.Session.Id);
                        trace?.Invoke($"claude sessions: {item.Session.Id} stopped on a transient API error ({item.Error.Code}/{item.Error.ApiError}) at {item.Error.At.Value:O}, retry {item.retries + 1}");
                        Say(item.Task.Id, $"It stopped on an API error, so Deskbar told it to carry on (retry {item.retries + 1} of {TurnErrorKinds.MaxRetries}).");
                        tasks.SendWatchNudge(new WatchNudge(item.Task.Id, TurnErrorKinds.RetryMessage(item.Error, item.retries + 1)) { Reason = WakeReason.KeeperResume, SlotTaken = true });
                        return;
                    case TurnErrorStep.Clear:
                        if (stopped || free <= 0 || ClearForTurnError is not { } clear) return;
                        var task = item.Task;
                        var error = item.Error;
                        var cleared = clear(task, item.Session.Id, e => AskAboutTurnError(task, error, 0, background: true, why: e));
                        if (cleared.IsFailure)
                        {
                            // Refused at once, so nothing started: tried again next poll (the list may still hold the
                            // session working), and put to Petre once that has not helped MaxClearRefusals times.
                            var refusals = clearRefusals.GetValueOrDefault(key) + 1;
                            clearRefusals = clearRefusals.SetItem(key, refusals);
                            trace?.Invoke($"claude sessions: the full-context clear of {item.Session.Id} was refused ({refusals}): {cleared.Error}");
                            if (refusals < TurnErrorKinds.MaxClearRefusals) return;
                            turnErrorsActed = turnErrorsActed.Add(key);
                            clearRefusals = clearRefusals.Remove(key);
                            AskAboutTurnError(task, error, 0, background: true, why: cleared.Error);
                            return;
                        }
                        free--;
                        turnErrorsActed = turnErrorsActed.Add(key);
                        clearRefusals = clearRefusals.Remove(key);
                        trace?.Invoke($"claude sessions: {item.Session.Id} stopped on a full context ({error.Code}/{error.ApiError}) at {error.At.Value:O}, cleared");
                        Say(task.Id, TurnErrorKinds.ClearNote(error));
                        return;
                    default:
                        turnErrorsActed = turnErrorsActed.Add(key);
                        trace?.Invoke($"claude sessions: {item.Session.Id} stopped on an API error ({item.Error.Code}/{item.Error.ApiError}) at {item.Error.At.Value:O}, asked");
                        AskAboutTurnError(item.Task, item.Error, item.retries, background: item.Listed && listed.Any(a => a.SessionId == item.Session.Id && a.Background), why: Maybe<string>.None);
                        return;
                }
            });
    }

    // The question about an error only Petre can deal with, quoting Claude's line. A task already waiting on a question
    // keeps it: that question is what he reads first, and the session's error shows in its chat.
    void AskAboutTurnError(TaskItem task, TurnError error, int retries, bool background, Maybe<string> why)
    {
        if (tasks.Board.Tasks.TryFirst(t => t.Id == task.Id).Map(t => t.Question.HasValue).GetValueOrDefault(true)) return;
        var question = TurnErrorKinds.Question(error, retries, background)
            + why.Map(reason => $"\n\nWhy no fresh session started: {reason}").GetValueOrDefault("");
        tasks.Ask(task.Id, question, TaskComment.DeskbarAuthor)
            .TapError(e => trace?.Invoke($"claude sessions: no question about the API error on {task.Id}: {e}"));
    }
}
