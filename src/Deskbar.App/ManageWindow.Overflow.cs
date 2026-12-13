using System.Windows;
using System.Windows.Controls;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;
using Deskbar.Windows.Performance;

namespace Deskbar.App;

// THE OVERFLOW CARD on Manage's Servers tab (server-first placement PR 4, layout B of the mockup
// .claude-mockups/manage-servers/index.html), the twin of `remote overflow on|off|status` and `remote overflow
// cpu|memory|sessions <n>|default` (AppState.Overflow*, SessionPlacement.WhyNotHere):
//
//   Overflow to this PC                 Off: a start waits for a server.            [ ] On
//   CPU            Same as the busy hold (90%)                                      Set stricter
//   Memory         [75] %  default 85%, the busy hold                               Apply  Reset
//   Sessions here  Same as the cap (10)                                             Set stricter
//   This PC now    |||  cpu 23 | mem 64 | disk 8   2 running, under the line
//
// An unset line IS this PC's ordinary gate (Petre, 2026-12-13), so it reads as the number it copies, with "Set stricter" to
// type one of its own. A line set (or being set) shows its box, the default it would fall back to, Apply and Reset; Reset
// stores nothing, so the line follows the busy hold or the cap again. Away from the busy hold it copies (the spec put
// them side by side; layout B moved it here), which is why the inherited numbers are spelt out.
//
// THIS PC NOW: the bar's own readings (ISystemStats, one a second on a pool thread, hopped here with BeginInvoke), and
// whether a start under auto could overflow here now, from ClaudeSessions.PlacementLoad against the settings.
public partial class ManageWindow
{
    // This PC's readings for "This PC now" (the bar's shared SystemStats) and its load against the overflow line
    // (ClaudeSessions.PlacementLoad). Both optional: the tests that build this window without App pass neither.
    readonly ISystemStats? stats;
    readonly Func<ThisPcLoad> placementLoad = () => ThisPcLoad.Unknown;

    // One line of the card: what it is called, its unit, the stored value (null while unset), the gate it copies, the
    // words for both, and its setter (WorkspaceManager.SetOverflow*, which refuses a number out of range).
    sealed record OverflowLine(string Name, string Unit, Func<int?> Stored, Func<int> Inherited,
        Func<int, string> Same, Func<int, string> Default, Func<int?, Result> Set);

    // A line's controls, made once, repainted by ShowOverflow.
    sealed record OverflowRow(OverflowLine Line, TextBlock Same, StackPanel Editor, TextBox Box, TextBlock DefaultNote,
        Button Stricter, StackPanel EditButtons)
    {
        // The stored value the box was last written from (review of PR 4): the box is written only when the stored value
        // changes, so a number typed and not yet applied survives the repaints (every link change, every 30 s).
        public int? Painted { get; set; }
    }

