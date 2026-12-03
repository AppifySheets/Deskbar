using CSharpFunctionalExtensions;
using Deskbar.Core.Reporting;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests;

// A problem report a Claude session files on its own (Deskbar task 97354d8c, Reporting.SessionReport): no window, no
// dump, and the outcome written on the task as a folded Deskbar line.
public class SessionReportTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    static ProblemReport Report(string text = "task list says done\nmore detail") =>
        SessionReport.Compose("0123456789abcdef0123456789abcdef", text, "2.6.150", "10.0.26300.0", store: false, pro: true);

    readonly List<string> notes = [];
    readonly List<string> traced = [];
    readonly List<ProblemReport> archived = [];

    Task File(Func<ProblemReport, Task<Result<int>>> send, bool withNote = true, Func<ProblemReport, Result<string>>? archive = null) =>
        SessionReport.FileAsync(Report(), send,
            archive ?? (r => { archived.Add(r); return Result.Success(@"C:\reports\0123"); }),
            withNote ? line => { notes.Add(line); return Result.Success(); } : null, traced.Add);

    // No dump, no screenshots, no contact: only the text and the build go.
    [Fact]
    public void The_report_carries_no_files_and_no_contact()
    {
        var report = Report();

        Assert.Empty(report.Attachments);
        Assert.Equal("", report.Contact);
        Assert.Equal("2.6.150", report.AppVersion);
        Assert.True(report.Pro);
    }

    [Fact]
    public async Task A_filed_report_writes_its_reference_and_first_line_and_saves_nothing()
    {
        await File(_ => Task.FromResult(Result.Success(42)));

        var note = Assert.Single(notes);
        Assert.Contains("#42", note);
        Assert.Contains("\"task list says done\"", note);
        Assert.DoesNotContain("more detail", note);
        Assert.Empty(archived);
        Assert.Contains(traced, line => line.Contains("as #42"));
    }

    [Fact]
    public async Task A_failed_send_saves_the_report_and_names_the_folder()
    {
        await File(_ => Task.FromResult(Result.Failure<int>("no connection")));

        Assert.Single(archived);
        var note = Assert.Single(notes);
        Assert.Contains("could not be sent (no connection)", note);
        Assert.Contains(@"C:\reports\0123", note);
    }

    // Nothing awaits this task, so a throw from the send must end as a written failure, never escape.
    [Fact]
    public async Task A_send_that_throws_ends_as_a_failure_line()
    {
        await File(_ => throw new HttpRequestException("dns"));

        Assert.Contains("dns", Assert.Single(notes));
        Assert.Single(archived);
    }

    [Fact]
    public async Task A_save_that_fails_leaves_the_folder_out()
    {
        await File(_ => Task.FromResult(Result.Failure<int>("offline")), archive: _ => Result.Failure<string>("disk full"));

        var note = Assert.Single(notes);
        Assert.Contains("offline", note);
        Assert.DoesNotContain("saved in", note);
    }

    [Fact]
    public async Task Without_a_task_the_outcome_goes_to_the_trace_alone()
    {
        await File(_ => Task.FromResult(Result.Success(7)), withNote: false);

        Assert.Empty(notes);
        Assert.Contains(traced, line => line.Contains("as #7"));
    }

    [Fact]
    public async Task A_note_that_throws_is_traced_not_thrown()
    {
        await SessionReport.FileAsync(Report(), _ => Task.FromResult(Result.Success(1)), _ => Result.Success(""),
            (Func<string, Result>)(_ => throw new InvalidOperationException("store gone")), traced.Add);

        Assert.Contains(traced, line => line.Contains("store gone"));
    }

    // The outcome line is Deskbar's own and is settled as it is written: folded in the chat, asking nothing.
    [Fact]
    public void A_folded_note_is_deskbars_and_settled_at_once()
    {
        var tasks = new TaskService(new MemoryTaskStore(), () => Now);
        var id = tasks.AddNote("Fix the bar", Maybe<Guid>.None).Value.Id;

        Assert.True(tasks.FoldedNote(id, "A Claude session filed a problem report").IsSuccess);

        var comment = Assert.Single(tasks.Board.Tasks.Single(t => t.Id == id).Comments);
        Assert.True(comment.ByDeskbar);
        Assert.True(comment.Settled.HasValue);
    }

    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    // Review of task 97354d8c: a note the store refuses (the task deleted while the send ran) is traced, not lost.
    [Fact]
    public async Task A_note_the_store_refuses_is_traced()
    {
        await SessionReport.FileAsync(Report(), _ => Task.FromResult(Result.Success(3)), _ => Result.Success(""),
            _ => Result.Failure("No task"), traced.Add);

        Assert.Contains(traced, line => line.Contains("outcome not written on the task: No task"));
    }
}

// How often a session may report on its own (SessionReportLimit, review of Deskbar task 97354d8c).
public class SessionReportLimitTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 3, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void The_same_problem_from_one_session_goes_once()
    {
        var limit = new SessionReportLimit();

        Assert.True(limit.Admit("s1", "Task list says done\ndetail", Now).IsSuccess);
        Assert.True(limit.Admit("s1", "  task list SAYS done  \nother detail", Now.AddHours(1)).IsFailure);
        // Another session may report the same thing: it is its own finding.
        Assert.True(limit.Admit("s2", "Task list says done", Now).IsSuccess);
    }

    [Fact]
    public void A_session_sends_at_most_five_a_day_and_more_once_a_day_has_passed()
    {
        var limit = new SessionReportLimit();

        Assert.All(Enumerable.Range(1, SessionReportLimit.PerDay), i => Assert.True(limit.Admit("s1", $"problem {i}", Now).IsSuccess));
        Assert.True(limit.Admit("s1", "problem 6", Now.AddHours(23)).IsFailure);
        Assert.True(limit.Admit("s1", "problem 6", Now.AddDays(1)).IsSuccess);
    }
}
