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
public static class LateListing
{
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