    IReadOnlyList<OverflowRow> overflowRows = [];
    // The lines "Set stricter" opened that have no value stored yet (UI thread).
    readonly HashSet<string> overflowEditing = [];
    readonly LoadMeter thisPcMeter = new();
    readonly TextBlock thisPcNote = new() { FontSize = 12, Opacity = 0.75, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    Maybe<LoadLevels> thisPcLevels;

    void StartOverflow()
    {
        var lines = new[]
        {
            new OverflowLine("CPU", "%", () => manager.State.OverflowCpu, () => manager.State.BusySettings.Cpu,
                OverflowTexts.SameAsBusyHold, OverflowTexts.DefaultBusyHold, manager.SetOverflowCpu),
            new OverflowLine("Memory", "%", () => manager.State.OverflowMemory, () => manager.State.BusySettings.Memory,
                OverflowTexts.SameAsBusyHold, OverflowTexts.DefaultBusyHold, manager.SetOverflowMemory),
            new OverflowLine("Sessions here", "", () => manager.State.OverflowSessions, () => manager.State.ClaudeMaxSessionsInEffect,
                OverflowTexts.SameAsCap, OverflowTexts.DefaultCap, manager.SetOverflowSessions),
        };
        overflowRows = lines.Select((line, i) => MakeOverflowRow(line, i)).ToList();

        // This PC now: the meter (only once a reading has come) and the line about the overflow.
        OverflowGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var label = new TextBlock { Text = "This PC now", Margin = new Thickness(0, 6, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(label, lines.Length);
        var now = new WrapPanel { Margin = new Thickness(0, 6, 0, 0), Children = { thisPcMeter.Element, thisPcNote } };
        Grid.SetRow(now, lines.Length);
        Grid.SetColumn(now, 1);
        Grid.SetColumnSpan(now, 2);
        OverflowGrid.Children.Add(label);
        OverflowGrid.Children.Add(now);
        thisPcMeter.Element.Visibility = Visibility.Collapsed;

        // One sample a second on a pool thread: only queued here, painted on the UI thread.
        if (stats is not null)
        {
            var samples = stats.Samples.Subscribe(sample => Dispatcher.BeginInvoke(() =>
            {
                thisPcLevels = new LoadLevels(sample.Cpu, sample.Memory, sample.Disk);
                ShowThisPc();
            }));
            Closed += (_, _) => samples.Dispose();
        }
    }

    OverflowRow MakeOverflowRow(OverflowLine line, int row)
    {
        OverflowGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var margin = new Thickness(0, 4, 0, 4);
        var name = new TextBlock { Text = line.Name, VerticalAlignment = VerticalAlignment.Center, Margin = margin };
        var same = new TextBlock { Opacity = 0.75, VerticalAlignment = VerticalAlignment.Center, Margin = margin };
        var box = new TextBox { Width = 80, VerticalAlignment = VerticalAlignment.Center };
        var note = new TextBlock { Opacity = 0.75, FontSize = 12, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var editor = new StackPanel { Orientation = Orientation.Horizontal, Margin = margin, Children = { box } };
        if (line.Unit.Length > 0) editor.Children.Add(new TextBlock { Text = line.Unit, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        editor.Children.Add(note);
        var middle = new Grid { Children = { same, editor } };
        var stricter = new Button { Content = "Set stricter", Padding = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var apply = new Button { Content = "Apply", Padding = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var reset = new Button { Content = "Reset", Padding = new Thickness(10, 0, 10, 0), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var editButtons = new StackPanel { Orientation = Orientation.Horizontal, Children = { apply, reset } };
        var right = new Grid { Children = { stricter, editButtons } };

        // Set stricter opens the box on the number in force now; nothing is stored until Apply.
        stricter.Click += (_, _) =>
        {
            overflowEditing.Add(line.Name);
            box.Text = line.Inherited().ToString();
            ShowOverflow();
            box.Focus();
            box.SelectAll();
        };
        apply.Click += (_, _) => ApplyOverflowLine(line, box.Text);
        box.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            ApplyOverflowLine(line, box.Text);
            e.Handled = true;
        };
        // Reset stores nothing: the line follows its gate again, as `remote overflow <line> default` does.
        reset.Click += (_, _) =>
        {
            line.Set(null).TapError(Complain);
            overflowEditing.Remove(line.Name);
            ShowOverflow();
        };

        new (UIElement Element, int Column)[] { (name, 0), (middle, 1), (right, 2) }.ToList().ForEach(c =>
        {
            Grid.SetRow(c.Element, row);
            Grid.SetColumn(c.Element, c.Column);
            OverflowGrid.Children.Add(c.Element);
        });
        return new OverflowRow(line, same, editor, box, note, stricter, editButtons);
    }

    void ApplyOverflowLine(OverflowLine line, string text)
    {
        (int.TryParse(text.Trim().TrimEnd('%'), out var n) ? line.Set(n) : Result.Failure($"The {line.Name.ToLowerInvariant()} line takes a whole number."))
            .Tap(() => overflowEditing.Remove(line.Name))
            .TapError(Complain);
        ShowOverflow();
    }

    // Repaints the switch, the three lines and This PC now from the settings. A box the user is typing in is left alone.
    void ShowOverflow()
    {
        var overflow = manager.State.Overflow;
        OverflowOnBox.IsChecked = overflow.On;
        OverflowSubtitle.Text = OverflowTexts.Subtitle(overflow.On);
        overflowRows.ToList().ForEach(row =>
        {
            var stored = row.Line.Stored();
            var inherited = row.Line.Inherited();
            var editing = stored.HasValue || overflowEditing.Contains(row.Line.Name);
            row.Same.Text = row.Line.Same(inherited);
            row.Same.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
            row.Stricter.Visibility = editing ? Visibility.Collapsed : Visibility.Visible;
            row.Editor.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            row.EditButtons.Visibility = editing ? Visibility.Visible : Visibility.Collapsed;
            row.DefaultNote.Text = row.Line.Default(inherited);
            if (stored != row.Painted)
            {
                row.Painted = stored;
                if (stored is { } value) row.Box.Text = value.ToString();
            }
        });
        ShowThisPc();
    }

    void ShowThisPc()
    {
        thisPcLevels.Tap(levels =>
        {
            thisPcMeter.Show(levels, busy: false);
            thisPcMeter.Element.Visibility = Visibility.Visible;
        });
        thisPcNote.Text = OverflowTexts.ThisPcNow(placementLoad(), manager.State.Overflow);
    }

    // The switch writes nothing for an unchanged value, so the Checked raised while painting is harmless.
    void OnOverflowToggled(object s, RoutedEventArgs e)
    {
        manager.SetOverflow(OverflowOnBox.IsChecked == true);
        if (OverflowSubtitle is not null) OverflowSubtitle.Text = OverflowTexts.Subtitle(manager.State.Overflow.On);
    }
}
