using Deskbar.App.Voice;
using Deskbar.Windows.Voice;

namespace Deskbar.Windows.Tests;

// Screenshots while a voice note is spoken (Deskbar task 7387962b): which grabs count as a new picture
// (ScreenGrab.Changed) and which pictures go with a note when more were kept than it may carry (ScreenWatch.Thinned).
// The grab itself needs real screens and was measured by hand (two screens, about 130 ms a grab, quiet screens 0 cells
// changed); these cover the decisions around it.
public class ScreenWatchTests
{
    static byte[] Grid(byte value) => Enumerable.Repeat(value, ScreenGrab.GridWidth * ScreenGrab.GridHeight).ToArray();

    static byte[] WithCells(int cells, int by)
    {
        var grid = Grid(100);
        Enumerable.Range(0, cells).ToList().ForEach(i => grid[i] = (byte)(100 + by));
        return grid;
    }

    [Fact]
    public void A_clock_or_a_meter_is_not_a_new_picture_but_a_new_page_is()
    {
        Assert.False(ScreenGrab.Changed(Grid(100), WithCells(ScreenGrab.ChangedCells - 1, 40)));
        Assert.False(ScreenGrab.Changed(Grid(100), WithCells(200, ScreenGrab.ChangedCell)));
        Assert.True(ScreenGrab.Changed(Grid(100), WithCells(ScreenGrab.ChangedCells, ScreenGrab.ChangedCell + 1)));
    }

    static ScreenWatch.Shot Shot(int screen, int order) => new(screen, order, [], []);

    [Fact]
    public void Few_shots_all_go()
    {
        var shots = new[] { Shot(0, 0), Shot(1, 1), Shot(0, 2) };
        Assert.Equal(shots, ScreenWatch.Thinned(shots, ScreenWatch.Most));
    }

    [Fact]
    public void Many_shots_are_thinned_keeping_each_screens_first_and_last_in_time_order()
    {
        var shots = Enumerable.Range(0, 40).Select(i => Shot(i % 2, i)).ToList();

        var kept = ScreenWatch.Thinned(shots, ScreenWatch.Most);

        Assert.Equal(ScreenWatch.Most, kept.Count);
        Assert.Equal(kept.OrderBy(s => s.Order), kept);
        Assert.Contains(shots[0], kept);
        Assert.Contains(shots[1], kept);
        Assert.Contains(shots[38], kept);
        Assert.Contains(shots[39], kept);
    }
}
