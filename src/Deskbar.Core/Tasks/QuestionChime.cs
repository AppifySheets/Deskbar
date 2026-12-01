using System.Collections.Immutable;

namespace Deskbar.Core.Tasks;

// THE QUESTION CHIME (Deskbar-reports #12, "Can we have a mild beep when the session has a question/waiting for me?";
// Petre picked it on Deskbar task 969cf0a2). When a task starts waiting on the user, Deskbar plays Windows' own
// notification sound once. Off by default: it is Manage's "Play a sound when a task asks you something" box
// (AppState.QuestionSound) and `question-sound on|off`. The App plays the sound (QuestionChimes in Deskbar.App); this
// file only decides WHEN, as a pure function of what is waiting now and what was waiting the last time it looked.
//
// WHAT COUNTS AS WAITING ON YOU, the two things a task's line shows the user must answer:
//   * an open, unsnoozed task in Waiting on you with a question (a `task ask`, a dialog question Claude Code holds open,
//     Deskbar's own "could not be restarted"); the same set the relay while away reads (ManagerWakes.Relay), and
//   * a permission question on show (PermissionDesk, Allow / Deny from a task's page), by its slot.
// A snoozed task is left out: the user has seen it and put it off. The manager's own question (ManagerRecord.Question)
// is not a task's and does not ring; the report was about a task's session.
//
// WHEN IT RINGS, and when it stays quiet on purpose:
//   * a task that was not waiting starts waiting: it rings;
//   * a waiting task asks a DIFFERENT question (TaskBoard.Ask moves Raised and the words change): it rings;
//   * the same words asked again (a session re-running `task ask`, Raised moves but the text does not): quiet;
//   * a question reworded in place (TaskBoard.RewordQuestion, the terminal's words replacing a dialog's; the text changes
//     but Raised does not): quiet, since nothing new was asked;
//   * a new permission slot: it rings;
//   * the chime only remembers what waits NOW, so a task that stops waiting and later waits again rings, even with the
//     same words: a question set aside by the user's reply and put back (TaskBoard.SetQuestionAside, then RestoreQuestion
//     or Ask's restore), and a waiting task whose snooze ends (WakeDue, or the user's own "Wake now"). Both put the
//     question back on the user, which is what the sound is for;
//   * the first look after Deskbar starts only learns what is waiting: questions asked while it was not running do not
//     ring all at once on start;
//   * several in one burst ring once: a second ring waits at least Gap after the last. What arrives inside the gap is
//     taken as seen, so a burst of five asks is one sound, not five spread over the next half minute.
// The App keeps looking whether or not the box is ticked, so ticking it never rings for questions already open.
public sealed record QuestionChime(ImmutableDictionary<Guid, QuestionChime.Asked>? Tasks, IReadOnlySet<string> Permissions,
    DateTimeOffset LastRang)
{
    /// <summary>What a waiting task was asking the last time the chime looked: the words, and when they were asked.</summary>
    public sealed record Asked(string Question, DateTimeOffset Raised);

    /// <summary>Before the first look: nothing known, so the first look only learns.</summary>
    public static readonly QuestionChime Start = new(null, ImmutableHashSet<string>.Empty, DateTimeOffset.MinValue);

    /// <summary>The least time between two rings.</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(5);

    /// <summary>The tasks waiting on the user now, each with what it asks (see the header for which tasks count).</summary>
    public static ImmutableDictionary<Guid, Asked> Waiting(TaskBoard board) =>
        board.Tasks
            .Where(t => t is { IsOpen: true, IsSnoozed: false, Status: TaskStatus.WaitingOnYou, Question.HasValue: true })
            .ToImmutableDictionary(t => t.Id, t => new Asked(t.Question.Value.Trim(), t.Raised));

    /// <summary>
    /// The chime after one look: what is waiting now becomes what was seen, and Ring says whether to play the sound.
    /// </summary>
    /// <param name="waiting">The tasks waiting now (<see cref="Waiting"/>).</param>
    /// <param name="permissions">The slots of the permission questions on show now (PermissionDesk.All).</param>
    public (QuestionChime Next, bool Ring) After(ImmutableDictionary<Guid, Asked> waiting, IReadOnlySet<string> permissions,
        DateTimeOffset now)
    {
        var fresh = Tasks is { } before
            && (waiting.Any(w => !before.TryGetValue(w.Key, out var was) || AskedAnew(was, w.Value))
                || permissions.Any(slot => !Permissions.Contains(slot)));
        var ring = fresh && now - LastRang >= Gap;
        return (new QuestionChime(waiting, permissions, ring ? now : LastRang), ring);
    }

    // A different question from a task that was already waiting: a new ask moved Raised AND changed the words. Either one
    // alone is the same question (see the header).
    static bool AskedAnew(Asked was, Asked now) =>
        now.Raised != was.Raised && !string.Equals(now.Question, was.Question, StringComparison.Ordinal);
}
