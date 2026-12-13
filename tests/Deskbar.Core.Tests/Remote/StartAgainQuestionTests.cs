using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Remote;

// The start-again question after a hosted session's silent end (Deskbar task 6841a606): its buttons obey the answer
// options' limits whatever the server is called, and only its own two buttons are read as a choice.
public class StartAgainQuestionTests
{
    sealed class MemoryTaskStore : ITaskStore
    {
        public Result<TaskBoard> Load() => TaskBoard.Empty;

        public Result Save(TaskBoard board) => Result.Success();
    }

    [Fact]
    public void The_buttons_name_the_server_and_pass_the_options_check()
    {
        var options = StartAgainQuestion.Options("IT-PC094");

        Assert.Equal(["Start again on this PC", "Start again on IT-PC094"], options);
        Assert.True(AnswerOptions.Check(options).IsSuccess);
    }

    // A name that would make the button longer than an option may be says "the server" instead.
    [Fact]
    public void A_long_server_name_falls_back_to_the_server()
    {
        var options = StartAgainQuestion.Options(new string('x', 40));

        Assert.Equal("Start again on the server", options[1]);
        Assert.True(AnswerOptions.Check(options).IsSuccess);
    }

    [Fact]
    public void The_reason_goes_in_brackets_and_none_leaves_them_out()
    {
        Assert.Equal("This task's Claude session on A ended without a status line, question or comment of its own (exit 4). Start it again on this PC or on A?",
            StartAgainQuestion.Text("A", "exit 4."));
        Assert.Equal("This task's Claude session on A ended without a status line, question or comment of its own. Start it again on this PC or on A?",
            StartAgainQuestion.Text("A", Maybe<string>.None));
    }

    [Fact]
    public void Only_its_own_buttons_are_a_choice()
    {
        var service = new TaskService(new MemoryTaskStore(), () => DateTimeOffset.UnixEpoch);
        var task = service.AddNote("t", Maybe<Guid>.None).Value;
        Assert.True(service.Ask(task.Id, StartAgainQuestion.Text("A", Maybe<string>.None), options: StartAgainQuestion.Options("A")).IsSuccess);
        var asked = service.Board.Tasks.Single();

        Assert.Equal(StartAgainWhere.Here, StartAgainQuestion.Chosen(asked, "Start again on this PC").Value);
        Assert.Equal(StartAgainWhere.Server, StartAgainQuestion.Chosen(asked, "Start again on A").Value);
        Assert.False(StartAgainQuestion.Chosen(asked, "Something else").HasValue);
    }
}
