using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// THE TRIAGE OF NEW TASKS (Deskbar task d425527d, TaskTriage's header): which tasks it looks at, what it is shown, how
// its answer is read, and what TaskService.ApplyTriage does with it, re-checked against the board as it is when the
// answer comes back.
public sealed class TaskTriageTests
{
    DateTimeOffset clock = new(2026, 12, 5, 9, 0, 0, TimeSpan.Zero);
    readonly MemoryStore store = new();
    readonly Guid ws = Guid.NewGuid();

    TaskService NewService() => new(store, () => clock);

    static TaskSession Session(string id, DateTimeOffset at) => new(id, @"C:\repos\TaskSpaces", at, Maybe<DateTimeOffset>.None);

    // Claude Code's result document around the model's text, as `--output-format json` prints it (measured, see the header).
    static string Output(string text) =>
        JsonSerializer.Serialize(new { type = "result", subtype = "success", is_error = false, result = text });

    static string Answer(string verdict, Guid task, string reason = "same work") =>
        Output($"{{\"verdict\":\"{verdict}\",\"task\":\"{task.ToString()[..8]}\",\"reason\":\"{reason}\"}}");

    // --- what it looks at -----------------------------------------------------------------------------------------

    [Fact]
    public void Added_announces_each_new_task_once_and_the_load_none()
    {
        var s = NewService();
        var added = new List<Guid>();
        using var _ = s.Added.Subscribe(added.Add);

        var note = s.AddNote("Bar flickers", ws).Value;
        s.SetStatusLine(note.Id, "looked at");
        s.Load();

        Assert.Equal([note.Id], added);
    }

    [Fact]
    public void Only_a_top_level_open_task_with_no_session_is_triaged()
    {
        var s = NewService();
        var note = s.AddNote("Bar flickers", ws).Value;
        var claudes = s.Create("Quick find lag", ws, Session("s1", clock)).Value;
        var sub = s.AddNote("A piece", ws, parent: Maybe.From(note.Id)).Value;

        Assert.True(TaskTriage.Wanted(s.Board.Tasks.Single(t => t.Id == note.Id)));
        Assert.False(TaskTriage.Wanted(s.Board.Tasks.Single(t => t.Id == claudes.Id)));
        Assert.False(TaskTriage.Wanted(s.Board.Tasks.Single(t => t.Id == sub.Id)));
    }

    // Task 09d9e800: a task the user added and started at once (here, or on another PC) is still triaged once its session
    // is on it, its answer a suggestion to that session. WantedStarted is Wanted without "no session" and "the user's"
    // (a start makes it Claude's), and still leaves out what a session filed itself, a subtask, a duplicate and a finished task.
    [Fact]
    public void A_started_task_the_user_made_is_still_triaged_and_a_session_s_own_follow_up_is_not()
    {
        var s = NewService();
        var note = s.AddNote("Bar flickers", ws).Value;
        s.Join(note.Id, Session("s1", clock));
        var started = s.Board.Tasks.Single(t => t.Id == note.Id);
        var later = s.AddNoteFrom("s1", "A follow-up", Maybe.From(ws)).Value;
        var sub = s.AddNote("A piece", ws, parent: Maybe.From(note.Id)).Value;

        Assert.False(TaskTriage.Wanted(started));
        Assert.True(TaskTriage.WantedStarted(started));
        Assert.False(TaskTriage.WantedStarted(s.Board.Tasks.Single(t => t.Id == later.Id)));
        Assert.False(TaskTriage.WantedStarted(s.Board.Tasks.Single(t => t.Id == sub.Id)));
        Assert.False(TaskTriage.WantedStarted(started with { DuplicateOf = Maybe.From(Guid.NewGuid()) }));
        Assert.False(TaskTriage.WantedStarted(started with { Status = TaskStatus.Done }));
    }

    // A task flagged SortingOut has its own short session deciding where it belongs; the triage must not also guess.
    [Fact]
    public void A_task_being_sorted_out_is_not_triaged()
    {
        var s = NewService();
        var note = s.AddNote("Bar flickers", ws).Value;
        var task = s.Board.Tasks.Single(t => t.Id == note.Id);

        Assert.True(TaskTriage.Wanted(task));
        Assert.False(TaskTriage.Wanted(task with { SortingOut = true }));
    }

