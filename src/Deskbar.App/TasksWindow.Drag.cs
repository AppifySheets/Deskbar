using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// DRAGGING A LINE IN THE TASKS WINDOW (Task 12; progress.md Rulings 24, 25 and 28), the bar's drag
// (FloatingBar.TaskDrag.cs) with the same rules, and the same answer to "where does it land" (TaskDropTarget): before or
// after the line under the pointer, in that line's quadrant, so a drop among another quadrant's lines sets its flags.
// Nothing drops above the Waiting on you lines (its questions and its Done tasks, TaskStatusPinning), and they move
// within their own part of the block (task f41d7857; in the Matrix, onto another cell to take its flags); a closed
// task, or a line in its undo window, is neither dragged nor a target.
//
//   * A THRESHOLD: the press only arms; the system drag distance starts the drag, so a click stays a click.
//   * MOUSE CAPTURE on the drag surface (DragMouse, the arrange drag's seam, so a test holds the button down); the
//     line's button loses its own capture with it and raises no Click on the release.
//   * NO REDRAW DURING A PRESS OR A DRAG (MustWait reads DragInFlight); the drop is applied from the dispatcher queue
//     after the release has finished routing, then what waited is drawn (Flush).
//   * THE PREVIEW is an adorner: the drop line, and the dragged line dimmed in place. Nothing changes size.
//   * A capture lost to another window, or a move with the button already up, calls it off; nothing moves.
public partial class TasksWindow
{
    // Entry: the subtask's entry in its parent's thread when the drag started there (see dragEntries), else null for a
    // drag of a line.
    sealed record DragState(Guid Id, Point PressedAt, bool Started, Button? Entry = null);

    // Every line drawn: its quadrant, whether it is pinned (waiting on Petre or Done), and whether it cannot move at all (closed, or
    // in its undo window). Filled as the lines are drawn (Line), cleared with them.
    // Nested: a subtask drawn under its parent (TaskViews.UnderParents). It is dragged (out of its parent's block, to
    // free it), but it is no drop target: its rank is not where it is drawn (review of #467, finding 2).
    // Part: which part of the pinned block a pinned line is in, the questions or the Done tasks, since a pinned line is
    // dragged within its own part (task f41d7857, TaskDropTarget).
    readonly Dictionary<Guid, (Quadrant Quadrant, bool Waiting, bool Fixed, bool Nested, TaskDropTarget.Part Part)> dragLines = [];

    // A SUBTASK IS DRAGGED OUT OF ITS PARENT'S THREAD TOO (task f64d06ae, Petre: "subtask can't be dragged out of a
    // parent, should be able to"). With "Subtasks" unticked a subtask has no line: it is only an entry in its parent's
    // open thread (SubtaskEntry), and an entry armed no drag, so nothing he could see of the subtask could be dragged.
    // Every entry of an open subtask is kept here as it is drawn (cleared with dragLines): its button, the parent whose
    // thread it is in, and the quadrant and pinned part the drop rule needs. A drag that starts on one drops by the
    // same rule as a line's (TaskDropTarget): released over another line's middle the subtask goes under that task,
    // anywhere else outside its parent's line and thread it is freed and placed there, and released inside them it
    // stays where it is (InOwnThread), so a wiggle never frees it.
    readonly Dictionary<Guid, (Button Entry, Guid Parent, Quadrant Quadrant, TaskDropTarget.Part Part)> dragEntries = [];

    /// <summary>For the tests: the entry of a subtask in its parent's thread that a drag can start on, or null.</summary>
    internal Button? DragEntryOf(Guid id) => dragEntries.TryGetValue(id, out var entry) ? entry.Entry : null;

    // For the tests: whether a drawn line is pinned (waiting on Petre or Done), so it moves only within its part of the
    // pinned block and no other line drops among it. A line in the Claude working block (task 93fa0b9b) is not.
    internal bool IsPinnedLine(Guid id) => dragLines.TryGetValue(id, out var line) && line.Waiting;

    DragState? drag;
    TaskDropTarget.Drop? dropShown;
    Adorner? dropAdorner;
    bool dropQueued;

    const double DragDimming = 0.45;

