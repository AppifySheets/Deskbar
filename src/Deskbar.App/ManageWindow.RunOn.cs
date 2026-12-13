using System.Windows;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// "RUN SESSIONS ON" on Manage's Servers tab (server-first placement PR 4, layout B of the mockup
// .claude-mockups/manage-servers/index.html), the twin of `remote run-on <folder> auto|here|server|<machine>|<label>`
// (AppState.SessionHosts, SessionHosting's words, WorkspaceManager.SetSessionHost):
//
//   Folder                     Run sessions on
//   e:\repos\taskspaces        [This PC            v]   ✕
//   e:\repos\remote-agent      [IT-PC094           v]   ✕
//
// One row per repo folder that has a setting, plus the folders "Add folder" picked in this window (shown at Auto until a
// pick stores something: Auto is the default, so it is never stored, and such a row is gone when Manage closes). The
// dropdown is PlacementChoices.For with Any server: Auto (servers first), This PC, Any server, then each machine and each
// label under their heads. ✕ sets the folder back to Auto, which drops its setting. The folder shows as the setting's key,
// which SessionHosting.KeyOf keeps in lower case so a path typed in any case finds it.
//
// The rows are rebuilt only when what they show changes (the settings, or the servers' names and labels), and never while
// a dropdown is open: ShowRemote runs on every link change and every 30 s, and a rebuild would close the list under the
// pointer.
public partial class ManageWindow
{
    // The folders Add folder picked that have no setting yet, by their key (UI thread).
    readonly List<string> runOnAdded = [];
    // What the rows were built from, to rebuild only on a change.
    string runOnShown = "";
    // Set while the rows are being filled, so the dropdowns' SelectionChanged stores nothing then.
    bool runOnFilling;

    void ShowRunOn(IReadOnlyList<ServerLink> servers)
    {
        var hosts = manager.State.SessionHosts ?? new Dictionary<string, string>();
        var stored = hosts.Select(kv => (Key: SessionHosting.KeyOf(kv.Key), Word: kv.Value)).ToList();
        // A folder added here that has since been given a setting (here or from the pipe) is a stored row now.
        runOnAdded.RemoveAll(key => stored.Any(s => s.Key == key));
        var rows = stored.Select(s => (s.Key, Word: Maybe.From(s.Word)))
            .Concat(runOnAdded.Select(key => (Key: key, Word: Maybe<string>.None)))
            .OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var choicesKey = string.Join("|", PlacementChoices.For(servers, anyServer: true, Maybe<string>.None).Select(c => $"{c.Word}:{c.Note}"));
        var signature = string.Join(";", rows.Select(r => $"{r.Key}={r.Word.GetValueOrDefault("")}")) + "#" + choicesKey;
        if (signature == runOnShown || RunOnGrid.Children.OfType<ComboBox>().Any(c => c.IsDropDownOpen)) return;
        runOnShown = signature;

        runOnFilling = true;
        try
        {
            BuildRunOn(rows, servers);
        }
        finally
        {
            runOnFilling = false;
        }
    }

