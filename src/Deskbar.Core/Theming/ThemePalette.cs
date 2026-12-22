using System.Collections.Immutable;
using System.Text.Json;

namespace Deskbar.Core.Theming;

// THE TWO THEMES (Deskbar task a9475f99, from a colleague's report): Midnight, the look Deskbar has always had, and
// Paper, a light one, for the bar, the tasks panel and its chat. The mockup both were picked from is
// docs/superpowers/mockups/2026-12-22-midnight-and-paper.html.
public enum DeskbarTheme { Midnight, Paper }

/// <summary>
/// Paper's colour for each of Midnight's. The app's colours are written in the code as Midnight's; whatever makes a
/// brush asks here once, so there is one place that knows the light look and a new colour gets one without being listed.
/// </summary>
/// <remarks>
/// Colours come in roles, and the role can be read off the colour, because the dark look is consistent: near-black is
/// ground, near-white is text, a bright hue is an ink, a deep hue is a tint behind text. Paper turns each round: grounds
/// become light, text dark, bright inks deep enough to read on white, deep tints pale. Both halves of a pair turn, so
/// dark text on an orange badge comes out as light text on a dark amber one, and stays readable.
///
/// Apply it ONCE per colour: a Paper colour put through again reads as a Midnight one and flips back. Code that mixes or
/// fades a brush it already has uses the result as it is.
/// </remarks>
public static class ThemePalette
{
    public const string PaperName = "paper";
    public const string MidnightName = "midnight";

    /// <summary>The theme a stored or typed name means; none for a word that names no theme.</summary>
    public static DeskbarTheme? Named(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        PaperName => DeskbarTheme.Paper,
        MidnightName => DeskbarTheme.Midnight,
        _ => null,
    };

    public static string NameOf(DeskbarTheme theme) => theme == DeskbarTheme.Paper ? PaperName : MidnightName;

