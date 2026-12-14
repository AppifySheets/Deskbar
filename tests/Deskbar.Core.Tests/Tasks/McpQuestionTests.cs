using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;
// System.Threading.Tasks (an implicit using) has a TaskStatus too; the alias says which one this file means.
using TaskStatus = Deskbar.Core.Tasks.TaskStatus;

namespace Deskbar.Core.Tests.Tasks;

// The MCP servers' question Deskbar asks on a task whose session waits at its start (Deskbar task e0324eb0): known by its
// opening and its two buttons, so a click on them is Deskbar's to carry out and any other answer stays a comment.
public class McpQuestionTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 13, 18, 0, 0, TimeSpan.Zero);

    static TaskItem Waiting(string question, IReadOnlyList<string> options) =>
        new TaskItem(Guid.NewGuid(), "Something", Maybe<Guid>.None, TaskStatus.WaitingOnYou, "", Maybe<string>.None,
            Now.AddHours(-2), Now.AddHours(-1), Now.AddHours(-2), [], [])
        { Question = question, QuestionOptions = options };

    [Fact]
    public void Its_buttons_obey_the_answer_options_limits() =>
        Assert.True(AnswerOptions.Check(McpQuestion.Options).IsSuccess);

    [Fact]
    public void The_question_names_the_servers_and_the_folder()
    {
        var text = McpQuestion.Text(@"D:\repos\X", ["serena", "grafana"]);
        Assert.Contains("serena, grafana", text);
        Assert.Contains(@"D:\repos\X\.mcp.json", text);
    }

    [Fact]
    public void Use_them_and_start_without_them_are_its_answers()
    {
        var task = Waiting(McpQuestion.Text(@"D:\repos\X", ["serena"]), McpQuestion.Options);
        Assert.True(McpQuestion.Asks(task));
        Assert.Equal(Maybe.From(McpAnswer.Everything), McpQuestion.Chosen(task, McpQuestion.UseOption));
        Assert.Equal(Maybe.From(McpAnswer.Nothing), McpQuestion.Chosen(task, McpQuestion.WithoutOption));
        Assert.True(McpQuestion.Chosen(task, "Something else").HasNoValue);
    }

    [Fact]
    public void The_hosted_question_is_the_same_question() =>
        Assert.True(McpQuestion.Asks(Waiting(McpQuestion.HostedText("IT-PC094"), McpQuestion.Options)));

    [Fact]
    public void A_sessions_own_question_with_the_same_buttons_is_not_it()
    {
        var task = Waiting("Should I use the MCP servers?", McpQuestion.Options);
        Assert.False(McpQuestion.Asks(task));
        Assert.True(McpQuestion.Chosen(task, McpQuestion.UseOption).HasNoValue);
    }

    [Fact]
    public void A_task_no_longer_waiting_is_not_asked() =>
        Assert.False(McpQuestion.Asks(Waiting(McpQuestion.HostedText("X"), McpQuestion.Options) with { Status = TaskStatus.InProgress }));
}
