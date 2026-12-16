using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The tasks panel's search box and its "Claude working" switch, pure (TaskSearch.cs). The panel only draws what these
// decide; the spec is docs/superpowers/specs/2026-11-23-tasks-panel-design.md.
public class TaskSearchTests
{
    static readonly DateTimeOffset clock = new(2026, 11, 23, 10, 0, 0, TimeSpan.Zero);

    static TaskSession Session(string id) => new(id, @"C:\repos\TaskSpaces", clock, Maybe<DateTimeOffset>.None);

    // A Claude task, asked a question and given a status line, so all three searched fields are filled.
    static (TaskBoard Board, TaskItem Task) StoreTask()
    {
        var made = TaskBoard.Empty.Create("Store submission for 2.6", Maybe<Guid>.None, Session("s1"), clock, Guid.NewGuid()).Value;
        var asked = made.Board.Ask(made.Task.Id, "Which price tier?", clock).Value;
        var task = asked.Tasks.Single() with { StatusLine = "waiting on certification" };
        return (new TaskBoard([task]), task);
    }

    [Fact]
    public void Every_word_must_match_somewhere_in_title_status_line_or_question()
    {
        var (_, task) = StoreTask();

        Assert.True(new TaskSearch("store tier", InText: true).Admits(task));
        Assert.True(new TaskSearch("STORE   Certification", InText: true).Admits(task));
        Assert.False(new TaskSearch("store video", InText: true).Admits(task));
    }

    // Task b1db5946 ("search in titles only by default"): without the "Text" tick the words are looked for in the title
    // alone, so the status line and the question no longer match; an id is still a lookup either way.
    [Fact]
    public void Without_the_text_tick_only_the_title_is_searched()
    {
        var (_, task) = StoreTask();

        Assert.True(new TaskSearch("STORE submission").Admits(task));
        Assert.False(new TaskSearch("store tier").Admits(task));
        Assert.False(new TaskSearch("certification").Admits(task));
        Assert.True(new TaskSearch(task.Id.ToString("N")[..8]).Admits(task));
    }

    [Fact]
    public void A_blank_search_admits_everything_and_narrows_nothing()
    {
        var (board, task) = StoreTask();
        var blank = new TaskSearch("   ");

        Assert.True(blank.IsBlank);
        Assert.True(blank.Admits(task));
        Assert.Same(board, blank.Narrow(board));
        Assert.Same(board, TaskSearch.None.Narrow(board));
    }

    [Fact]
    public void A_task_with_no_question_is_matched_on_title_and_status_line()
    {
        var note = TaskBoard.Empty.AddNote("Dishwasher tablets", Maybe<Guid>.None, clock, Guid.NewGuid()).Value.Task with { StatusLine = "buy on friday" };

        Assert.True(new TaskSearch("dishwasher friday", InText: true).Admits(note));
        Assert.False(new TaskSearch("dishwasher tier", InText: true).Admits(note));
    }

    [Fact]
    public void Narrow_keeps_only_the_tasks_the_search_admits()
    {
        var (board, _) = StoreTask();
        var plusNote = board.AddNote("Dishwasher tablets", Maybe<Guid>.None, clock, Guid.NewGuid()).Value.Board;

        Assert.Equal(["Dishwasher tablets"], new TaskSearch("dishwasher").Narrow(plusNote).Tasks.Select(t => t.Title));
    }

    // --- search by id (task 6e4dc116) -------------------------------------------------------------------------------

    static readonly Guid storeId = Guid.Parse("173ef268-1111-4222-8333-444455556666");
    static readonly Guid noteId = Guid.Parse("9e85caee-aaaa-4bbb-8ccc-ddddeeeeffff");

