using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tests;

// Petre: "my edge browsers are dancing, opening and closing". Measured on 2026-12-06: after Edge updated
// itself and restored its session, with one Edge window on each of six workspaces, the desktop circled
// Personal -> Services -> ecom -> contabo -> HRIS -> Deskbar -> Personal at 150-350ms a hop for 75 seconds,
// and every arrival's focus restore activated that desktop's Edge window. The bounce guard only knew the
// A -> B -> A shape, so a ring of six never tripped it. These tests hold the second shape, and hold that
// switching at a person's pace still restores focus.
public class DesktopRingTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeActivator activator = new();
    DateTimeOffset clock = new(2026, 12, 6, 9, 28, 28, TimeSpan.Zero);

    static WindowInfo Window(nint handle) =>
        new(new WindowHandle(handle), (int)handle, "msedge", @"C:\msedge.exe", $"page {handle}", @"""C:\msedge.exe""");

    // Six desktops, one browser window on each, each window already the one its desktop remembers.
    List<Guid> Started()
    {
        var ring = Enumerable.Range(1, 6).Select(i => desktops.Create($"Workspace {i}").Value.Id).ToList();
        desktops.CurrentDesktopId = ring[0];
        var windows = ring.Select((desktop, i) => (desktop, window: Window(0x100 + i))).ToList();
        monitor.InitialWindows.AddRange(windows.Select(w => w.window));
        windows.ForEach(w => desktops.WindowPlacements[w.window.Handle] = w.desktop);

        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), new FakeStore(),
            clock: () => clock, activator: activator);
        Assert.True(manager.Start().IsSuccess);
        // Focus each window once, so every desktop's ledger names its own window.
        windows.ForEach(w => monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Activated, w.window)));
        clock += TimeSpan.FromSeconds(10);
        activator.Activated.Clear();
        return ring;
    }

    void ArriveAt(Guid desktop, TimeSpan after)
    {
        clock += after;
        desktops.CurrentDesktopId = desktop;
        desktops.CurrentChangedSubject.OnNext(desktop);
    }

    [Fact]
    public void A_ring_of_six_desktops_stops_the_focus_restore_once_four_arrivals_land_inside_a_second()
    {
        var ring = Started();

        // Five laps at 200ms a hop, six seconds in all, so the ring runs well past the first two-second cool-down
        // as the 75-second one in the trace did.
        Enumerable.Range(1, 30).ToList().ForEach(hop => ArriveAt(ring[hop % ring.Count], TimeSpan.FromMilliseconds(200)));

        // The first three arrivals restore focus as usual; from the fourth on, the app stops feeding the ring.
        Assert.Equal(3, activator.Activated.Count);
    }

    // The trace's hops ran from 150 to 350ms. Three 350ms hops span more than the one-second window, so once a
    // ring is caught it must stay caught while it slows down, or each slow stretch hands it a restore to feed on.
    [Fact]
    public void A_caught_ring_stays_ignored_when_its_hops_slow_down()
    {
        var ring = Started();
        Enumerable.Range(1, 6).ToList().ForEach(hop => ArriveAt(ring[hop % ring.Count], TimeSpan.FromMilliseconds(200)));
        activator.Activated.Clear();

        Enumerable.Range(1, 18).ToList().ForEach(hop => ArriveAt(ring[hop % ring.Count], TimeSpan.FromMilliseconds(350)));

        Assert.Empty(activator.Activated);
    }

    [Fact]
    public void Switching_round_the_same_desktops_at_a_persons_pace_keeps_restoring_focus()
    {
        var ring = Started();

        // 400ms a hop, the fastest deliberate switching the trace that set the guard ever showed.
        Enumerable.Range(1, 12).ToList().ForEach(hop => ArriveAt(ring[hop % ring.Count], TimeSpan.FromMilliseconds(400)));

        Assert.Equal(12, activator.Activated.Count);
    }

    [Fact]
    public void Once_the_ring_has_settled_the_next_arrival_restores_focus_again()
    {
        var ring = Started();
        Enumerable.Range(1, 6).ToList().ForEach(hop => ArriveAt(ring[hop % ring.Count], TimeSpan.FromMilliseconds(200)));
        activator.Activated.Clear();

        // Past the two-second cool-down, and the ring's arrivals have aged out of its one-second window.
        ArriveAt(ring[1], TimeSpan.FromSeconds(3));

        Assert.Single(activator.Activated);
    }
}
