using System.Collections.Immutable;
using System.Text.RegularExpressions;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using Xunit;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// A waiting task stops waiting once Claude works on it again after Petre's reply (task 8bd18246). RepliedTasks holds the
// rule, TaskBoard.SetQuestionAside / Answered / HandBack the changes, JsonTaskStore keeps the set-aside question and
// TaskService.Prompted + Stalled drive it. The Stop hook's side is in SetAsideStopHookTests.
public sealed class QuestionSetAsideTests : IDisposable
{
    static readonly DateTimeOffset T0 = new(2026, 11, 25, 9, 0, 0, TimeSpan.Zero);
    const string Question = "Review and merge the pull request?";

    static DateTimeOffset At(int minutes) => T0.AddMinutes(minutes);

    static TaskSession Session(string id, bool ended = false) =>
        new(id, @"C:\repos\TaskSpaces", T0, ended ? At(1) : Maybe<DateTimeOffset>.None);

    static readonly ImmutableDictionary<string, DateTimeOffset> NoPrompts = ImmutableDictionary<string, DateTimeOffset>.Empty;
    static readonly IReadOnlySet<string> NobodyWorks = new HashSet<string>();
    static readonly IReadOnlySet<string> S1Works = new HashSet<string> { "s1" };

    // A Claude task whose session s1 asked Question at minute 10.
    static (TaskBoard Board, Guid Id) Waiting(string session = "s1", bool ended = false)
    {
        var made = TaskBoard.Empty.Create("Tasks panel", Maybe<Guid>.None, Session(session, ended), T0, Guid.NewGuid()).Value;
        return (made.Board.Ask(made.Task.Id, Question, At(10)).Value, made.Task.Id);
    }

    static TaskItem Get(TaskBoard board, Guid id) => board.Tasks.Single(t => t.Id == id);

    // A board whose task has had Question set aside at minute 20.
    static (TaskBoard Board, Guid Id) Aside()
    {
        var (board, id) = Waiting();
        return (board.SetQuestionAside(id, Question, "note", At(20), Guid.NewGuid()), id);
    }

    // --- RepliedTasks.SetAside -------------------------------------------------------------------------------------

    [Fact]
    public void A_user_comment_after_the_ask_and_a_working_session_sets_the_question_aside()
    {
        var (board, id) = Waiting();
        board = board.Comment(id, Maybe<string>.None, "remove the footnote", At(12), Guid.NewGuid()).Value;

        var found = Assert.Single(RepliedTasks.SetAside(board, S1Works, NoPrompts));

        Assert.Equal((id, Question), found);
    }

    [Fact]
    public void Working_without_a_reply_sets_nothing_aside()
    {
        var (board, _) = Waiting();

        Assert.Empty(RepliedTasks.SetAside(board, S1Works, NoPrompts));
    }

    [Fact]
    public void A_reply_without_a_working_session_sets_nothing_aside()
    {
        var (board, id) = Waiting();
        board = board.Comment(id, Maybe<string>.None, "remove the footnote", At(12), Guid.NewGuid()).Value;

        Assert.Empty(RepliedTasks.SetAside(board, NobodyWorks, NoPrompts));
        // Another session working is not this task's session.
        Assert.Empty(RepliedTasks.SetAside(board, new HashSet<string> { "s2" }, NoPrompts));
    }

    [Fact]
    public void A_prompt_after_the_ask_counts_as_a_reply()
    {
        var (board, id) = Waiting();

        Assert.Equal([(id, Question)], RepliedTasks.SetAside(board, S1Works, NoPrompts.SetItem("s1", At(11))));
    }

    [Fact]
    public void A_prompt_or_comment_before_the_ask_does_not_count()
    {
        var made = TaskBoard.Empty.Create("Tasks panel", Maybe<Guid>.None, Session("s1"), T0, Guid.NewGuid()).Value;
        var commented = made.Board.Comment(made.Task.Id, Maybe<string>.None, "early thought", At(5), Guid.NewGuid()).Value;
        var board = commented.Ask(made.Task.Id, Question, At(10)).Value;

        Assert.Empty(RepliedTasks.SetAside(board, S1Works, NoPrompts.SetItem("s1", At(5))));
        Assert.Empty(RepliedTasks.SetAside(board, S1Works, NoPrompts));
    }