    // A closed note, a snoozed note and an open note: one of every section the open view leaves out, and one in it.
    static TaskBoard ThreeSections()
    {
        var store = TaskBoard.Empty.AddNote("Store submission", Maybe<Guid>.None, clock, storeId).Value.Board;
        var closed = store.Close(storeId, clock).Value;
        var snoozed = closed.AddNote("Dishwasher tablets", Maybe<Guid>.None, clock, noteId).Value.Board.Snooze(noteId, clock.AddDays(1), clock).Value;
        return snoozed.AddNote("Decade review", Maybe<Guid>.None, clock, Guid.NewGuid()).Value.Board;
    }

    [Theory]
    [InlineData("173ef268", "173ef268")]
    [InlineData("  173EF268 ", "173ef268")]
    [InlineData("173ef268-1111", "173ef2681111")]
    [InlineData("{173EF268-1111-4222-8333-444455556666}", "173ef268111142228333444455556666")]
    [InlineData("173e", "173e")]
    public void Hex_text_reads_as_the_start_of_an_id(string text, string prefix) =>
        Assert.Equal(prefix, new TaskSearch(text).IdPrefix.Value);

    [Theory]
    [InlineData("")]
    [InlineData("add")]
    [InlineData("store tier")]
    [InlineData("173ef268 store")]
    [InlineData("173g")]
    [InlineData("173ef268111142228333444455556666a")]
    public void Anything_else_is_no_id(string text) => Assert.True(new TaskSearch(text).IdPrefix.HasNoValue);

    [Fact]
    public void An_id_prefix_finds_its_task_whatever_its_section()
    {
        var board = ThreeSections();

        Assert.Equal([storeId], new TaskSearch("173ef268").Found(board).Value.Tasks.Select(t => t.Id));
        Assert.Equal([noteId], new TaskSearch("9E85CAEE-AAAA").Found(board).Value.Tasks.Select(t => t.Id));
        Assert.True(new TaskSearch("173ef268").Admits(board.Tasks.Single(t => t.Id == storeId)));
    }

    // Hex text no id starts with is an ordinary word search: "decade" is all hex digits and still finds the title.
    [Fact]
    public void Hex_text_no_id_starts_with_searches_the_words()
    {
        var board = ThreeSections();
        var decade = new TaskSearch("decade");

        Assert.True(decade.Found(board).HasNoValue);
        Assert.Equal(["Decade review"], decade.Narrow(board).Tasks.Select(t => t.Title));
    }

    // --- task 0870c5d3: "85" found one task --------------------------------------------------------------------------

    // Petre searched "85": it read as pull request 85, one closed task linked a #85, and the lookup showed only that task,
    // dropping every task with "85" in its title. A lookup now keeps the word matches the panel's filters show; only the
    // pull request's own task goes past them (here the filters hide closed tasks, as the Open status does).
    [Fact]
    public void A_number_that_names_a_pull_request_still_finds_the_tasks_that_say_it()
    {
        var linkedId = Guid.NewGuid();
        var titledId = Guid.NewGuid();
        var closedTitledId = Guid.NewGuid();
        var board = TaskBoard.Empty
            .AddNote("Image endpoint", Maybe<Guid>.None, clock, linkedId).Value.Board
            .Comment(linkedId, "s1", "Opened [stacks #85](https://github.com/Owner/stacks/pull/85).", clock, Guid.NewGuid()).Value
            .Close(linkedId, clock).Value
            .AddNote("Past 85% running sessions keep burning", Maybe<Guid>.None, clock, titledId).Value.Board
            .AddNote("Audit how the 85% hold worked", Maybe<Guid>.None, clock, closedTitledId).Value.Board
            .Close(closedTitledId, clock).Value
            .AddNote("Dishwasher tablets", Maybe<Guid>.None, clock, Guid.NewGuid()).Value.Board;

        var open = new TaskSearch("85").Found(board, t => t.Id != linkedId && t.Id != closedTitledId);

        Assert.Equal(new[] { linkedId, titledId }.Order(), open.Value.Tasks.Select(t => t.Id).Order());
        Assert.Equal([linkedId], new TaskSearch("85").Found(board).Value.Tasks.Select(t => t.Id));
    }

