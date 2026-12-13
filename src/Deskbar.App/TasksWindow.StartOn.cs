using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// "START ON" in the tasks panel (server-first placement PR 4, section 4 of the mockup .claude-mockups/manage-servers/index.html;
// TasksBoard.StartOn.cs has the act). Two places draw the same list, PlacementChoices.For without "Any server":
//
//   * the "⋯" menus (the panel's line menu and the task window's), "Start on ▸" right under "Start Claude on this":
//       ✓ Auto  servers first
//         This PC
//         ─ Machines
//         IT-PC094  3 of 6
//         VPS-1  connecting        (greyed: not connected, so nothing could start there now)
//         ─ Labels
//         Label: gpu
//     The tick is the task's pin (TaskItem.StartOn, none is Auto). A pick pins the task and starts it, as
//     `task start <id> --on <where>` does.
//   * the add box's pill, "Start on: Auto ▾" after the workspace chip: the same list for the task being added, Auto by
//     default; the pick waits for the add (TasksBoard.NextAddStartsOn) and is pinned on the new task before anything
//     starts it. The pill goes back to Auto whenever the box opens or closes, since it applies to one task only.
// With no server paired the list is empty and neither shows.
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
    // separator and a dim head before the machines and the labels. Shared by the submenu and the pill's menu.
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

    // --- the add box's pill ------------------------------------------------------------------------------------------

    // The pill's word for the task being added (none is Auto). UI thread.
    Maybe<string> addStartOn;

    /// <summary>The pill's menu as last opened, for the tests.</summary>
    internal ContextMenu? StartOnPillMenu { get; private set; }

    /// <summary>The pill's word, for the tests.</summary>
    internal Maybe<string> AddStartOn => addStartOn;

    // "Start on: Auto ▾", or none while no server is paired.
    Button? AddStartOnPill()
    {
        if (Actions?.StartOnChoices is not { } choicesFor || Actions.NextAddStartsOn is null) return null;
        var choices = choicesFor(addStartOn);
        if (choices.Count == 0) return null;
        var text = new TextBlock { Text = $"{StartOnText}: {ShortText(PlacementChoices.TextOf(choices, addStartOn))} ▾", Foreground = Ink, FontSize = 11 };
        Button? pill = null;
        pill = Flat(text, StartOnText, () => OpenStartOnPillMenu(pill!), new Thickness(8, 2, 8, 2));
        pill.Margin = new Thickness(6, 0, 0, 0);
        pill.ToolTip = "Where this task's sessions start. It applies to this task only.";
        return pill;
    }

    // "Auto (servers first)" is just "Auto" on the narrow pill, as the mockup draws it.
    static string ShortText(string text) => text == PlacementChoices.AutoLabel ? "Auto" : text;

    void OpenStartOnPillMenu(Button pill)
    {
        if (Actions?.StartOnChoices is not { } choicesFor) return;
        var menu = new ContextMenu { PlacementTarget = pill, Placement = PlacementMode.Bottom };
        StartOnPillMenu = menu;
        PlacementMenuItems(choicesFor(addStartOn), addStartOn, word =>
        {
            addStartOn = word == SessionHosting.Auto ? Maybe<string>.None : Maybe.From(word);
            PaintAddPlace();
        }).ToList().ForEach(item => menu.Items.Add(item));
        // The box gets the keyboard back however the menu closes, as after the workspace chip's menu.
        menu.Closed += (_, _) => Dispatcher.BeginInvoke(() => { if (AddBoxShown && openMenu is null) AddBox.Focus(); },
            System.Windows.Threading.DispatcherPriority.Input);
        OpenMenu(menu);
    }

    // Hands the pill's word to the board for the add about to happen, and takes it back after, so a refused add leaves
    // nothing pinned for the next one.
    bool WithAddStartOn(Func<bool> add)
    {
        Actions?.NextAddStartsOn?.Invoke(addStartOn);
        try
        {
            return add();
        }
        finally
        {
            Actions?.NextAddStartsOn?.Invoke(Maybe<string>.None);
        }
    }
}
