using CSharpFunctionalExtensions;

namespace Deskbar.Core.Reporting;

// A problem report a Claude session files ON ITS OWN (Deskbar task 97354d8c; Petre: "whenever a bug or inconsistency in
// deskbar is identified by a task, file a bug report in deskbar. tell sessions to look for inconsistencies and file bugs
// automatically, without user's involvement, let them know if they want to know").
//
// It is `deskbar.cmd report - --session <id>` (RemoteControl.Report.cs), the same relay and the same private
// Deskbar-reports repo as "Report a problem…", with three differences, each because the user is not involved:
//
//  * NO WINDOW. The plain `report` opens the report window on the user's screen to show the send (the manager files at
//    the user's request, so the user expects it). A session that noticed something on its own must not put a window in
//    front of the user, so the send runs in the background (FileAsync) and nothing appears.
//  * NO DEBUG DUMP. The dump lists every window title on the user's screens. The report window shows it with View and a
//    box to untick, and the manager sends one only when the user asks (ManagerSession's briefing says why). Nobody is
//    asked here, so the titles stay on the machine; the session's own text (what it ran, what Deskbar answered, what it
//    expected) is the report.
//  * THE USER CAN LOOK, NOT MUST. "Let them know if they want to know": once the relay answers, Deskbar writes a line on
//    the session's task with the report's reference, already settled, so it sits folded in the task's chat (a click
//    opens it) and moves nothing to the top. A send that fails saves the report under %APPDATA%\Deskbar\reports, as the
//    window does, and the folded line names the folder.
public static class SessionReport
{
    /// <summary>What a report a session filed by itself carries at its end, so its reader knows nobody was asked.</summary>
    // The task by its short id alone, never its title: the report leaves the machine without the user seeing it, and a
    // title is the user's own words about their work (a customer, a colleague's name). The id still lets the user, asked
    // about a report, find the task it came from.
    public static string Note(Maybe<Guid> task) =>
        task.HasValue
            ? $"Filed on its own by a Claude session working on Deskbar task {task.Value.ToString()[..8]} (deskbar.cmd report --session); the user was not asked and no debug dump was sent."
            : "Filed on its own by a Claude session (deskbar.cmd report --session); the user was not asked and no debug dump was sent.";

    /// <summary>
    /// The report as the relay takes it: the signed text, no contact (nobody is at a window to give one), the build, and
    /// no files at all (no screenshots, and no dump, see the header).
    /// </summary>
    public static ProblemReport Compose(string id, string text, string appVersion, string windowsBuild, bool store, bool pro) =>
        new(id, text, "", appVersion, windowsBuild, store, pro, []);

    /// <summary>The folded line on the task once the relay has filed the report as issue <paramref name="number"/>.</summary>
    public static string Filed(int number, string text) =>
        $"A Claude session filed a problem report with Deskbar's developers, reference #{number}: \"{FirstLine(text)}\"";

    /// <summary>The folded line on the task when the send failed, with where the report was kept (if it could be).</summary>
    public static string NotSent(string text, string error, Maybe<string> folder) =>
        $"A Claude session's problem report for Deskbar's developers could not be sent ({error}): \"{FirstLine(text)}\"."
        + (folder.HasValue ? $" It is saved in {folder.Value}." : "");

    /// <summary>
    /// Sends the report and writes the outcome on the task. Every failure, a thrown one included, ends as the NotSent
    /// line, because the caller starts this and does not wait for it: nothing may escape a task nobody awaits.
    /// <paramref name="note"/> is null for a session that has no task: the outcome then goes to the trace alone.
    /// </summary>
    public static async Task FileAsync(
        ProblemReport report,
        Func<ProblemReport, Task<Result<int>>> send,
        Func<ProblemReport, Result<string>> archive,
        Func<string, Result>? note,
        Action<string> trace)
    {
        Result<int> sent;
        try { sent = await send(report); }
        catch (Exception e) { sent = Result.Failure<int>($"Something went wrong while sending: {e.Message}"); }

        var line = sent.IsSuccess
            ? Filed(sent.Value, report.Text)
            : NotSent(report.Text, sent.Error, Saved(archive, report));
        trace(sent.IsSuccess
            ? $"report: {report.Id[..8]} filed by a session as #{sent.Value}"
            : $"report: {report.Id[..8]} filed by a session, not sent: {sent.Error}");
        // The note is the task store's business and runs where the caller started this (the UI thread, for the app);
        // a failure to write it, thrown or answered (the task deleted while the send ran, review of task 97354d8c), is
        // traced rather than thrown, so the reference of a sent report is never lost without a line saying so.
        Result written;
        try { written = note?.Invoke(line) ?? Result.Success(); }
        catch (Exception e) { written = Result.Failure(e.Message); }
        written.TapError(error => trace($"report: {report.Id[..8]} outcome not written on the task: {error}"));
    }

    // The saved copy's folder, or none when even saving failed (a full disk): the line then says only that it failed.
    static Maybe<string> Saved(Func<ProblemReport, Result<string>> archive, ProblemReport report)
    {
        try { return archive(report).Match(Maybe<string>.From, _ => Maybe<string>.None); }
        catch (Exception) { return Maybe<string>.None; }
    }

    // The report's first line, cut, so the folded line names the problem without carrying the whole report.
    static string FirstLine(string text) =>
        Cut(text.ReplaceLineEndings("\n").Split('\n').FirstOrDefault(line => line.Trim().Length > 0) ?? "", 120);

    static string Cut(string text, int length)
    {
        var line = text.Trim();
        return line.Length <= length ? line : line[..(length - 3)] + "...";
    }
}