    // A pull request number no task has is no lookup at all: the ordinary word search, under the panel's filters.
    [Fact]
    public void A_number_no_task_links_is_an_ordinary_word_search()
    {
        var board = TaskBoard.Empty.AddNote("Past 85% running sessions", Maybe<Guid>.None, clock, Guid.NewGuid()).Value.Board;

        Assert.True(new TaskSearch("85").Found(board).HasNoValue);
        Assert.Single(new TaskSearch("85").Narrow(board).Tasks);
    }

    // "or even in the text?": the description and the comments are searched too, each word in any of the texts.
    [Fact]
    public void The_words_are_found_in_the_description_and_the_comments()
    {
        var (board, task) = StoreTask();
        var described = new TaskBoard([task with { Description = "Upload the 85 MB package" }]);
        var commented = board.Comment(task.Id, "s1", "The hold kept usage at 85%.", clock, Guid.NewGuid()).Value;

        Assert.True(new TaskSearch("package", InText: true).Admits(described.Tasks.Single()));
        Assert.True(new TaskSearch("hold usage", InText: true).Admits(commented.Tasks.Single()));
        Assert.True(new TaskSearch("store hold", InText: true).Admits(commented.Tasks.Single()));
        Assert.False(new TaskSearch("package", InText: true).Admits(task));
        Assert.False(new TaskSearch("package").Admits(described.Tasks.Single()));
    }

    // An image line's path carries the task id and a timestamp, so it is not searched: "0604" is in this path only.
    [Fact]
    public void An_image_line_is_not_searched()
    {
        var (_, task) = StoreTask();
        var pictured = task with { Description = "Why dark?\n\n![image](task-images/" + task.Id + "/20261130-060432-170.png)" };

        Assert.False(new TaskSearch("060432", InText: true).Admits(pictured));
        Assert.True(new TaskSearch("dark", InText: true).Admits(pictured));
    }

    // A voice note's recording line (TaskAudio) is not searched either: its label and path are Deskbar's, not words anyone
    // said or typed. The note's words, in the text, still are.
    [Fact]
    public void A_recording_line_is_not_searched()
    {
        var (_, task) = StoreTask();
        var line = "[Recording 0:14](task-audio/" + task.Id + "/20261212-050607-089.wav)";
        var heard = task with { Description = "Fix the login page\n\n" + line };

        Assert.False(new TaskSearch("050607", InText: true).Admits(heard));
        Assert.False(new TaskSearch("Recording", InText: true).Admits(heard));
        Assert.True(new TaskSearch("login", InText: true).Admits(heard));
    }

    // Everywhere groups every task in its own section, the closed and snoozed ones included, with no filter.
    [Fact]
    public void Everywhere_shows_every_section()
    {
        var groups = TaskViews.Everywhere(ThreeSections());

        Assert.Equal([TaskGroupKind.IV, TaskGroupKind.Snoozed, TaskGroupKind.Closed], groups.Select(g => g.Kind));
        Assert.Equal([noteId], groups.Single(g => g.Kind == TaskGroupKind.Snoozed).Tasks.Select(t => t.Id));
        Assert.Equal([storeId], groups.Single(g => g.Kind == TaskGroupKind.Closed).Tasks.Select(t => t.Id));
    }

    [Fact]
    public void Claude_working_keeps_only_tasks_with_a_live_session()
    {
        var ended = TaskBoard.Empty.Create("Ended session", Maybe<Guid>.None, Session("s-ended"), clock, Guid.NewGuid()).Value.Board.SessionEnded("s-ended", clock);
        var live = ended.Create("Live session", Maybe<Guid>.None, Session("s-live"), clock, Guid.NewGuid()).Value.Board;
        var board = live.AddNote("A note", Maybe<Guid>.None, clock, Guid.NewGuid()).Value.Board;

        Assert.Equal(["Live session"], ClaudeWorking.Narrow(board, on: true).Tasks.Select(t => t.Title));
        Assert.Same(board, ClaudeWorking.Narrow(board, on: false));
    }