    [Fact]
    public void A_sessions_own_comment_or_a_Deskbar_comment_is_not_a_reply()
    {
        var (board, id) = Waiting();
        board = board.Comment(id, "s1", "details of the ask", At(11), Guid.NewGuid()).Value;
        board = board.Comment(id, TaskComment.DeskbarAuthor, "Deskbar settled something", At(12), Guid.NewGuid()).Value;

        Assert.Empty(RepliedTasks.SetAside(board, S1Works, NoPrompts));
    }

    // Task c45eb527: another session's `task comment <id>` is stored with no session id but marked FromClaude (reply
    // false), and it set aside a question nobody had answered.
    [Fact]
    public void Another_sessions_comment_by_id_is_not_a_reply()
    {
        var (board, id) = Waiting();
        board = board.Comment(id, Maybe<string>.None, "hold off, answered elsewhere", At(12), Guid.NewGuid(), reply: false).Value;

        Assert.Empty(RepliedTasks.SetAside(board, S1Works, NoPrompts));
    }

    [Fact]
    public void An_ended_session_does_not_count_as_working()
    {
        var (board, id) = Waiting(ended: true);
        board = board.Comment(id, Maybe<string>.None, "remove the footnote", At(12), Guid.NewGuid()).Value;

        Assert.Empty(RepliedTasks.SetAside(board, S1Works, NoPrompts.SetItem("s1", At(12))));
    }

    // --- TaskBoard.SetQuestionAside ---------------------------------------------------------------------------------

    [Fact]
    public void Setting_aside_moves_the_task_to_Claude_keeps_the_question_and_writes_why()
    {
        var (board, id) = Waiting();
        board = board.Comment(id, "s1", "details of the ask", At(11), Guid.NewGuid()).Value;
        var noteId = Guid.NewGuid();

        var task = Get(board.SetQuestionAside(id, Question, "Deskbar set it aside", At(20), noteId), id);

        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.True(task.Assignee.IsClaude);
        Assert.True(task.Question.HasNoValue);
        Assert.Equal(Question, task.QuestionSetAside.Value);
        Assert.Equal(At(20), task.UpdatedAt);
        var note = task.Comments.Last();
        Assert.Equal(noteId, note.Id);
        Assert.True(note.ByDeskbar);
        Assert.Equal("Deskbar set it aside", note.Markdown);
        // Nothing is settled: the question may still hold, so the session's comment stays open.
        Assert.True(task.Comments[0].Settled.HasNoValue);
    }

    [Fact]
    public void Setting_aside_a_different_question_or_a_task_not_waiting_changes_nothing()
    {
        var (board, id) = Waiting();

        Assert.Same(board, board.SetQuestionAside(id, "A newer question?", "note", At(20), Guid.NewGuid()));

        var answered = board.Answered("s1", At(15));
        Assert.Same(answered, answered.SetQuestionAside(id, Question, "note", At(20), Guid.NewGuid()));
        Assert.Same(answered, answered.SetQuestionAside(Guid.NewGuid(), Question, "note", At(20), Guid.NewGuid()));
    }

    // --- TaskBoard.Answered, Ask, status ----------------------------------------------------------------------------

    [Fact]
    public void Answered_settles_a_set_aside_question_and_the_sessions_comments_since_the_ask()
    {
        var (board, id) = Waiting();
        board = board.Comment(id, "s1", "details of the ask", At(11), Guid.NewGuid()).Value;
        board = board.SetQuestionAside(id, Question, "note", At(20), Guid.NewGuid());

        var task = Get(board.Answered("s1", At(30)), id);

        Assert.True(task.QuestionSetAside.HasNoValue);
        Assert.True(task.Question.HasNoValue);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.True(task.Assignee.IsClaude);
        Assert.Equal(At(30), task.Comments[0].Settled);
    }

    [Fact]
    public void Answered_on_an_In_progress_task_without_a_set_aside_question_changes_nothing()
    {
        var made = TaskBoard.Empty.Create("Tasks panel", Maybe<Guid>.None, Session("s1"), T0, Guid.NewGuid()).Value;

        Assert.Same(made.Board, made.Board.Answered("s1", At(5)));
    }

