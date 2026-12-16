using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The Inbox's Recent tab (InboxRecent, Deskbar task 21476d41): the tasks Petre added in the last week, newest first, under
// a caption per day, and the flag that keeps the tasks a session files out of it (TaskItem.FiledBySession). Since task
// 2a38121c the tab is ordered by activity: running lines on top whatever their age, then questions, then the rest by
// their latest activity (added, state change, his comment), which is also the time the line shows.
public sealed class InboxRecentTests : IDisposable
{
    // A zone two hours ahead of UTC, so "today" is decided by the local calendar and not by UTC's.
    static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("plus2", TimeSpan.FromHours(2), "plus2", "plus2");
    // 10:00 local on 10 December.
    static readonly DateTimeOffset Now = new(2026, 12, 10, 8, 0, 0, TimeSpan.Zero);

    readonly Dictionary<Guid, TaskItem> tasks = [];
    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-recent-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    // A line for a task made at `created`, in the section the other tabs put it in, with the mark and state time given
    // (a note's: the time it was made), and the comments given.
    InboxLine Line(DateTimeOffset created, InboxSection section = InboxSection.Someday, bool filed = false, bool nested = false,
        InboxMark mark = InboxMark.Note, DateTimeOffset? since = null, params TaskComment[] comments)
    {
        var task = new TaskItem(Guid.NewGuid(), "A task", Maybe<Guid>.None, TaskStatus.Backlog, "", Maybe<string>.None,
            created, created, created, [], comments) { FiledBySession = filed };
        tasks[task.Id] = task;
        return new InboxLine(task.Id, InboxTabs.TabOf(section), section, mark, since ?? created, nested, false) { Group = Maybe<Guid>.None };
    }

    // A comment written at `at`: his own with no session, a session's with one.
    static TaskComment Comment(DateTimeOffset at, string? session = null) =>
        new(Guid.NewGuid(), session is null ? Maybe<string>.None : Maybe<string>.From(session), at, "a comment");

    InboxView Recent(params InboxLine[] lines) => Recent(new InboxView(true, lines));

    InboxView Recent(InboxView view) =>
        InboxRecent.With(view, id => tasks.TryGetValue(id, out var task) ? task : Maybe<TaskItem>.None, Now, Zone);

    [Fact]
    public void Lines_come_newest_first_whatever_tab_they_are_in()
    {
        var older = Line(Now.AddHours(-3), InboxSection.Questions);
        var newest = Line(Now.AddMinutes(-1), InboxSection.Someday);
        var middle = Line(Now.AddHours(-1), InboxSection.WorkingNow);

        var view = Recent(older, newest, middle);

        Assert.Equal([newest.Id, middle.Id, older.Id], view.In(InboxTab.Recent).Select(l => l.Id));
        Assert.All(view.Recent, l => Assert.Equal(InboxTab.Recent, l.Tab));
    }

    [Fact]
    public void Captions_follow_the_local_calendar_and_stop_after_seven_days()
    {
        // 00:30 local today is 22:30 UTC yesterday: still today here.
        var justAfterMidnight = Line(new DateTimeOffset(2026, 12, 9, 22, 30, 0, TimeSpan.Zero));
        // 23:30 local yesterday.
        var lateYesterday = Line(new DateTimeOffset(2026, 12, 9, 21, 30, 0, TimeSpan.Zero));
        // Six local days ago (4 December, noon local): the last day in.
        var sixDaysAgo = Line(new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero));
        // Seven local days ago (3 December, 23:00 local): out.
        var sevenDaysAgo = Line(new DateTimeOffset(2026, 12, 3, 21, 0, 0, TimeSpan.Zero));

        var view = Recent(sevenDaysAgo, sixDaysAgo, lateYesterday, justAfterMidnight);