    [Fact]
    public void Candidates_are_the_open_unfinished_tasks_of_the_same_workspace()
    {
        var s = NewService();
        var open = s.AddNote("Bar blinks on switch", ws).Value;
        var done = s.AddNote("Finished thing", ws).Value;
        s.MarkDone(done.Id);
        var closed = s.AddNote("Closed thing", ws).Value;
        s.Close(closed.Id);
        var elsewhere = s.AddNote("Another repo's task", Maybe.From(Guid.NewGuid())).Value;
        var fresh = s.AddNote("Bar flickers", ws).Value;

        var candidates = TaskTriage.Candidates(s.Board, s.Board.Tasks.Single(t => t.Id == fresh.Id));

        Assert.Equal([open.Id], candidates.Select(t => t.Id));
        Assert.DoesNotContain(elsewhere.Id, candidates.Select(t => t.Id));
    }

    [Fact]
    public void The_prompt_names_each_candidate_by_its_short_id_and_asks_for_json()
    {
        var s = NewService();
        var open = s.AddNote("Bar blinks on switch", ws).Value;
        s.SetStatusLine(open.Id, "rows blank mid-rebuild");
        var fresh = s.AddNote("Bar flickers", ws).Value;
        var board = s.Board;

        var prompt = TaskTriage.Prompt(board.Tasks.Single(t => t.Id == fresh.Id), TaskTriage.Candidates(board, board.Tasks.Single(t => t.Id == fresh.Id)));

        Assert.Contains($"- {open.Id.ToString()[..8]} [not started] \"Bar blinks on switch\": rows blank mid-rebuild", prompt);
        Assert.Contains("Title: Bar flickers", prompt);
        Assert.Contains("{\"verdict\":\"duplicate|subtask|related|none\"", prompt);
    }

    [Fact]
    public void The_prompt_stops_listing_at_its_budget()
    {
        var s = NewService();
        Enumerable.Range(0, TaskTriage.MaxCandidates).ToList().ForEach(i => s.AddNote(new string('x', 110) + i, ws));
        var fresh = s.AddNote("Bar flickers", ws).Value;
        var board = s.Board;
        var task = board.Tasks.Single(t => t.Id == fresh.Id);

        var prompt = TaskTriage.Prompt(task, TaskTriage.Candidates(board, task));

        Assert.True(prompt.Length < TaskTriage.PromptBudget + 3000, $"prompt is {prompt.Length} characters");
    }

    // A voice note's recording line (TaskAudio) never reaches `claude -p`: the model cannot hear it, and its words are in
    // the description already.
    [Fact]
    public void The_prompt_leaves_out_recording_lines()
    {
        var s = NewService();
        var fresh = s.AddNote("Bar flickers", ws).Value;
        var task = s.Board.Tasks.Single(t => t.Id == fresh.Id) with
        {
            Description = $"It flickers on wake\n\n[Recording 0:09](task-audio/{fresh.Id}/20261212-050607-089.wav)",
        };
        var board = new TaskBoard(s.Board.Tasks.Select(t => t.Id == task.Id ? task : t).ToArray());

        var prompt = TaskTriage.Prompt(task, TaskTriage.Candidates(board, task));

        Assert.Contains("It flickers on wake", prompt);
        Assert.DoesNotContain("task-audio", prompt);
    }

    // --- reading the answer ---------------------------------------------------------------------------------------

    [Fact]
    public void An_answer_naming_a_candidate_reads()
    {
        var target = TaskOf("Bar blinks");
        var verdict = TaskTriage.Parse(Answer("duplicate", target.Id, "same symptom"), [target]);

        Assert.Equal(new TriageVerdict(TriageKind.Duplicate, Maybe.From(target.Id), "same symptom"), verdict.Value);
    }

