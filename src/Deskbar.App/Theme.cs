using System.IO;
using System.Text.RegularExpressions;
using System.Windows.Markup;
using System.Windows.Media;
using Deskbar.Core.Persistence;
using Deskbar.Core.Theming;

namespace Deskbar.App;

// THE THEME THIS COPY DRAWS IN (Deskbar task a9475f99). Set once, at the very start (App.OnStartup, from state.json),
// before anything makes a brush, and never changed while the app runs: the app's brushes are static and frozen, made
// when their class is first used, and rows, chats and cards keep the ones they were built with. So choosing another theme
// takes a restart, which Settings offers beside the choice, instead of a half-repainted bar.
//
// Colours stay written in the code as Midnight's. Each class's own Frozen(...) helper passes them through Paint, and XAML
// through {local:Paint ...}. A colour goes through ONCE: what is mixed or faded from a finished brush uses Raw.
internal static class Theme
{
    internal static DeskbarTheme Current { get; private set; } = DeskbarTheme.Midnight;
    internal static bool IsPaper => Current == DeskbarTheme.Paper;

    internal static void Set(DeskbarTheme theme) => Current = theme;

    /// <summary>Reads the theme from the state folder: from state.json, or, when that is missing or damaged, from the
    /// previous copy the load falls back to as well (DurableFile). Neither readable is Midnight.</summary>
    internal static DeskbarTheme InFolder(string stateFolder)
    {
        var path = Path.Combine(stateFolder, "state.json");
        return InFile(path) ?? InFile(DurableFile.PreviousOf(path)) ?? DeskbarTheme.Midnight;
    }

    static DeskbarTheme? InFile(string path)
    {
        try { return ThemePalette.Peek(File.ReadAllText(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A Midnight colour as the theme draws it.</summary>
    internal static Color Paint(Color midnight)
    {
        if (!IsPaper) return midnight;
        var (a, r, g, b) = ThemePalette.Paper(midnight.A, midnight.R, midnight.G, midnight.B);
        return Color.FromArgb(a, r, g, b);
    }

    /// <summary>White on the dark look, near-black on the light one: the strongest ink on the theme's own grounds.</summary>
    /// <remarks>Asked each time, never a value made with the class: Theme's own statics are made before Set has run, so a
    /// brush worked out there was white under Paper too.</remarks>
    internal static Brush Bright => IsPaper ? PaperBright : Brushes.White;
    static readonly Brush PaperBright = Raw(Color.FromRgb(0x0B, 0x0E, 0x14));

    /// <summary>The ink for words on a fill of the user's own colour (a workspace's chip or tag). The dark look has always
    /// written `midnight` on it; the light one takes whichever of dark and white reads better on that colour.</summary>
    internal static Brush InkOn(Brush? fill, Brush midnight) =>
        !IsPaper || fill is not SolidColorBrush { Color: var c } ? midnight
        : ThemePalette.Contrast((c.R, c.G, c.B), (0xFF, 0xFF, 0xFF)) > ThemePalette.Contrast((c.R, c.G, c.B), (0x0B, 0x0E, 0x14)) ? Brushes.White
        : PaperBright;

    /// <summary>A brush for words written in a colour the user picked (a workspace's name): on the light look, deep enough
    /// to read on a row tinted with that same colour.</summary>
    internal static Brush Ink(Brush picked)
    {
        if (!IsPaper || picked is not SolidColorBrush { Color: var c }) return picked;
        var (r, g, b) = ThemePalette.Readable(c.R, c.G, c.B, 5.5);
        return Raw(Color.FromArgb(c.A, r, g, b));
    }

    /// <summary>A brush of either colour, where the light look wants another role than the dark one's.</summary>
    internal static Brush Pick(Color midnight, Color paper) => Raw(IsPaper ? paper : midnight);

    /// <summary>A frozen brush of exactly this colour: one already painted, or one the theme leaves alone.</summary>
    internal static Brush Raw(Color colour)
    {
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        return brush;
    }

    /// <summary>A template written as text, its #AARRGGBB colours painted.</summary>
    internal static string Xaml(string template) =>
        !IsPaper ? template : Regex.Replace(template, "#[0-9A-Fa-f]{8}\\b", hex => Paint((Color)ColorConverter.ConvertFromString(hex.Value)).ToString());
}

/// <summary>A Midnight colour in XAML, drawn as the theme draws it: Background="{local:Paint #FF1E1F24}".</summary>
[MarkupExtensionReturnType(typeof(Brush))]
public sealed class PaintExtension(string colour) : MarkupExtension
{
    [ConstructorArgument("colour")] public string Colour { get; } = colour;

    public override object ProvideValue(IServiceProvider services) =>
        Theme.Raw(Theme.Paint((Color)ColorConverter.ConvertFromString(Colour)));
}
