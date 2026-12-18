using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// WHEN CLAUDE CODE'S LOGIN DIES (Deskbar task f106a9d2, 2026-12-07).
//
// What happened. On 2026-12-06 at 21:46Z the Claude login on Petre's machine expired ("OAuth session expired and could not
// be refreshed"). From then on every turn of every session ended at once on Claude Code's own entry "Login expired · Please
// run /login", written like any API error (isApiErrorMessage, a "<synthetic>" model) with "error": "authentication_failed".
// Deskbar read those as ordinary cut-off turns and went on: by 06:10Z it had sent 502 stall asks, 37 deploy checks and
// 243 compactions into the dead login (the wake ledger and usage.log of that night), 56 sessions over 23 open tasks ended
// on the notice, and when Petre logged in again at 06:10Z nothing woke any of them. The manager nudged each by hand.
//
// What Deskbar does about it now, the same way it treats a usage limit (ClaudeTranscript.LastTurnError, SessionKeeper):
//   * A LOGIN STOP is a session whose last turn ended on that error (TurnError.Login). It is held like a session stopped
//     on a usage limit (ClaudeSessions.HeldByLimit): no stall ask, no deploy check, no compaction; Deskbar's messages for
//     it wait in its inbox. A usage limit names its reset; a login names nothing, so only a proof frees it.
//   * THE PROOF is the usage probe (UsageLimitProbe), which runs every minute while sessions run and every 3 minutes
//     while they only wait (UsageMeter.WhileWaiting). While the login is dead its output carries the same "error":
//     "authentication_failed" (measured every minute that night), and its first good answer came at 06:10:14Z, the
//     minute Petre finished /login. So the probe's latest good answer is when the login was last known to work, and a
//     login stop written before it is over.
//   * THE WAKE is the keeper's, as after a usage limit: an idle background session is stopped and resumed with
//     SessionKeeper.LoginContinueMessage, a missing one resumed, a few at a time under the cap. An interactive one (a
//     VS Code panel, a terminal) cannot be restarted from outside, so its line asks Petre to type in it.
//   * ONE PLACE TELLS PETRE: the bar's usage line turns into a bold red "Claude login expired · click to sign in" while the
//     probe says the login is dead (ExpiredLine). A click on it signs in with no terminal (Deskbar task 69214298,
//     ClaudeAccountSwitch.SignInAnother: `claude auth login` runs hidden and opens the browser itself). Each stopped task's status line says so too (StatusLine), as a usage limit's
//     does, and Deskbar takes the line back once the session is woken. No notification (Petre's pick, 2026-12-07).
//   * STARTS NOBODY CLICKED FOR WAIT (Petre's pick, 2026-12-07): a capped start would only fail at its first request, so
//     it waits in the start queue with StartReason on its line and goes once the probe answers again. His own click goes.
//
// No early warning: the probe's output also names "credential_expires_at", but it read dates from 12-24 to 12-30 all week
// and the login still died on 12-06, so that date does not say when a login ends.
//
// A PURE CLASS: output, errors and times in, answers and words out.

/// <summary>The rules for a dead Claude login (see the header): how it is seen, when it is over, and what is said.</summary>
public static class ClaudeLogin
{
    /// <summary>The "error" Claude Code writes on an entry when the login is gone, in a transcript and in --print output.</summary>
    public const string ErrorCode = "authentication_failed";

    /// <summary>
    /// Whether the usage probe's output says the login is gone: one of its JSON lines carries "error": ErrorCode (the
    /// assistant line Claude Code writes for the failed request; measured on 2026-12-07 with Claude Code 2.1.337).
    /// </summary>
    public static bool ExpiredIn(string output) =>
        UsageMeter.JsonLines(output).Any(line => UsageMeter.Text(line.Json, "error") == ErrorCode);

    /// <summary>
    /// Whether the login is dead now: a probe failed on it at <paramref name="deadAt"/>, and no probe answered after that
    /// (<paramref name="backAt"/>, the probe's latest good answer). False before any probe failed on it.
    /// </summary>
    public static bool Dead(Maybe<DateTimeOffset> deadAt, Maybe<DateTimeOffset> backAt) =>
        deadAt.HasValue && !(backAt.HasValue && backAt.Value > deadAt.Value);

    /// <summary>
    /// Whether a session whose last turn ended on <paramref name="error"/> is still held by the login: the error is a login
    /// error, and the probe has not answered since it was written (SessionKeeper.LiftedSince, the rule a usage limit's
    /// proof follows). An error with no timestamp cannot be placed, so it holds until something else wakes the session.
    /// </summary>
    public static bool Holds(TurnError error, Maybe<DateTimeOffset> backAt) =>
        error.Login && !SessionKeeper.LiftedSince(error, backAt);

    /// <summary>
    /// The status line a task whose session stopped on the login carries (ClaudeSessions.NoteLogins), Deskbar's own, taken
    /// back once the session is woken or no longer ends on the error.
    /// </summary>
    public const string StatusLine = "Stopped: Claude login expired";

    /// <summary>What follows "Waits to start: " on a start held while the login is dead.</summary>
    public const string StartReason = "the Claude login expired, it starts once you sign in again";

    /// <summary>The thread's line once per login stop: what Deskbar will do, or for an interactive session, what Petre can.</summary>
    public static string StoppedNote(bool interactive, bool resuming) =>
        interactive ? "Stopped: Claude Code's login expired. It runs in a window Deskbar cannot restart, so type in it once you have signed in again (click the bar's red line)."
        : resuming ? "Stopped: Claude Code's login expired. Deskbar resumes it once you have signed in again (click the bar's red line)."
        : "Stopped: Claude Code's login expired. Sign in again (click the bar's red line), then type in it or open it to carry on.";

    /// <summary>The thread's line when the keeper resumed a session after the login came back.</summary>
    public const string ResumedNote = "Resumed, since the Claude login works again. It was told to continue.";

    /// <summary>
    /// The bar's usage line while the login is dead (the one place Petre is told, see the header): bold red words in place
    /// of the five-hour figure, nothing on the week's side, and a tooltip saying since when, how many tasks wait and what
    /// to do. <paramref name="stopped"/>: the open tasks whose session stopped on it.
    /// SignIn is set (Deskbar task 69214298, "add /login without having to open the terminal"): a click on the line signs
    /// Claude Code in again with no terminal (ClaudeAccountSwitch.SignInAnother), so the words say "click to sign in".
    /// </summary>
    public static UsageLine ExpiredLine(DateTimeOffset since, int stopped, TimeZoneInfo zone) =>
        new("Claude login expired · click to sign in", "", "", Tip(since, stopped, zone), UsageLevel.Near, SignIn: true);

    static string Tip(DateTimeOffset since, int stopped, TimeZoneInfo zone) =>
        $"Claude Code's login has not worked since {TimeZoneInfo.ConvertTime(since, zone):HH:mm}."
        + (stopped switch
        {
            0 => "",
            1 => " 1 task stopped on it and waits.",
            _ => $" {stopped} tasks stopped on it and wait.",
        })
        + "\nClick to sign in: your browser opens on Claude's sign-in page, and no terminal is needed (/login in any Claude "
        + "window works too). Deskbar notices within a few minutes and resumes the stopped sessions, a few at a time.";
}
