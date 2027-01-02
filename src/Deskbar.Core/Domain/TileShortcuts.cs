using Deskbar.Core.Tiling;

namespace Deskbar.Core.Domain;

// One jump as it is registered: a direction and its parsed chord.
public readonly record struct TileJump(TileDirection Direction, Chord Chord);

// The four chords that jump to the tile beside the active one (Tiler.Jump.cs), as text, for the reason the switcher's
// is text (AppState.SwitcherShortcut): readable in state.json, and parsed by Chord where it is used. Four chords rather
// than one set of modifiers, so a direction can be put on any key, not only on its arrow.
//
// Each half defaults, so a state.json that holds only some of them still loads with all four.
public sealed record TileShortcuts
{
    // WHY WIN+CTRL+SHIFT+ARROWS. Checked 2027-01-02:
    //   - Windows: free to RegisterHotKey on Windows 11 in all four directions, and in no list of Windows shortcuts.
    //     Win, Win+Shift and Win+Alt with the arrows are Windows' own, and so is Win+Ctrl+Left/Right (desktops).
    //   - PowerToys: FancyZones takes Win+Ctrl+ALT+arrows, when it overrides Windows Snap by relative position, to grow
    //     a window over several zones. It does that in a keyboard hook (FancyZones::OnKeyDown), so a registration would
    //     succeed and the key would still never arrive. Its condition lets Win+Ctrl+Shift through.
    // All four modifiers together are the Office key, which is why it is not simply every one of them.
    public static TileShortcuts Default { get; } = new();

    public string Left { get; init; } = "Win+Ctrl+Shift+Left";
    public string Right { get; init; } = "Win+Ctrl+Shift+Right";
    public string Up { get; init; } = "Win+Ctrl+Shift+Up";
    public string Down { get; init; } = "Win+Ctrl+Shift+Down";

    public static IReadOnlyList<TileDirection> Directions { get; } =
        [TileDirection.Left, TileDirection.Right, TileDirection.Up, TileDirection.Down];

    public string Of(TileDirection direction) =>
        direction switch
        {
            TileDirection.Left => Left,
            TileDirection.Right => Right,
            TileDirection.Up => Up,
            _ => Down,
        };

    // A copy with every chord put through `text`, its direction given.
    public TileShortcuts Each(Func<TileDirection, string, string> text) => new()
    {
        Left = text(TileDirection.Left, Left),
        Right = text(TileDirection.Right, Right),
        Up = text(TileDirection.Up, Up),
        Down = text(TileDirection.Down, Down),
    };
}