    [Fact]
    public void An_answer_in_a_code_fence_still_reads()
    {
        var target = TaskOf("Bar blinks");
        var fenced = Output($"```json\n{{\"verdict\":\"related\",\"task\":\"{target.Id.ToString()[..8]}\",\"reason\":\"r\"}}\n```");

        Assert.Equal(TriageKind.Related, TaskTriage.Parse(fenced, [target]).Value.Kind);
    }

    [Fact]
    public void None_reads_with_no_target()
    {
        var verdict = TaskTriage.Parse(Output("{\"verdict\":\"none\",\"task\":\"\",\"reason\":\"nothing fits\"}"), [TaskOf("Bar blinks")]);

        Assert.Equal(TriageKind.None, verdict.Value.Kind);
        Assert.True(verdict.Value.Target.HasNoValue);
    }

    [Theory]
    [InlineData("{\"verdict\":\"duplicate\",\"task\":\"deadbeef\",\"reason\":\"r\"}")]   // a task it was never shown
    [InlineData("{\"verdict\":\"merge\",\"task\":\"\",\"reason\":\"r\"}")]               // an unknown verdict
    [InlineData("I think it is a duplicate.")]                                            // no JSON at all
    public void A_wrong_answer_is_a_failure(string text) =>
        Assert.True(TaskTriage.Parse(Output(text), [TaskOf("Bar blinks")]).IsFailure);

    [Fact]
    public void An_error_result_is_a_failure() =>
        Assert.True(TaskTriage.Parse(JsonSerializer.Serialize(new { type = "result", is_error = true, result = "limit" }), [TaskOf("Bar blinks")]).IsFailure);

    // --- applying it ----------------------------------------------------------------------------------------------

