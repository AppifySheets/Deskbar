using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Windows.Tests;

// What `task health` answers from (Deskbar-reports #37, ClaudeSessions.Health.cs).
public partial class ClaudeSessionsTests
{
    static HealthFacts FreshHealthOf(Rig rig)
    {
        var asked = rig.Sessions!.FreshHealth();
        // The process look runs on the pool, so the virtual clock is moved on until the answer has crossed back.
        SpinWait.SpinUntil(() =>
        {
            rig.Run(Seconds(0.01));
            return asked.IsCompleted;
        }, Seconds(5));
        return asked.Result;
    }

    [Fact]
    public void Health_reads_the_list_afresh_and_falls_back_to_the_last_one()
    {
        using var rig = new Rig();
        var (taskId, sessionId) = rig.Running("check the data");
        rig.Begin();
        rig.RunTo(Seconds(1));
        var reads = rig.Cli.Reads.Count;

        var fresh = FreshHealthOf(rig);

        Assert.Equal(reads + 1, rig.Cli.Reads.Count);
        Assert.True(fresh.Stale.HasNoValue);
        Assert.True(fresh.Processes.HasValue);
        Assert.Equal(sessionId, Assert.Single(fresh.Listed.Value).SessionId);
        Assert.Empty(fresh.Unlisted(taskId));

        Assert.EndsWith("it was not read again for this answer", rig.Sessions!.PolledHealth().Stale.Value);

        rig.Cli.Agents = () => Result.Failure<string>("claude took too long");
        var stale = FreshHealthOf(rig);

        Assert.Contains("claude took too long", stale.Stale.Value);
        Assert.Equal(sessionId, Assert.Single(stale.Listed.Value).SessionId);
    }
}