    /// <summary>The mouse the drag reads; the arrange drag's seam, held down in tests.</summary>
    internal ArrangeMouse DragMouse { get; set; } = ArrangeMouse.Real;

    /// <summary>What the drag measures against and captures: the List's panel, or the Matrix's grid.</summary>
    internal FrameworkElement DragSurface => matrixShown ? MatrixGrid : Rows;

    // Where the drop line is drawn across: the List's width, or the width of the Matrix cell it lands in.
    Rect dropSpan = Rect.Empty;

    internal bool Dragging => drag is { Started: true };

    /// <summary>For the tests: whether a press has armed a drag (started or not), which a sorted list refuses (task b6afd4f1).</summary>
    internal bool DragArmed => drag is not null;

    /// <summary>For the tests: where the drop line is drawn, in the drag's coordinates, while a drag shows one.</summary>
    internal double? DropLineY => dropShown?.LineY;

    bool DragInFlight => drag is not null || dropQueued;

    // Wired on both surfaces once; only the one on show ever sees a press.
    void WireDrag() => new FrameworkElement[] { Rows, MatrixGrid }.ToList().ForEach(surface =>
    {
        surface.PreviewMouseMove += (_, e) =>
        {
            if (drag is null) return;
            if (!DragMouse.ButtonDown(e)) CancelDrag();
            else DragMove(DragMouse.Position(e, DragSurface));
        };
        surface.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (drag is null) return;
            if (drag.Started) e.Handled = true;
            DragRelease();
        };
        surface.LostMouseCapture += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, surface) && drag is { Started: true }) CancelDrag();
            // A press still armed when the capture goes (another window took the mouse) ends, and the redraw it held back
            // is drawn, from the queue rather than inside the capture change (review of 4fc4441..a1acd60, item 3).
            else if (drag is { Started: false })
            {
                drag = null;
                Dispatcher.BeginInvoke(new Action(Flush));
            }
        };
    });

    /// <summary>
    /// A press on a line: arms a drag, unless the line is fixed (closed). A waiting line arms one too. With
    /// <paramref name="fromThread"/>, a press on the subtask's entry in its parent's thread instead (see dragEntries);
    /// a subtask can have both a line and an entry, so the caller says which was pressed.
    /// </summary>
    internal void DragPress(Guid id, Point at, bool fromThread = false)
    {
        drag = null;
        if (renaming is not null) return;
        // NO DRAG WHILE SORTED (task b6afd4f1, TaskSorts): a drop puts a line between two others, and a sorted list would
        // move it straight back on the next redraw, so the drop would look like it failed. The Cost and Age headers' tooltips
        // and the Inbox's Sort menu say so; "your order" brings the drag back. The Matrix is never sorted, so its drag to
        // another cell stays, and neither is the slim List (TasksBoard.View), so its drags stay too. A subtask's entry
        // dragged out of its parent's thread is not stopped (review of this change): freeing it is no reorder, and it
        // only lands where the sort puts it.
        // The Inbox's Recent tab (task 21476d41) is always sorted, newest added first, so a drop there would come back
        // the same way; its lines are dragged on the tabs that keep their order.
        var sorted = latest is { Matrix: false, Slim: false, Sort: not TaskSort.Own }
            || latest is { Inbox.Tabbed: true } && inboxTab == InboxTab.Recent;
        if (fromThread)
        {
            // Only an entry inside the drag surface: the surface is what sees the release and lets the press go, and a
            // press left armed would hold every redraw back (MustWait).
            if (dragEntries.TryGetValue(id, out var entry) && entry.Entry.IsDescendantOf(DragSurface))
                drag = new DragState(id, at, Started: false, entry.Entry);
            return;
        }
        if (sorted || !dragLines.TryGetValue(id, out var line) || line.Fixed) return;
        drag = new DragState(id, at, Started: false);
    }

    /// <summary>A move: past the drag distance the drag starts; then the drop line follows the pointer.</summary>
    internal void DragMove(Point at)
    {
        if (drag is not { } current) return;
        if (!current.Started)
        {
            if (Math.Abs(at.X - current.PressedAt.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(at.Y - current.PressedAt.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            // A click that wobbles stays a click, as on the bar (task 8284d764, FloatingBar.TaskDrag.cs, TaskDragMove): a
            // few pixels of travel on a line or a chip inside it started a drag that ate the Click and then dropped the
            // line where it already was. The drag starts once the pointer has left the pressed line's (or entry's) box.
            if (WithinPressed(current, at)) return;
            drag = current = current with { Started = true };
            DragMouse.Capture(DragSurface);
            if (DraggedButton(current) is { } dragged) dragged.Opacity = DragDimming;
            Cursor = Cursors.SizeNS;
            if (AdornerLayer.GetAdornerLayer(DragSurface) is { } layer)
            {
                dropAdorner = new DropLine(DragSurface, PaintDrop) { IsHitTestVisible = false };
                layer.Add(dropAdorner);
            }
        }
        dropShown = DropAt(current.Id, at);
        dropAdorner?.InvalidateVisual();
    }

    // Whether a point (in the drag surface's coordinates) is still inside the pressed line's or entry's own box
    // (DragMove). A button not drawn on the surface answers no, so it can never hold a drag back.
    bool WithinPressed(DragState current, Point at) =>
        DraggedButton(current) is { } pressed && pressed.IsDescendantOf(DragSurface)
        && new Rect(pressed.TranslatePoint(new Point(0, 0), DragSurface), pressed.RenderSize).Contains(at);

    /// <summary>
    /// The release: a press that never became a drag is only let go (its Click follows); a drag drops where its line
    /// was last drawn, from the dispatcher queue, and then what waited is drawn.
    /// </summary>
    internal void DragRelease()
    {
        if (drag is not { } current) return;
        var drop = dropShown;
        // Read now, at the release: the view is the one the drop was aimed in, whatever the queue runs after it.
        var free = !matrixShown || current.Entry is not null;
        EndDrag();
        if (!current.Started) return;
        dropQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (drop is not null) Dropped(current.Id, drop, free);
            }
            finally
            {
                dropQueued = false;
                Flush();
                // A drop let go of outside the panel took no MouseLeave (task 0469ea9b, RecheckPointer).
                RecheckPointer();
            }
        }));
    }

    // What a drop does (drag to nest, TaskDropTarget's header), as on the bar: on a line's middle the task becomes its
    // subtask; dropped anywhere else it is freed first, then placed. Every subtask is freed so: one drawn under its parent,
    // one dragged by its entry in its parent's thread (task f64d06ae), and one on a line of its own, whose parent is not
    // listed beside it (task 7378433e: it could only be moved under another task). Clearing the parent of a task that has
    // none changes nothing. In the Matrix (`free` false) a line's drag is only a move, as before: the Matrix offers no
    // nesting, so a drag between its cells means "change its quadrant", and freeing there would leave no drag that moves
    // a subtask and keeps it one (review of this branch). A thread entry's drag frees in the Matrix too (task f64d06ae):
    // pulling it out of the thread is what it is for.
    void Dropped(Guid id, TaskDropTarget.Drop drop, bool free)
    {
        if (drop.Into is { } parent)
        {
            Actions?.SetParent?.Invoke(id, parent);
            return;
        }
        // Freed first; a freeing that failed places nothing (it would only rewrite the flags of a task drawn back under
        // its parent; review of the drag-to-nest branch, minor 3).
        if (free && Actions?.SetParent?.Invoke(id, CSharpFunctionalExtensions.Maybe<Guid>.None) == false) return;
        Actions?.Place(id, drop.Quadrant, drop.Place);
    }

    void CancelDrag()
    {
        EndDrag();
        Flush();
        RecheckPointer();
    }

    // The state first, then the capture: releasing it raises LostMouseCapture, which must find no drag left.
    void EndDrag()
    {
        var current = drag;
        drag = null;
        dropShown = null;
        // Back to the line's own opacity: an idle line of the Claude block rests dimmed (task 10b49554), and a drop where it
        // was redraws nothing that would dim it again.
        if (current is not null && DraggedButton(current) is { } dragged)
            dragged.Opacity = current.Entry is null && idleLines.Contains(current.Id) ? IdleOpacity : 1;
        if (dropAdorner is not null) AdornerLayer.GetAdornerLayer(DragSurface)?.Remove(dropAdorner);
        dropAdorner = null;
        ClearValue(CursorProperty);
        if (DragSurface.IsMouseCaptured) DragSurface.ReleaseMouseCapture();
    }

    // TaskDropTarget's answer over the lines on show that can be aimed at. In the Matrix, over the cell under the
    // pointer (or the nearest one) alone: its lines, and the whole cell as a place to drop when it has no line that
    // moves (empty, or only waiting lines), so every quadrant can be dropped into.
    TaskDropTarget.Drop? DropAt(Guid dragged, Point at)
    {
        // A drag from a parent's thread (task f64d06ae) reads the subtask's entry, since it may have no line at all;
        // said as a line would be: pinned when it is a question or Done, and nested, which it is.
        var entry = drag is { Entry: not null } && dragEntries.TryGetValue(dragged, out var found) ? found : default;
        var mine = entry.Entry is not null
            ? (entry.Quadrant, Waiting: entry.Part != TaskDropTarget.Part.None, Fixed: false, Nested: true, entry.Part)
            : dragLines.GetValueOrDefault(dragged);
        var own = entry.Entry is not null || dragLines.ContainsKey(dragged) ? mine.Quadrant : Quadrant.IV;
        // Released inside its parent's line and thread, the subtask stays where it is.
        if (entry.Entry is not null && InOwnThread(entry.Entry, entry.Parent, at)) return null;
        if (!matrixShown)
        {
            dropSpan = new Rect(0, 0, Rows.ActualWidth, Rows.ActualHeight);
            // Drag to nest, in the List only: the Matrix's drag between cells already means "change its quadrant".
            var parents = Actions?.NestTargets?.Invoke(dragged) ?? new HashSet<Guid>();
            var drawn = LineButtons()
                .Where(b => b.Tag is Guid id && dragLines.TryGetValue(id, out var line) && !line.Fixed && b.IsVisible)
                .Select(b => (Id: (Guid)b.Tag, Line: dragLines[(Guid)b.Tag], Button: b))
                .Select(x => new TaskDropTarget.Drawn(new TaskDropTarget.Placed(x.Id, x.Line.Quadrant, x.Line.Waiting,
                    new Rect(x.Button.TranslatePoint(new Point(0, 0), DragSurface), x.Button.RenderSize))
                    { TakesChild = parents.Contains(x.Id), Pinned = x.Line.Part }, x.Line.Nested))
                .ToList();
            // A nested subtask released inside its own parent's block stays where it is (as on the bar).
            // An entry's subtask may also have a line nested under the parent; its drag did not start there, so that
            // line's block is not asked. A drop back onto its own parent's middle changes nothing either.
            if (entry.Entry is null && TaskDropTarget.InOwnBlock(drawn, dragged, at)) return null;
            return TaskDropTarget.At(TaskDropTarget.Anchors(drawn), [], own, at, mine.Part, self: dragged) is { } drop
                && !(entry.Entry is not null && drop.Into == entry.Parent) ? drop : null;
        }
        if (cells.Count == 0) return null;
        var (quadrant, box) = cells
            .Select(c => (Quadrant: c.Key, Bounds: new Rect(c.Value.Box.TranslatePoint(new Point(0, 0), MatrixGrid), c.Value.Box.RenderSize)))
            .OrderBy(c => c.Bounds.Contains(at) ? 0 : Math.Abs(at.X - (c.Bounds.Left + c.Bounds.Width / 2))
                + Math.Abs(at.Y - (c.Bounds.Top + c.Bounds.Height / 2)))
            .First();
        dropSpan = box;
        var lines = Placed(cells[quadrant].Lines.Children.OfType<Button>().Where(b => b.Tag is Guid));
        // A pinned line moves within its part of its own cell's pinned lines, and anywhere on another cell takes that
        // cell's flags (it stays pinned on top of it; task f41d7857). Any other line takes a cell with no line that moves
        // as a whole.
        var areas = (mine.Waiting ? quadrant != own : lines.All(l => l.Waiting)) ? new[] { new TaskDropTarget.Area(quadrant, box) } : [];
        // A drop on the cell's waiting lines goes to the top of the cell's own quadrant.
        return TaskDropTarget.At(lines, areas, quadrant, at, mine.Part, self: dragged);
    }

    // The lines that can be aimed at, with their boxes in the drag's coordinates.
    IReadOnlyList<TaskDropTarget.Placed> Placed(IEnumerable<Button> buttons) =>
        buttons
            .Where(b => b.Tag is Guid id && dragLines.TryGetValue(id, out var line) && !line.Fixed && !line.Nested && b.IsVisible)
            .Select(b => new TaskDropTarget.Placed((Guid)b.Tag, dragLines[(Guid)b.Tag].Quadrant, dragLines[(Guid)b.Tag].Waiting,
                new Rect(b.TranslatePoint(new Point(0, 0), DragSurface), b.RenderSize)) { Pinned = dragLines[(Guid)b.Tag].Part })
            .ToList();

    void PaintDrop(DrawingContext dc)
    {
        if (dropShown is not { } drop) return;
        // Drag to nest: the line the task would go under is outlined, instead of a line between two.
        if (drop.Into is not null)
            dc.DrawRoundedRectangle(null, new Pen(DropInk, 1.5), FloatingBar.Inside(drop.IntoBounds), 4, 4);
        else
            dc.DrawRoundedRectangle(DropInk, null, new Rect(dropSpan.Left, drop.LineY - 1, dropSpan.Width, 2), 1, 1);
    }

    static readonly Brush DropInk = Frozen(0xE6, 0xFF, 0xFF, 0xFF);

    IEnumerable<Button> LineButtons() =>
        (matrixShown ? cells.Values.SelectMany(c => c.Lines.Children.OfType<Button>()) : Rows.Children.OfType<Button>()).Where(b => b.Tag is Guid);

    // What a drag dims: the entry it started on in a thread, else the task's line.
    Button? DraggedButton(DragState state) => state.Entry ?? LineButton(state.Id);

    // Whether `at` is inside the block a subtask's entry belongs to: its parent's line and the parent's whole thread
    // under it (the thread's frame is the child of the lines panel the entry sits in). In the List only the height
    // counts, as for a nested line (TaskDropTarget.InOwnBlock): the pointer may leave the panel sideways. In the Matrix
    // the cells stand side by side, so the box itself is asked, and only the part of it inside its own cell: a cell
    // scrolls, so a thread taller than the cell reaches, unclipped, over the cell below, where a release must still
    // drop (review of this branch).
    bool InOwnThread(Button entry, Guid parent, Point at)
    {
        IReadOnlyList<Panel> panels = matrixShown ? [.. cells.Values.Select(c => (Panel)c.Lines)] : [Rows];
        var frame = Ancestors(entry).OfType<FrameworkElement>().FirstOrDefault(a => a.Parent is Panel p && panels.Contains(p));
        if (frame is null) return false;
        var block = new Rect(frame.TranslatePoint(new Point(0, 0), DragSurface), frame.RenderSize);
        if (LineButton(parent) is { } line) block.Union(new Rect(line.TranslatePoint(new Point(0, 0), DragSurface), line.RenderSize));
        if (!matrixShown) return at.Y >= block.Top && at.Y <= block.Bottom;
        var cell = cells.Values.First(c => ReferenceEquals(c.Lines, frame.Parent)).Box;
        block.Intersect(new Rect(cell.TranslatePoint(new Point(0, 0), DragSurface), cell.RenderSize));
        return block.Contains(at);
    }

    static IEnumerable<DependencyObject> Ancestors(DependencyObject from) =>
        VisualTreeHelper.GetParent(from) is { } parent ? Ancestors(parent).Prepend(parent) : [];

    Button? LineButton(Guid id) => LineButtons().FirstOrDefault(b => (Guid)b.Tag == id);

    sealed class DropLine(UIElement adorned, Action<DrawingContext> paint) : Adorner(adorned)
    {
        protected override void OnRender(DrawingContext drawingContext) => paint(drawingContext);
    }
}
