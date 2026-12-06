using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// The keeper's rule (task 21fa2d8a, ManagerKeeper in Core): the stored manager kept running so the phone always has it.
public class ManagerKeeperTests
{
    static readonly DateOnly today = new(2026, 12, 6);
    static readonly DateTimeOffset now = new(2026, 12, 6, 14, 0, 0, TimeSpan.Zero);
    const string Id = "aaaaaaaa-1111-2222-3333-444444444444";
    const string Other = "bbbbbbbb-1111-2222-3333-444444444444";

    static ClaudeAgent Agent(string id, bool busy = false, string folder = @"C:\state\manager") =>
        new(id, id[..8], folder, true, busy, ManagerSession.Name);

    static bool InFolder(ClaudeAgent agent) => ManagerSession.IsManager(agent.Folder, @"C:\state\manager", path => path);

    static ManagerKeepStep Plan(IReadOnlyCollection<ClaudeAgent> listed, DateOnly? day = null, bool transcript = true,
        Maybe<DateTimeOffset> lastTried = default, Maybe<double> memory = default) =>
        ManagerKeeper.Plan(new ManagerRecord(Id, day ?? today), today, listed, _ => transcript, InFolder, now, lastTried, memory);

    [Fact]
    public void Plan_leaves_a_running_manager_alone()
    {
        Assert.IsType<ManagerKeepStep.Nothing>(Plan([Agent(Id)]));
        Assert.IsType<ManagerKeepStep.Nothing>(Plan([Agent(Id, busy: true)]));
    }

    [Fact]
    public void Plan_resumes_the_manager_the_daemon_retired() =>
        Assert.Equal(new ManagerKeepStep.Resume(Id), Plan([]));

    // The day never turns over here: yesterday's manager comes back, and only the user's click or message starts today's.
    [Fact]
    public void Plan_resumes_yesterdays_manager_rather_than_starting_one() =>
        Assert.Equal(new ManagerKeepStep.Resume(Id), Plan([], day: today.AddDays(-1)));

    // Kept past yesterday it would grow uncompacted (ManagerCompaction covers today's only): the next click starts one.
    [Fact]
    public void Plan_leaves_a_manager_older_than_yesterdays_alone() =>
        Assert.IsType<ManagerKeepStep.Nothing>(Plan([], day: today.AddDays(-2)));

    // Claude Code lists an ended background session with no process (task 7e59e27c): that runs nothing, so it is resumed.
    [Fact]
    public void Plan_resumes_a_manager_listed_without_a_process() =>
        Assert.Equal(new ManagerKeepStep.Resume(Id), Plan([Agent(Id) with { HasProcess = false }]));

    [Fact]
    public void Plan_does_nothing_when_the_conversation_is_gone() =>
        Assert.IsType<ManagerKeepStep.Nothing>(Plan([], transcript: false));

    // A manager in the folder whose id was never stored: something runs, the click claims it, the keeper waits.
    [Fact]
    public void Plan_leaves_an_unclaimed_manager_in_the_folder_alone() =>
        Assert.IsType<ManagerKeepStep.Nothing>(Plan([Agent(Other)]));

    // A task's session elsewhere is not a manager.
    [Fact]
    public void Plan_resumes_beside_sessions_in_other_folders() =>
        Assert.Equal(new ManagerKeepStep.Resume(Id), Plan([Agent(Other, folder: @"E:\repos\app")]));

    [Fact]
    public void Plan_waits_ten_minutes_after_its_last_resume()
    {
        Assert.IsType<ManagerKeepStep.Nothing>(Plan([], lastTried: now - TimeSpan.FromMinutes(9)));
        Assert.Equal(new ManagerKeepStep.Resume(Id), Plan([], lastTried: now - ManagerKeeper.Retry));
    }

    // The daemon retires idle sessions under memory pressure; the keeper does not fight it.
    [Fact]
    public void Plan_leaves_the_manager_down_while_memory_is_short()
    {
        Assert.IsType<ManagerKeepStep.Nothing>(Plan([], memory: 90.0));
        Assert.Equal(new ManagerKeepStep.Resume(Id), Plan([], memory: 89.9));
    }
}
