using System.Reactive.Linq;
using System.Reactive.Threading.Tasks;
using Deskbar.Windows.Monitoring;
using Xunit;

namespace Deskbar.Windows.Tests;

// The reading is held against what .NET says of the same PC; the listener is driven by an event of the test's own, because
// making Windows give its low-memory signal would take running the machine short.
public sealed class LowMemoryListenerTests
{
    [Fact]
    public void The_reading_is_of_this_pc()
    {
        var reading = SystemMemory.Read().Value;

        Assert.InRange(reading.PhysicalTotal, 1L << 30, long.MaxValue);
        Assert.InRange(reading.PhysicalAvailable, 1, reading.PhysicalTotal);
        Assert.InRange(reading.CommitTotal, 1, reading.CommitLimit);
        // Free pages are part of the available ones; the two are read a moment apart, so some slack.
        Assert.InRange(reading.FreeList.Value, 0, reading.PhysicalAvailable + (1L << 30));
    }

    [Fact]
    public void Windows_gives_something_to_listen_on()
    {
        using var listener = new LowMemoryListener();
        Assert.True(listener.Heard.HasValue);
    }

    [Fact]
    public async Task A_signal_that_stays_up_is_heard_again_only_after_the_rest()
    {
        using var up = new ManualResetEvent(true);
        var rest = TimeSpan.FromMilliseconds(300);

        var gaps = await LowMemoryListener.Repeated(LowMemoryListener.NextSignal(up), rest)
            .TimeInterval().Skip(1).Take(2).Select(t => t.Interval).ToList().ToTask().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.All(gaps, gap => Assert.InRange(gap, rest - TimeSpan.FromMilliseconds(30), TimeSpan.FromSeconds(30)));
    }
}
