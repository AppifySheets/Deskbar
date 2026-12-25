using System.Diagnostics;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Monitoring;
using Xunit;

namespace Deskbar.Windows.Tests;

// SystemProcessList reads fields at fixed offsets, so its answers are held against what .NET and an opened process say.
public sealed class SystemProcessListTests
{
    [Fact]
    public void This_process_reads_as_dotnet_reads_it()
    {
        using var self = Process.GetCurrentProcess();
        var row = Assert.Single(SystemProcessList.Read(), r => r.ProcessId == Environment.ProcessId);

        Assert.Equal(self.ProcessName, row.Name);
        Assert.Equal(self.SessionId, row.SessionId);
        // To the tick: the stop guard ends a process only when this equals the time read off its handle.
        Assert.Equal(self.StartTime.ToFileTimeUtc(), row.Started.ToFileTime());
        // Memory moves between the two reads, so the size only has to be of the same order.
        self.Refresh();
        Assert.InRange(row.PrivateBytes, self.PrivateMemorySize64 / 4, self.PrivateMemorySize64 * 4);
    }

    // The case the class exists for: the session manager runs as SYSTEM and is protected, so Deskbar cannot open it.
    [Fact]
    public void A_process_of_another_account_has_a_start_time()
    {
        var smss = SystemProcessList.Read().First(r => r.Name.Equals("smss", StringComparison.OrdinalIgnoreCase));
        Assert.InRange(smss.Started, DateTimeOffset.Now.AddYears(-5), DateTimeOffset.Now);
    }

    [Fact]
    public void A_sample_has_a_start_time_for_every_process() =>
        Assert.All(new ProcessMemory().Sample(), sample => Assert.NotNull(sample.Started));

    [Fact]
    public void The_command_line_asked_with_fewer_rights_is_the_one_read_from_memory()
    {
        var line = ProcessCommandLine.TryReadLimited((uint)Environment.ProcessId);
        Assert.NotNull(line);
        Assert.Equal(ProcessCommandLine.TryRead((uint)Environment.ProcessId), line);
    }

    [Fact]
    public void A_process_of_ours_may_be_ended() =>
        Assert.True(new ProcessMemory().EndBlockOf(Sampled(p => p.ProcessId == Environment.ProcessId)).HasNoValue);

    // The session manager is protected and runs with the services, so its block is Service, unless the tests run in the
    // services' own session (a runner installed as a service), where the session says nothing.
    [Fact]
    public void A_protected_system_process_is_blocked_as_a_service()
    {
        using var self = Process.GetCurrentProcess();
        var smss = Sampled(p => p.Name.Equals("smss", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(self.SessionId == 0 ? EndBlock.MoreRights : EndBlock.Service, new ProcessMemory().EndBlockOf(smss).Value);
    }

    static ProcessSample Sampled(Func<ProcessSample, bool> which) => new ProcessMemory().Sample().First(which);
}
