using CSharpFunctionalExtensions;
using Deskbar.Core.Reporting;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// `report <text>|-`: the remote twin of "Report a problem…" (task c28ed674, "let the manager session submit a bug report
// to deskbar"). The manager session has no window and no hands, and the user may be talking to it from the phone, so it
// cannot fill in the report window and press Send. With this it files the same report the window files: the text, a
// debug dump of this moment, and the build, to the relay at report.deskbar.app, which files it in the private
// Deskbar-reports repo.
//
// WHY IT OPENS THE WINDOW AND ANSWERS AT ONCE, instead of sending and answering the issue number: the control pipe is
// ONE instance serving one request at a time (ControlPipeServer), and every Claude hook on the machine goes through it
// with half a second to connect. A send takes seconds (a dump to upload, a slow line), and holding the pipe for that
// long would drop hook calls from every session. So the app opens the report window already filled in and sending
// (ReportWindow.SendNow), and the window shows what the user would see after pressing Send themselves: the progress,
// the report's reference once it is filed, or the saved folder and Try again when it fails. The reply carries the
// report's id, which is also the name the relay files it under.
//
// The text is marked with who sent it from the command line, so whoever reads the report knows the words may be an
// agent's summary rather than the user's own: the manager (told by the caller's folder, as `task` tells it), or
// another caller of deskbar.cmd.
//
// `report <text>|- --session <id>` (Deskbar task 97354d8c) is a Claude session filing a problem it found in Deskbar ON
// ITS OWN, as the start briefing and the skill tell every task session to. Nobody asked for it, so it opens no window and
// sends no debug dump; the app sends it in the background and writes the outcome, folded, on the session's task
// (Reporting.SessionReport has the reasoning). The reply cannot carry the reference for the pipe's reason above, so it
// says where the reference will show.
public sealed partial class RemoteControl
{
    /// <summary>What a report sent by the manager session carries at its end, so the reader knows who wrote it.</summary>
    public const string ManagerReportNote = "Sent by the Deskbar manager session at the user's request (deskbar.cmd report).";

    /// <summary>What a report sent by any other caller of the command carries at its end.</summary>
    public const string CommandReportNote = "Sent from the command line (deskbar.cmd report).";

    ControlReply Report(string[] rest)
    {
        // The client appends the caller's folder last (ControlArguments.WithCallerFolder), as it does for `task`.
        var (afterFrom, from) = SplitFrom(rest);
        // `--session <id>` may stand anywhere among the words, as in a `task` command (SplitSession).
        var (words, session) = SplitSession(afterFrom);
        if (words is not [var text] || text.Trim().Length == 0)
            return ControlReply.Fail($"Say what happened.\n{ControlUsage.LineFor("report")}");
        if (session is not null) return ReportBySession(text, session);
        if (fileReport is null) return ControlReply.Fail("A problem report cannot be sent from here.");

        var byManager = ManagerSession.IsManager(Folder(from), taskSessions?.ManagerFolder ?? "", LongPath);
        var signed = $"{text.Trim()}\n\n{(byManager ? ManagerReportNote : CommandReportNote)}";
        // Refused here rather than by the relay, which would refuse it only after the dump had gone up.
        if (signed.Length > ReportLimits.TextChars)
            return ControlReply.Fail($"The report is {signed.Length:N0} characters with its note; the limit is {ReportLimits.TextChars:N0}.");

        return fileReport(signed).Match(
            id => Success(new
            {
                report = id,
                sending = true,
                // Said in the reply because the caller cannot see the window: where the outcome shows.
                outcome = "The Report a problem window on the user's screen shows the send and the report's reference.",
            }),
            ControlReply.Fail);
    }

    // A session's own report (the --session form, see the header). Its task is the one it works on, live or ended (a
    // resumed session keeps its id): the one the report's note names and the one that gets the folded outcome line. A
    // session with no task may still file; the outcome then goes to the trace alone.
    // The guard on how often a session reports on its own (SessionReportLimit): one per problem, a few a day. One per
    // RemoteControl, which the app builds once and serves on the UI thread.
    readonly SessionReportLimit sessionReports = new();

    ControlReply ReportBySession(string text, string session)
    {
        if (fileSessionReport is null) return ControlReply.Fail("A problem report cannot be sent from here.");
        var task = tasks is { } service ? service.Board.LastTaskOf(session) : Maybe<TaskItem>.None;
        var signed = $"{text.Trim()}\n\n{SessionReport.Note(task.Map(t => t.Id))}";
        if (signed.Length > ReportLimits.TextChars)
            return ControlReply.Fail($"The report is {signed.Length:N0} characters with its note; the limit is {ReportLimits.TextChars:N0}.");
        // Last of the checks, so only a report that would otherwise go counts against the session.
        if (sessionReports.Admit(session, text, DateTimeOffset.UtcNow) is { IsFailure: true } refused)
            return ControlReply.Fail(refused.Error);

        return fileSessionReport(signed, task.Map(t => t.Id)).Match(
            id => Success(new
            {
                report = id,
                sending = true,
                // What the session may tell the user, and that it must not wait for anything.
                outcome = task.HasValue
                    ? "Sent in the background, with no window and no debug dump. Deskbar writes the reference on your task as a folded line once it is filed; carry on with your work."
                    : "Sent in the background, with no window and no debug dump; carry on with your work.",
            }),
            ControlReply.Fail);
    }
}