        Assert.Equal([justAfterMidnight.Id, lateYesterday.Id, sixDaysAgo.Id], view.Recent.Select(l => l.Id));
        Assert.Equal([InboxSection.AddedToday, InboxSection.AddedYesterday, InboxSection.AddedEarlier], view.Recent.Select(l => l.Section));
    }

    // Petre (task 2a38121c): "if it asked me a question 10 minutes ago and there's something else that's currently
    // running, currently running goes to the top, doesn't matter if it was added a month ago".
    [Fact]
    public void Running_lines_lead_whatever_their_age_then_questions_then_the_rest()
    {
        var fresh = Line(Now.AddMinutes(-1));
        var question = Line(Now.AddDays(-3), InboxSection.Questions, mark: InboxMark.Asks, since: Now.AddMinutes(-10));
        var running = Line(Now.AddDays(-30), InboxSection.WorkingNow, mark: InboxMark.Working, since: Now.AddHours(-2));
        var filedRunning = Line(Now.AddDays(-40), InboxSection.WorkingNow, filed: true, mark: InboxMark.Working, since: Now.AddMinutes(-5));

        var view = Recent(fresh, question, running, filedRunning);

        Assert.Equal([filedRunning.Id, running.Id, question.Id, fresh.Id], view.Recent.Select(l => l.Id));
        Assert.Equal([InboxSection.WorkingNow, InboxSection.WorkingNow, InboxSection.Questions, InboxSection.AddedToday],
            view.Recent.Select(l => l.Section));
    }

    // Task 03b603f9 ("put working and pending at the top ... and in recents too"): a start in flight leads the tab, then the
    // running lines, then a start the cap holds, then questions, however old the task and whoever filed it.
    [Fact]
    public void Starting_running_and_slot_waiting_lines_lead_the_tab()
    {
        var question = Line(Now.AddDays(-1), InboxSection.Questions, mark: InboxMark.Asks, since: Now.AddMinutes(-1));
        var queued = Line(Now.AddDays(-20), InboxSection.WaitingForSlot, filed: true, mark: InboxMark.WaitsForSlot, since: Now.AddMinutes(-30));
        var running = Line(Now.AddDays(-30), InboxSection.WorkingNow, mark: InboxMark.Working, since: Now.AddHours(-2));
        var added = Line(Now.AddSeconds(-5), InboxSection.Starting, mark: InboxMark.NotStarted);
        // A month-old subtask drawn under a starting parent wears its section, yet is not starting itself: not in the tab.
        var underIt = Line(Now.AddDays(-30), InboxSection.Starting, filed: true, nested: true, mark: InboxMark.NotStarted);

        var view = InboxRecent.With(new InboxView(true, [question, queued, running, added, underIt]),
            id => tasks.TryGetValue(id, out var task) ? task : Maybe<TaskItem>.None, Now, Zone, starting: t => t.Id == added.Id);

        Assert.Equal([added.Id, running.Id, queued.Id, question.Id], view.Recent.Select(l => l.Id));
        Assert.Equal([InboxSection.Starting, InboxSection.WorkingNow, InboxSection.WaitingForSlot, InboxSection.Questions],
            view.Recent.Select(l => l.Section));
    }

    // "tasks that have a question should go to the top and change their time mark to now": a task added a month ago that
    // asked this morning is in Recent, dated by its question; one that asked eight days ago is not.
    [Fact]
    public void A_question_dates_the_line_by_when_it_was_asked()
    {
        var asked = Line(Now.AddDays(-30), InboxSection.Questions, mark: InboxMark.Asks, since: Now.AddMinutes(-3));
        var stale = Line(Now.AddDays(-30), InboxSection.Questions, mark: InboxMark.Asks, since: Now.AddDays(-8));

        var line = Recent(asked, stale).Recent.Single();

        Assert.Equal(asked.Id, line.Id);
        Assert.Equal(Now.AddMinutes(-3), line.Since);
    }

    // "or what i added a comment to": his comment is activity, and becomes the line's time; a session's comment is not his.
    [Fact]
    public void His_comment_brings_a_task_back_and_is_its_time()
    {
        var older = Line(Now.AddHours(-1));
        var commented = Line(Now.AddDays(-20), comments: [Comment(Now.AddMinutes(-2))]);
        var sessionCommented = Line(Now.AddDays(-20), comments: [Comment(Now.AddMinutes(-1), session: "s1")]);

        var view = Recent(older, commented, sessionCommented);

        Assert.Equal([commented.Id, older.Id], view.Recent.Select(l => l.Id));
        Assert.Equal(Now.AddMinutes(-2), view.Recent[0].Since);
        Assert.Equal(InboxSection.AddedToday, view.Recent[0].Section);
    }

    // A state change is activity too: a task added days ago that finished a minute ago sits above one added an hour ago.
    [Fact]
    public void The_lines_state_time_counts_as_activity()
    {
        var addedAnHourAgo = Line(Now.AddHours(-1));
        var finishedJustNow = Line(Now.AddDays(-4), InboxSection.Finished, mark: InboxMark.Finished, since: Now.AddMinutes(-1));

        Assert.Equal([finishedJustNow.Id, addedAnHourAgo.Id], Recent(addedAnHourAgo, finishedJustNow).Recent.Select(l => l.Id));
    }

    [Fact]
    public void A_task_stamped_ahead_of_the_clock_counts_as_today()
    {
        var ahead = Line(Now.AddDays(2));

        Assert.Equal(InboxSection.AddedToday, Recent(ahead).Recent.Single().Section);
    }

    [Fact]
    public void Tasks_a_session_filed_are_left_out()
    {
        var mine = Line(Now.AddMinutes(-5));
        var filed = Line(Now.AddMinutes(-1), filed: true);

        Assert.Equal([mine.Id], Recent(mine, filed).Recent.Select(l => l.Id));
    }

    [Fact]
    public void A_copy_has_no_nesting_no_workspace_run_and_no_pinned_section()
    {
        var pinned = Line(Now.AddMinutes(-2), InboxSection.Pinned, nested: true);

        var copy = Recent(pinned).Recent.Single();

        Assert.False(copy.Nested);
        Assert.Null(copy.Group);
        Assert.Equal(InboxSection.AddedToday, copy.Section);
    }

    [Fact]
    public void Counts_and_the_other_tabs_ignore_the_copies()
    {
        var note = Line(Now.AddMinutes(-2), InboxSection.Someday);
        var question = Line(Now.AddMinutes(-1), InboxSection.Questions);
        var old = Line(Now.AddDays(-20), InboxSection.Someday);

        var view = Recent(note, question, old);

        Assert.Equal(2, view.Count(InboxTab.Recent));
        Assert.Equal(3, view.Count(InboxTab.All));
        Assert.Equal(2, view.Count(InboxTab.Notes));
        Assert.Equal(3, view.In(InboxTab.All).Count);
        Assert.Equal(InboxTab.Notes, view.TabOf(note.Id).Value);
    }

    [Fact]
    public void Showing_a_task_keeps_Recent_on_show_only_while_it_holds_the_line()
    {
        var fresh = Line(Now.AddMinutes(-1), InboxSection.Someday);
        var old = Line(Now.AddDays(-20), InboxSection.Questions);

        var view = Recent(fresh, old);

        Assert.Equal(InboxTab.Recent, view.TabToShow(fresh.Id, InboxTab.Recent).Value);
        Assert.Equal(InboxTab.NeedsYou, view.TabToShow(old.Id, InboxTab.Recent).Value);
    }

    [Fact]
    public void No_recent_lines_while_the_tabs_do_not_apply()
    {
        var fresh = Line(Now.AddMinutes(-1));

        Assert.Empty(Recent(new InboxView(false, [fresh])).Recent);
    }

    [Fact]
    public void A_session_filing_a_task_marks_it_and_a_note_added_by_hand_is_not_marked()
    {
        var at = Now;
        var own = Guid.NewGuid();
        var board = TaskBoard.Empty.Create("Own task", Maybe<Guid>.None, new TaskSession("s1", @"C:\repo", at, Maybe<DateTimeOffset>.None), at, own).Value.Item1;
        var later = Guid.NewGuid();
        var subtask = Guid.NewGuid();
        var note = Guid.NewGuid();
        board = board.AddNoteFrom("s1", "Follow-up", Maybe<Guid>.None, at, later).Value.Board;
        board = board.AddSubtask("s1", "Piece", at, subtask).Value.Board;
        board = board.AddNote("Mine", Maybe<Guid>.None, at, note).Value.Item1;

        TaskItem Get(Guid id) => board.Tasks.Single(t => t.Id == id);
        Assert.True(Get(later).FiledBySession);
        Assert.True(Get(subtask).FiledBySession);
        Assert.False(Get(note).FiledBySession);
        Assert.False(Get(own).FiledBySession);
    }

    [Fact]
    public void The_flag_survives_a_save_and_a_load()
    {
        var filed = new TaskItem(Guid.NewGuid(), "Filed", Maybe<Guid>.None, TaskStatus.Backlog, "", Maybe<string>.None,
            Now, Now, Now, [], []) { FiledBySession = true };
        var mine = filed with { Id = Guid.NewGuid(), Title = "Mine", FiledBySession = false };
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(new TaskBoard([filed, mine])).IsSuccess);
        var loaded = new JsonTaskStore(dir).Load().Value.Tasks;

        Assert.True(loaded.Single(t => t.Id == filed.Id).FiledBySession);
        Assert.False(loaded.Single(t => t.Id == mine.Id).FiledBySession);
        Assert.DoesNotContain("\"filedBySession\": false", File.ReadAllText(Path.Combine(dir, "tasks.json")));
    }

    // The bar footer's "last filed" button (Deskbar task 4755ed42) opens InboxRecent.LastFiled: the newest task he added,
    // still open (Done counts, Closed does not), never one a session filed or a helper a session started.
    [Fact]
    public void Last_filed_is_his_newest_open_task_skipping_closed_session_filed_and_helper_tasks()
    {
        TaskItem Made(DateTimeOffset created, TaskStatus status = TaskStatus.Backlog, bool filed = false, string? startedBy = null) =>
            new(Guid.NewGuid(), "A task", Maybe<Guid>.None, status, "", Maybe<string>.None, created, created, created, [], [])
            {
                FiledBySession = filed,
                StartedBy = startedBy is null ? Maybe<string>.None : Maybe<string>.From(startedBy),
            };
        var older = Made(Now.AddHours(-3));
        var mineDone = Made(Now.AddHours(-1), TaskStatus.Done);
        var mineClosed = Made(Now.AddMinutes(-10), TaskStatus.Closed);
        var sessionFiled = Made(Now.AddMinutes(-5), filed: true);
        var helper = Made(Now.AddMinutes(-2), startedBy: "a-session");

        Assert.Equal(mineDone.Id, InboxRecent.LastFiled([older, sessionFiled, mineDone, mineClosed, helper]).Value.Id);
        Assert.True(InboxRecent.LastFiled([sessionFiled, helper, mineClosed]).HasNoValue);
        Assert.True(InboxRecent.LastFiled([]).HasNoValue);
    }
}
