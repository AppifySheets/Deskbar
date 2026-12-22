using System.IO;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// A recurring task's next run takes over from the last one (Deskbar task 91dbb922, ClaudeSessions.EndRun.cs): what is ended,
// how, and what its last sign of life is.
public partial class ClaudeSessionsTests
{
    static Result? EndRunOf(Rig rig, Guid taskId)
    {
        Result? answer = null;
        rig.Sessions!.EndRun(rig.Task(taskId)).Subscribe(result => answer = result);
        // EndSession answers through a task, whose end reaches the virtual clock from the pool: moved on until it has.
        SpinWait.SpinUntil(() =>
        {
            rig.Run(Seconds(0.01));
            return answer is not null;
        }, Seconds(5));
        return answer;
    }

    // The session is stopped and marked, so nothing brings it back, and the thread is left to the runner's one line.
    [Fact]
    public void EndRun_stops_and_marks_an_idle_background_session()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("check the data");
        rig.Begin();
        rig.RunTo(Seconds(1));

        var answer = EndRunOf(rig, taskId);

        Assert.True(answer!.Value.IsSuccess);
        Assert.Equal(["stop", sessionId[..8]], Assert.Single(rig.Cli.Stops).Arguments);
        Assert.True(Assert.Single(rig.Task(taskId).Sessions).EndedByUser);
        Assert.Empty(rig.Task(taskId).Comments);
    }

    // The user's own window (VS Code, a terminal) leaves the task and is never stopped or killed.
    [Fact]
    public void EndRun_only_takes_an_interactive_session_off_the_task()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("check the data");
        rig.Cli.Listed[0] = rig.Cli.Listed[0] with { Kind = "interactive" };
        rig.Begin();
        rig.RunTo(Seconds(1));

        Assert.True(EndRunOf(rig, taskId)!.Value.IsSuccess);

        Assert.Empty(rig.Cli.Stops);
        Assert.True(Assert.Single(rig.Task(taskId).Sessions).EndedByUser);
        Assert.Equal(sessionId, rig.Task(taskId).Sessions[0].Id);
    }

    // A session on a server is ended there with an act that is answered; one that cannot be reached is not marked ended.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EndRun_asks_the_server_that_runs_the_session(bool reached)
    {
        using var rig = new Rig();
        var session = new TaskSession("11111111-aaaa", @"E:\repos\Work", rig.Clock.Now, Maybe<DateTimeOffset>.None) { Host = Guid.NewGuid() };
        var taskId = rig.Tasks.Create("check the data", Maybe<Guid>.None, session).Value.Id;
        rig.Begin();
        var asked = new List<string>();
        rig.Sessions!.AskHosted = (_, _, kind, _, _) =>
        {
            asked.Add(kind);
            return System.Threading.Tasks.Task.FromResult(reached
                ? Result.Success(new HostedActDone(Guid.NewGuid(), "", null))
                : Result.Failure<HostedActDone>("the other PC is not connected"));
        };
        rig.RunTo(Seconds(1));

        var answer = EndRunOf(rig, taskId);

        Assert.Equal([HostedActKind.End], asked);
        Assert.Equal(reached, answer!.Value.IsSuccess);
        Assert.Equal(reached, Assert.Single(rig.Task(taskId).Sessions).EndedByUser);
        Assert.Empty(rig.Cli.Stops);
    }

    [Fact]
    public void The_last_sign_is_the_transcripts_last_write_and_none_without_one()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("check the data");
        var (bare, _) = rig.Running("no transcript");
        rig.WriteTranscript(sessionId, @"E:\repos\Work", cutOff: false);
        var written = new DateTime(2026, 12, 22, 10, 6, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(ClaudeTranscript.PathOf(rig.Home, @"E:\repos\Work", sessionId), written);
        rig.Begin();

        Assert.Equal(new DateTimeOffset(written), rig.Sessions!.LastSignOf(rig.Task(taskId)).Value);
        Assert.False(rig.Sessions.LastSignOf(rig.Task(bare)).HasValue);
    }
}