    void BuildRunOn(IReadOnlyList<(string Key, Maybe<string> Word)> rows, IReadOnlyList<ServerLink> servers)
    {
        var grid = RunOnGrid;
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();
        new[] { new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto }
            .ToList().ForEach(w => grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w }));

        void Place(UIElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }

        if (rows.Count == 0)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(new TextBlock { Text = "Every repo runs Auto: servers first, this PC as the overflow.", Opacity = 0.75, TextWrapping = TextWrapping.Wrap }, 0, 0);
            return;
        }

        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Place(new TextBlock { Text = "Folder", FontSize = 12, Opacity = 0.55, Margin = new Thickness(0, 0, 10, 4) }, 0, 0);
        Place(new TextBlock { Text = "Run sessions on", FontSize = 12, Opacity = 0.55, Margin = new Thickness(0, 0, 10, 4) }, 0, 1);

        rows.Select((r, i) => (r.Key, r.Word, Row: i + 1)).ToList().ForEach(r =>
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Place(new TextBlock { Text = r.Key, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = r.Key, Margin = new Thickness(0, 4, 10, 4) }, r.Row, 0);
            Place(PlacementBox(r.Key, r.Word, servers), r.Row, 1);
            var remove = new Button { Content = "✕", Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Back to Auto" };
            remove.Click += (_, _) =>
            {
                runOnAdded.Remove(r.Key);
                if (r.Word.HasValue) manager.SetSessionHost(r.Key, SessionHosting.Auto).TapError(Complain);
                runOnShown = "";
                ShowRunOn(remote?.Servers ?? []);
            };
            Place(remove, r.Row, 2);
        });
    }

    // The dropdown for one folder: the places, then the machines and the labels under their heads, the stored word picked.
    ComboBox PlacementBox(string key, Maybe<string> word, IReadOnlyList<ServerLink> servers)
    {
        var choices = PlacementChoices.For(servers, anyServer: true, word);
        var box = new ComboBox { Width = 200, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
        PlacementItems(choices).ToList().ForEach(item => box.Items.Add(item));
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is PlacementChoice c && PlacementChoices.IsCurrent(c, word));
        box.SelectionChanged += (_, _) =>
        {
            if (runOnFilling || box.SelectedItem is not ComboBoxItem { Tag: PlacementChoice picked }) return;
            manager.SetSessionHost(key, picked.Word).TapError(Complain);
        };
        return box;
    }

    // A list's items: one per choice, its note dim beside it, with a separator and a dim head before the machines and the
    // labels. The separator sits in a disabled item of its own: a bare Separator in a ComboBox is wrapped in a selectable
    // item. The task menu's Start on and the add box's pill draw the same list as menu items (TasksWindow.StartOn.cs).
    internal static IEnumerable<ComboBoxItem> PlacementItems(IReadOnlyList<PlacementChoice> choices) =>
        choices.Select((choice, i) => (choice, head: i == 0 || choices[i - 1].Group != choice.Group ? HeadOf(choice.Group) : null))
            .SelectMany(x => (x.head is null ? Array.Empty<ComboBoxItem>() : [Rule(), Head(x.head)])
                .Append(new ComboBoxItem { Content = ChoiceContent(x.choice), Tag = x.choice }));

    static ComboBoxItem Rule() => new() { Content = new Separator { Margin = new Thickness(0) }, IsEnabled = false, Focusable = false, HorizontalContentAlignment = HorizontalAlignment.Stretch };

    static string? HeadOf(PlacementChoiceGroup group) => group switch
    {
        PlacementChoiceGroup.Machine => "Machines",
        PlacementChoiceGroup.Label => "Labels",
        _ => null,
    };

    static ComboBoxItem Head(string text) => new()
    {
        Content = new TextBlock { Text = text, FontSize = 12, Opacity = 0.55 },
        IsEnabled = false,
        Focusable = false,
    };

    // "VPS-1  connecting": the label, then its note dim.
    internal static StackPanel ChoiceContent(PlacementChoice choice)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = choice.Label });
        if (choice.Note.Length > 0) panel.Children.Add(new TextBlock { Text = choice.Note, FontSize = 12, Opacity = 0.55, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    // Add folder: a folder picker; the folder's repo gets a row at Auto until a pick stores something. A folder that already
    // has a row is not added twice.
    void OnRunOnAddFolder(object s, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "A repo folder to choose where its sessions run", InitialDirectory = manager.State.ReposFolder ?? "" };
        if (dialog.ShowDialog(this) != true) return;
        var key = SessionHosting.KeyOf(dialog.FolderName);
        var stored = (manager.State.SessionHosts ?? new Dictionary<string, string>()).Keys.Select(SessionHosting.KeyOf);
        if (!stored.Contains(key) && !runOnAdded.Contains(key)) runOnAdded.Add(key);
        runOnShown = "";
        ShowRunOn(remote?.Servers ?? []);
    }
}
