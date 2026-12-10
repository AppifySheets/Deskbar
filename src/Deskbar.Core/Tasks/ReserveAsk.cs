using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// ASK FIRST PAST THE RESERVE (Deskbar task 7b445bda, Petre's answer "ask me first" on 2026-12-01).
//
// Until now his own work went straight past the 85% line: since his call on 2026-11-29 a start or comment of his inside
// the reserve was a choice made knowing the cost (ReserveStop's ONLY WHAT HE WAKES INSIDE THE RESERVE), recorded as his
// wake, so the reserve stop left the turn it began running. On 2026-11-30 that was most of what spent the window: from
// 85% to 97% about two thirds came from things he had woken past the line (two answers and a start at 11:56-12:29), and at
// 23:09 his start of a task at 95% ran on until the manager held it. He said "it shouldn't be allowed to consume the
// limit". Offered three ways (wait until the reserve is over, ask first, run as now), he picked "ask me first".
//
// So inside the reserve each of his own acts that wakes a session asks first, in a Yes/No box whose default is No:
//   * OwnWork.Start: "Start Claude on this" and the add boxes' start (ClaudeTaskActions.Offer), and a session line's
//     Clear, which starts a fresh session (ClaudeTaskActions.ClearSession).
//   * OwnWork.Comment: a comment or an answer button on a task with a Claude session or a repeat (TasksBoard.Comment). A
//     task no session works on wakes nothing, so it is not asked about.
//   * OwnWork.Reevaluate: the Reevaluate item (TasksBoard and the bar's line menu).
//   * OwnWork.RunNow: "Wake now" on a recurring task between runs, which starts its run.
//   * OwnWork.AddAndStart: an add box's start (Enter, the play button, the camera) on the task it has just added.
// Yes goes as before: recorded as his wake, so the reserve stop leaves its turn running. No does nothing: the start does
// not go. A comment's No posts it HELD (Deskbar task 3fa342e8, Petre: "no should send it and have session see it when the
// limits are back"): it used to stay in its box unsent, so he had to come back and post it again once the window reset.
// Now it is on the task with the Held mark, and the app's CommentWaker hands it over once the reserve is over, or at once
// when he clicks Send now under it (OwnWork.SendHeld, asked the same way while the reserve lasts). An add box's No keeps the task it added, as a plain note that nothing
// starts (Deskbar task b120db86; Petre: "no should still create a task, but not start it"): the add has already
// happened by the time the question is put, and the box said "No starts nothing", which read as if No dropped the task
// too. Since task 6ea4e6fb (Petre: "they should be added to the tasks that will be picked up automatically and should show
// under the limited tasks") that No also queues the task's start, capped, so it waits under Usage limit and goes once the
// usage allows (ClaudeTaskActions.Offer). The question names where usage stands (the pace's own words for the reserve, PaceDecision.Why) and what the act
// would wake.
//
// NOT ASKED: Start anyway (the line menu, `task start --anyway`), which is the explicit way past every hold and was
// already a choice; Open Claude, which only opens a terminal on the session and starts no turn until he types in it; and
// the manager's relay of his words, which has no one at the desktop to ask (he may be on his phone). The relay does stop
// lifting his hold, though (CommentWaker's HELD BY HAND): only his own comment or Start anyway lifts it now. On
// 2026-11-30 at 23:20 the manager posted his "stop" words on a task two seconds after holding it, and that relay lifted
// the hold it had just put on.
//
// A pure class: the reserve's decision (UsagePace.Reserve, none outside it) and the task in, the question out.

/// <summary>Which of Petre's own acts would wake a task's session (see ReserveAsk).</summary>
public enum OwnWork
{
    /// <summary>Start Claude on this, an add box's start, a session line's Clear.</summary>
    Start,
    /// <summary>A comment or an answer button.</summary>
    Comment,
    /// <summary>Send now under a comment of his held until the limits are back (Deskbar task 3fa342e8).</summary>
    SendHeld,
    /// <summary>The Reevaluate item.</summary>
    Reevaluate,
    /// <summary>Wake now on a recurring task between runs.</summary>
    RunNow,
    /// <summary>
    /// An add box's start on the task it has just added (Deskbar task b120db86): asked as Start is, but No keeps the
    /// task and queues its start until the usage allows (task 6ea4e6fb), so the question says so.
    /// </summary>
    AddAndStart,
}

public static class ReserveAsk
{
    /// <summary>
    /// Whether the act wakes a session at all: a comment only on a task a Claude session works on, or a recurring task
    /// between runs (whose comment starts a run, CommentWake's FreshRun; review: a recurring task that never ran and is
    /// not between runs wakes nothing). The other acts always start work.
    /// </summary>
    public static bool Wakes(TaskItem task, OwnWork work) =>
        work is not (OwnWork.Comment or OwnWork.SendHeld) || task.IsClaudes || task.IsBetweenRuns;

    /// <summary>
    /// The question to ask before the act, while the window is inside a reserve (<paramref name="inside"/>, the decision
    /// UsagePace.Reserve gives; none outside it); none when nothing needs asking.
    /// </summary>
    public static Maybe<string> Question(Maybe<PaceDecision> inside, TaskItem task, OwnWork work) =>
        inside.Where(_ => Wakes(task, work)).Map(decision => $"{Sentence(decision.Why)}\n\n{What(work, task.Title)}\n\n{Choice(work)}");

    // The pace's words for the reserve ("the five-hour window is at 96%, inside the 15% kept for you") as a sentence.
    static string Sentence(string why) =>
        why.Length == 0 ? "Usage is inside the reserve kept for you." : $"{char.ToUpperInvariant(why[0])}{why[1..]}.";

    static string What(OwnWork work, string title) => work switch
    {
        OwnWork.Comment or OwnWork.SendHeld => $"This comment wakes Claude on \"{title}\", and its work spends from that reserve.",
        OwnWork.Reevaluate => $"Reevaluating \"{title}\" wakes its Claude session, and its work spends from that reserve.",
        OwnWork.RunNow => $"Running \"{title}\" now starts Claude on it, and its work spends from that reserve.",
        _ => $"Starting Claude on \"{title}\" spends from that reserve.",
    };

    static string Choice(OwnWork work) => work switch
    {
        // No posts it held (Deskbar task 3fa342e8): the session gets it once the limits are back.
        OwnWork.Comment => "Send it now? No posts it and holds it: Claude gets it once the limits are back.",
        OwnWork.SendHeld => "Send it now? No keeps it held until the limits are back.",
        OwnWork.Reevaluate => "Reevaluate anyway? No leaves the session as it is.",
        // The add has already happened when this is asked, so No keeps the task, and its start waits in the queue until
        // the usage allows it (task 6ea4e6fb, ClaudeTaskActions.Offer).
        OwnWork.AddAndStart => "Start anyway? No adds the task and starts Claude on it once the usage allows.",
        _ => "Start anyway? No starts nothing.",
    };
}
