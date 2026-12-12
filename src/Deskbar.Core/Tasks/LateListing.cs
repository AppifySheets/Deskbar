namespace Deskbar.Core.Tasks;

// A SESSION THAT STARTED BUT IS LISTED LATE (Deskbar task "Slow-listed session start shows a failure dialog", 2026-12-05).
//
// WHAT HAPPENED. A start on a busy machine (memory and CPU both short) showed a modal box: "Deskbar could not start a Claude
// session in E:\repos\personalized-health: Claude started session 4643b31d, but did not list it within 12 seconds. It joins
// the task when it appears." The heading said the start failed and the body said it worked. The body was right: `claude --bg`
// had printed the session's short id, so the session existed. Only `claude agents --json` had not shown it yet within the
// start wait (ClaudeSessions.Found, about twelve seconds).
//
// WHY IT IS NOT A FAILURE. The start leaves a claim on the short id (ClaudeSessions.StartClaim), and every later poll of the
// list joins a claimed session to its task the moment it shows up (ClaudeSessions.Claim), so the task gets its session
// without anyone doing anything. A modal box asks for a click about something that needs none, and "could not start" in
// front of it is untrue. So the line goes to the task's thread alone, as it is: no "Could not start a Claude session" before
// it and no message box (ClaudeTaskActions.StartFailed and the quiet start's Failed). A recurring run asks no question that
// would hold its next runs back (RecurringRunner.Failed), and the usage investigator notes it as it is.
//
// WHAT IS NOT COVERED. A claim never lapses, so a session that dies before Claude Code ever lists it leaves the task waiting
// with nothing more said. The line therefore tells Petre to start the task again if it has not joined in a few minutes.
//
// HOW IT IS TOLD APART. The start wait hands its callers a plain failure string, as every other start failure does, so the
// line carries a marker the callers look for (Says), the way WaitingAtStart's lines do. The two are different cases: a session
// waiting at its start IS listed and needs the user to answer a question, so it keeps its message box; this one is not listed
// yet and needs nothing.
//
// The manager's start (ClaudeSessions.RunAndFind) has no task and no claim, so its "did not list it" keeps its own wording.
//
// A SESSION STILL TO BE LISTED HOLDS ITS TASK FOR A WHILE (Deskbar task 2d7d202f; Deskbar-reports #29, #36, #37). The claim
// joined the late session once it showed, but nothing else knew about it: the start's own guard (ClaudeSessions.launching)
// ends with the wait, and the task has no session yet, so the next comment found "no session left to resume" and started
// another (WakePlan.StartNew), and a queued start (a recurring run, a session's `task start`) launched another. On a slow
// machine every one of those was listed late too, so each try added one more session to the task: four on one report's
// task, eight on another's. So for HoldsFor after the start, a claim still waiting holds its task: a capped start launches
// nothing (ClaudeSessions.Start, StillComingLine) and a comment or one of Deskbar's messages starts and resumes nothing
// (CommentWake.Plan, WakePlan.NotListedYet, CommentLine). After HoldsFor the claim still joins the session if it ever
// shows, but holds nothing, which is when Line tells Petre to start the task again. His own click (an uncapped start) goes
// at any time: it is his act, and the way out the lines name.
public static class LateListing
{
    /// <summary>
    /// How long a start's claim on a session Claude Code has not listed yet holds its task (see the header): the "few
    /// minutes" <see cref="Line"/> asks Petre to wait. One report's session joined about two minutes after its start.
    /// </summary>
    public static readonly TimeSpan HoldsFor = TimeSpan.FromMinutes(5);

    /// <summary>Whether a claim made at <paramref name="claimedAt"/> still holds its task at <paramref name="now"/>.</summary>
    public static bool Holds(DateTimeOffset claimedAt, DateTimeOffset now) => now - claimedAt < HoldsFor;

    /// <summary>
    /// A capped start asked for while the task's last start still waits for its session to be listed (see the header):
    /// nothing was launched. It carries the marker, so the callers say it in the thread only, as they say <see cref="Line"/>.
    /// </summary>
    public static string StillComingLine(string shortId) =>
        $"Session {shortId}, which Deskbar started for this task moments ago, is not listed by Claude Code yet, so no second "
        + $"session was started. It {Marker}. If it has not joined in a few minutes, start the task again.";

    /// <summary>
    /// What the thread says when a comment or one of Deskbar's messages finds the task's last start still waiting to be
    /// listed (WakePlan.NotListedYet): nothing was sent and nothing else was started or resumed.
    /// </summary>
    public static string CommentLine(string shortId) =>
        $"Session {shortId}, which Deskbar started for this task moments ago, is not listed by Claude Code yet, so the comment "
        + "was not sent to Claude and no other session was started. Once it joins it can read the thread. If it has not "
        + "joined in a few minutes, start the task again.";

    /// <summary>The words every such line carries, so a caller holding only the failure's text can tell it apart (<see cref="Says"/>).</summary>
    public const string Marker = "joins the task when it appears";

    /// <summary>
    /// A task's start whose session Claude Code had not listed when the start wait ended (ClaudeSessions.Find).
    /// <paramref name="waited"/> is how long the wait was, in seconds.
    /// </summary>
    public static string Line(string shortId, string folder, double waited) =>
        $"Claude started session {shortId} in {folder}. Claude Code had not listed it after {waited:0} seconds, which a busy "
        + $"computer can cause, so it {Marker}. If it has not joined in a few minutes, start the task again.";

    /// <summary>Whether a start failure's text is <see cref="Line"/>: the session started, so it is no failure to show.</summary>
    public static bool Says(string text) => text.Contains(Marker, StringComparison.Ordinal);
}
