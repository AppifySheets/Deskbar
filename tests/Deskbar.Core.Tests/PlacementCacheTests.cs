using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tests;

// Petre: "when activating a bar in deskbar, it takes a little while to activate", "can you make it
// instantaneous?" The desktop itself switched within 10ms of the click; what lagged was the bar's rebuild,
// and the trace put most of it in the overview query: one IsPinned and one DesktopOf per window, both
// cross-process COM calls into Explorer, 70 of them per rebuild and two rebuilds per switch. Measured at
// 14ms to 488ms for the IsPinned half alone, slowest right after a switch, when Explorer is busiest.
//
// A switch moves no window, so the answers from a moment ago are still right. PlacementCache remembers
// each window's answers for a short while and forgets them the moment this app itself moves, pins or
// unpins the window. Anything another program does to a window shows up after the memory lapses, which
// is the one trade this makes and why the memory is short.
public class PlacementCacheTests
{
    readonly CountingDesktops os = new();
    DateTimeOffset now = new(2026, 11, 2, 17, 0, 0, TimeSpan.Zero);
    static readonly TimeSpan Ttl = TimeSpan.FromSeconds(2);

    // Refreshes of the desktop list are held here instead of running on the thread pool, so a test says when
    // one runs and can tell "asked on the caller's thread" from "asked in the background".
    readonly List<Action> background = [];

    PlacementCache Cache() => new(os, Ttl, () => now, background.Add);

    // Runs every held background job, including any a job queues while it runs.
    void RunBackground()
    {
        while (background.Count > 0)
        {
            var next = background[0];
            background.RemoveAt(0);
            next();
        }
    }

    readonly WindowHandle window = new(0x1234);
    readonly Guid desktop = Guid.NewGuid();

    [Fact]
    public void A_second_desktop_lookup_within_the_memory_does_not_ask_the_os_again()
    {
        os.Inner.WindowPlacements[window] = desktop;
        var cache = Cache();

        Assert.Equal(desktop, cache.DesktopOf(window).Value);
        now += TimeSpan.FromSeconds(1);
        Assert.Equal(desktop, cache.DesktopOf(window).Value);

        Assert.Equal(1, os.DesktopOfCalls);
    }

    [Fact]
    public void A_lookup_after_the_memory_lapses_asks_again()
    {
        os.Inner.WindowPlacements[window] = desktop;
        var cache = Cache();

        cache.DesktopOf(window);
        now += Ttl;
        var moved = Guid.NewGuid();
        os.Inner.WindowPlacements[window] = moved;

        Assert.Equal(moved, cache.DesktopOf(window).Value);
        Assert.Equal(2, os.DesktopOfCalls);
    }

    [Fact]
    public void A_failed_lookup_is_never_remembered()
    {
        var cache = Cache();

        Assert.True(cache.DesktopOf(window).IsFailure);
        os.Inner.WindowPlacements[window] = desktop;

        Assert.Equal(desktop, cache.DesktopOf(window).Value);
        Assert.Equal(2, os.DesktopOfCalls);
    }

    [Fact]
    public void Pinned_is_remembered_the_same_way()
    {
        var cache = Cache();

        Assert.False(cache.IsPinned(window).Value);
        Assert.False(cache.IsPinned(window).Value);

        Assert.Equal(1, os.IsPinnedCalls);
    }

    [Fact]
    public void Pinning_through_the_cache_forgets_what_it_knew_about_the_window()
    {
        var cache = Cache();
        Assert.False(cache.IsPinned(window).Value);

        Assert.True(cache.Pin(window).IsSuccess);

        Assert.True(cache.IsPinned(window).Value);
        Assert.Equal(2, os.IsPinnedCalls);
    }

    [Fact]
    public void Unpinning_and_moving_through_the_cache_forget_the_windows_desktop()
    {
        os.Inner.WindowPlacements[window] = desktop;
        var cache = Cache();
        cache.DesktopOf(window);
        cache.IsPinned(window);

        var elsewhere = Guid.NewGuid();
        Assert.True(cache.Unpin(window).IsSuccess);
        Assert.True(cache.MoveWindow(window, elsewhere).IsSuccess);

        Assert.Equal(elsewhere, cache.DesktopOf(window).Value);
        Assert.False(cache.IsPinned(window).Value);
        Assert.Equal(2, os.DesktopOfCalls);
        Assert.Equal(2, os.IsPinnedCalls);
    }

    [Fact]
    public void The_current_desktop_is_remembered_and_follows_a_switch_without_asking()
    {
        var cache = Cache();
        var first = cache.CurrentDesktop().Value;
        Assert.Equal(first, cache.CurrentDesktop().Value);

        Assert.True(cache.Switch(desktop).IsSuccess);

        Assert.Equal(desktop, cache.CurrentDesktop().Value);
        Assert.Equal(1, os.CurrentDesktopCalls);
    }

