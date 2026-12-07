using System.Collections.Immutable;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// A DEAD CLAUDE LOGIN (Deskbar task f106a9d2; the rules and the night that asked for them are in Core's ClaudeLogin).
//
// This half keeps what the usage probe says about the login and hands it to the gates the usage limit already has:
//   * NoteLogin, from the probe's callback (ReadUsageIfDue): an answer carrying "authentication_failed" marks the login
//     dead (loginDeadAt), an answer that read the meter or reached the API marks it working (loginBackAt). In memory only:
//     the probe runs as Deskbar starts (UsageMeter.Due's "Deskbar started"), so a restart knows again within a minute,
//     and until then every login stop stays held, which is the safe side.
//   * HeldByLimit holds a login stop too (HeldByLogin), so the stalled ask, the deploy checks, the manager's compaction and
//     CommentWaker's deliveries leave it alone, as they leave a session stopped on the usage limit.
//   * The keeper is handed login errors beside limit errors (KeeperError) and the probe's latest good answer (loginBackAt),
//     so it wakes every login stop once the login works again (SessionKeeper.MayWake).
//   * NoteLogins writes ClaudeLogin.StatusLine and one thread line per stop, and takes the line back once it no longer holds.
//   * LoginLine is the bar's red "Claude login expired · run /login" (App.UsageLineNow puts it before the meter's line).
//   * LoginHoldsStarts keeps capped starts in the queue while the login is dead (ClaudeLogin.StartReason on their line),
//     and keep-warm sends no round meanwhile (KeepWarmTick), since every call would only fail.
public sealed partial class ClaudeSessions
{
    // When the probe whose answer failed on the login was sent, and when the latest one that did not fail was sent (see
    // the header). Send times, not answer times, as probeLifted is: a probe answered at 10:00:03 and back at 10:00:15
    // proves nothing about a login that died at 10:00:05.
    Maybe<DateTimeOffset> loginDeadAt = Maybe<DateTimeOffset>.None;
    Maybe<DateTimeOffset> loginBackAt = Maybe<DateTimeOffset>.None;

    // The login stops NoteLogins has said, by session and the error's time, so each is said once. Forgotten for a session
    // the keeper woke (Answered), so a second stop on the same session is said again.
    ImmutableHashSet<(string SessionId, DateTimeOffset At)> loginNoted = ImmutableHashSet<(string SessionId, DateTimeOffset At)>.Empty;

    /// <summary>
    /// Whether the login is dead now: the probe's latest word on it was a failure (ClaudeLogin.Dead). The bar's red line
    /// and the held starts follow this.
    /// </summary>
    public bool LoginDead => ClaudeLogin.Dead(loginDeadAt, loginBackAt);

    // What one probe answer says about the login. `reached`: the answer read the meter or got through to the API
    // (UsageLimitProbe.Answered), so the login worked. A failure with no login error (a timeout, Claude Code not found)
    // says nothing either way.
    void NoteLogin(DateTimeOffset sentAt, string output, bool reached)
    {
        if (ClaudeLogin.ExpiredIn(output))
        {
            if (!LoginDead) trace?.Invoke("claude sessions: the usage probe failed on the login (authentication_failed); the Claude login is dead");
            loginDeadAt = sentAt;
        }
        else if (reached)
        {
            if (LoginDead) trace?.Invoke("claude sessions: the usage probe answered again; the Claude login works");
            loginBackAt = sentAt;
        }
    }

    // The session's last turn ended on a dead login (TurnError.Login), held or not. Cached with LastTurnError.
    Maybe<TurnError> LoginError(TaskSession session) => LastTurnError(session).Where(error => error.Login);

    /// <summary>
    /// Whether the session is stopped on a dead login that the probe has not seen working since (ClaudeLogin.Holds).
    /// Part of HeldByLimit, so every gate that waits out a usage limit waits out the login too.
    /// While the login is dead, every login stop holds, whatever an earlier good answer said (review of the branch).
    /// </summary>
    public bool HeldByLogin(TaskSession session) =>
        LoginError(session).Map(error => LoginDead || ClaudeLogin.Holds(error, loginBackAt)).GetValueOrDefault(false);

    // What the keeper is handed for a session (SessionKeeper.Plan's limitedUntil): its usage-limit error, or else its login
    // error, which the keeper wakes on loginBackAt alone (SessionKeeper.MayWake).
    Maybe<TurnError> KeeperError(TaskSession session) => LimitError(session).Or(() => LoginError(session));

