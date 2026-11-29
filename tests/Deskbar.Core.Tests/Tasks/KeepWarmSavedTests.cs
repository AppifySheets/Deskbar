using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// Keep-warm's state across a restart (task c7626c04, review of the branch; KeepWarmSaved): the window's spend, each
// session's measurement and miss, and a resumed round under way come back, so a restart grants no fresh budget and the
// session it cut is stopped.
public sealed class KeepWarmSavedTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-keepwarm-saved-" + Guid.NewGuid().ToString("N"));

    string FilePath => Path.Combine(folder, KeepWarmSaved.FileName);

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    [Fact]
    public void The_state_comes_back_as_it_was_written()
    {
        var task = Guid.NewGuid();
        var saved = new KeepWarmSaved(
            [new KeepWarmRound(task, "s1", Now.AddHours(-1), 0.15), new KeepWarmRound(task, "s1", Now.AddMinutes(-10), 0.02)],
            new Dictionary<string, long> { ["s1"] = 1_800 },
            new Dictionary<string, DateTimeOffset> { ["s2"] = Now.AddMinutes(-30) },
            new KeepWarmSaved.Round(task, "s1", "abcd1234", @"E:\repos\X", Now.AddMinutes(-1)));

        Assert.True(saved.Write(FilePath, Now).IsSuccess);
        var read = KeepWarmSaved.Read(FilePath);

        Assert.Equal(saved.Rounds, read.Rounds);
        Assert.Equal(1_800, read.Measured["s1"]);
        Assert.Equal(Now.AddMinutes(-30), read.Missed["s2"]);
        Assert.Equal(saved.InFlight, read.InFlight);
        // The window's spend is what the budget reads, so a restart does not hand out a fresh one.
        Assert.Equal(0.17, KeepWarm.Spent(read.Rounds, Now.AddHours(-5)), 9);
    }

    [Fact]
    public void Old_rounds_are_left_out()
    {
        var old = new KeepWarmRound(Guid.NewGuid(), "s1", Now - KeepWarmSaved.KeptFor - TimeSpan.FromMinutes(1), 1);
        var recent = new KeepWarmRound(Guid.NewGuid(), "s1", Now.AddHours(-1), 1);
        new KeepWarmSaved([old, recent], new Dictionary<string, long>(), new Dictionary<string, DateTimeOffset>(), null).Write(FilePath, Now);

        Assert.Equal([recent], KeepWarmSaved.Read(FilePath).Rounds);
    }

    [Fact]
    public void A_missing_or_broken_file_is_an_empty_state()
    {
        Assert.Same(KeepWarmSaved.Empty, KeepWarmSaved.Read(FilePath));
        Directory.CreateDirectory(folder);
        File.WriteAllText(FilePath, "{ not json");

        Assert.Empty(KeepWarmSaved.Read(FilePath).Rounds);
        Assert.Null(KeepWarmSaved.Read(FilePath).InFlight);
    }

    // A session that was mid-round at the restart: its Stop and its waiter are the round's while Deskbar stops it.
    [Fact]
    public void A_marked_turn_after_a_restart_is_a_rounds_turn_and_holds_its_waiter()
    {
        var desk = new KeepWarmDesk();

        desk.MarkTurn("s1", resumed: true);

        Assert.True(desk.InTurn("s1"));
        Assert.True(desk.HoldsWaiter("s1"));
    }
}