    [Fact]
    public void Asking_again_or_changing_the_status_drops_the_set_aside_question()
    {
        var (board, id) = Aside();
        Assert.True(Get(board, id).QuestionSetAside.HasValue);

        var asked = Get(board.Ask(id, "Which option?", At(30)).Value, id);
        Assert.True(asked.QuestionSetAside.HasNoValue);
        Assert.Equal("Which option?", asked.Question.Value);

        var done = Get(board.SetStatus(id, TaskStatus.Done, At(30)).Value, id);
        Assert.True(done.QuestionSetAside.HasNoValue);
    }

    // --- TaskBoard.HandBack -----------------------------------------------------------------------------------------

    [Fact]
    public void Handing_back_a_set_aside_task_makes_it_wait_again_on_its_question()
    {
        var (board, id) = Aside();

        var task = Get(board.HandBack(id, At(40)), id);

        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal(Question, task.Question.Value);
        Assert.True(task.QuestionSetAside.HasNoValue);
        Assert.Equal(Assignee.Me, task.Assignee);
        // Restored as it stood: the ask's WaitingSince and place in the block are kept, Raised moves (RepliedTasks counts after it).
        Assert.Equal(At(10), task.WaitingSince.Value);
        Assert.Equal(Get(board, id).Pin, task.Pin);
        Assert.Equal(At(40), task.Raised);
        Assert.True(task.HandedBack.HasNoValue);
    }

    [Fact]
    public void Handing_back_without_a_set_aside_question_is_the_old_hand_back()
    {
        var made = TaskBoard.Empty.Create("Tasks panel", Maybe<Guid>.None, Session("s1"), T0, Guid.NewGuid()).Value;

        var task = Get(made.Board.HandBack(made.Task.Id, At(40)), made.Task.Id);

        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Equal(Assignee.Me, task.Assignee);
        Assert.Equal(At(40), task.HandedBack.Value);
    }

    // --- Restored: Ask with the same text, RestoreQuestion ---------------------------------------------------------

    // Two waiting tasks, so that "a new ask goes on top" differs from "keeps its place": A (set aside at minute 20) was
    // asked first, B asked at minute 15 and sits above it.
    static (TaskBoard Board, Guid A) AsideBelowAnother()
    {
        var a = TaskBoard.Empty.Create("Tasks panel", Maybe<Guid>.None, Session("s1"), T0, Guid.NewGuid()).Value;
        var asked = a.Board.Ask(a.Task.Id, Question, At(10)).Value;
        var b = asked.Create("Other", Maybe<Guid>.None, Session("s2"), T0, Guid.NewGuid()).Value;
        var both = b.Board.Ask(b.Task.Id, "Other question?", At(15)).Value;
        return (both.SetQuestionAside(a.Task.Id, Question, "note", At(20), Guid.NewGuid()), a.Task.Id);
    }

    [Fact]
    public void Asking_the_same_question_again_restores_it_in_place()
    {
        var (board, id) = AsideBelowAnother();
        var before = Get(board, id);

        var task = Get(board.Ask(id, "  " + Question + " ", At(30)).Value, id);

        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal(Question, task.Question.Value);
        Assert.True(task.QuestionSetAside.HasNoValue);
        Assert.Equal(Assignee.Me, task.Assignee);
        Assert.Equal(At(30), task.Raised);
        Assert.Equal(At(10), task.WaitingSince.Value);
        Assert.Equal(before.Pin, task.Pin);
    }

    [Fact]
    public void Asking_a_different_question_is_a_normal_ask()
    {
        var (board, id) = AsideBelowAnother();
        var before = Get(board, id);

        var task = Get(board.Ask(id, "Which option?", At(30)).Value, id);

        Assert.Equal("Which option?", task.Question.Value);
        Assert.True(task.QuestionSetAside.HasNoValue);
        Assert.Equal(At(30), task.WaitingSince.Value);
        Assert.NotEqual(before.Pin, task.Pin);
    }

    [Fact]
    public void RestoreQuestion_restores_a_set_aside_task_and_leaves_others_alone()
    {
        var (board, id) = Aside();

        var task = Get(board.RestoreQuestion(id, At(30)), id);
        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal(Question, task.Question.Value);
        Assert.True(task.QuestionSetAside.HasNoValue);
        Assert.Equal(At(10), task.WaitingSince.Value);

        var made = TaskBoard.Empty.Create("Tasks panel", Maybe<Guid>.None, Session("s1"), T0, Guid.NewGuid()).Value;
        Assert.Same(made.Board, made.Board.RestoreQuestion(made.Task.Id, At(30)));
    }

