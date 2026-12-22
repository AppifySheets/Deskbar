using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHAT DESKBAR KNOWS ABOUT THE DIALOGS SESSIONS WAIT ON (task b310a649; SessionPrompt words the question). Two things per
// session, both in memory only, since a dialog does not outlive the Claude Code process that drew it:
//
//   * the latest DETAIL a hook gave when a dialog opened (a PermissionRequest's tool and command, an Elicitation's server
//     and message). The Notification that makes the question comes six seconds later and names neither. A detail is
//     not used once its own dialog was decided (its transcript mark moved on: the conversation went on, so the dialog
//     now on screen is another one, say a computer-use approval that fires no PermissionRequest of its own), nor when
//     older than DetailFor: a wrong command on the bar is worse than none (review of the branch, finding 3);
//   * the questions PLACED on tasks from dialogs, each with where the session's transcript stood (TranscriptMark). The
//     transcript takes nothing while a dialog waits, and its next conversation line means the dialog was answered,
//     refused or escaped (TranscriptMark's probe), so Moved finds the answered ones on Deskbar's five-second tick, and
//     Take hands back a session's when it ends or an MCP request is answered, TurnWentOn the main thread's on a Stop or
//     the user's prompt, and Answered one asker's when its multiple-choice dialog returns.
//
// Not thread-safe: the pipe's handler and the tick both run on the UI thread in the app (RemoteControl.SettlePrompts).
public sealed class SessionPrompts(Func<DateTimeOffset> now)
{
    /// <summary>How long a noted detail may name a dialog: the Notification follows its dialog by six seconds.</summary>
    public static readonly TimeSpan DetailFor = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A question placed on a task from a session's dialog, the transcript it is answered in, and when it was placed (so a
    /// page-led question is not reworded before its card had time to register, RemoteControl.CardsGone). <c>Agent</c>: the
    /// session's agent whose dialog it is, none for the main thread's (TurnWentOn).
    /// </summary>
    public sealed record Placement(string Session, Guid Task, string Question, Maybe<TranscriptMark> Mark, DateTimeOffset At,
        Maybe<string> Agent = default);

    readonly Dictionary<string, (PromptDetail Detail, Maybe<TranscriptMark> Mark)> details = new(StringComparer.Ordinal);
    readonly List<Placement> placed = [];

    /// <summary>The questions placed and not yet settled, oldest first.</summary>
    public IReadOnlyList<Placement> All => placed.ToList();

    /// <summary>
    /// Notes what a hook said about a dialog that just opened, with where the transcript it is decided in stood then; a
    /// newer detail replaces the session's older one.
    /// </summary>
    public void Note(string session, PromptDetail detail, Maybe<TranscriptMark> mark = default) => details[session] = (detail, mark);

    /// <summary>The session's latest detail while it is fresh (DetailFor) and its dialog undecided, or none.</summary>
    public Maybe<PromptDetail> Detail(string session) =>
        details.TryGetValue(session, out var noted)
        && now() - noted.Detail.At <= DetailFor
        && !noted.Mark.Map(m => m.MovedOn()).GetValueOrDefault(false)
            ? noted.Detail
            : Maybe<PromptDetail>.None;

    /// <summary>Where the transcript of the session's latest detail stood (<see cref="Detail"/>), naming the asking call.</summary>
    public Maybe<TranscriptMark> DetailMark(string session) =>
        details.TryGetValue(session, out var noted) ? noted.Mark : Maybe<TranscriptMark>.None;

    /// <summary>
    /// Remembers a question placed on a task, with the transcript mark it is settled by (none: only the session's
    /// events settle it) and the agent that asked, if one did. A task shows one question, so the session's older
    /// placement goes.
    /// </summary>
    public void Placed(string session, Guid task, string question, Maybe<TranscriptMark> mark, Maybe<string> agent = default)
    {
        placed.RemoveAll(p => p.Session == session);
        placed.Add(new Placement(session, task, question, mark, now(), agent));
    }

    /// <summary>
    /// The placement's question now reads <paramref name="question"/> (its card left the page and it was reworded,
    /// RemoteControl.CardsGone). Its mark and time stay, so it settles exactly as before; a placement no longer held
    /// changes nothing.
    /// </summary>
    public void Reworded(Placement placement, string question)
    {
        var at = placed.IndexOf(placement);
        if (at >= 0) placed[at] = placement with { Question = question };
    }

    /// <summary>Removes and returns the placements whose transcript has moved on: their dialogs were answered.</summary>
    public IReadOnlyList<Placement> Moved() => Remove(p => p.Mark.Map(m => m.MovedOn()).GetValueOrDefault(false));

    /// <summary>Removes and returns the session's placements, and forgets its detail: the session went on or ended.</summary>
    public IReadOnlyList<Placement> Take(string session)
    {
        details.Remove(session);
        return Remove(p => p.Session == session);
    }

    /// <summary>
    /// The session's main thread went on (its turn ended, or the user typed to it): as <see cref="Take"/>, but an agent's
    /// dialog can wait on through that (measured 2026-12-22: a Stop came half a second after one opened, PermissionDesk's
    /// header). So its detail stays, for the Notification six seconds later (DetailFor ends it), and its placement stays
    /// while a transcript mark can settle it. Known limit: a hosted session's transcript is on its server, so on the
    /// client an agent's placement has no mark and still goes here.
    /// </summary>
    public IReadOnlyList<Placement> TurnWentOn(string session)
    {
        if (details.TryGetValue(session, out var noted) && noted.Detail.AgentId.HasNoValue)
            details.Remove(session);
        return Remove(p => p.Session == session && (p.Agent.HasNoValue || p.Mark.HasNoValue));
    }

    /// <summary>The session's agents ended with their process: their placements removed and returned, the main thread's left.</summary>
    public IReadOnlyList<Placement> AgentsGone(string session) => Remove(p => p.Session == session && p.Agent.HasValue);

    /// <summary>
    /// One asker's dialog returned: its placement removed and returned and its detail forgotten, <paramref name="agent"/>
    /// none for the main thread. Another asker's dialog may still wait, so its own stay.
    /// </summary>
    public IReadOnlyList<Placement> Answered(string session, Maybe<string> agent)
    {
        if (details.TryGetValue(session, out var noted) && noted.Detail.AgentId == agent) details.Remove(session);
        return Remove(p => p.Session == session && p.Agent == agent);
    }

    IReadOnlyList<Placement> Remove(Func<Placement, bool> which)
    {
        var gone = placed.Where(which).ToList();
        placed.RemoveAll(p => gone.Contains(p));
        return gone;
    }
}
