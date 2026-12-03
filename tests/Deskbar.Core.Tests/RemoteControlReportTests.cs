using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Control;
using Deskbar.Core.Reporting;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// `deskbar.cmd report <text>|-` (task c28ed674): the remote twin of "Report a problem…". The client half (stdin, the
// caller's folder, the trace line) is ControlArguments; the server half signs the text and hands it to the app.
public class RemoteControlReportTests
{
    const string ManagerDir = @"C:\State\manager";

    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly List<string> filed = [];

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    // A control whose fileReport records the text it was handed and answers `answer` (an id by default).
    ControlReply Run(Result<string>? answer, bool withFileReport, params string[] args) =>
        new RemoteControl(Started(),
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success())
            {
                ManagerFolder = ManagerDir,
            },
            fileReport: withFileReport ? text => { filed.Add(text); return answer ?? Result.Success("0a1b2c3d-id"); } : null).Execute(args);

    static JsonElement Json(ControlReply reply) => JsonDocument.Parse(reply.Output).RootElement;

    // --- ControlArguments: stdin ---

    [Fact]
    public void Report_dash_is_replaced_by_stdin_with_the_trailing_line_break_trimmed() =>
        Assert.Equal(["report", "it broke\nbadly"], ControlArguments.WithTextInput(["report", "-"], () => "it broke\nbadly\r\n"));

    [Fact]
    public void Report_text_on_the_command_line_never_reads_stdin() =>
        Assert.Equal(["report", "hello"], ControlArguments.WithTextInput(["report", "hello"], () => throw new InvalidOperationException("stdin was read")));

    [Fact]
    public void A_dash_after_from_is_the_folder_not_the_text() =>
        Assert.Equal(["report", "text", "--from", "-"], ControlArguments.WithTextInput(["report", "text", "--from", "-"], () => throw new InvalidOperationException("stdin was read")));

    // --- ControlArguments: the caller's folder ---

    [Fact]
    public void Report_gets_the_callers_folder_appended() =>
        Assert.Equal(["report", "x", "--from", @"C:\work"], ControlArguments.WithCallerFolder(["report", "x"], @"C:\work"));

    // Like `task`: the caller's own --from is kept, but the client's folder comes last and wins.
    [Fact]
    public void Report_gets_the_callers_folder_last_even_when_the_caller_typed_a_from() =>
        Assert.Equal(["report", "x", "--from", @"C:\given", "--from", @"C:\work"], ControlArguments.WithCallerFolder(["report", "x", "--from", @"C:\given"], @"C:\work"));

    // --- ControlArguments: the trace line ---

    [Fact]
    public void Report_text_is_traced_as_its_length_and_keeps_the_folder() =>
        Assert.Equal(@"report (9 characters) --from C:\f", ControlArguments.ForTrace(["report", "my secret", "--from", @"C:\f"]));

    // Review of task c28ed674: a text that starts with `--` (a pasted CLI error) is the user's words all the same.
    [Fact]
    public void Report_text_that_starts_with_dashes_is_traced_as_its_length_too() =>
        Assert.Equal(@"report (17 characters) --from C:\f", ControlArguments.ForTrace(["report", "--foo is not good", "--from", @"C:\f"]));

    // --- the server half ---

    [Fact]
    public void A_report_from_another_folder_carries_the_command_line_note_and_answers_the_id()
    {
        var reply = Run(null, true, "report", "  the bar vanished  ", "--from", @"C:\elsewhere");

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("0a1b2c3d-id", Json(reply).GetProperty("report").GetString());
        Assert.Equal([$"the bar vanished\n\n{RemoteControl.CommandReportNote}"], filed);
    }

    [Fact]
    public void A_report_from_the_manager_folder_carries_the_manager_note()
    {
        var reply = Run(null, true, "report", "the bar vanished", "--from", ManagerDir);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal([$"the bar vanished\n\n{RemoteControl.ManagerReportNote}"], filed);
    }

    [Fact]
    public void A_failed_filing_is_the_replys_failure() =>
        Assert.Equal(ControlReply.Failed, Run(Result.Failure<string>("window gone"), true, "report", "x", "--from", @"C:\f").ExitCode);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_text_is_refused_and_nothing_is_filed(string text)
    {
        var reply = Run(null, true, "report", text, "--from", @"C:\f");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Empty(filed);
    }

    [Fact]
    public void Text_over_the_limit_with_its_note_is_refused_before_filing()
    {
        // Exactly at the limit before the note: the note pushes it over.
        var reply = Run(null, true, "report", new string('a', ReportLimits.TextChars), "--from", @"C:\f");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Empty(filed);
    }

    [Fact]
    public void Without_a_way_to_file_a_report_is_refused()
    {
        var reply = Run(null, false, "report", "x", "--from", @"C:\f");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Empty(filed);
    }

    [Fact]
    public void Report_is_listed_in_the_usage() =>
        Assert.Contains(ControlUsage.All, c => c.Verb == "report");

    // --- a session's own report: `report <text>|- --session <id>` (Deskbar task 97354d8c) ---

    const string Session = "5e55105e-0000-4000-8000-000000000001";
    const string Repo = @"C:\repos\TaskSpaces";

    readonly TaskService tasks = new(new MemoryTaskStore(), () => new DateTimeOffset(2026, 12, 3, 9, 0, 0, TimeSpan.Zero));
    readonly List<(string Text, Maybe<Guid> Task)> filedBySession = [];

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // A control with both ways of filing, so a test can tell which one a form took.
    RemoteControl WithTasks(WorkspaceManager manager, bool withSessionReport = true) =>
        new(manager, tasks: tasks,
            taskSessions: new TaskSessionCommands(_ => Result.Success(), _ => [], (_, _, _) => Result.Success(), (_, _) => Result.Success()),
            fileReport: text => { filed.Add(text); return Result.Success("window-id"); },
            fileSessionReport: withSessionReport
                ? (text, task) => { filedBySession.Add((text, task)); return Result.Success("session-id"); }
                : null);

    [Fact]
    public void A_sessions_report_goes_the_session_way_names_its_task_and_opens_no_window()
    {
        var manager = Started();
        var control = WithTasks(manager);
        Assert.Equal(ControlReply.Ok, control.Execute(["task", "new", "Fix the bar", "--session", Session, "--from", Repo]).ExitCode);
        var task = tasks.Board.Tasks.Single();

        var reply = control.Execute(["report", "  task list says done, the page says in progress  ", "--session", Session, "--from", Repo]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("session-id", Json(reply).GetProperty("report").GetString());
        Assert.Contains("folded line", Json(reply).GetProperty("outcome").GetString());
        // Not the window's way: the window opens on the user's screen with a dump.
        Assert.Empty(filed);
        var (text, named) = Assert.Single(filedBySession);
        Assert.Equal(task.Id, named.Value);
        Assert.StartsWith("task list says done, the page says in progress\n\n", text);
        Assert.Equal(SessionReport.Note(task.Id), text.Split("\n\n")[1]);
        Assert.Contains(task.Id.ToString()[..8], text);
        // The title stays on the machine: it is the user's own words about their work.
        Assert.DoesNotContain("Fix the bar", text);
        Assert.Contains("the user was not asked and no debug dump was sent", text);
    }

    // `--session` may come before the text, as in a `task` command.
    [Fact]
    public void The_session_flag_may_come_first()
    {
        var reply = WithTasks(Started()).Execute(["report", "--session", Session, "it broke", "--from", Repo]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        Assert.Equal("it broke", Assert.Single(filedBySession).Text.Split("\n\n")[0]);
    }

    // A session with no task may still report; its note says so, and there is no task to write the outcome on.
    [Fact]
    public void A_session_with_no_task_still_reports_with_no_task_named()
    {
        var reply = WithTasks(Started()).Execute(["report", "it broke", "--session", Session, "--from", Repo]);

        Assert.Equal(ControlReply.Ok, reply.ExitCode);
        var (text, named) = Assert.Single(filedBySession);
        Assert.True(named.HasNoValue);
        Assert.EndsWith(SessionReport.Note(Maybe<Guid>.None), text);
        Assert.DoesNotContain("folded line", Json(reply).GetProperty("outcome").GetString());
    }

    [Fact]
    public void A_sessions_report_is_refused_without_a_way_to_send_it_and_never_falls_back_to_the_window()
    {
        var reply = WithTasks(Started(), withSessionReport: false).Execute(["report", "x", "--session", Session, "--from", Repo]);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Empty(filed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_sessions_empty_report_is_refused(string text)
    {
        var reply = WithTasks(Started()).Execute(["report", text, "--session", Session, "--from", Repo]);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Empty(filedBySession);
    }

    [Fact]
    public void A_sessions_report_over_the_limit_with_its_note_is_refused()
    {
        var reply = WithTasks(Started()).Execute(["report", new string('a', ReportLimits.TextChars), "--session", Session, "--from", Repo]);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Empty(filedBySession);
    }

    // Review of task 97354d8c: "once" is enforced, not only asked for. The same problem again is refused and not sent.
    [Fact]
    public void A_session_reporting_the_same_problem_again_is_refused()
    {
        var control = WithTasks(Started());

        Assert.Equal(ControlReply.Ok, control.Execute(["report", "the bar is blank", "--session", Session, "--from", Repo]).ExitCode);
        var again = control.Execute(["report", "The bar is blank\nstill", "--session", Session, "--from", Repo]);

        Assert.Equal(ControlReply.Failed, again.ExitCode);
        Assert.Single(filedBySession);
    }

    // The client side: the text after `report` still comes from stdin with --session after it, and only its length is traced.
    [Fact]
    public void A_sessions_report_reads_stdin_and_traces_only_the_length()
    {
        Assert.Equal(["report", "it broke", "--session", Session], ControlArguments.WithTextInput(["report", "-", "--session", Session], () => "it broke\n"));
        // Every word after `report` is traced as its length (the flag and the id too, which costs nothing).
        var trace = ControlArguments.ForTrace(["report", "it broke", "--session", Session, "--from", @"C:\f"]);
        Assert.StartsWith("report (8 characters)", trace);
        Assert.DoesNotContain("it broke", trace);
    }
}
