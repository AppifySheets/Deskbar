using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The Inbox's Recent tab (InboxRecent, Deskbar task 21476d41): the tasks Petre added in the last week, newest first, under
// a caption per day, and the flag that keeps the tasks a session files out of it (TaskItem.FiledBySession). Since task
// acca670c the tab is one list by Petre's last touch (InboxRecent.TouchedAt): when he added the task, his last comment,
// when he last opened its page (TaskItem.Opened). What a session does (it runs, asks, finishes) moves nothing.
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
        InboxMark mark = InboxMark.Note, DateTimeOffset? since = null, DateTimeOffset? opened = null, params TaskComment[] comments)
    {
        var task = new TaskItem(Guid.NewGuid(), "A task", Maybe<Guid>.None, TaskStatus.Backlog, "", Maybe<string>.None,
            created, created, created, [], comments)
        {
            FiledBySession = filed,
            Opened = opened is { } at ? at : Maybe<DateTimeOffset>.None,
        };
        tasks[task.Id] = task;
        return new InboxLine(task.Id, InboxTabs.TabOf(section), section, mark, since ?? created, nested, false) { Group = Maybe<Guid>.None };
    }

    // A comment written at `at`: his own with no session, a session's with one.
    static TaskComment Comment(DateTimeOffset at, string? session = null) =>
        new(Guid.NewGuid(), session is null ? Maybe<string>.None : Maybe<string>.From(session), at, "a comment");

    InboxView Recent(params InboxLine[] lines) => Recent(new InboxView(true, lines));

    InboxView Recent(InboxView view) =>
        InboxRecent.With(view, id => tasks.TryGetValue(id, out var task) ? task : Maybe<TaskItem>.None,
            id => new TaskBoard(tasks.Values.ToArray()).DuplicatesByOriginal()[id], Now, Zone);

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

    // Petre (task acca670c) picked "One list by my last touch": a running line and a question lead nothing. A month-old
    // task whose session runs or asks, untouched since, is not in the tab at all; one he opened a while ago sits where
    // that open puts it, below what he touched since.
    [Fact]
    public void Running_and_asking_lines_take_their_place_by_his_touch_only()
    {
        var fresh = Line(Now.AddMinutes(-1));
        var runningOpened = Line(Now.AddDays(-30), InboxSection.WorkingNow, mark: InboxMark.Working, since: Now.AddSeconds(-5),
            opened: Now.AddHours(-2));
        var askedUntouched = Line(Now.AddDays(-30), InboxSection.Questions, mark: InboxMark.Asks, since: Now.AddMinutes(-1));
        var runningUntouched = Line(Now.AddDays(-30), InboxSection.WorkingNow, mark: InboxMark.Working, since: Now.AddSeconds(-1));

        var view = Recent(runningOpened, askedUntouched, runningUntouched, fresh);

        Assert.Equal([fresh.Id, runningOpened.Id], view.Recent.Select(l => l.Id));
        Assert.Equal(Now.AddHours(-2), view.Recent[1].Since);
        Assert.Equal(InboxSection.AddedToday, view.Recent[1].Section);
    }

    // "the last one i interacted at the top": opening a task's page is a touch, and the latest one leads.
    [Fact]
    public void Opening_a_task_puts_it_on_top_and_dates_its_line()
    {
        var addedJustNow = Line(Now.AddMinutes(-10));
        var openedJustNow = Line(Now.AddDays(-20), opened: Now.AddMinutes(-1));
        var openedYesterday = Line(Now.AddDays(-20), opened: Now.AddDays(-1));
        var openedLongAgo = Line(Now.AddDays(-20), opened: Now.AddDays(-9));

        var view = Recent(openedLongAgo, addedJustNow, openedYesterday, openedJustNow);

        Assert.Equal([openedJustNow.Id, addedJustNow.Id, openedYesterday.Id], view.Recent.Select(l => l.Id));
        Assert.Equal(Now.AddMinutes(-1), view.Recent[0].Since);
        Assert.Equal([InboxSection.AddedToday, InboxSection.AddedToday, InboxSection.AddedYesterday], view.Recent.Select(l => l.Section));
    }

    // His comment (an answer included) is a touch and becomes the line's time; a session's comment is not his.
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

    // Deskbar task 5fcddb3a, "sort it out tasks don't show in recent": he added "c drive is full, free it up" with "Sort it
    // out", and half a minute later the sort-out session closed it as a duplicate of a task from two days before. The
    // closed one has no line, so the task it was folded into takes its place, dated by his touch of the duplicate.
    [Fact]
    public void A_duplicate_he_just_added_puts_the_task_it_was_folded_into_on_top()
    {
        var original = Line(Now.AddDays(-20), InboxSection.Questions);
        var other = Line(Now.AddHours(-1));
        var duplicate = Line(Now.AddMinutes(-3));
        tasks[duplicate.Id] = tasks[duplicate.Id] with { Status = TaskStatus.Closed, DuplicateOf = original.Id };

        // The duplicate is closed, so the Inbox hands Recent no line for it.
        var view = Recent(other, original);

        Assert.Equal([original.Id, other.Id], view.Recent.Select(l => l.Id));
        Assert.Equal(Now.AddMinutes(-3), view.Recent[0].Since);
        Assert.Equal(InboxSection.AddedToday, view.Recent[0].Section);
    }

    // Folded into a task that was later folded into another: the first duplicate still names the one in the middle, and his
    // touch of it counts for the task the work goes on in.
    [Fact]
    public void A_chain_of_duplicates_counts_for_the_task_at_its_end()
    {
        var original = Line(Now.AddDays(-20), InboxSection.Questions);
        var middle = Line(Now.AddDays(-15));
        var first = Line(Now.AddMinutes(-3));
        tasks[middle.Id] = tasks[middle.Id] with { Status = TaskStatus.Closed, DuplicateOf = original.Id };
        tasks[first.Id] = tasks[first.Id] with { Status = TaskStatus.Closed, DuplicateOf = middle.Id };

        Assert.Equal(Now.AddMinutes(-3), Assert.Single(Recent(original).Recent).Since);
    }

    // A duplicate a session filed from its own work is no touch of his, so folding it in moves nothing.
    [Fact]
    public void A_duplicate_a_session_filed_does_not_bring_the_original_back()
    {
        var original = Line(Now.AddDays(-20), InboxSection.Questions);
        var duplicate = Line(Now.AddMinutes(-3), filed: true);
        tasks[duplicate.Id] = tasks[duplicate.Id] with { Status = TaskStatus.Closed, DuplicateOf = original.Id };

        Assert.Empty(Recent(original).Recent);
    }

    // A state change is not his touch: a task added days ago that finished a minute ago stays where his own touch puts it.
    [Fact]
    public void The_lines_state_time_does_not_move_it()
    {
        var addedAnHourAgo = Line(Now.AddHours(-1));
        var finishedJustNow = Line(Now.AddDays(-4), InboxSection.Finished, mark: InboxMark.Finished, since: Now.AddMinutes(-1));

        var view = Recent(addedAnHourAgo, finishedJustNow);

        Assert.Equal([addedAnHourAgo.Id, finishedJustNow.Id], view.Recent.Select(l => l.Id));
        Assert.Equal(Now.AddDays(-4), view.Recent[1].Since);
    }

    [Fact]
    public void A_task_stamped_ahead_of_the_clock_counts_as_today()
    {
        var ahead = Line(Now.AddDays(2));

        Assert.Equal(InboxSection.AddedToday, Recent(ahead).Recent.Single().Section);
    }

    // Filing is the session's touch, not his: a task a session filed is out until he opens it or writes to it.
    [Fact]
    public void Tasks_a_session_filed_are_left_out_until_he_touches_them()
    {
        var mine = Line(Now.AddMinutes(-5));
        var filed = Line(Now.AddMinutes(-1), filed: true);
        var filedOpened = Line(Now.AddDays(-3), filed: true, opened: Now.AddMinutes(-3));

        Assert.Equal([filedOpened.Id, mine.Id], Recent(mine, filed, filedOpened).Recent.Select(l => l.Id));
    }

    // A task waiting on others (71acc6ac) is out of view until they answer, even right after he opened it.
    [Fact]
    public void A_task_waiting_on_others_stays_out_even_when_opened()
    {
        var mine = Line(Now.AddMinutes(-5));
        var waits = Line(Now.AddDays(-2), InboxSection.WaitingOnOthers, opened: Now.AddMinutes(-1));

        Assert.Equal([mine.Id], Recent(mine, waits).Recent.Select(l => l.Id));
    }

    // TaskBoard.Opened stamps the time and nothing else: UpdatedAt stays, so a standing stall ask is not cancelled.
    [Fact]
    public void Opening_stamps_the_time_and_leaves_updated_alone()
    {
        var id = Guid.NewGuid();
        var board = TaskBoard.Empty.AddNote("Mine", Maybe<Guid>.None, Now.AddDays(-2), id).Value.Item1;

        var opened = board.Opened(id, Now).Value.Tasks.Single();

        Assert.Equal(Now, opened.Opened.Value);
        Assert.Equal(Now.AddDays(-2), opened.UpdatedAt);
        Assert.True(board.Opened(Guid.NewGuid(), Now).IsFailure);
    }

    [Fact]
    public void The_open_time_survives_a_save_and_a_load()
    {
        var opened = new TaskItem(Guid.NewGuid(), "Opened", Maybe<Guid>.None, TaskStatus.Backlog, "", Maybe<string>.None,
            Now, Now, Now, [], []) { Opened = Now.AddMinutes(-7) };
        var never = opened with { Id = Guid.NewGuid(), Opened = Maybe<DateTimeOffset>.None };
        var store = new JsonTaskStore(dir);

        Assert.True(store.Save(new TaskBoard([opened, never])).IsSuccess);
        var loaded = new JsonTaskStore(dir).Load().Value.Tasks;

        Assert.Equal(Now.AddMinutes(-7), loaded.Single(t => t.Id == opened.Id).Opened.Value);
        Assert.True(loaded.Single(t => t.Id == never.Id).Opened.HasNoValue);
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
