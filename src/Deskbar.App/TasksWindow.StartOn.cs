using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// "START ON" in the tasks panel (server-first placement PR 4, section 4 of the mockup .claude-mockups/manage-servers/index.html;
// TasksBoard.StartOn.cs has the act). The "⋯" menus (the panel's line menu and the task window's) draw the list,
// PlacementChoices.For without "Any server", as "Start on ▸" right under "Start Claude on this":
//
//       ✓ Auto  servers first
//         This PC
//         ─ Machines
//         IT-PC094  3 of 6
//         VPS-1  connecting        (greyed: not connected, so nothing could start there now)
//         ─ Labels
//         Label: gpu
//     The tick is the task's pin (TaskItem.StartOn, none is Auto). A pick pins the task and starts it, as
//     `task start <id> --on <where>` does.
// With no server paired the list is empty and it does not show.
public partial class TasksWindow
{
    internal const string StartOnText = "Start on";

    /// <summary>
    /// The "Start on" submenu for a task, shared by the panel's line menu and the task window's "⋯" menu: one item per
    /// place, each pinning and starting the task through <paramref name="later"/> once the menu has closed. None while no
    /// server is paired or nothing can start the task.
    /// </summary>
    internal static MenuItem? StartOnMenu(TasksWindowActions? actions, Guid id, Action<Action> later)
    {
        if (actions?.StartOn is not { } startOn || actions.StartOnChoices is not { } choicesFor) return null;
        var current = actions.StartOnOf?.Invoke(id) ?? Maybe<string>.None;
        var choices = choicesFor(current);
        if (choices.Count == 0) return null;
        var submenu = Item(StartOnText).WithIcon(TaskMenuIcons.RestartOn);
        PlacementMenuItems(choices, current, word => later(() => startOn(id, word))).ToList().ForEach(item => submenu.Items.Add(item));
        return submenu;
    }

    // The list as menu items: a tick on the current word, a greyed item for a place that cannot take a start now, and a
    // separator and a dim head before the machines and the labels.
    static IEnumerable<Control> PlacementMenuItems(IReadOnlyList<PlacementChoice> choices, Maybe<string> current, Action<string> pick) =>
        choices.Select((choice, i) => (choice, head: i > 0 && choices[i - 1].Group != choice.Group || i == 0 && choice.Group != PlacementChoiceGroup.Place
                ? choice.Group == PlacementChoiceGroup.Label ? "Labels" : "Machines"
                : null))
            .SelectMany(x => (x.head is null ? Array.Empty<Control>() : [new Separator(), new MenuItem { Header = new TextBlock { Text = x.head, FontSize = 12, Opacity = 0.6 }, IsEnabled = false }])
                .Append(PlacementMenuItem(x.choice, current, pick)));

    static MenuItem PlacementMenuItem(PlacementChoice choice, Maybe<string> current, Action<string> pick)
    {
        var item = new MenuItem
        {
            Header = ManageWindow.ChoiceContent(choice),
            IsChecked = PlacementChoices.IsCurrent(choice, current),
            IsEnabled = choice.Available,
            Tag = choice,
        };
        item.Click += (_, _) => pick(choice.Word);
        return item;
    }
}
