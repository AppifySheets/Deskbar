using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The manager's own question to the user (task 61e4d143, ManagerQuestion): the pure rules. RemoteControl stores what these
// return; its tests cover the pipe forms and the hook.
public class ManagerQuestionTests
{
    const string Id = "aaaaaaaa-1111-2222-3333-444444444444";
    static readonly DateOnly today = new(2026, 11, 25);
    static readonly DateTimeOffset at = new(2026, 11, 25, 9, 30, 0, TimeSpan.Zero);

    static ManagerRecord Record(string? question = null) => new(Id, today, Question: question, AskedAt: question is null ? null : at);

    static Maybe<ManagerRecord> Stored(string? question = null) => Record(question);

    [Fact]
    public void Ask_stores_the_trimmed_question_and_when_it_was_asked()
    {
        var kept = ManagerQuestion.Ask(Stored(), "  Which comes first?\n", at).Value;

        Assert.Equal("Which comes first?", kept.Question);
        Assert.Equal(at, kept.AskedAt);
        Assert.Equal(Id, kept.SessionId);
    }

    [Fact]
    public void A_second_ask_replaces_the_first()
    {
        var kept = ManagerQuestion.Ask(Stored("old"), "new", at.AddMinutes(5)).Value;

        Assert.Equal("new", kept.Question);
        Assert.Equal(at.AddMinutes(5), kept.AskedAt);
    }

    [Fact]
    public void A_question_over_the_limit_is_cut_with_an_ellipsis()
    {
        var kept = ManagerQuestion.Ask(Stored(), new string('x', ManagerQuestion.MaxLength + 500), at).Value;

        Assert.Equal(ManagerQuestion.MaxLength, kept.Question!.Length);
        Assert.EndsWith("…", kept.Question);
    }

    [Fact]
    public void A_question_at_the_limit_is_kept_whole() =>
        Assert.Equal(ManagerQuestion.MaxLength, ManagerQuestion.Ask(Stored(), new string('x', ManagerQuestion.MaxLength), at).Value.Question!.Length);

    [Fact]
    public void Ask_without_a_manager_on_record_fails() =>
        Assert.Equal(ManagerQuestion.NoManager, ManagerQuestion.Ask(Maybe<ManagerRecord>.None, "x", at).Error);

    [Theory]
    [InlineData("")]
    [InlineData("   \n ")]
    public void A_blank_question_fails(string text) =>
        Assert.Equal(ManagerQuestion.Empty, ManagerQuestion.Ask(Stored("kept"), text, at).Error);

    [Fact]
    public void Answered_clears_the_question_and_its_time()
    {
        var kept = ManagerQuestion.Answered(Stored("open")).Value;

        Assert.Null(kept.Question);
        Assert.Null(kept.AskedAt);
        Assert.Equal(Id, kept.SessionId);
    }

    [Fact]
    public void Answered_without_a_manager_on_record_fails() =>
        Assert.Equal(ManagerQuestion.NoManager, ManagerQuestion.Answered(Maybe<ManagerRecord>.None).Error);

    [Fact]
    public void A_users_prompt_to_the_stored_session_clears_the_question()
    {
        var kept = ManagerQuestion.AfterPrompt(Stored("open"), Id, "yes, close it");

        Assert.True(kept.HasValue);
        Assert.Null(kept.Value.Question);
        Assert.Null(kept.Value.AskedAt);
    }

    [Theory]
    [InlineData("Deskbar wake. Since your last look:")]
    [InlineData("  \n Deskbar wake. Since your last look:")]
    // A wake wrapped in other text (the inbox road through the Stop hook was not measured; pre-PR review, finding 4).
    [InlineData("Stop hook feedback:\nDeskbar wake. Since your last look:")]
    public void A_deskbar_wake_leaves_the_question_open(string prompt) =>
        Assert.True(ManagerQuestion.AfterPrompt(Stored("open"), Id, prompt).HasNoValue);

    [Fact]
    public void A_prompt_to_another_session_leaves_the_question_open() =>
        Assert.True(ManagerQuestion.AfterPrompt(Stored("open"), "bbbbbbbb", "yes").HasNoValue);

    // The user's message marks the turn as their reply even with no question open (task 2c5de076): its end is an answer.
    [Fact]
    public void A_users_prompt_with_no_question_open_marks_the_turn_as_a_reply()
    {
        var kept = ManagerQuestion.AfterPrompt(Stored(), Id, "yes");

        Assert.True(kept.HasValue);
        Assert.True(kept.Value.Replying);
    }

    [Fact]
    public void A_second_users_prompt_while_replying_stores_nothing_new() =>
        Assert.True(ManagerQuestion.AfterPrompt(Record() with { Replying = true }, Id, "and also").HasNoValue);

    // --- the manager's answer (task 2c5de076) ---

    static ManagerRecord Replying() => Record() with { Replying = true };

    static ManagerRecord Answered(string answer = "Done.") => Record() with { Answer = answer, AnsweredAt = at };

    [Fact]
    public void A_users_prompt_reads_the_unread_answer()
    {
        var kept = ManagerQuestion.AfterPrompt(Answered(), Id, "thanks, next").Value;

        Assert.Null(kept.Answer);
        Assert.Null(kept.AnsweredAt);
        Assert.True(kept.Replying);
    }

