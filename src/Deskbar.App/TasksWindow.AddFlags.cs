using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE MATRIX'S ACTIVE CELL (Petre: "actually use the box which is active when adding through the matrix").
//
// The active cell is the quadrant Petre last clicked in, or the one holding the task he selected, quadrant II until
// either has happened (Covey's quadrant to put first). It wears a blue edge. A task written in the new-task window
// opened from the Matrix starts with its flags (TasksBoard.OpenAddTask), and lands at the top of that quadrant unless he
// changes them there. (The flag toggles of the panel's add box lived here too, with the box, until the box gave way to
// the new-task window, AddTaskWindow.)
//
// Nothing here redraws the lines: the cells' edges are repainted in place (PaintActiveCell), so a click in a cell never
// moves a line under the pointer.
public partial class TasksWindow
{
    // The Matrix's active cell, none until Petre clicks in a cell or selects a task there.
    Quadrant? activeCell;

    static readonly Brush ActiveCellEdge = Frozen(0xFF, 0x4F, 0x8C, 0xFF);

    /// <summary>The Matrix's active cell: the one last clicked in or holding the selected task, quadrant II at first.</summary>
    internal Quadrant ActiveCell => activeCell ?? Quadrant.II;

    /// <summary>For the tests: the cell drawn with the active edge, if any.</summary>
    internal Quadrant? HighlightedCell =>
        cells.Where(c => ReferenceEquals(c.Value.Box.BorderBrush, ActiveCellEdge)).Select(c => (Quadrant?)c.Key).FirstOrDefault();

    // A press anywhere in a cell makes it the active one (its own lines, buttons and empty space alike: a preview
    // handler, so a line's button that handles the click still counts).
    void WireActiveCell(Border box, Quadrant quadrant) =>
        box.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler((_, _) => MakeActiveCell(quadrant)), handledEventsToo: true);

    /// <summary>For the tests: a left-button press routed to a cell's box, as a click anywhere in the cell makes.</summary>
    internal void PressInCell(Quadrant quadrant) =>
        cells[quadrant].Box.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = PreviewMouseLeftButtonDownEvent });

    void MakeActiveCell(Quadrant quadrant)
    {
        if (activeCell == quadrant) return;
        activeCell = quadrant;
        PaintActiveCell();
    }

    // The selected task's cell becomes the active one (the selection is a click on a line, or a pick in the bar).
    void FollowSelectionToCell(Guid selected)
    {
        if (!matrixShown) return;
        var cell = latest?.Cells.FirstOrDefault(c => c.Rows.Any(r => r.Id == selected));
        if (cell is not null) MakeActiveCell(cell.Quadrant);
    }

    // Every cell's edge as it should be: the active one blue, the others their own (quadrant II a little stronger).
    void PaintActiveCell() =>
        cells.ToList().ForEach(c => c.Value.Box.BorderBrush = matrixShown && c.Key == ActiveCell ? ActiveCellEdge
            : c.Key == Quadrant.II ? StrongCellEdge : CellEdge);
}