    [Fact]
    public void A_duplicate_closes_the_new_task_and_leaves_a_line_on_both()
    {
        var s = NewService();
        var target = s.AddNote("Bar blinks on switch", ws).Value;
        var fresh = s.AddNote("Bar flickers", ws).Value;

        var decision = s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Duplicate, Maybe.From(target.Id), "same symptom"));

        var closed = s.Board.Tasks.Single(t => t.Id == fresh.Id);
        Assert.True(closed.IsDuplicate);
        Assert.Equal(target.Id, closed.DuplicateOf.Value);
        Assert.Contains(closed.Comments, c => c.ByDeskbar && c.Markdown.Contains("closed this as a duplicate") && c.Markdown.Contains("same symptom"));
        Assert.Contains(s.Board.Tasks.Single(t => t.Id == target.Id).Comments, c => c.ByDeskbar && c.Markdown.Contains("folded the new task"));
        Assert.True(decision.Value.Applied);
        Assert.Equal([decision.Value], s.Triaged);
    }

    [Fact]
    public void A_duplicate_of_a_task_being_built_tells_its_session()
    {
        var s = NewService();
        var nudges = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(nudges.Add);
        var target = s.Create("Bar blinks on switch", ws, Session("s1", clock)).Value;
        var fresh = s.AddNote("Bar flickers", ws).Value;

        s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Duplicate, Maybe.From(target.Id), "same symptom"));

        var nudge = Assert.Single(nudges);
        Assert.Equal(target.Id, nudge.TaskId);
        Assert.Contains("by Deskbar's triage of new tasks", nudge.Text);
    }

    [Fact]
    public void A_subtask_goes_under_the_target_and_its_building_session_is_told()
    {
        var s = NewService();
        var nudges = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(nudges.Add);
        var target = s.Create("Tasks redesign", ws, Session("s1", clock)).Value;
        var fresh = s.AddNote("Redesign the add box", ws).Value;

        s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Subtask, Maybe.From(target.Id), "one of its steps"));

        Assert.Equal(target.Id, s.Board.Tasks.Single(t => t.Id == fresh.Id).ParentId.Value);
        Assert.Contains("cannot be marked done while it is unfinished", Assert.Single(nudges).Text);
    }

    // Report #134 (Deskbar task e6162fff): a repeating task never finishes and never holds its parent's Done
    // (SubtaskWait.Unfinished), so the building session is not told that it does.
    [Fact]
    public void A_repeating_subtask_is_said_not_to_hold_the_parents_done()
    {
        var repeating = new TaskItem(Guid.NewGuid(), "Daily value audit", ws, TaskStatus.Backlog, "", Maybe<string>.None,
                clock, clock, clock, [], [])
            with { Repeat = new TaskRepeat(TaskRepeats.Parse("daily 10:00").Value, "sonnet", @"E:\repos\TaskSpaces") };

        var text = TaskTriage.SubtaskAdded(repeating, "its standing check");

        Assert.Contains("never holds your task's done", text);
        Assert.DoesNotContain("cannot be marked done", text);
    }

    [Fact]
    public void A_subtask_of_a_subtask_becomes_a_related_link()
    {
        var s = NewService();
        var parent = s.AddNote("Tasks redesign", ws).Value;
        var child = s.AddNote("Add box", ws, parent: Maybe.From(parent.Id)).Value;
        var fresh = s.AddNote("Add box hint text", ws).Value;

        var decision = s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Subtask, Maybe.From(child.Id), "a step of the add box"));

        Assert.Equal(TriageKind.Related, decision.Value.Kind);
        Assert.True(s.Board.Tasks.Single(t => t.Id == fresh.Id).ParentId.HasNoValue);
        Assert.Contains(child.Id, s.Board.Tasks.Single(t => t.Id == fresh.Id).Related);
    }

    [Fact]
    public void Related_links_the_two()
    {
        var s = NewService();
        var target = s.AddNote("Quick find lag", ws).Value;
        var fresh = s.AddNote("Quick find ranks badly", ws).Value;

        s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Related, Maybe.From(target.Id), "same feature"));

        Assert.Contains(target.Id, s.Board.Tasks.Single(t => t.Id == fresh.Id).Related);
        Assert.True(s.Board.Tasks.Single(t => t.Id == fresh.Id).IsOpen);
    }

    [Fact]
    public void A_session_that_joined_meanwhile_gets_a_suggestion_and_nothing_changes()
    {
        var s = NewService();
        var nudges = new List<WatchNudge>();
        using var _ = s.WatchNudges.Subscribe(nudges.Add);
        var target = s.AddNote("Bar blinks on switch", ws).Value;
        var fresh = s.AddNote("Bar flickers", ws).Value;
        s.Join(fresh.Id, Session("s2", clock));

        var decision = s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Duplicate, Maybe.From(target.Id), "same symptom"));

        Assert.False(decision.Value.Applied);
        Assert.True(s.Board.Tasks.Single(t => t.Id == fresh.Id).IsOpen);
        var nudge = Assert.Single(nudges);
        Assert.Equal(fresh.Id, nudge.TaskId);
        Assert.Contains($"task duplicate-of {target.Id.ToString()[..8]}", nudge.Text);
    }

    // Since Deskbar task 64782c01 a finished task can take a link: a duplicate of a target closed while the call ran is
    // no longer dropped but becomes a related link, and the new task stays open.
    [Fact]
    public void A_duplicate_of_a_target_closed_meanwhile_becomes_a_link()
    {
        var s = NewService();
        var target = s.AddNote("Bar blinks on switch", ws).Value;
        var fresh = s.AddNote("Bar flickers", ws).Value;
        s.Close(target.Id);

        var decision = s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Duplicate, Maybe.From(target.Id), "same"));

        Assert.Equal(TriageKind.Related, decision.Value.Kind);
        Assert.True(s.Board.Tasks.Single(t => t.Id == fresh.Id).IsOpen);
        Assert.Contains(target.Id, s.Board.Tasks.Single(t => t.Id == fresh.Id).Related);
    }

    // A closed duplicate is never a target: the task it was folded into is the one to link.
    [Fact]
    public void An_answer_naming_a_closed_duplicate_is_dropped()
    {
        var s = NewService();
        var original = s.AddNote("Bar blinks on switch", ws).Value;
        var folded = s.AddNote("Bar blinks", ws).Value;
        s.MarkDuplicate(folded.Id, original.Id);
        var fresh = s.AddNote("Bar flickers", ws).Value;

        Assert.True(s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Related, Maybe.From(folded.Id), "same")).HasNoValue);
        Assert.Empty(s.Board.Tasks.Single(t => t.Id == fresh.Id).Related);
    }

    // --- tasks finished lately (Deskbar task 64782c01, TaskTriage's "TASKS FINISHED LATELY ARE SHOWN TOO") -----------

    [Fact]
    public void Finished_are_the_done_and_closed_tasks_of_the_workspace_from_the_last_30_days()
    {
        var s = NewService();
        var old = s.AddNote("Finished long ago", ws).Value;
        s.MarkDone(old.Id);
        clock = clock.AddDays(31);
        var open = s.AddNote("Still open", ws).Value;
        var done = s.AddNote("Done lately", ws).Value;
        s.MarkDone(done.Id);
        var closed = s.AddNote("Closed lately", ws).Value;
        s.Close(closed.Id);
        var folded = s.AddNote("Folded lately", ws).Value;
        s.MarkDuplicate(folded.Id, done.Id);
        var elsewhere = s.AddNote("Another repo's task", Maybe.From(Guid.NewGuid())).Value;
        s.MarkDone(elsewhere.Id);
        var fresh = s.AddNote("Bar flickers", ws).Value;

        var finished = TaskTriage.Finished(s.Board, s.Board.Tasks.Single(t => t.Id == fresh.Id), clock);

        Assert.Equal(new[] { closed.Id, done.Id }.Order(), finished.Select(t => t.Id).Order());
    }

    [Fact]
    public void The_prompt_lists_the_finished_tasks_apart_for_a_link_only()
    {
        var s = NewService();
        var done = s.AddNote("Online create 500", ws).Value;
        s.MarkDone(done.Id);
        var fresh = s.AddNote("Online create rollback 500", ws).Value;
        var board = s.Board;
        var task = board.Tasks.Single(t => t.Id == fresh.Id);

        var prompt = TaskTriage.Prompt(task, TaskTriage.Candidates(board, task), TaskTriage.Finished(board, task, clock));

        Assert.Contains("Tasks finished in the last 30 days (only \"related\" may name one of these", prompt);
        Assert.Contains($"- {done.Id.ToString()[..8]} [done] \"Online create 500\"", prompt);
        Assert.Contains("follows up one finished task", prompt);
    }

    [Fact]
    public void Without_finished_tasks_the_prompt_has_no_finished_list()
    {
        var s = NewService();
        s.AddNote("Bar blinks on switch", ws);
        var fresh = s.AddNote("Bar flickers", ws).Value;
        var board = s.Board;
        var task = board.Tasks.Single(t => t.Id == fresh.Id);

        Assert.DoesNotContain("Tasks finished", TaskTriage.Prompt(task, TaskTriage.Candidates(board, task), []));
    }

    [Fact]
    public void A_duplicate_of_a_finished_task_becomes_a_link_with_no_line_on_the_finished_one()
    {
        var s = NewService();
        var done = s.AddNote("Online create 500", ws).Value;
        s.MarkDone(done.Id);
        var before = s.Board.Tasks.Single(t => t.Id == done.Id).Comments.Count;
        var fresh = s.AddNote("Online create rollback 500", ws).Value;

        var decision = s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Duplicate, Maybe.From(done.Id), "the same 500 again"));

        Assert.Equal(TriageKind.Related, decision.Value.Kind);
        Assert.True(decision.Value.Applied);
        var linked = s.Board.Tasks.Single(t => t.Id == fresh.Id);
        Assert.True(linked.IsOpen);
        Assert.Contains(done.Id, linked.Related);
        Assert.Contains(linked.Comments, c => c.ByDeskbar && c.Markdown.Contains("related to the finished task"));
        Assert.Equal(before, s.Board.Tasks.Single(t => t.Id == done.Id).Comments.Count);
        Assert.Equal(TaskStatus.Done, s.Board.Tasks.Single(t => t.Id == done.Id).Status);
    }

    [Fact]
    public void An_answer_naming_a_finished_task_it_was_shown_reads()
    {
        var open = TaskOf("Bar blinks");
        var finished = TaskOf("Online create 500");

        var verdict = TaskTriage.Parse(Answer("related", finished.Id), [open, finished]);

        Assert.Equal(finished.Id, verdict.Value.Target.Value);
    }

    // Review of this change: a follow-up a session left (`task later`) is Claude's from birth and made on purpose.
    [Fact]
    public void A_task_assigned_to_claude_is_not_triaged()
    {
        var s = NewService();
        var source = s.Create("Tasks redesign", ws, Session("s1", clock)).Value;
        var later = s.AddNoteFrom("s1", "Follow-up: the add box", ws).Value;

        Assert.False(TaskTriage.Wanted(s.Board.Tasks.Single(t => t.Id == later.Id)));
        Assert.True(s.ApplyTriage(later.Id, new TriageVerdict(TriageKind.Duplicate, Maybe.From(source.Id), "same")).HasNoValue);
    }

    // Review of this change: an answer about a task changed while the call ran (its description typed in) is dropped.
    [Fact]
    public void An_answer_about_a_task_changed_since_the_prompt_is_dropped()
    {
        var s = NewService();
        var target = s.AddNote("Bar blinks on switch", ws).Value;
        var fresh = s.AddNote("Bar", ws).Value;
        var seen = s.Board.Tasks.Single(t => t.Id == fresh.Id).UpdatedAt;
        clock = clock.AddSeconds(5);
        s.SetStatusLine(fresh.Id, "actually about the quick find box");

        Assert.True(s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Duplicate, Maybe.From(target.Id), "same"), seen).HasNoValue);
        Assert.True(s.Board.Tasks.Single(t => t.Id == fresh.Id).IsOpen);
    }

    // Review of this change: a task waiting on the user (its session not building) would bury a duplicate's words.
    [Fact]
    public void A_duplicate_of_a_task_waiting_on_the_user_becomes_a_link()
    {
        var s = NewService();
        var target = s.Create("Bar blinks on switch", ws, Session("s1", clock)).Value;
        s.Ask(target.Id, "Merge PR 512?");
        var fresh = s.AddNote("Bar flickers", ws).Value;

        var decision = s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Duplicate, Maybe.From(target.Id), "same symptom"));

        Assert.Equal(TriageKind.Related, decision.Value.Kind);
        Assert.True(s.Board.Tasks.Single(t => t.Id == fresh.Id).IsOpen);
        Assert.Contains(target.Id, s.Board.Tasks.Single(t => t.Id == fresh.Id).Related);
    }

    // Review of this change: a link that is already there writes no lines and tells the manager nothing.
    [Fact]
    public void Related_to_a_task_already_related_does_nothing()
    {
        var s = NewService();
        var target = s.AddNote("Quick find lag", ws).Value;
        var fresh = s.AddNote("Quick find ranks badly", ws).Value;
        s.Relate(target.Id, fresh.Id);
        var before = s.Board;

        Assert.True(s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.Related, Maybe.From(target.Id), "same feature")).HasNoValue);
        Assert.Same(before, s.Board);
        Assert.Empty(s.Triaged);
    }

    [Fact]
    public void None_changes_nothing_and_is_not_kept()
    {
        var s = NewService();
        var fresh = s.AddNote("Bar flickers", ws).Value;
        var before = s.Board;

        Assert.True(s.ApplyTriage(fresh.Id, new TriageVerdict(TriageKind.None, Maybe<Guid>.None, "nothing fits")).HasNoValue);
        Assert.Same(before, s.Board);
        Assert.Empty(s.Triaged);
    }

    TaskItem TaskOf(string title) =>
        new(Guid.NewGuid(), title, Maybe.From(ws), TaskStatus.Backlog, "", Maybe<string>.None, clock, clock, clock, [], []);

    sealed class MemoryStore : ITaskStore
    {
        TaskBoard stored = TaskBoard.Empty;

        public Result<TaskBoard> Load() => stored;

        public Result Save(TaskBoard board)
        {
            stored = board;
            return Result.Success();
        }
    }
}