    // --- Assign ----------------------------------------------------------------------------------------------------

    [Fact]
    public void Handing_the_task_to_someone_else_drops_the_set_aside_question_but_Claude_keeps_it()
    {
        var (board, id) = Aside();

        Assert.True(Get(board.Assign(id, Assignee.Me, At(30)).Value, id).QuestionSetAside.HasNoValue);
        Assert.Equal(Question, Get(board.Assign(id, Assignee.Claude, At(30)).Value, id).QuestionSetAside.Value);
    }

    // --- RepliedTasks: after a restore, snoozed, Restore ------------------------------------------------------------

    [Fact]
    public void After_a_restore_the_old_reply_no_longer_counts_but_a_newer_one_does()
    {
        var (board, id) = Waiting();
        board = board.Comment(id, Maybe<string>.None, "remove the footnote", At(12), Guid.NewGuid()).Value;
        board = board.SetQuestionAside(id, Question, "note", At(20), Guid.NewGuid()).RestoreQuestion(id, At(30));

        Assert.Empty(RepliedTasks.SetAside(board, S1Works, NoPrompts.SetItem("s1", At(12))));

        Assert.Equal([(id, Question)], RepliedTasks.SetAside(board, S1Works, NoPrompts.SetItem("s1", At(31))));
    }

    [Fact]
    public void A_snoozed_waiting_task_is_not_set_aside()
    {
        var (board, id) = Waiting();
        board = board.Comment(id, Maybe<string>.None, "remove the footnote", At(12), Guid.NewGuid()).Value;
        Assert.Single(RepliedTasks.SetAside(board, S1Works, NoPrompts));

        var snoozed = board.Snooze(id, At(600), At(13)).Value;

        Assert.Empty(RepliedTasks.SetAside(snoozed, S1Works, NoPrompts));
    }

    [Fact]
    public void Restore_names_set_aside_tasks_whose_live_sessions_are_not_busy()
    {
        var (board, id) = Aside();

        Assert.Equal([id], RepliedTasks.Restore(board, NobodyWorks));
        Assert.Equal([id], RepliedTasks.Restore(board, new HashSet<string> { "s2" }));
        Assert.Empty(RepliedTasks.Restore(board, S1Works));

        // A waiting task, and an In progress one with nothing set aside, are not named.
        var (waiting, _) = Waiting();
        Assert.Empty(RepliedTasks.Restore(waiting, NobodyWorks));
        var plain = TaskBoard.Empty.Create("Tasks panel", Maybe<Guid>.None, Session("s1"), T0, Guid.NewGuid()).Value.Board;
        Assert.Empty(RepliedTasks.Restore(plain, NobodyWorks));
    }

    // --- JsonTaskStore ----------------------------------------------------------------------------------------------

    readonly string dir = Path.Combine(Path.GetTempPath(), "deskbar-setaside-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
    }

