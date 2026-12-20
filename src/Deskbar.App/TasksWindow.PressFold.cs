using System.Windows;
using System.Windows.Controls;

namespace Deskbar.App;

// A FOLD ACTS ON THE PRESS, AND A PRESS THAT NEVER BECOMES A CLICK IS TRACED (Deskbar task 9e256388, Petre: "clicking
// things doesn't always work in the inbox; i clicked this to collapse and it didn't on the first attempt", on a project's
// head).
//
// A WPF button clicks on the RELEASE, and only if the very button pressed is still in the tree and the pointer is still
// inside its box at that moment. Anything between the press and the release that replaces the button (a redraw) or moves
// it from under the pointer (a layout above it growing, the list scrolling) leaves a press with no click, and nothing
// recorded it: Flat's trace line only covered a click its guard dropped, not one that never came.
//
// So, two parts:
//   * PressToFold: the fold captions (a workspace's, a bar group's, a project's head, and the sticky copy, which is a
//     workspace caption) take ClickMode.Press, as WPF's own TreeViewItem expander does. The fold happens the instant the
//     button goes down, while it is certainly the button under the pointer; nothing that moves or redraws before the
//     release can lose it. The redraw it asks for is held while the button is down (MustWait) and drawn by the release's
//     Flush, as for any click. A caption is a toggle with nothing to cancel, so the press-and-slide-off escape a release
//     click offers is not worth keeping there; the other buttons keep clicking on release.
//   * NotePress / TraceLostPress: every Flat button notes its press; its Click clears it; the window's release (the
//     handler that flushes held redraws, which sees handled events too and runs after the button's own Click) writes a
//     line when the press is still noted, with what the button looked like then: gone from the tree (a redraw replaced it),
//     the pointer outside it (it moved), and how many redraws ran since the press. Only while tracing is on
//     (%APPDATA%\Deskbar\trace.on), so the next "a click did nothing" is measured rather than guessed.
public partial class TasksWindow
{
    // The fold captions' press-to-toggle (see the header).
    static void PressToFold(Button button) => button.ClickMode = ClickMode.Press;

    // The Flat button pressed last whose Click has not come yet, its name, and the redraw count at the press.
    Button? pressedFlat;
    string pressedFlatName = "";
    int pressedAtRebuilds;

    // Flat's press: noted while tracing is on.
    void NotePress(Button button, string name)
    {
        if (!ClickTrace.On) return;
        pressedFlat = button;
        pressedFlatName = name;
        pressedAtRebuilds = Rebuilds;
    }

    // Flat's Click: the press it came from is accounted for (a dropped click is traced by Flat itself).
    void ClickCame(Button button)
    {
        if (ReferenceEquals(pressedFlat, button)) pressedFlat = null;
    }

    // The window's release, before the held redraw is drawn: a press still noted never became a click.
    void TraceLostPress()
    {
        if (pressedFlat is not { } button) return;
        pressedFlat = null;
        if (!ClickTrace.On) return;
        var inTree = button.IsLoaded && PresentationSource.FromVisual(button) is not null;
        var at = inTree ? System.Windows.Input.Mouse.GetPosition(button) : new Point(double.NaN, double.NaN);
        var over = inTree && at.X >= 0 && at.Y >= 0 && at.X < button.ActualWidth && at.Y < button.ActualHeight;
        ClickTrace.Write($"tasks window: a press on {pressedFlatName} never clicked (in tree {inTree}, pointer over it {over}, "
            + $"at {at.X:0.#},{at.Y:0.#}, redraws since the press {Rebuilds - pressedAtRebuilds}, held {held})");
    }
}
