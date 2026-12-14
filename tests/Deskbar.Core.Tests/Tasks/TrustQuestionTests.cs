using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The folder trust question Deskbar asks on a task whose session waits at its start (Deskbar task 9b507251): known by its
// opening and the terminal's two choices, so a click on them is Deskbar's to carry out and any other answer stays a comment.
public class TrustQuestionTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 15, 10, 0, 0, TimeSpan.Zero);

    static TaskItem Waiting(string question, IReadOnlyList<string> options) =>
        new TaskItem(Guid.NewGuid(), "Something", Maybe<Guid>.None, TaskStatus.WaitingOnYou, "", Maybe<string>.None,
            Now.AddHours(-2), Now.AddHours(-1), Now.AddHours(-2), [], [])
        { Question = question, QuestionOptions = options };

    [Fact]
    public void Its_buttons_obey_the_answer_options_limits() =>
        Assert.True(AnswerOptions.Check(TrustQuestion.Options).IsSuccess);

    [Fact]
    public void The_question_names_the_folder() =>
        Assert.Contains(@"D:\repos\X", TrustQuestion.Text(@"D:\repos\X"));

    [Fact]
    public void Trust_and_exit_are_its_answers()
    {
        var task = Waiting(TrustQuestion.Text(@"D:\repos\X"), TrustQuestion.Options);
        Assert.True(TrustQuestion.Asks(task));
        Assert.Equal(Maybe.From(true), TrustQuestion.Chosen(task, TrustQuestion.TrustOption));
        Assert.Equal(Maybe.From(false), TrustQuestion.Chosen(task, TrustQuestion.ExitOption));
        Assert.True(TrustQuestion.Chosen(task, "Something else").HasNoValue);
    }

    [Fact]
    public void The_hosted_question_is_the_same_question() =>
        Assert.True(TrustQuestion.Asks(Waiting(TrustQuestion.HostedText("IT-PC094"), TrustQuestion.Options)));

    [Fact]
    public void It_is_not_the_mcp_question_and_the_mcp_question_is_not_it()
    {
        var trust = Waiting(TrustQuestion.Text(@"D:\repos\X"), TrustQuestion.Options);
        var mcp = Waiting(McpQuestion.Text(@"D:\repos\X", ["serena"]), McpQuestion.Options);
        Assert.False(McpQuestion.Asks(trust));
        Assert.False(TrustQuestion.Asks(mcp));
        Assert.True(McpQuestion.Chosen(trust, TrustQuestion.TrustOption).HasNoValue);
    }

    [Fact]
    public void A_sessions_own_question_with_the_same_buttons_is_not_it() =>
        Assert.True(TrustQuestion.Chosen(Waiting("Do you trust me?", TrustQuestion.Options), TrustQuestion.TrustOption).HasNoValue);

    [Fact]
    public void A_task_no_longer_waiting_is_not_asked() =>
        Assert.False(TrustQuestion.Asks(Waiting(TrustQuestion.HostedText("X"), TrustQuestion.Options) with { Status = TaskStatus.InProgress }));
}
