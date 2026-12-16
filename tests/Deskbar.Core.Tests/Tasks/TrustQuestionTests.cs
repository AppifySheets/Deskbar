using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The folder trust question Deskbar asks on a task whose start was refused as untrusted (Deskbar task 9b507251): known by
// its opening and its two buttons, and carrying its folder on its second line, so a click is Deskbar's to carry out after a
// restart too and any other answer stays a comment.
public class TrustQuestionTests
{
    const string Folder = @"D:\repos\X";
    const string Refusal = @"Workspace not trusted. Run `claude` in D:\repos\X once and accept the trust prompt, then retry.";
    static readonly DateTimeOffset Now = new(2026, 12, 16, 18, 0, 0, TimeSpan.Zero);

    static TaskItem Waiting(string question, IReadOnlyList<string> options) =>
        new TaskItem(Guid.NewGuid(), "Something", Maybe<Guid>.None, TaskStatus.WaitingOnYou, "", Maybe<string>.None,
            Now.AddHours(-2), Now.AddHours(-1), Now.AddHours(-2), [], [])
        { Question = question, QuestionOptions = options };

    [Fact]
    public void Its_buttons_obey_the_answer_options_limits() =>
        Assert.True(AnswerOptions.Check(TrustQuestion.Options).IsSuccess);

    [Fact]
    public void The_question_carries_claudes_words_and_its_folder()
    {
        var task = Waiting(TrustQuestion.Text(Folder, Refusal), TrustQuestion.Options);
        Assert.Contains(Refusal, task.Question.Value);
        Assert.Equal(Maybe.From(Folder), TrustQuestion.FolderOf(task));
    }

    [Fact]
    public void Yes_and_no_are_its_answers()
    {
        var task = Waiting(TrustQuestion.Text(Folder, Refusal), TrustQuestion.Options);
        Assert.True(TrustQuestion.Asks(task));
        Assert.Equal(Maybe.From(true), TrustQuestion.Chosen(task, TrustQuestion.TrustOption));
        Assert.Equal(Maybe.From(false), TrustQuestion.Chosen(task, TrustQuestion.NoOption));
        Assert.True(TrustQuestion.Chosen(task, "Something else").HasNoValue);
    }

    [Fact]
    public void The_same_words_with_other_buttons_are_not_it()
    {
        var task = Waiting(TrustQuestion.Text(Folder, Refusal), ["Yes", "No"]);
        Assert.False(TrustQuestion.Asks(task));
        Assert.True(TrustQuestion.FolderOf(task).HasNoValue);
        Assert.True(TrustQuestion.Chosen(task, "Yes").HasNoValue);
    }

    [Fact]
    public void Another_question_with_its_buttons_is_not_it() =>
        Assert.False(TrustQuestion.Asks(Waiting("Merge PR 512", TrustQuestion.Options)));
}