    // The three-way switch (task 10b49554): Any is every task with a live session, Working those the busy test says yes
    // to, Idle the others; a task with no live session is in neither part, and Off returns the same board.
    [Fact]
    public void The_Claude_switch_splits_live_tasks_into_working_and_idle()
    {
        var ended = TaskBoard.Empty.Create("Ended session", Maybe<Guid>.None, Session("s-ended"), clock, Guid.NewGuid()).Value.Board.SessionEnded("s-ended", clock);
        var working = ended.Create("Working session", Maybe<Guid>.None, Session("s-working"), clock, Guid.NewGuid()).Value.Board;
        var idle = working.Create("Idle session", Maybe<Guid>.None, Session("s-idle"), clock, Guid.NewGuid()).Value.Board;
        var board = idle.AddNote("A note", Maybe<Guid>.None, clock, Guid.NewGuid()).Value.Board;
        bool Busy(TaskItem t) => t.Title == "Working session";
        IReadOnlyList<string> Titles(ClaudeSessionFilter part) =>
            ClaudeWorking.Narrow(board, part, Busy).Tasks.Select(t => t.Title).Order().ToList();

        Assert.Equal(["Idle session", "Working session"], Titles(ClaudeSessionFilter.Any));
        Assert.Equal(["Working session"], Titles(ClaudeSessionFilter.Working));
        Assert.Equal(["Idle session"], Titles(ClaudeSessionFilter.Idle));
        Assert.Same(board, ClaudeWorking.Narrow(board, ClaudeSessionFilter.Off, Busy));
    }

    // A panel state written while the switch was the "Claude working" chip opens on the switch's Claude part; one written
    // since reads its own part, and a save clears the chip's flag so it cannot turn the switch back on.
    [Fact]
    public void An_old_Claude_working_chip_opens_as_the_Claude_part()
    {
        var old = new Deskbar.Core.Persistence.TasksPanelState(true, 460) { ClaudeWorking = true };
        Assert.Equal(ClaudeSessionFilter.Any, old.ClaudeSwitch);
        Assert.Equal(ClaudeSessionFilter.Idle, (old with { ClaudeFilter = ClaudeSessionFilter.Idle, ClaudeWorking = false }).ClaudeSwitch);
        Assert.Equal(ClaudeSessionFilter.Off, (old with { ClaudeWorking = false }).ClaudeSwitch);
    }

    // The "Waiting for merge" chip (Deskbar task 4d890f8c): on keeps the tasks the App's test says wait for a merge, and the
    // selected one whatever it says; off returns the same board.
    [Fact]
    public void The_waiting_for_merge_chip_keeps_the_tasks_the_test_admits_and_the_selected_one()
    {
        var first = TaskBoard.Empty.Create("Waits", Maybe<Guid>.None, Session("s-waits"), clock, Guid.NewGuid()).Value.Board;
        var second = first.Create("Does not wait", Maybe<Guid>.None, Session("s-other"), clock, Guid.NewGuid()).Value.Board;
        var board = second.Create("Selected, does not wait", Maybe<Guid>.None, Session("s-selected"), clock, Guid.NewGuid()).Value.Board;
        var selected = board.Tasks.Single(t => t.Title == "Selected, does not wait").Id;
        bool Waits(TaskItem t) => t.Title == "Waits";
        IReadOnlyList<string> Titles(Maybe<Guid> keep = default) =>
            WaitingForMergeOnly.Narrow(board, on: true, Waits, keep).Tasks.Select(t => t.Title).ToList();

        Assert.Equal(["Waits"], Titles());
        Assert.Equal(["Waits", "Selected, does not wait"], Titles(selected));
        Assert.Same(board, WaitingForMergeOnly.Narrow(board, on: false, Waits));
    }

    [Fact]
    public void The_waiting_for_merge_chip_admits_every_task_while_off_and_only_the_waiting_ones_on()
    {
        var (_, task) = StoreTask();

        Assert.True(WaitingForMergeOnly.Admits(false, task, _ => false));
        Assert.True(WaitingForMergeOnly.Admits(true, task, _ => true));
        Assert.False(WaitingForMergeOnly.Admits(true, task, _ => false));
    }