    [Fact]
    public void A_deskbar_wake_leaves_the_unread_answer_and_is_no_reply()
    {
        var kept = ManagerQuestion.AfterPrompt(Answered() with { Replying = true }, Id, "Deskbar wake. Since your last look:").Value;

        Assert.Equal("Done.", kept.Answer);
        Assert.False(kept.Replying);
    }

    // The overview Deskbar asks a cleared manager for is not the user's message (Deskbar task a550456f): it must leave the
    // question open, and its turn's end is no answer to the user.
    [Fact]
    public void The_overview_deskbar_asks_for_is_not_the_users_message()
    {
        Assert.True(ManagerQuestion.AfterPrompt(Stored("open"), Id, ManagerSession.FirstMessage).HasNoValue);
        Assert.False(ManagerQuestion.AfterPrompt(Record() with { Replying = true }, Id, ManagerSession.FirstMessage).Value.Replying);
    }

    [Fact]
    public void The_end_of_a_reply_stores_its_first_line_and_when()
    {
        var kept = ManagerQuestion.AfterStop(Replying(), Id, "\n  Yes, it shows now.\n\nThe details: ...", false, at).Value;

        Assert.Equal("Yes, it shows now.", kept.Answer);
        Assert.Equal(at, kept.AnsweredAt);
        Assert.False(kept.Replying);
    }

    [Theory]
    [InlineData("## Where it stands", "Where it stands")]
    [InlineData("**No.** The Inbox shows nothing.", "No. The Inbox shows nothing.")]
    [InlineData("- first point", "first point")]
    [InlineData("> quoted", "quoted")]
    public void The_answer_drops_the_marks_the_line_cannot_draw(string reply, string shown) =>
        Assert.Equal(shown, ManagerQuestion.AfterStop(Replying(), Id, reply, false, at).Value.Answer);

    // Task fa99f981: the manager repeats a page message on its reply's first line for its terminal; the Inbox line shows the
    // answer under it, not the user's own words back.
    [Fact]
    public void The_answer_skips_the_echo_of_the_users_message() =>
        Assert.Equal("Rebased and pushed.", ManagerQuestion.AfterStop(Replying(), Id,
            $"{ManagerSession.EchoMarker} PR 599 needs rebasing\n\nRebased and pushed.\nMore.", false, at).Value.Answer);

    [Fact]
    public void A_long_first_line_is_cut()
    {
        var answer = ManagerQuestion.AfterStop(Replying(), Id, new string('a', 500), false, at).Value.Answer!;

        Assert.Equal(ManagerQuestion.AnswerLength, answer.Length);
        Assert.EndsWith("…", answer);
    }

    [Fact]
    public void A_reply_without_its_text_still_asks_to_be_read() =>
        Assert.Equal(ManagerQuestion.NoReplyText, ManagerQuestion.AfterStop(Replying(), Id, Maybe<string>.None, false, at).Value.Answer);

    [Fact]
    public void A_reply_written_with_the_window_in_front_stores_no_answer()
    {
        var kept = ManagerQuestion.AfterStop(Replying(), Id, "Yes.", true, at).Value;

        Assert.Null(kept.Answer);
        Assert.False(kept.Replying);
    }

    [Fact]
    public void The_end_of_a_turn_that_was_no_reply_stores_nothing() =>
        Assert.True(ManagerQuestion.AfterStop(Stored(), Id, "Nothing needs the user.", false, at).HasNoValue);

    [Fact]
    public void The_end_of_another_sessions_turn_stores_nothing() =>
        Assert.True(ManagerQuestion.AfterStop(Replying(), "bbbbbbbb", "Yes.", false, at).HasNoValue);

    [Fact]
    public void Seeing_the_manager_reads_the_answer_and_keeps_the_question()
    {
        var kept = ManagerQuestion.Seen(Answered() with { Question = "Which first?", AskedAt = at }).Value;

        Assert.Null(kept.Answer);
        Assert.Equal("Which first?", kept.Question);
    }

    [Fact]
    public void Seeing_the_manager_with_nothing_unread_stores_nothing() =>
        Assert.True(ManagerQuestion.Seen(Stored("open")).HasNoValue);

    [Fact]
    public void A_prompt_with_no_text_still_counts_as_the_users_reply() =>
        Assert.True(ManagerQuestion.AfterPrompt(Stored("open"), Id, Maybe<string>.None).HasValue);

    [Fact]
    public void Record_equality_covers_the_question_and_when_it_was_asked()
    {
        Assert.Equal(Record("q"), Record("q"));
        Assert.NotEqual(Record("q"), Record("other"));
        Assert.NotEqual(Record("q"), Record("q") with { AskedAt = at.AddHours(1) });
        Assert.NotEqual(Record("q"), Record());
        Assert.NotEqual(Record(), Record() with { Replying = true });
        Assert.NotEqual(Record(), Answered());
        Assert.NotEqual(Answered(), Answered() with { AnsweredAt = at.AddHours(1) });
    }

