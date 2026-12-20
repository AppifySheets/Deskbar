using Deskbar.Core.Bookmarks;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tests.Bookmarks;

// How a row's first screen lane is shared between its windows and its bookmark chips: the chips follow the
// windows on their last line while they all fit there, else they start lines of their own under the windows; either
// way the bar's own wrap does the arithmetic, and the lines come back split into the two kinds, aligned by index.
public sealed class ChipLayoutTests
{
    static Bookmark Chip(string name) => new(Guid.NewGuid(), name, BookmarkKind.Link, $"https://{name}.org");

    // Four cells a line, as a stand-in for IconRowLimit's width arithmetic.
    static IReadOnlyList<IReadOnlyList<RowCell<string>>> FourPerLine(IReadOnlyList<RowCell<string>> cells) =>
        cells.Chunk(4).Select(line => (IReadOnlyList<RowCell<string>>)line).ToList();

    [Fact]
    public void Chips_that_fit_beside_the_windows_share_their_last_line()
    {
        var b1 = Chip("b1");

        var (windows, chips) = ChipLayout.Split(["w1", "w2", "w3", "w4", "w5"], [b1], FourPerLine);

        Assert.Equal(2, windows.Count);
        Assert.Equal(["w1", "w2", "w3", "w4"], windows[0]);
        Assert.Equal(["w5"], windows[1]);
        Assert.Empty(chips[0]);
        Assert.Equal([b1], chips[1]);
        Assert.True(ChipLayout.SharesLine(windows, chips));
    }

    // Petre: "when a workspace has too many bookmarks, I want them separated out from the windows". Mixed, these would
    // straddle ([w1 w2 w3 b1] [b2]); instead the windows keep their line and the chips start one of their own.
    [Fact]
    public void Chips_that_would_straddle_a_wrap_get_lines_of_their_own()
    {
        var b1 = Chip("b1");
        var b2 = Chip("b2");

        var (windows, chips) = ChipLayout.Split(["w1", "w2", "w3"], [b1, b2], FourPerLine);

        Assert.Equal(2, windows.Count);
        Assert.Equal(["w1", "w2", "w3"], windows[0]);
        Assert.Empty(windows[1]);
        Assert.Equal(2, chips.Count);
        Assert.Empty(chips[0]);
        Assert.Equal([b1, b2], chips[1]);
        Assert.False(ChipLayout.SharesLine(windows, chips));
    }

    // More chips than one line holds: wrapped among themselves, under every window line.
    [Fact]
    public void Many_chips_wrap_among_themselves_under_the_windows()
    {
        var marks = Enumerable.Range(1, 6).Select(i => Chip($"b{i}")).ToList();

        var (windows, chips) = ChipLayout.Split(["w1", "w2", "w3", "w4", "w5"], marks, FourPerLine);

        Assert.Equal(4, windows.Count);
        Assert.Equal(["w1", "w2", "w3", "w4"], windows[0]);
        Assert.Equal(["w5"], windows[1]);
        Assert.Empty(windows[2]);
        Assert.Empty(windows[3]);
        Assert.Empty(chips[0]);
        Assert.Empty(chips[1]);
        Assert.Equal(marks.Take(4), chips[2]);
        Assert.Equal(marks.Skip(4), chips[3]);
    }

    // A full window line already pushes the chips onto the next line; they all fit there, so nothing changes.
    [Fact]
    public void Chips_after_a_full_window_line_start_the_next_one_without_a_divider()
    {
        var b1 = Chip("b1");

        var (windows, chips) = ChipLayout.Split(["w1", "w2", "w3", "w4"], [b1], FourPerLine);

        Assert.Equal(["w1", "w2", "w3", "w4"], windows[0]);
        Assert.Equal([b1], chips[1]);
        Assert.False(ChipLayout.SharesLine(windows, chips));
    }

    [Fact]
    public void A_row_with_no_windows_holds_only_chips()
    {
        var b1 = Chip("b1");
        var b2 = Chip("b2");

        var (windows, chips) = ChipLayout.Split<string>([], [b1, b2], FourPerLine);

        Assert.Single(windows);
        Assert.Empty(windows[0]);
        Assert.Single(chips);
        Assert.Equal([b1, b2], chips[0]);
    }

    [Fact]
    public void No_chips_changes_nothing()
    {
        var titles = new[] { "a", "b", "c", "d", "e", "f", "g" };

        var (windows, chips) = ChipLayout.Split(titles, [], cells => IconRowLimit.Lines(cells));

        Assert.Equal(IconRowLimit.Lines(titles).Select(l => l.ToList()), windows.Select(l => l.ToList()));
        Assert.Equal(windows.Count, chips.Count);
        Assert.All(chips, Assert.Empty);
    }
}