    // The server filter (Deskbar task 5602b339): a server's id keeps the tasks with a live session on it, and the selected
    // one whatever it says; an ended hosted session or a local one does not count; none returns the same board.
    [Fact]
    public void The_server_filter_keeps_the_tasks_running_on_that_server_and_the_selected_one()
    {
        var server = Guid.NewGuid();
        var other = Guid.NewGuid();
        var first = TaskBoard.Empty.Create("On the server", Maybe<Guid>.None, Session("s-hosted") with { Host = server }, clock, Guid.NewGuid()).Value.Board;
        var second = first.Create("On another server", Maybe<Guid>.None, Session("s-other") with { Host = other }, clock, Guid.NewGuid()).Value.Board;
        var third = second.Create("Here", Maybe<Guid>.None, Session("s-local"), clock, Guid.NewGuid()).Value.Board;
        var fourth = third.Create("Ran on the server", Maybe<Guid>.None, Session("s-ended") with { Host = server }, clock, Guid.NewGuid()).Value.Board
            .SessionEnded("s-ended", clock);
        var board = fourth.Create("Selected", Maybe<Guid>.None, Session("s-selected"), clock, Guid.NewGuid()).Value.Board;
        var selected = board.Tasks.Single(t => t.Title == "Selected").Id;
        IReadOnlyList<string> Titles(Maybe<Guid> keep = default) =>
            HostFilter.Narrow(board, server, keep).Tasks.Select(t => t.Title).ToList();

        Assert.Equal(["On the server"], Titles());
        Assert.Equal(["On the server", "Selected"], Titles(selected));
        Assert.Same(board, HostFilter.Narrow(board, Maybe<Guid>.None));
    }

    // The line's chip names the server of the task's newest live hosted session, and none while all run here.
    [Fact]
    public void A_task_is_marked_with_the_server_its_newest_live_hosted_session_runs_on()
    {
        var server = Guid.NewGuid();
        var board = TaskBoard.Empty.Create("Mixed", Maybe<Guid>.None, Session("s-local"), clock, Guid.NewGuid()).Value.Board;
        var id = board.Tasks.Single().Id;
        Assert.Equal(Maybe<Guid>.None, HostFilter.HostOf(board.Tasks.Single()));

        var hosted = board.Join(id, Session("s-hosted") with { Host = server }, clock).Value;
        Assert.Equal(server, HostFilter.HostOf(hosted.Tasks.Single()).Value);
        Assert.Equal(Maybe<Guid>.None, HostFilter.HostOf(hosted.SessionEnded("s-hosted", clock).Tasks.Single()));
    }

    // The machine chips (Deskbar task 5602b339): this PC runs a task with a live session that has no host; a task with
    // live sessions on both runs on both.
    [Fact]
    public void This_pc_runs_the_tasks_with_a_live_local_session()
    {
        var server = Guid.NewGuid();
        var board = TaskBoard.Empty.Create("Here", Maybe<Guid>.None, Session("s-local"), clock, Guid.NewGuid()).Value.Board;
        board = board.Create("There", Maybe<Guid>.None, Session("s-hosted") with { Host = server }, clock, Guid.NewGuid()).Value.Board;
        var both = board.Create("Both", Maybe<Guid>.None, Session("s-both-here"), clock, Guid.NewGuid()).Value;
        board = both.Board.Join(both.Task.Id, Session("s-both-there") with { Host = server }, clock).Value;
        IReadOnlyList<string> On(Machine m) => HostFilter.Narrow(board, Maybe.From(m)).Tasks.Select(t => t.Title).ToList();

        Assert.Equal(["Here", "Both"], On(Machine.ThisPc));
        Assert.Equal(["There", "Both"], On(Machine.Of(server)));
        Assert.True(Machine.ThisPc.IsThisPc);
    }
}