    /// <summary>
    /// The theme in a state.json, read on its own before the state is loaded: the app's brushes are made once, when their
    /// classes are first used, so the theme has to be known before anything draws. None for a
    /// file that is not a state.json at all; the real load reports the trouble.
    /// </summary>
    public static DeskbarTheme? Peek(string stateJson)
    {
        try
        {
            using var document = JsonDocument.Parse(stateJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            return document.RootElement.TryGetProperty("Theme", out var theme) && theme.ValueKind == JsonValueKind.String
                ? Named(theme.GetString()) ?? DeskbarTheme.Midnight
                : DeskbarTheme.Midnight;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Paper's colour for one of Midnight's.</summary>
    public static (byte A, byte R, byte G, byte B) Paper(byte a, byte r, byte g, byte b)
    {
        if (a == 0) return (a, r, g, b);
        // A dark veil (a shade, a scrim) darkens in both themes.
        if (a < 0x80 && Luminance(r, g, b) < 0.05) return (a, r, g, b);
        // A faint wash of a hue (a waiting line's orange) tints a light ground as it tints a dark one; darkened first, it
        // comes out muddy.
        if (a < 0x80 && Spread(r, g, b) > NeutralSpread) return (a, r, g, b);
        var (pr, pg, pb) = Exact.TryGetValue((r << 16) | (g << 8) | b, out var known) ? Split(known) : ByRole(r, g, b);
        return (a, pr, pg, pb);
    }

    // The colours the mockup settled, the Inbox's tokens (InboxLook) and the surfaces around them.
    static readonly ImmutableDictionary<int, int> Exact = new Dictionary<int, int>
    {
        [0x0F1218] = 0xF5F6F8, // the Inbox's ground
        [0x161A22] = 0xFFFFFF, // a card on it
        [0x1F2531] = 0xE8EBF0, // raised: mark tiles, buttons
        [0x2A3242] = 0xDCE1E9, // raised, under the pointer
        [0x1D2330] = 0xFFFFFF, // a sheet
        [0x232A36] = 0xDDE1E8, // a hairline
        [0x3B4455] = 0x8B95A5, // a strong line
        [0xEEF1F6] = 0x1A1F29, // text
        [0xB6BECC] = 0x434C5B, // quieter text
        [0x8A94A6] = 0x586171, // the quietest
        [0xDDE2EA] = 0x2C3340, // a finished step
        [0xC9CFDA] = 0x2F3744, // reading text
        [0xFFFFFF] = 0x0B0E14, // what stands out in it
        [0x3A4355] = 0xE0E5ED, // the chip behind code
        [0xFFC25A] = 0x8A5000, // amber: needs you
        [0x8AB4FF] = 0x1D58B8, // blue: links, Claude at work
        [0x4F8CFF] = 0x1D58B8, // the selection's edge
        [0x4DD4FF] = 0x00607A, // a server's cyan
        [0x102C38] = 0xDCF1F8, // the chip behind it
        [0xFF86B4] = 0xAD1F5A, // other people
        [0x7FD6A0] = 0x17683A, // done, recommended
        [0xFF6B6B] = 0xB9212A, // red
        [0x2A52B0] = 0xD6E4FF, // your bubble
        [0x2E5BAA] = 0xD6E4FF, // a picked button, the send disc
        [0x1B1C21] = 0xECEEF2, // the bar
        [0x1E1F24] = 0xF5F6F8, // the panel's older pages
        [0x24262C] = 0xFFFFFF, // a tile on them
        [0x15161A] = 0xFFFFFF, // a text box
        [0x33353C] = 0xDDE1E8, // their lines
    }.ToImmutableDictionary();

    static (byte, byte, byte) ByRole(byte r, byte g, byte b)
    {
        int high = Math.Max(r, Math.Max(g, b));
        if (Spread(r, g, b) <= NeutralSpread) return Grey(high - Spread(r, g, b) / 2);
        var light = Luminance(r, g, b);
        // A deep hue is a tint behind text (the ask's brown, a green chip): the same hue, pale.
        // The cut sits just under the darkest hues that are inks and edges already (the Pro tab's green, a chip's violet).
        if (light < 0.135) return Toward(255, r, g, b, high, 0.86);
        // A middling one is a disc or an edge, and shows on both grounds.
        if (light < 0.35) return (r, g, b);
        return Readable(r, g, b);
    }

    /// <summary>
    /// The colour as an ink on Paper's grounds: down until it reads on the hover grey, the least forgiving of them. Also for
    /// a colour the user picked, where a name is written in it; <paramref name="contrast"/> asks for more where the ground
    /// is tinted with that same colour.
    /// </summary>
    public static (byte R, byte G, byte B) Readable(byte r, byte g, byte b, double contrast = 4.5) =>
        Enumerable.Range(0, 101)
            .Select(step => Scaled(r, g, b, 1 - step / 100.0))
            .First(c => Contrast(c, (0xDC, 0xE1, 0xE9)) >= contrast);

    static int Spread(byte r, byte g, byte b) => Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b));

    // The greys of the dark look carry a little blue, up to this much between their channels.
    const int NeutralSpread = 22;

    // Grey for grey: how light a dark-look grey becomes. Grounds stay at the light end and part only a little, text goes to
    // the dark end; between the points it is a straight line.
    static readonly ImmutableArray<(int From, int To)> Greys =
        [(0x00, 0xFC), (0x1E, 0xF5), (0x2B, 0xE6), (0x34, 0xDD), (0x4A, 0xB6), (0x77, 0x88), (0x8B, 0x60), (0xA9, 0x50), (0xC8, 0x3C), (0xE6, 0x1F), (0xFF, 0x0E)];

    static (byte, byte, byte) Grey(int level)
    {
        var next = Greys.First(p => p.From >= level);
        var before = Greys.Last(p => p.From <= level);
        var to = next.From == before.From ? next.To : before.To + (next.To - before.To) * (level - before.From) / (double)(next.From - before.From);
        // Cool, as the greys it stands for are.
        return (Clamp(to - 3), Clamp(to), Clamp(to + 4));
    }

    // The hue at full strength, then `share` of the way to white: a pale tint whose hue still shows.
    static (byte, byte, byte) Toward(int end, byte r, byte g, byte b, int high, double share)
    {
        byte At(byte channel)
        {
            var full = channel * 255.0 / high;
            return Clamp(full + (end - full) * share);
        }
        return (At(r), At(g), At(b));
    }

    static (byte R, byte G, byte B) Scaled(byte r, byte g, byte b, double by) => (Clamp(r * by), Clamp(g * by), Clamp(b * by));

    static byte Clamp(double value) => (byte)Math.Round(Math.Clamp(value, 0, 255));

    static (byte, byte, byte) Split(int rgb) => ((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>WCAG relative luminance, 0 to 1.</summary>
    public static double Luminance(byte r, byte g, byte b)
    {
        static double Linear(byte channel)
        {
            var c = channel / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(r) + 0.7152 * Linear(g) + 0.0722 * Linear(b);
    }

    /// <summary>WCAG contrast between two opaque colours, 1 to 21.</summary>
    public static double Contrast((byte R, byte G, byte B) one, (byte R, byte G, byte B) other)
    {
        double a = Luminance(one.R, one.G, one.B), b = Luminance(other.R, other.G, other.B);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
}