    [Fact]
    public void A_desktop_change_from_outside_updates_the_remembered_current_desktop()
    {
        var cache = Cache();
        using var heard = cache.CurrentChanged.Subscribe(_ => { });
        cache.CurrentDesktop();

        os.Inner.CurrentChangedSubject.OnNext(desktop);

        Assert.Equal(desktop, cache.CurrentDesktop().Value);
        Assert.Equal(1, os.CurrentDesktopCalls);
    }

    // --- the desktop list (Deskbar task d8fce360) ---------------------------------------------------------
    // GetDesktops was a COM call into Explorer on the UI thread at the start of every rebuild, 454 ms once on a
    // starved machine. The list is now handed out from memory and refreshed in the background; only the first
    // call, before anything is known, asks on the caller's thread.

    DesktopInfo Desk(string name)
    {
        var d = new DesktopInfo(Guid.NewGuid(), name);
        os.Inner.Desktops.Add(d);
        return d;
    }

    [Fact]
    public void The_first_desktop_list_is_asked_for_on_the_spot_and_then_remembered()
    {
        var one = Desk("one");
        var cache = Cache();

        Assert.Equal([one], cache.GetDesktops().Value);
        now += TimeSpan.FromSeconds(1);
        Assert.Equal([one], cache.GetDesktops().Value);

        Assert.Equal(1, os.GetDesktopsCalls);
        Assert.Empty(background);
    }

    [Fact]
    public void A_lapsed_desktop_list_is_handed_out_as_it_was_and_refreshed_in_the_background()
    {
        var one = Desk("one");
        var cache = Cache();
        cache.GetDesktops();
        now += Ttl;
        var two = Desk("two");

        // The caller gets the old list at once: Windows is not asked on its thread.
        Assert.Equal([one], cache.GetDesktops().Value);
        Assert.Equal(1, os.GetDesktopsCalls);

        RunBackground();

        Assert.Equal(2, os.GetDesktopsCalls);
        Assert.Equal([one, two], cache.GetDesktops().Value);
    }

    [Fact]
    public void Only_one_refresh_of_the_desktop_list_runs_at_a_time()
    {
        Desk("one");
        var cache = Cache();
        cache.GetDesktops();
        now += Ttl;

        cache.GetDesktops();
        cache.GetDesktops();
        cache.GetDesktops();

        Assert.Single(background);
    }

    [Fact]
    public void A_refresh_that_finds_the_list_changed_says_so_and_one_that_does_not_stays_quiet()
    {
        Desk("one");
        var cache = Cache();
        var pulses = 0;
        using var heard = cache.DesktopsChanged.Subscribe(_ => pulses++);
        cache.GetDesktops();

        now += Ttl;
        cache.GetDesktops();
        RunBackground();
        Assert.Equal(0, pulses);

        now += Ttl;
        Desk("two");
        cache.GetDesktops();
        RunBackground();
        Assert.Equal(1, pulses);
    }

    [Fact]
    public void A_desktop_made_through_the_cache_survives_a_refresh_that_set_off_before_it()
    {
        Desk("one");
        var cache = Cache();
        cache.GetDesktops();
        now += Ttl;
        cache.GetDesktops(); // a refresh sets off now (queued here, so it lands later)

        var made = cache.Create("made").Value;
        Assert.Contains(made, cache.GetDesktops().Value);

        // The refresh lands with an answer from before the desktop existed (the fake is made to give one).
        os.Inner.Desktops.RemoveAll(d => d.Id == made.Id);
        RunBackground();

        // Dropped: the desktop this app made is still on the list, and the list is due for another refresh.
        Assert.Contains(made, cache.GetDesktops().Value);
        Assert.Single(background);
    }

    [Fact]
    public void The_fresh_list_always_asks_windows_and_is_remembered()
    {
        var one = Desk("one");
        var cache = Cache();
        cache.GetDesktops();
        var two = Desk("two");

        Assert.Equal([one, two], cache.GetDesktopsNow().Value);
        Assert.Equal([one, two], cache.GetDesktops().Value);
        Assert.Equal(2, os.GetDesktopsCalls);
    }

    [Fact]
    public void A_failed_refresh_keeps_the_old_list()
    {
        var one = Desk("one");
        var cache = Cache();
        cache.GetDesktops();
        now += Ttl;
        os.Inner.FailGetDesktops = true;

        cache.GetDesktops();
        RunBackground();

        Assert.Equal([one], cache.GetDesktops().Value);
    }

    [Fact]
    public void Renaming_and_removing_through_the_cache_change_the_remembered_list_without_asking()
    {
        var one = Desk("one");
        var two = Desk("two");
        var cache = Cache();
        cache.GetDesktops();

        Assert.True(cache.Rename(one.Id, "uno").IsSuccess);
        Assert.True(cache.Remove(two.Id).IsSuccess);

        Assert.Equal([one with { Name = "uno" }], cache.GetDesktops().Value);
        Assert.Equal(1, os.GetDesktopsCalls);
    }

