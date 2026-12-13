using System.IO;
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
// One row per repo folder that has a setting, plus the folders given a row in this window (Add folder, or a pick here).
// Those keep their row at Auto, which is the default and so never stored, until Manage closes or ✕. The dropdown is
// PlacementChoices.For with Any server: Auto (servers first), This PC, Any server, then each machine and each label under
// their heads. ✕ sets the folder back to Auto, which drops its setting. The setting's key is lower case (SessionHosting.KeyOf,
// so a path typed in any case finds it); the row shows the folder as the dialog or the disk spells it.
//
// The rows are rebuilt only when what they show changes (the settings, or the servers' words and names; not their notes,
// which change with every load report), and never while a dropdown is open: ShowRemote runs on every link change and every
// 30 s, and a rebuild would close the list under the pointer. A list's items are made again as it opens, notes included.
public partial class ManageWindow
{
    // The folders given a row in this window, by their key (UI thread): picked with Add folder, or given a place here. They
    // keep their row until Manage closes or ✕, even at Auto, which stores nothing (review of PR 4: picking Auto made the
    // row vanish under the pointer).
    readonly List<string> runOnAdded = [];
    // How Add folder's dialog spelt a folder, by its key, for the row's text.
    readonly Dictionary<string, string> runOnNames = [];
    // What the rows were built from, to rebuild only on a change.
    string runOnShown = "";
    // Set while the rows are being filled, so the dropdowns' SelectionChanged stores nothing then.
    bool runOnFilling;

    void ShowRunOn(IReadOnlyList<ServerLink> servers)
    {
        var hosts = manager.State.SessionHosts ?? new Dictionary<string, string>();
        var stored = hosts.Select(kv => (Key: SessionHosting.KeyOf(kv.Key), Word: kv.Value)).ToList();
        // A folder added here keeps its row whether or not it has a setting now.
        var rows = stored.Select(s => (s.Key, Word: Maybe.From(s.Word)))
            .Concat(runOnAdded.Where(key => stored.All(s => s.Key != key)).Select(key => (Key: key, Word: Maybe<string>.None)))
            .OrderBy(r => r.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
        // Words and labels only (review of PR 4): a machine's note ("3 of 6") changes with every load report, and a rebuild
        // for it would recreate the rows under the pointer and the keyboard. The notes are refreshed when a list opens.
        var choicesKey = string.Join("|", PlacementChoices.For(servers, anyServer: true, Maybe<string>.None).Select(c => $"{c.Word}:{c.Label}"));
        var signature = string.Join(";", rows.Select(r => $"{r.Key}={r.Word.GetValueOrDefault("")}")) + "#" + choicesKey;
        if (signature == runOnShown || RunOnGrid.Children.OfType<ComboBox>().Any(c => c.IsDropDownOpen)) return;
        runOnShown = signature;

        runOnFilling = true;
        try
        {
            BuildRunOn(rows);
        }
        finally
        {
            runOnFilling = false;
        }
    }

    void BuildRunOn(IReadOnlyList<(string Key, Maybe<string> Word)> rows)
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
            var shown = FolderText(r.Key);
            Place(new TextBlock { Text = shown, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = shown, Margin = new Thickness(0, 4, 10, 4) }, r.Row, 0);
            Place(PlacementBox(r.Key, r.Word), r.Row, 1);
            var remove = new Button { Content = "✕", Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "Back to Auto" };
            remove.Click += (_, _) =>
            {
                runOnAdded.Remove(r.Key);
                runOnNames.Remove(r.Key);
                if (r.Word.HasValue) manager.SetSessionHost(r.Key, SessionHosting.Auto).TapError(Complain);
                runOnShown = "";
                ShowRunOn(remote?.Servers ?? []);
            };
            Place(remove, r.Row, 2);
        });
    }

    // The dropdown for one folder: the places, then the machines and the labels under their heads, the stored word picked.
    // Its items are made again each time it opens, so the machines' notes are current without rebuilding the rows.
    ComboBox PlacementBox(string key, Maybe<string> word)
    {
        var box = new ComboBox { Width = 200, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 4, 0, 4) };
        FillPlacementBox(box, key);
        box.DropDownOpened += (_, _) => FillPlacementBox(box, key);
        box.SelectionChanged += (_, _) =>
        {
            if (runOnFilling || box.SelectedItem is not ComboBoxItem { Tag: PlacementChoice picked }) return;
            // The row stays while Manage is open, even at Auto, which drops the stored setting.
            if (!runOnAdded.Contains(key)) runOnAdded.Add(key);
            // A refused word (a name the setter does not take) puts the stored choice back in the box.
            if (manager.SetSessionHost(key, picked.Word).TapError(Complain).IsFailure) FillPlacementBox(box, key);
        };
        return box;
    }

    // The items for the folder's stored word now, with that word selected; nothing is stored while they are filled.
    void FillPlacementBox(ComboBox box, string key)
    {
        var word = SessionHosting.WordOf(manager.State.SessionHosts, key);
        var filling = runOnFilling;
        runOnFilling = true;
        try
        {
            box.Items.Clear();
            PlacementItems(PlacementChoices.For(remote?.Servers ?? [], anyServer: true, word)).ToList().ForEach(item => box.Items.Add(item));
            box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => i.Tag is PlacementChoice c && PlacementChoices.IsCurrent(c, word));
        }
        finally
        {
            runOnFilling = filling;
        }
    }

    // A folder as the person knows it (review of PR 4): the key is lower case (SessionHosting.KeyOf), so a row shows how Add
    // folder's dialog spelt it, or its casing on disk while it exists, and the key itself only for a folder that is gone.
    string FolderText(string key) =>
        runOnNames.TryGetValue(key, out var named) ? named : OnDiskCasing(key).GetValueOrDefault(key);

    // The path with each part spelt as the disk spells it, walking down from the drive; none when a part is missing or the
    // disk cannot be read.
    static Maybe<string> OnDiskCasing(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return Maybe<string>.None;
            var root = Path.GetPathRoot(path)!.ToUpperInvariant();
            var parts = path[root.Length..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Aggregate(Maybe.From(root), (at, part) => at.Bind(dir =>
                Directory.EnumerateDirectories(dir, part).FirstOrDefault() is { } found ? Maybe.From(found) : Maybe<string>.None));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return Maybe<string>.None;
        }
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
        if (!runOnAdded.Contains(key)) runOnAdded.Add(key);
        // The dialog's spelling, when the folder picked is the repo's own (a worktree or a subfolder keys to its repo).
        if (string.Equals(dialog.FolderName.TrimEnd('\\'), key.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) runOnNames[key] = dialog.FolderName.TrimEnd('\\');
        runOnShown = "";
        ShowRunOn(remote?.Servers ?? []);
    }
}
