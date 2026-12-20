using Deskbar.Core.Remote;

namespace Deskbar.Core.Tests.Remote;

// A hosted session that stopped on the usage limit starts again by itself (Deskbar task 9c6fceac): when it is due, and the
// line that says when.
public class HostedLimitResumeTests
{
    static readonly DateTimeOffset Reset = new(2026, 12, 24, 2, 0, 0, TimeSpan.Zero);

    [Fact]
    public void It_is_due_only_after_the_reset_and_its_margin()
    {
        Assert.False(HostedLimitResume.Due(Reset, Reset, liftSeen: false));
        Assert.False(HostedLimitResume.Due(Reset, Reset + HostedLimitResume.AfterReset - TimeSpan.FromSeconds(1), liftSeen: false));
        Assert.True(HostedLimitResume.Due(Reset, Reset + HostedLimitResume.AfterReset, liftSeen: false));
    }

    // A lift seen on the server makes it due days before the reset.
    [Fact]
    public void A_lift_makes_it_due_at_once() =>
        Assert.True(HostedLimitResume.Due(Reset, Reset - TimeSpan.FromDays(4), liftSeen: true));

    [Fact]
    public void Its_line_names_the_machine_and_is_recognised()
    {
        var line = HostedLimitResume.Line("IT-PC094", Reset);

        Assert.StartsWith("Stopped on the usage limit on IT-PC094; starts again by itself at ", line);
        Assert.True(HostedLimitResume.IsLine(line));
        Assert.False(HostedLimitResume.IsLine("Ran on IT-PC094 and ended."));
        Assert.False(HostedLimitResume.IsLine(null));
    }
}
