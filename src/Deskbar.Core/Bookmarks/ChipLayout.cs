using CSharpFunctionalExtensions;

namespace Deskbar.Core.Bookmarks;

// One cell of a row's first screen lane while it is being wrapped: a window, or a bookmark chip, never both.
// Window is a Maybe rather than a nullable so a value-type T (a test's int, say) is not boxed into a question.
public sealed record RowCell<T>(Maybe<T> Window, Bookmark? Chip);

// WHERE A ROW'S BOOKMARK CHIPS GO (docs/superpowers/specs/2026-11-26-workspace-bookmarks-design.md, "Showing",
// option A of the mockup): after the row's windows, in the row's FIRST screen lane, wrapped WITH those windows while
// they fit beside them (a crowded lane is the exception, below).
//
// The bar wraps a lane by IconRowLimit (a fixed count, or the cells that fit the lane's width), and a chip is the
// same width as a window's icon (IconCellWidth). So the lane's windows and its chips are first handed to the bar's
// own wrap as one sequence of cells, windows first, and the lines that come back
// are split into the two kinds again. A chip therefore takes exactly the room an icon would, a line that is full of
// windows pushes the chips onto the next line, and the arithmetic that keeps a lane from overflowing (#58) covers
// the chips without a second copy of it.
//
// The two lists that come back are ALIGNED BY INDEX: line i of the lane holds Windows[i] and then Chips[i], either
// of which can be empty. The bar draws line i of the row from both.
//
// A CROWDED LANE KEEPS ITS CHIPS APART (Petre: "when a workspace has too many bookmarks, I want them separated out
// from the windows that are open in the workspace"). Chips share a line with windows only while ALL of them fit on
// the windows' last line, after the divider. Once they do not, they would straddle: a few at the end of a window
// line, the rest wrapped under it, and a glance can no longer tell where the open windows stop. So then the windows
// are wrapped alone and the chips start a line of their own under them, wrapped among themselves by the same `wrap`,
// as a titled row's chips already are (ruling P12). "Too many" is therefore not a fixed count: it is whatever no
// longer fits beside the windows at the lane's width, which is exactly when mixing them starts to read badly.
public static class ChipLayout
{
    public static (IReadOnlyList<IReadOnlyList<T>> Windows, IReadOnlyList<IReadOnlyList<Bookmark>> Chips) Split<T>(
        IReadOnlyList<T> windows,
        IReadOnlyList<Bookmark> chips,
        Func<IReadOnlyList<RowCell<T>>, IReadOnlyList<IReadOnlyList<RowCell<T>>>> wrap)
    {
        var windowCells = windows.Select(w => new RowCell<T>(Maybe.From(w), null)).ToList();
        var chipCells = chips.Select(c => new RowCell<T>(Maybe<T>.None, c)).ToList();
        var mixed = wrap(windowCells.Concat(chipCells).ToList());
        // Mixed is kept when the chips all landed on ONE line (the windows' last one, or the only line of a lane with
        // no windows). Otherwise the chips get lines of their own: the windows' lines, then the chips' lines.
        var chipLineCount = mixed.Count(line => line.Any(c => c.Chip is not null));
        var lines = chipLineCount <= 1 || windowCells.Count == 0
            ? mixed
            : wrap(windowCells).Concat(wrap(chipCells)).ToList();
        return (
            lines.Select(line => (IReadOnlyList<T>)line.Where(c => c.Window.HasValue).Select(c => c.Window.Value).ToList()).ToList(),
            lines.Select(line => (IReadOnlyList<Bookmark>)line.Select(c => c.Chip).OfType<Bookmark>().ToList()).ToList());
    }

    // Whether the lane's chips share a line with its windows, the case where the bar draws the divider before the
    // first chip. False when the chips sit on lines of their own (Split, above), where the line break already sets
    // them apart and a divider would stand at the lane's edge with nothing before it.
    public static bool SharesLine<T>(IReadOnlyList<IReadOnlyList<T>> windows, IReadOnlyList<IReadOnlyList<Bookmark>> chips) =>
        windows.Zip(chips).Any(line => line.First.Count > 0 && line.Second.Count > 0);

    // WHICH LANE a chip sits in (the second bookmarks PR): the lane of the screen it remembers (Bookmark.Screen), when
    // the row draws a lane for that screen, else the first lane, as before. `screenByRank` is the bar's own rank to
    // display number map (the lanes it lays every row out over); `firstRank` the lane chips without a screen go to. A
    // screen that is no longer connected, or one the bar has no lane for, falls back to the first lane, so a chip is
    // never drawn nowhere.
    public static int LaneOf(Bookmark chip, IReadOnlyDictionary<int, int> screenByRank, int firstRank) =>
        chip.Screen is { } screen && screenByRank.Where(lane => lane.Value == screen).Select(lane => (int?)lane.Key).FirstOrDefault() is { } rank
            ? rank
            : firstRank;

    // Whether the strip of screen `stripScreen` shows a chip (part A of the second PR, Petre's call in the brief): a chip
    // that remembers a screen shows only on that screen's strip; one without, or whose screen has no strip now, shows
    // on every strip. `stripScreens` is every strip's screen number, so the second case can be told from the first.
    // THE ORDINAL BAND FOR CHIPS THAT LOOK ALIKE (Petre: "when i have the same icon twice in the bar, automatically give
    // another a different color", then "or maybe an underline ... like with running apps that are repeated on the same
    // workspace"). Two Portainer bookmarks on two hosts both show the Portainer logo; the windows' answer to the same
    // problem is the ordinal colour band (OverviewBuilder.Ordinals), so chips get exactly that, scoped the same way: ONE
    // ROW's chips at a time, as a window's ordinal is counted within its own group.
    //
    // `artworkOf` is the fingerprint of the picture each chip draws (the app's IconCache fingerprint, or the letter
    // tile's letter and fill), null while it is not known. Chips that share a key with any other chip of the row form a
    // family; the members WITHOUT a colour of their own are numbered 1, 2, ... in bar order (the order given), and that
    // number picks the band's colour as a window's ordinal does. A chip with its own colour already stands apart, so it
    // gets no number and does not use one up. A chip whose picture is unique, or not known yet, gets none. Worked out
    // on every rebuild and never saved.
    public static IReadOnlyDictionary<Guid, int> Ordinals(IReadOnlyList<Bookmark> chips, Func<Bookmark, string?> artworkOf) =>
        chips
            .Select(chip => (Chip: chip, Key: artworkOf(chip)))
            .Where(x => x.Key is not null)
            .GroupBy(x => x.Key!, StringComparer.Ordinal)
            .Where(family => family.Count() > 1)
            .SelectMany(family => family
                .Where(x => x.Chip.Color is null)
                .Select((x, index) => (x.Chip.Id, Ordinal: index + 1)))
            .ToDictionary(x => x.Id, x => x.Ordinal);

    public static bool OnStrip(Bookmark chip, int? stripScreen, IReadOnlySet<int> stripScreens) =>
        chip.Screen is not { } screen || !stripScreens.Contains(screen) || stripScreen == screen;
}
