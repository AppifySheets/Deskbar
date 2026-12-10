using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The Inbox's Recent tab (InboxRecent, Deskbar task 21476d41): the tasks Petre added in the last week, newest first, under
// a caption per day, and the flag that keeps the tasks a session files out of it (TaskItem.FiledBySession).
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

    // A line for a task made at `created`, in the section the other tabs put it in.
    InboxLine Line(DateTimeOffset created, InboxSection section = InboxSection.Someday, bool filed = false, bool nested = false)
    {
        var task = new TaskItem(Guid.NewGuid(), "A task", Maybe<Guid>.None, TaskStatus.Backlog, "", Maybe<string>.None,
            created, created, created, [], []) { FiledBySession = filed };
        tasks[task.Id] = task;
        return new InboxLine(task.Id, InboxTabs.TabOf(section), section, InboxMark.Note, created, nested, false) { Group = Maybe<Guid>.None };
    }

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
}
