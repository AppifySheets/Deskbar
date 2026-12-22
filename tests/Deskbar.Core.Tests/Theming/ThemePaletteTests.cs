using Deskbar.Core.Theming;

namespace Deskbar.Core.Tests.Theming;

// Paper's colours (ThemePalette): what is ink on a ground in Midnight must still be readable on that ground in Paper.
public class ThemePaletteTests
{
    static (byte R, byte G, byte B) Paper(int rgb)
    {
        var (a, r, g, b) = ThemePalette.Paper(0xFF, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        Assert.Equal(0xFF, a);
        return (r, g, b);
    }

    // Ink, ground: pairs the app draws, the listed ones and ones only the roles know.
    [Theory]
    [InlineData(0xEEF1F6, 0x0F1218)] [InlineData(0xB6BECC, 0x1F2531)] [InlineData(0x8A94A6, 0x1F2531)] // the Inbox's text
    [InlineData(0xFFC25A, 0x1F2531)] [InlineData(0x8AB4FF, 0x1F2531)] [InlineData(0xFF86B4, 0x1F2531)] // its marks
    [InlineData(0x4DD4FF, 0x102C38)] [InlineData(0xFFFFFF, 0x3A4355)] [InlineData(0x0F1218, 0xEEF1F6)] // chips, a main button
    [InlineData(0xFFFFFF, 0x2A52B0)] [InlineData(0xC9CFDA, 0x1F2531)] // the chat's bubbles
    [InlineData(0xE6E6E6, 0x1B1C21)] [InlineData(0xA9ADB8, 0x1B1C21)] [InlineData(0x8B8F99, 0x1E1F24)] // the bar and older pages
    [InlineData(0xE6E6E6, 0x2A2C33)] [InlineData(0xD9B98A, 0x1E1F24)] [InlineData(0xFFA726, 0x3A2C1C)] // buttons, names, the ask's tint
    [InlineData(0x1E1F24, 0xFFA726)] [InlineData(0x3A2A00, 0xFFD15C)] [InlineData(0x00263A, 0x4CC2FF)] // dark ink on a bright fill
    [InlineData(0x9BE9A8, 0x1F4D2B)] [InlineData(0xFFC98A, 0x5A3410)] [InlineData(0xA6E3BD, 0x24392D)] // status and run chips
    [InlineData(0xE4D6FF, 0x2E2640)] [InlineData(0xD2BCFF, 0x3B2A5C)] // the manager's violet
    public void Ink_stays_readable_on_its_ground(int ink, int ground) =>
        Assert.True(ThemePalette.Contrast(Paper(ink), Paper(ground)) >= 4.5,
            $"#{ink:X6} on #{ground:X6} is {ThemePalette.Contrast(Paper(ink), Paper(ground)):F2}: {Paper(ink)} on {Paper(ground)}");

    // Translucent white (a hover, a rule) becomes translucent dark; a dark veil stays one; clear stays clear.
    [Fact]
    public void Veils_keep_their_strength_and_darken()
    {
        var (a, r, g, b) = ThemePalette.Paper(0x1F, 0xFF, 0xFF, 0xFF);
        Assert.Equal(0x1F, a);
        Assert.True(ThemePalette.Luminance(r, g, b) < 0.05);
        Assert.Equal((0x29, 0, 0, 0), ThemePalette.Paper(0x29, 0, 0, 0));
        Assert.Equal((0, 0xFF, 0xFF, 0xFF), ThemePalette.Paper(0, 0xFF, 0xFF, 0xFF));
    }

    // Hues already dark enough to be read on white stay dark, rather than turning into a pale tint.
    [Theory]
    [InlineData(0x0F7B0F)] [InlineData(0x7A5C96)]
    public void A_dark_hue_that_is_an_ink_stays_one(int ink) =>
        Assert.True(ThemePalette.Contrast(Paper(ink), (0xFF, 0xFF, 0xFF)) >= 4.5);

    [Theory]
    [InlineData("""{ "Theme": "paper" }""", DeskbarTheme.Paper)]
    [InlineData("""{ "Theme": "midnight" }""", DeskbarTheme.Midnight)]
    [InlineData("""{ "Theme": "dusk" }""", DeskbarTheme.Midnight)]
    [InlineData("""{ "Theme": 3 }""", DeskbarTheme.Midnight)]
    [InlineData("{ }", DeskbarTheme.Midnight)]
    [InlineData("not json", null)]
    [InlineData("", null)]
    [InlineData("[]", null)]
    public void The_theme_is_read_from_a_state_file(string json, DeskbarTheme? expected) =>
        Assert.Equal(expected, ThemePalette.Peek(json));

    // What the app stores is what the next start reads.
    [Fact]
    public void A_stored_theme_is_found_again() =>
        Assert.Equal(DeskbarTheme.Paper, ThemePalette.Peek(System.Text.Json.JsonSerializer.Serialize(
            Deskbar.Core.Persistence.AppState.Empty with { Theme = ThemePalette.NameOf(DeskbarTheme.Paper) })));
}