    // The open tasks the keeper would wake once the login works, whose latest session is held by it now.
    IReadOnlyList<(TaskItem Task, TaskSession Session, TurnError Error)> LoginStops() =>
        tasks.Board.Tasks
            .Where(task => task.IsClaudes && task.IsOpen && task.Status is TaskStatus.Backlog or TaskStatus.InProgress or TaskStatus.WaitingOnYou)
            .Where(task => !SessionKeeper.LeftAlone(task) && !SessionKeeper.GivenUp(task))
            .Select(task => (Task: task, Session: LatestSession(task)))
            .Where(pair => pair.Session is { HasValue: true, Value.Replaced: false, Value.EndedByUser: false })
            .Select(pair => (pair.Task, Session: pair.Session.Value, Error: LoginError(pair.Session.Value)))
            .Where(item => item.Error.HasValue && (LoginDead || ClaudeLogin.Holds(item.Error.Value, loginBackAt)))
            .Select(item => (item.Task, item.Session, item.Error.Value))
            .ToList();

    /// <summary>
    /// The bar's usage line while the login is dead (ClaudeLogin.ExpiredLine), none while it works. App.UsageLineNow shows
    /// it in place of the meter's line. UI thread.
    /// </summary>
    public Maybe<UsageLine> LoginLine() =>
        LoginDead ? ClaudeLogin.ExpiredLine(loginDeadAt.Value, LoginStops().Count, TimeZoneInfo.Local) : Maybe<UsageLine>.None;

    // Starts nobody clicked for wait while the login is dead (ClaudeLogin's header, Petre's pick): they would fail at their
    // first request. Asked beside ReserveHoldsStarts wherever a capped start may go.
    // Accepted gap (review of the branch): right after a Deskbar restart the login is not known to be dead until the first
    // probe answers, seconds later, so a start requeued on the first poll can still go into a dead login. It fails at
    // once, costs nothing, and its session is then a login stop the keeper wakes with the rest.
    bool LoginHoldsStarts() => LoginDead;

    // SHOWN AS STOPPED ON THE LOGIN, as NoteLimits shows a usage limit: once per stop a thread line, and the status line
    // ClaudeLogin.StatusLine until the session is woken or writes its own. The line is Deskbar's, so Deskbar takes it back
    // (ClearLoginLines) once the session no longer ends on a held login error.
    void NoteLogins(IReadOnlyCollection<ClaudeAgent> listed, bool resuming)
    {
        ClearLoginLines();
        LoginStops()
            .Where(stop => stop.Error.At.HasValue && !loginNoted.Contains((stop.Session.Id, stop.Error.At.Value)))
            .ToList()
            .ForEach(stop =>
            {
                loginNoted = loginNoted.Add((stop.Session.Id, stop.Error.At.Value));
                if (stop.Task.StatusLine == ClaudeLogin.StatusLine) return;
                // An interactive session (a VS Code panel, a terminal) cannot be restarted from outside (SessionKeeper's
                // header), so its line says what Petre can do instead of promising a wake.
                var interactive = listed.Any(agent => agent.SessionId == stop.Session.Id && !agent.Background);
                Say(stop.Task.Id, ClaudeLogin.StoppedNote(interactive, resuming));
                tasks.SetStatusLine(stop.Task.Id, ClaudeLogin.StatusLine)
                    .TapError(e => trace?.Invoke($"claude sessions: no status line on {stop.Task.Id}: {e}"));
            });
    }

    // Takes ClaudeLogin.StatusLine back from a task whose latest session is no longer held by the login (woken, typed in,
    // or the login works and the keeper's wake is on its way). Only a status line still exactly Deskbar's.
    void ClearLoginLines() =>
        tasks.Board.Tasks
            .Where(task => task.StatusLine == ClaudeLogin.StatusLine)
            .Where(task => LatestSession(task).Map(session => !HeldByLogin(session)).GetValueOrDefault(true))
            .ToList()
            .ForEach(ClearLoginLine);

    void ClearLoginLine(TaskItem task)
    {
        if (task.StatusLine != ClaudeLogin.StatusLine) return;
        tasks.SetStatusLine(task.Id, "")
            .TapError(e => trace?.Invoke($"claude sessions: status line not cleared on {task.Id}: {e}"));
    }

    // The keeper woke a login stop (Answered): its line goes now, and the stop is forgotten as said, so a second dead login
    // on the same session is said again.
    void LoginWoken(Guid taskId, string sessionId)
    {
        tasks.Board.Tasks.TryFirst(t => t.Id == taskId).Tap(ClearLoginLine);
        loginNoted = loginNoted.Where(noted => noted.SessionId != sessionId).ToImmutableHashSet();
    }
}
