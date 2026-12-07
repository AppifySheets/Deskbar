using System.Text.Json.Serialization;

namespace Deskbar.Core.Tasks;

// THE TASKS PANEL'S RESIZABLE COLUMNS (task 3df2d28f, "use space more wisely"; Petre: "let's make it a grid, resizeable",
// "buttons shouldn't take so much space", "arrange them so that we're conserving space and putting as much text as we
// can"). A full line in the panel's List is a grid under a header row: the title takes what is left, and five text
// columns to its right have the widths kept here, which Petre sets by dragging the dividers in the header. The icon
// buttons (the flag toggles, comments, Open Claude, "⋯") are not here: they sit together at the line's right end, as
// narrow as their glyphs, and are not resizable.
//
// Before this every column had a fixed width sized for the widest thing it could ever hold ("2 sessions, 1 live", a
// long workspace name, Reopen), 560 DIP in all, so at a 740 DIP panel the title wrapped at about 140 DIP while the
// columns beside it were mostly air (Petre's screenshot on the task).
//
// Pure, so the window and the tests ask one place: the defaults, the narrowest a column may be dragged to, and how a
// divider's drag turns into a width.

/// <summary>Which resizable column of a full task line, in the order they stand, left to right after the title.</summary>
public enum TaskColumn { Status, Sessions, Assignee, Age, Cost, Workspace }

/// <summary>
/// The widths, in DIPs, of the six resizable columns of a full task line in the tasks panel, saved with the panel
/// (TasksPanelState.Columns). A record of numbers, so two equal sets compare equal and a drag that ends where it started
/// saves nothing (WorkspaceManager.SaveTasksPanel compares).
/// </summary>
public sealed record TaskColumnWidths(double Status, double Sessions, double Assignee, double Age, double Workspace, double Cost = TaskColumnWidths.DefaultCost)
{
    // THE DEFAULTS, measured against what each column usually holds, not the widest it ever could: "In progress" in its
    // chip (the status chip's 10 DIP text, 6 DIP padding each side and its 1 DIP edge); a square and "1 session";
    // "Claude"; an age up to "12h34m" after its 6 DIP margin; "Deskbar" in its chip. Wider content trims with an
    // ellipsis and is whole in the tooltip, and a drag widens the column for good.
    public static readonly TaskColumnWidths Default = new(Status: 72, Sessions: 70, Assignee: 42, Age: 40, Workspace: 72, Cost: DefaultCost);

    // THE COST COLUMN (task b6afd4f1): the dollars a task's sessions spent on it, right-aligned, "$25.69" in the line's
    // 10.5 DIP text, about 40 DIP for "$452.69" with its 6 DIP right margin, before the ellipsis. No wider: at the
    // narrowest full line (TasksPanelLayout.SlimBelow) every DIP of it comes out of the title. Last in the record's
    // parameters, with its default, so a panel state saved before the column existed loads with the column at its usual
    // width (TasksPanelState.ColumnWidths checks it too, in case a reader leaves it at zero).
    public const double DefaultCost = 46;

    /// <summary>The narrowest a column can be dragged to: room for a few letters and the ellipsis, so it never vanishes.</summary>
    public const double MinWidth = 24;

    public double this[TaskColumn column] => column switch
    {
        TaskColumn.Status => Status,
        TaskColumn.Sessions => Sessions,
        TaskColumn.Assignee => Assignee,
        TaskColumn.Age => Age,
        TaskColumn.Cost => Cost,
        _ => Workspace,
    };

    /// <summary>These widths with one column set to <paramref name="width"/>, as given (no clamping: see Dragged).</summary>
    public TaskColumnWidths With(TaskColumn column, double width) => column switch
    {
        TaskColumn.Status => this with { Status = width },
        TaskColumn.Sessions => this with { Sessions = width },
        TaskColumn.Assignee => this with { Assignee = width },
        TaskColumn.Age => this with { Age = width },
        TaskColumn.Cost => this with { Cost = width },
        _ => this with { Workspace = width },
    };

    /// <summary>The six widths in the order the columns stand (the Cost column between Age and Workspace).</summary>
    [JsonIgnore] public IReadOnlyList<double> InOrder => [Status, Sessions, Assignee, Age, Cost, Workspace];

    /// <summary>
    /// What a drag of the divider on <paramref name="column"/>'s LEFT edge makes of the widths. The line is anchored on
    /// its right (the icon buttons stay flush with the right edge), so a column grows to its left: dragging its left
    /// divider left by d widens it by d and the title, to its left, gives up d. Every other column keeps its width, so
    /// the divider follows the pointer. <paramref name="moved"/> is the pointer's move since the press, in DIPs, and
    /// <paramref name="startWidths"/> the widths then; <paramref name="room"/> is what the line could give up then
    /// without the title going under its readable floor or "⋯" leaving the line (the window works it out: the title's
    /// width over its floor plus the menu strip's over "⋯" alone), which caps the growth. With no room a column cannot
    /// grow, but it can still shrink. The column never goes under MinWidth.
    ///
    /// The cap was the title's width less 80 DIP until task 39d58e5b, so a drag could squeeze the title to 80 DIP. Now
    /// the title outranks the columns and the menu strip (Petre's pick, option B on that task): a column grows into the
    /// strip's spare buttons and the title's room over its floor, and no further.
    /// </summary>
    public static TaskColumnWidths Dragged(TaskColumnWidths startWidths, TaskColumn column, double moved, double room)
    {
        var start = startWidths[column];
        var most = start + Math.Max(0, room);
        return startWidths.With(column, Math.Round(Math.Clamp(start - moved, MinWidth, Math.Max(MinWidth, most))));
    }
}