    // --- a question that sends the user to a task (task 189617bf, ManagerQuestion.SettledOnTask) ---

    static readonly Guid Investigation = new("f95d0280-9329-46de-ad1b-654ccbb2e1ed");

    static TaskItem Investigating(TaskStatus status = TaskStatus.WaitingOnYou, params TaskComment[] comments) =>
        new(Investigation, "Memory 03:41: a command stopped for low memory", Maybe<Guid>.None, status, "", Maybe<string>.None,
            at.AddHours(-1), at.AddHours(-1), at.AddHours(-1), [], comments);

    static TaskComment UserSays(DateTimeOffset when, string text = "cap wsl memory") => new(Guid.NewGuid(), Maybe<string>.None, when, text);

    static ManagerRecord Tied() => ManagerQuestion.Ask(Stored(), "Memory is at 89%. Options on f95d0280.", at, Investigation).Value;

    [Fact]
    public void Ask_with_a_task_ties_the_question_to_it() =>
        Assert.Equal(Investigation, Tied().QuestionTask);

    [Fact]
    public void A_later_ask_without_a_task_unties_the_question() =>
        Assert.Null(ManagerQuestion.Ask(Tied(), "Which first?", at.AddMinutes(1)).Value.QuestionTask);

    [Fact]
    public void The_users_reply_on_the_task_after_the_ask_clears_the_question()
    {
        // Petre's case: the line sent him to the memory task, he answered there, and the line stayed for six hours.
        var kept = ManagerQuestion.SettledOnTask(Tied(), new TaskBoard([Investigating(comments: UserSays(at.AddHours(5)))])).Value;

        Assert.Null(kept.Question);
        Assert.Null(kept.AskedAt);
        Assert.Null(kept.QuestionTask);
    }

    [Fact]
    public void The_managers_relay_of_the_user_on_the_task_clears_it_too() =>
        Assert.True(ManagerQuestion.SettledOnTask(Tied(), new TaskBoard([Investigating(comments:
            new TaskComment(Guid.NewGuid(), Maybe<string>.From(TaskComment.ManagerAuthor), at.AddMinutes(3), $"{ManagerSession.QuoteMarker} do it"))])).HasValue);

    [Fact]
    public void A_reply_from_before_the_ask_leaves_the_question_open() =>
        Assert.True(ManagerQuestion.SettledOnTask(Tied(), new TaskBoard([Investigating(comments: UserSays(at.AddMinutes(-1)))])).HasNoValue);

    [Fact]
    public void Sessions_deskbar_and_the_managers_own_words_on_the_task_leave_it_open()
    {
        var board = new TaskBoard([Investigating(comments:
        [
            new TaskComment(Guid.NewGuid(), Maybe<string>.From("9576d353-3d68-499b-b363-9ddb3ec113b8"), at.AddMinutes(1), "Memory is at 89%"),
            new TaskComment(Guid.NewGuid(), Maybe<string>.From(TaskComment.DeskbarAuthor), at.AddMinutes(2), "Tripped again at 04:11"),
            new TaskComment(Guid.NewGuid(), Maybe<string>.From(TaskComment.ManagerAuthor), at.AddMinutes(3), "Please look at this"),
            UserSays(at.AddMinutes(4), "another session's task comment by id") with { FromClaude = true },
        ])]);

        Assert.True(ManagerQuestion.SettledOnTask(Tied(), board).HasNoValue);
    }

    [Fact]
    public void A_closed_or_deleted_task_clears_the_question()
    {
        Assert.True(ManagerQuestion.SettledOnTask(Tied(), new TaskBoard([Investigating(TaskStatus.Closed)])).HasValue);
        Assert.True(ManagerQuestion.SettledOnTask(Tied(), new TaskBoard([])).HasValue);
    }

    // The task's question settled with no comment of the user's (its session's `task answered`, a reply typed in its
    // terminal), or answered before the manager asked: the task is back at work and asks nothing.
    [Theory]
    [InlineData(TaskStatus.InProgress)]
    [InlineData(TaskStatus.Backlog)]
    public void A_task_that_no_longer_waits_on_the_user_clears_the_question(TaskStatus status) =>
        Assert.True(ManagerQuestion.SettledOnTask(Tied(), new TaskBoard([Investigating(status)])).HasValue);

    [Fact]
    public void A_done_task_alone_leaves_the_question_open() =>
        // The memory alert's "freed it" ending is sent for a finished investigation: the line is how the user hears of it.
        Assert.True(ManagerQuestion.SettledOnTask(Tied(), new TaskBoard([Investigating(TaskStatus.Done)])).HasNoValue);

    [Fact]
    public void A_question_tied_to_no_task_is_never_settled_by_the_board() =>
        Assert.True(ManagerQuestion.SettledOnTask(Record("open"), new TaskBoard([])).HasNoValue);

    [Fact]
    public void Answering_the_manager_unties_the_question_as_well() =>
        Assert.Null(ManagerQuestion.Answered(Tied()).Value.QuestionTask);

    [Fact]
    public void Record_equality_covers_the_task_the_question_is_about() =>
        Assert.NotEqual(Record("q"), Record("q") with { QuestionTask = Investigation });
}
