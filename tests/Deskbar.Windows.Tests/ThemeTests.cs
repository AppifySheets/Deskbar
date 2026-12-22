using System.IO;
using System.Windows.Media;
using Deskbar.App;
using Deskbar.Core.Theming;

namespace Deskbar.Windows.Tests;

// The theme as the app holds it (Theme.cs). Only what is asked for each time is checked under Paper here: brushes made
// once belong to the whole test process, so this class puts Midnight back and touches no window.
public class ThemeTests
{
    static double Light(Brush brush) =>
        brush is SolidColorBrush { Color: var c } ? ThemePalette.Luminance(c.R, c.G, c.B) : throw new InvalidOperationException("not a plain colour");

    static void UnderPaper(Action body)
    {
        Theme.Set(DeskbarTheme.Paper);
        try { body(); }
        finally { Theme.Set(DeskbarTheme.Midnight); }
    }

    // The strongest ink follows the theme set at start, however early the class was made.
    [Fact]
    public void Bright_is_white_in_midnight_and_dark_in_paper()
    {
        Assert.Same(Brushes.White, Theme.Bright);
        UnderPaper(() => Assert.True(Light(Theme.Bright) < 0.05));
        Assert.Same(Brushes.White, Theme.Bright);
    }

    // A name in the user's own colour, and words on a fill of it: untouched in Midnight, readable in Paper.
    [Fact]
    public void Picked_colours_carry_readable_words_in_paper()
    {
        var yellow = Theme.Raw(Color.FromRgb(0xFF, 0xD0, 0x3A));
        var navy = Theme.Raw(Color.FromRgb(0x10, 0x18, 0x50));
        Assert.Same(yellow, Theme.Ink(yellow));
        Assert.Same(Brushes.Red, Theme.InkOn(navy, Brushes.Red));
        UnderPaper(() =>
        {
            Assert.True(Light(Theme.Ink(yellow)) < 0.15);
            Assert.True(Light(Theme.InkOn(navy, Theme.Bright)) > 0.9);
            Assert.True(Light(Theme.InkOn(yellow, Theme.Bright)) < 0.05);
        });
    }

    // As the load does, a damaged or missing state.json falls back to the previous copy.
    [Fact]
    public void The_theme_comes_from_the_state_folder_or_its_previous_copy()
    {
        var folder = Directory.CreateTempSubdirectory("deskbar-theme-").FullName;
        try
        {
            var state = Path.Combine(folder, "state.json");
            Assert.Equal(DeskbarTheme.Midnight, Theme.InFolder(folder));
            File.WriteAllText(state + ".previous", """{ "Theme": "paper" }""");
            Assert.Equal(DeskbarTheme.Paper, Theme.InFolder(folder));
            File.WriteAllText(state, "{ dama");
            Assert.Equal(DeskbarTheme.Paper, Theme.InFolder(folder));
            File.WriteAllText(state, "{ }");
            Assert.Equal(DeskbarTheme.Midnight, Theme.InFolder(folder));
        }
        finally { Directory.Delete(folder, true); }
    }
}