    [Fact]
    public void The_set_aside_question_round_trips_and_a_file_without_it_reads_none()
    {
        var store = new JsonTaskStore(dir);
        var (board, id) = Aside();

        Assert.True(store.Save(board).IsSuccess);
        Assert.Equal(Question, Get(store.Load().Value, id).QuestionSetAside.Value);

        // Handed back: the question is the waiting one again and no set-aside value is read.
        Assert.True(store.Save(board.HandBack(id, At(40))).IsSuccess);
        Assert.True(Get(store.Load().Value, id).QuestionSetAside.HasNoValue);

        // A file from before the field existed: strip the property from the text and read it again.
        Assert.True(store.Save(board).IsSuccess);
        var path = Path.Combine(dir, "tasks.json");
        var stripped = Regex.Replace(File.ReadAllText(path), "\"questionSetAside\"\\s*:\\s*\"[^\"]*\"\\s*,?", "", RegexOptions.IgnoreCase);
        Assert.DoesNotContain("questionSetAside", stripped, StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(path, stripped);
        Assert.True(Get(store.Load().Value, id).QuestionSetAside.HasNoValue);
    }

    // --- TaskService ------------------------------------------------------------------------------------------------

    sealed class MemoryStore : ITaskStore
    {
        public TaskBoard Stored { get; private set; } = TaskBoard.Empty;
        public int Saves { get; private set; }

        public Result<TaskBoard> Load() => Stored;

        public Result Save(TaskBoard board)
        {
            Saves++;
            Stored = board;
            return Result.Success();
        }
    }

    // A service with a moving clock (`move` sets it to a minute) and a task whose session s1 asked at minute 10.
    static (TaskService Service, MemoryStore Store, Action<int> Move, Guid Id, List<string> Trace) Asked()
    {
        var clock = T0;
        var store = new MemoryStore();
        var trace = new List<string>();
        var service = new TaskService(store, () => clock, trace: trace.Add);
        var task = service.Create("Tasks panel", Maybe<Guid>.None, Session("s1")).Value;
        clock = At(10);
        service.Ask(task.Id, Question);
        return (service, store, minutes => clock = At(minutes), task.Id, trace);
    }

    [Fact]
    public void A_prompt_then_a_working_session_sets_the_question_aside_and_saves_it()
    {
        var (service, store, move, id, trace) = Asked();
        move(12);
        service.Prompted("s1");
        move(13);
        var saves = store.Saves;

        service.Stalled(S1Works, S1Works);

        var task = Get(service.Board, id);
        Assert.Equal(TaskStatus.InProgress, task.Status);
        Assert.Equal(Question, task.QuestionSetAside.Value);
        Assert.Equal(saves + 1, store.Saves);
        Assert.Equal(Question, Get(store.Stored, id).QuestionSetAside.Value);
        Assert.Contains(trace, line => line.Contains("aside"));
    }

    [Fact]
    public void Stalled_restores_a_set_aside_question_when_its_session_is_not_busy_and_leaves_it_while_busy()
    {
        var (service, store, move, id, trace) = Asked();
        var regenerations = new List<Guid>();
        using var watch = service.Regenerations.Subscribe(regenerations.Add);
        move(12);
        service.Prompted("s1");
        move(13);
        service.Stalled(S1Works, S1Works);
        Assert.Equal(TaskStatus.InProgress, Get(service.Board, id).Status);

        move(14);
        service.Stalled(S1Works, S1Works);
        Assert.Equal(TaskStatus.InProgress, Get(service.Board, id).Status);

        // Task 0cac3082: the first quiet poll asks the session to write the question afresh and leaves it set aside.
        move(15);
        service.Stalled(NobodyWorks, NobodyWorks);
        Assert.Equal([id], regenerations);
        Assert.Equal(TaskStatus.InProgress, Get(service.Board, id).Status);
        Assert.Contains(trace, line => line.Contains("afresh"));

        // Within the grace, quiet or busy, nothing more happens: no second ask, no restore.
        move(16);
        service.Stalled(NobodyWorks, NobodyWorks);
        Assert.Equal(TaskStatus.InProgress, Get(service.Board, id).Status);
        Assert.Single(regenerations);

        // The grace is over and the session is quiet again without having asked or answered: the old text comes back.
        move(15 + (int)TaskService.RegenerateGrace.TotalMinutes);
        var saves = store.Saves;
        service.Stalled(NobodyWorks, NobodyWorks);

        var task = Get(service.Board, id);
        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal(Question, task.Question.Value);
        Assert.True(task.QuestionSetAside.HasNoValue);
        Assert.True(store.Saves > saves);
        Assert.Contains(trace, line => line.Contains("restored"));

        // The reply that set it aside does not set it aside a second time.
        move(30);
        service.Stalled(S1Works, S1Works);
        Assert.Equal(TaskStatus.WaitingOnYou, Get(service.Board, id).Status);
        Assert.Single(regenerations);
    }

    // Task 0cac3082: the session asked to write the question afresh does so, and the new text is what waits on Petre.
    [Fact]
    public void A_session_asked_to_write_the_question_afresh_asks_the_new_text_and_nothing_is_restored()
    {
        var (service, _, move, id, _) = Asked();
        var regenerations = new List<Guid>();
        using var watch = service.Regenerations.Subscribe(regenerations.Add);
        move(12);
        service.Prompted("s1");
        move(13);
        service.Stalled(S1Works, S1Works);
        move(15);
        service.Stalled(NobodyWorks, NobodyWorks);
        Assert.Single(regenerations);
        Assert.True(service.IsRegenerating(id));

        move(16);
        Assert.True(service.Ask(id, "Merge PR 629 once CI is green").IsSuccess);
        // A request still queued in the waker is no longer due once the session asked.
        Assert.False(service.IsRegenerating(id));
        move(30);
        service.Stalled(NobodyWorks, NobodyWorks);

        var task = Get(service.Board, id);
        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal("Merge PR 629 once CI is green", task.Question.Value);
        Assert.Single(regenerations);
    }

    // Task 0cac3082: when no session can be reached, the old question comes back at once rather than after the grace.
    [Fact]
    public void A_request_to_write_afresh_that_reaches_no_session_restores_the_question_at_once()
    {
        var (service, _, move, id, trace) = Asked();
        move(12);
        service.Prompted("s1");
        move(13);
        service.Stalled(S1Works, S1Works);
        move(15);
        service.Stalled(NobodyWorks, NobodyWorks);
        Assert.Equal(TaskStatus.InProgress, Get(service.Board, id).Status);

        service.RegenerateUndelivered(id);

        var task = Get(service.Board, id);
        Assert.Equal(TaskStatus.WaitingOnYou, task.Status);
        Assert.Equal(Question, task.Question.Value);
        Assert.Contains(trace, line => line.Contains("no session could be asked"));
        // A second call, or one for a task never asked, changes nothing.
        var board = service.Board;
        service.RegenerateUndelivered(id);
        Assert.Same(board, service.Board);
    }

    // Task 0cac3082: the message quotes the old question and sends the session to gh, not to its memory.
    [Fact]
    public void The_regenerate_message_quotes_the_old_question_and_names_both_ways_out()
    {
        var (board, id) = Aside();

        var message = SessionBriefing.Regenerate(Get(board, id));

        Assert.Contains(Question, message);
        Assert.Contains("gh pr view", message);
        Assert.Contains("task ask", message);
        Assert.Contains("task answered", message);
    }

    [Fact]
    public void Without_a_prompt_a_working_session_changes_nothing()
    {
        var (service, store, move, id, _) = Asked();
        move(13);
        var saves = store.Saves;

        service.Stalled(S1Works, S1Works);

        Assert.Equal(TaskStatus.WaitingOnYou, Get(service.Board, id).Status);
        Assert.Equal(saves, store.Saves);
    }

    // --- task aa42794f: Deskbar's set-aside line is short, and folds once it says nothing new -------------------------

    // Guards the exact wording: no author, no time (the thread header has both), the question quoted line by line.
    [Fact]
    public void The_set_aside_note_is_short_and_quotes_every_line_of_the_question() =>
        Assert.Equal("Set aside while Claude works on your reply:\n\n> Merge it?\n> Or wait for CI?", RepliedTasks.Note("Merge it?\r\nOr wait for CI?"));

    // Guards that a restored question does not leave its "set aside" line open in the thread.
    [Fact]
    public void Restoring_the_question_folds_the_set_aside_note()
    {
        var (waiting, id) = Waiting();
        var board = waiting.SetQuestionAside(id, Question, RepliedTasks.Note(Question), At(20), Guid.NewGuid());

        var restored = Get(board.RestoreQuestion(id, At(30)), id);

        Assert.Equal(At(30), restored.Comments.Single(c => c.IsSetAsideNote).Settled.Value);
    }

    // Guards that the session's own `task answered` folds the set-aside line too.
    [Fact]
    public void Answering_folds_the_set_aside_note()
    {
        var (waiting, id) = Waiting();
        var board = waiting.SetQuestionAside(id, Question, RepliedTasks.Note(Question), At(20), Guid.NewGuid());

        var answered = Get(board.Answered("s1", At(30)), id);

        Assert.Equal(At(30), answered.Comments.Single(c => c.IsSetAsideNote).Settled.Value);
    }

    // Guards the realistic flow (task aa42794f): set aside, restored (folds at the restore time), then settled; the new
    // "Question settled" line is Deskbar's newest word and stays open.
    [Fact]
    public void Set_aside_then_restored_then_settled_leaves_the_note_folded_at_the_restore_and_the_settled_line_open()
    {
        var (waiting, id) = Waiting();
        var board = waiting.SetQuestionAside(id, Question, RepliedTasks.Note(Question), At(20), Guid.NewGuid()).RestoreQuestion(id, At(25));

        var settled = Get(board.SettleQuestion(id, Question, "Question settled: x was merged.", At(30), Guid.NewGuid()), id);

        Assert.Equal(At(25), settled.Comments.Single(c => c.IsSetAsideNote).Settled.Value);
        Assert.True(settled.Comments.Single(c => c.Markdown.StartsWith("Question settled", StringComparison.Ordinal)).Settled.HasNoValue);
    }

    // Guards that the note stays open while its question is out of sight (task aa42794f).
    [Fact]
    public void The_note_stays_unsettled_while_the_question_is_set_aside_and_through_an_unrelated_change()
    {
        var (board, id) = AsideWithNote();
        Assert.True(Get(board, id).Comments.Single(c => c.IsSetAsideNote).Settled.HasNoValue);

        var changed = board.SetStatusLine(id, "still working", At(21)).Value;

        Assert.True(Get(changed, id).QuestionSetAside.HasValue);
        Assert.True(Get(changed, id).Comments.Single(c => c.IsSetAsideNote).Settled.HasNoValue);
    }

    // A set-aside board whose note has the real wording, for the cases here (task aa42794f).
    static (TaskBoard Board, Guid Id) AsideWithNote()
    {
        var (waiting, id) = Waiting();
        return (waiting.SetQuestionAside(id, Question, RepliedTasks.Note(Question), At(20), Guid.NewGuid()), id);
    }

    // Guards that asking the same question again restores it, and the restore folds the note (task aa42794f).
    [Fact]
    public void Asking_the_same_question_again_folds_the_note()
    {
        var (board, id) = AsideWithNote();

        var asked = Get(board.Ask(id, Question, At(30)).Value, id);

        Assert.Equal(At(30), asked.Comments.Single(c => c.IsSetAsideNote).Settled.Value);
    }

    // Guards that a different question drops the set-aside one and folds the note (task aa42794f).
    [Fact]
    public void Asking_a_different_question_folds_the_note()
    {
        var (board, id) = AsideWithNote();

        var asked = Get(board.Ask(id, "Something else entirely?", At(30)).Value, id);

        Assert.True(asked.QuestionSetAside.HasNoValue);
        Assert.Equal(At(30), asked.Comments.Single(c => c.IsSetAsideNote).Settled.Value);
    }

    // Guards that `task done` without answering folds the note (task aa42794f).
    [Fact]
    public void Marking_done_without_answering_folds_the_note()
    {
        var (board, id) = AsideWithNote();

        var done = Get(board.MarkDone(id, At(30)).Value, id);

        Assert.Equal(At(30), done.Comments.Single(c => c.IsSetAsideNote).Settled.Value);
    }

    // Guards that a folded note keeps its first fold time through later changes (task aa42794f).
    [Fact]
    public void A_folded_note_keeps_its_original_time_through_later_changes()
    {
        var (board, id) = AsideWithNote();
        board = board.RestoreQuestion(id, At(25));

        var later = Get(board.SetStatusLine(id, "waiting again", At(40)).Value, id);

        Assert.Equal(At(25), later.Comments.Single(c => c.IsSetAsideNote).Settled.Value);
    }

    // Guards that the rule folds only the set-aside lines, never Deskbar's other ones (task aa42794f).
    [Fact]
    public void Other_Deskbar_lines_are_never_folded_by_the_rule()
    {
        var (waiting, id) = Waiting();
        var board = waiting.Comment(id, TaskComment.DeskbarAuthor, "Resumed.", At(12), Guid.NewGuid()).Value
            .SetQuestionAside(id, Question, RepliedTasks.Note(Question), At(20), Guid.NewGuid())
            .RestoreQuestion(id, At(25));

        var comments = Get(board, id).Comments;

        Assert.True(comments.Single(c => c.Markdown == "Resumed.").Settled.HasNoValue);
        Assert.True(comments.Single(c => c.IsSetAsideNote).Settled.HasValue);
    }

    // Guards that lines already in tasks.json (the longer wording) fold too, and that only Deskbar's own lines count.
    [Fact]
    public void An_old_wording_Deskbar_note_is_a_set_aside_note_and_the_same_text_from_the_user_is_not()
    {
        const string old = "Deskbar set the question aside at 10:05: Claude is working on the task again after your reply.";

        Assert.True(new TaskComment(Guid.NewGuid(), TaskComment.DeskbarAuthor, T0, old).IsSetAsideNote);
        Assert.False(new TaskComment(Guid.NewGuid(), Maybe<string>.None, T0, old).IsSetAsideNote);
    }
}