    [Fact]
    public void A_desktop_windows_destroyed_leaves_the_remembered_list()
    {
        var one = Desk("one");
        var two = Desk("two");
        var cache = Cache();
        using var heard = cache.Destroyed.Subscribe(_ => { });
        cache.GetDesktops();

        os.Inner.DestroyedSubject.OnNext(two.Id);

        Assert.Equal([one], cache.GetDesktops().Value);
    }

    [Fact]
    public void A_switch_to_a_desktop_the_list_lacks_refreshes_it_straight_away()
    {
        var one = Desk("one");
        var cache = Cache();
        using var heard = cache.CurrentChanged.Subscribe(_ => { });
        cache.GetDesktops();

        var outside = Desk("made in Task View");
        os.Inner.CurrentChangedSubject.OnNext(outside.Id);
        RunBackground();

        Assert.Equal([one, outside], cache.GetDesktops().Value);
    }

    // Code review, round 1: a refresh landing while Create is half done already has the new desktop, and the
    // rewrite after it added it a second time, so OverviewBuilder's dictionary threw on every rebuild.
    [Fact]
    public void A_refresh_landing_in_the_middle_of_a_create_does_not_put_the_desktop_on_the_list_twice()
    {
        Desk("one");
        var cache = Cache();
        cache.GetDesktops();
        os.DuringCreate = () => cache.GetDesktopsNow();

        var made = cache.Create("made").Value;

        Assert.Single(cache.GetDesktops().Value, d => d.Id == made.Id);
    }

    [Fact]
    public void A_slow_refresh_cannot_put_back_a_list_older_than_one_kept_after_it_was_asked()
    {
        var one = Desk("one");
        var cache = Cache();
        cache.GetDesktops();
        now += Ttl;
        cache.GetDesktops(); // a refresh is asked for, and is slow to land

        var two = Desk("two");
        Assert.Equal([one, two], cache.GetDesktopsNow().Value);

        // It lands with what Windows said when it was asked: no "two" yet.
        os.Inner.Desktops.RemoveAll(d => d.Id == two.Id);
        RunBackground();

        Assert.Equal([one, two], cache.GetDesktops().Value);
    }

    [Fact]
    public void A_switch_to_an_unknown_desktop_drops_a_refresh_already_under_way()
    {
        var one = Desk("one");
        var cache = Cache();
        using var heard = cache.CurrentChanged.Subscribe(_ => { });
        cache.GetDesktops();
        now += Ttl;
        cache.GetDesktops(); // under way, asked before the new desktop existed

        var outside = new DesktopInfo(Guid.NewGuid(), "made in Task View");
        os.Inner.CurrentChangedSubject.OnNext(outside.Id);
        RunBackground(); // lands with the old list (the fake does not have the desktop yet): dropped

        os.Inner.Desktops.Add(outside);
        cache.GetDesktops(); // so the next call asks again
        RunBackground();

        Assert.Equal([one, outside], cache.GetDesktops().Value);
    }

    // FakeDesktops with a call count per lookup, so a test can say "the OS was not asked".
    sealed class CountingDesktops : IVirtualDesktopService
    {
        public FakeDesktops Inner { get; } = new();
        public int DesktopOfCalls { get; private set; }
        public int IsPinnedCalls { get; private set; }
        public int CurrentDesktopCalls { get; private set; }
        public int GetDesktopsCalls { get; private set; }

        public Result Initialize() => Inner.Initialize();
        public Result<IReadOnlyList<DesktopInfo>> GetDesktops() { GetDesktopsCalls++; return Inner.GetDesktops(); }
        // Runs after Windows has made the desktop and before Create returns, as a pool refresh could.
        public Action? DuringCreate { get; set; }
        public Result<DesktopInfo> Create(string name)
        {
            var made = Inner.Create(name);
            DuringCreate?.Invoke();
            return made;
        }
        public Result Rename(Guid desktopId, string name) => Inner.Rename(desktopId, name);
        public Result Switch(Guid desktopId) => Inner.Switch(desktopId);
        public Result Remove(Guid desktopId) => Inner.Remove(desktopId);
        public Result Remove(Guid desktopId, Guid fallbackDesktopId) => Inner.Remove(desktopId, fallbackDesktopId);
        public Result MoveWindow(WindowHandle window, Guid desktopId) => Inner.MoveWindow(window, desktopId);
        public Result<Guid> DesktopOf(WindowHandle window) { DesktopOfCalls++; return Inner.DesktopOf(window); }
        public Result Pin(WindowHandle window) => Inner.Pin(window);
        public Result Unpin(WindowHandle window) => Inner.Unpin(window);
        public Result<bool> IsPinned(WindowHandle window) { IsPinnedCalls++; return Inner.IsPinned(window); }
        public Result<Guid> CurrentDesktop() { CurrentDesktopCalls++; return Inner.CurrentDesktop(); }
        public IObservable<Guid> CurrentChanged => Inner.CurrentChanged;
        public IObservable<Guid> Destroyed => Inner.Destroyed;
    }
}
