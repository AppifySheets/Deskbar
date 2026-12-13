using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// MANAGE'S SERVERS TAB (server-first placement PR 4, docs/superpowers/specs/2026-12-12-server-first-placement-design.md,
// "Manage"; Petre picked layout B of the mockup .claude-mockups/manage-servers/index.html). This file has the frame and two
// of its four cards:
//   * Servers: one grid row per paired server (ShowServers: a status dot, the machine over its state line, OS and label
//     chips, the cpu|mem|disk reading, sessions working of its cap, Pair again for a refused one, Unpair), and the Add a
//     server form, which pairs as `remote pair <host:port> <code>` does.
//   * This PC as a server: the role switch ("Run Claude sessions for another PC", `remote server on|off`), and while it is
//     on, its work folder (`remote root`), where it listens, its labels as chips (`remote labels`), the pairing code
//     (`remote code`) and the paired PC with Forget (`remote forget`).
// The other two cards are ManageWindow.Overflow.cs (`remote overflow`) and ManageWindow.RunOn.cs (`remote run-on`, and the
// client's `remote repos`). Before PR 4 all of this was the Settings tab's "Claude sessions on another PC" section; the
// Settings tab now keeps the session cap and the busy hold, with a line pointing here (OnShowServersTab).
//
// Every handler is a thin adapter onto WorkspaceManager's setters (the settings) or IRemoteLink (pairing); the link host
// follows the settings by itself, so nothing here restarts anything.
//
// THREADS: the link's Changed stream fires on POOL threads with its locks held, so the subscription only hops to the UI
// thread with BeginInvoke (never Invoke, never a blocking call) and reads the statuses from the properties there. A 30 s
// timer redraws as well, so "last heard 2 min ago" keeps moving while nothing changes. The manager's StateChanged (a
// setting changed from the pipe while Manage is open) hops the same way.
public partial class ManageWindow
{
    readonly IRemoteLink? remote;

    // How often the status lines are redrawn when the link says nothing, so relative times stay true.
    static readonly TimeSpan RemoteRedrawEvery = TimeSpan.FromSeconds(30);

    // The chips' and dots' colours, from the mockup. Frozen: a static WPF brush that is not frozen takes the first thread's
    // affinity. The label chip's violet is a wash under the theme's own text colour, so it reads in light mode as in dark.
    static readonly Brush DotOk = FrozenBrush(Color.FromRgb(0x6C, 0xCB, 0x5F));
    static readonly Brush DotWait = FrozenBrush(Color.FromRgb(0xFF, 0xB4, 0x54));
    static readonly Brush DotBad = FrozenBrush(Color.FromRgb(0xFF, 0x99, 0xA4));
    static readonly Brush LabelChipWash = FrozenBrush(Color.FromArgb(0x33, 0xB4, 0x8C, 0xFF));
    static readonly Brush OsChipRim = FrozenBrush(Color.FromArgb(0x66, 0x80, 0x80, 0x80));

    static Brush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    // Fills the boxes once and starts keeping the tab fresh. The Servers tab and the Settings tab's pointer to it are hidden
    // when no link was passed in (the tests that build this window without App).
    void StartRemote()
    {
        if (remote is not { } link)
        {
            ServersTabItem.Visibility = Visibility.Collapsed;
            ServersPointer.Visibility = Visibility.Collapsed;
            return;
        }

        RemoteReposBox.Text = manager.State.ReposFolder ?? "";
        RemoteWorkRootBox.Text = manager.State.RemoteWorkRoot ?? "";
        RemotePortBox.Text = (manager.State.RemotePort ?? LinkEndpoint.DefaultPort).ToString();
        FillRemoteAddresses();
        StartOverflow();
        ShowRemote();

        var changes = link.Changed.Subscribe(_ => Dispatcher.BeginInvoke(ShowRemote));
        // A setting changed from the pipe (`remote overflow`, `remote run-on`, `remote labels`) while Manage is open.
        var settings = manager.StateChanged.Subscribe(_ => Dispatcher.BeginInvoke(ShowRemote));
        var timer = new DispatcherTimer { Interval = RemoteRedrawEvery };
        timer.Tick += (_, _) => ShowRemote();
        timer.Start();
        Closed += (_, _) =>
        {
            changes.Dispose();
            settings.Dispose();
            timer.Stop();
        };
    }

    // The Settings tab's "Servers and overflow: Servers tab" line.
    void OnShowServersTab(object s, RoutedEventArgs e) => ServersTabItem.IsSelected = true;

    // The private addresses this PC could listen on, Tailscale's labelled as such, with the stored one (or the default
    // choice) selected. A stored address that is no longer on this PC stays in the list, marked, so Apply does not
    // silently swap it for another.
    void FillRemoteAddresses()
    {
        var found = ListenAddresses.OnThisMachine().ToList();
        var candidates = ListenAddresses.Candidates(found);
        string Label(IPAddress a) =>
            ListenAddresses.IsTailscale(a) ? $"{a} (Tailscale)"
            : $"{a} ({found.FirstOrDefault(f => f.Item2.Equals(a)).Item1})";

        var stored = manager.State.RemoteListenAddress;
        var items = candidates.Select(a => (Address: a.ToString(), Text: Label(a))).ToList();
        if (stored is not null && items.All(i => i.Address != stored))
            items.Insert(0, (stored, $"{stored} (not on this PC now)"));

        RemoteAddressBox.ItemsSource = items.Select(i => new ComboBoxItem { Content = i.Text, Tag = i.Address }).ToList();
        var selected = stored ?? ListenAddresses.Default(candidates).Match(a => a.ToString(), () => null!);
        RemoteAddressBox.SelectedItem = RemoteAddressBox.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == selected);
    }

    // Redraws everything that follows the link or the settings, and nothing the user may be typing in.
    void ShowRemote()
    {
        if (remote is not { } link) return;
        var now = DateTimeOffset.Now;
        var servers = link.Servers;

        // The Add a server form shows while no server is paired (pairing is the next step), and after Add a server or a
        // refused server's Pair again until it pairs or Cancel closes it.
        RemotePairRow.Visibility = servers.Count == 0 || pairFormOpen ? Visibility.Visible : Visibility.Collapsed;
        RemotePairCancel.Visibility = servers.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShowServers(link, servers, now);

        // A failed pairing changes nothing in the client's status, so it gets a line of its own. A success needs none:
        // its row then reads Connected.
        RemotePairResult.Text = link.LastPair.Where(a => !a.Succeeded).Match(a => $"Pairing with {a.Endpoint} failed: {a.Text}", () => "");
        RemotePairResult.Visibility = RemotePairResult.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // The server half. Setting IsChecked raises the toggle handler, which writes nothing for an unchanged value.
        var on = manager.State.RemoteServer;
        RemoteServerOnBox.IsChecked = on;
        RemoteServerPanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        RemoteServerText.Text = LinkStatusText.Describe(link.Server, now);
        RemoteForgetButton.Visibility = link.Server.PeerMachine is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!on) RemoteCodeText.Text = "";
        ShowLabels();

        // The other two cards read the servers too: the overflow card's This PC line, the Run sessions on dropdowns.
        ShowOverflow();
        ShowRunOn(servers);
    }

    // Whether the Add a server form was opened by Add a server or Pair again (UI thread).
    bool pairFormOpen;

    // --- the Servers card's grid ------------------------------------------------------------------------------------------

    // One server's row in the grid and the parts a repaint changes. Its buttons are made once: ShowRemote runs on every
    // Changed and every 30 s, and a button replaced between press and release loses the click.
    sealed record ServerGridRow(Guid Id, Ellipse Dot, TextBlock Name, TextBlock State, WrapPanel Chips, LoadMeter Meter,
        TextBlock NoReading, TextBlock Sessions, Button PairAgain, Button Unpair)
    {
        // The address Pair again fills in, from the last paint.
        public string Endpoint { get; set; } = "";
    }

    // The server ids the grid was last built for, and its rows (UI thread).
    IReadOnlyList<Guid> shownServers = [];
    IReadOnlyList<ServerGridRow> serverRows = [];
    bool serverGridBuilt;

    // The grid: a head row, then one row per paired server; with none, one line: "Not paired with a server.", or why the
    // stored pairings could not be read. Rebuilt only when the set of servers changes, otherwise repainted in place.
    void ShowServers(IRemoteLink link, IReadOnlyList<ServerLink> servers, DateTimeOffset now)
    {
        var ids = servers.Select(s => s.Id).ToList();
        if (!serverGridBuilt || !ids.SequenceEqual(shownServers))
        {
            BuildServerGrid(ids);
            shownServers = ids;
            serverGridBuilt = true;
        }

        if (servers.Count == 0)
        {
            RemoteServersGrid.Children.OfType<TextBlock>().Where(t => Equals(t.Tag, NoServerTag)).ToList()
                .ForEach(t => t.Text = LinkStatusText.Describe(link.PairingsProblem.Match(
                    problem => new LinkStatus(LinkState.Problem, Problem: problem),
                    () => new LinkStatus(LinkState.NotPaired)), now));
            return;
        }
        serverRows.Zip(servers).ToList().ForEach(p => PaintServerRow(p.First, ServerRowViews.Of(p.Second, now)));
    }

    const string NoServerTag = "no-server";
    internal const string ServerStateTag = "server-state";

    void BuildServerGrid(IReadOnlyList<Guid> ids)
    {
        var grid = RemoteServersGrid;
        grid.Children.Clear();
        grid.RowDefinitions.Clear();
        grid.ColumnDefinitions.Clear();
        new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto, GridLength.Auto, GridLength.Auto }
            .ToList().ForEach(w => grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w }));

        if (ids.Count == 0)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var none = new TextBlock { Tag = NoServerTag, TextWrapping = TextWrapping.Wrap, Opacity = 0.75 };
            Grid.SetColumnSpan(none, 6);
            grid.Children.Add(none);
            serverRows = [];
            return;
        }

        // The head row, small and dim, as the mockup's column heads.
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        new[] { "", "Machine", "OS and labels", "Load", "Sessions", "" }
            .Select((text, column) => (text, column)).ToList()
            .ForEach(h => Place(new TextBlock { Text = h.text, FontSize = 12, Opacity = 0.55, Margin = new Thickness(0, 0, 10, 4) }, 0, h.column));

        serverRows = ids.Select((id, i) => MakeServerRow(id, i + 1)).ToList();

        void Place(UIElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }

        ServerGridRow MakeServerRow(Guid id, int row)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var cell = new Thickness(0, 6, 10, 6);
            var dot = new Ellipse { Width = 8, Height = 8, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            var name = new TextBlock { FontWeight = FontWeights.SemiBold };
            var state = new TextBlock { Tag = ServerStateTag, FontSize = 12, Opacity = 0.65, TextWrapping = TextWrapping.Wrap };
            var machine = new StackPanel { Margin = cell, VerticalAlignment = VerticalAlignment.Center, Children = { name, state } };
            var chips = new WrapPanel { Margin = cell, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 160 };
            var meter = new LoadMeter();
            var noReading = new TextBlock { FontSize = 12, Opacity = 0.5, VerticalAlignment = VerticalAlignment.Center };
            var load = new Grid { Margin = cell, VerticalAlignment = VerticalAlignment.Center, Children = { meter.Element, noReading } };
            var sessions = new TextBlock { Margin = cell, VerticalAlignment = VerticalAlignment.Center, FontSize = 13 };
            var pairAgain = new Button { Content = "Pair again", Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 6, 0), FontSize = 12 };
            var unpair = new Button { Content = "Unpair", Padding = new Thickness(8, 0, 8, 0), FontSize = 12 };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Children = { pairAgain, unpair } };
            var gridRow = new ServerGridRow(id, dot, name, state, chips, meter, noReading, sessions, pairAgain, unpair);

            // Unpair by id, since two servers may share a machine name; the outcome shows through Changed.
            unpair.Click += (_, _) => remote?.Unpair(id.ToString("D")).TapError(Complain);
            // Pair again opens the form filled in with its address: pairing again replaces the dead pairing.
            pairAgain.Click += (_, _) => OpenPairForm(gridRow.Endpoint);

            new (UIElement Element, int Column)[] { (dot, 0), (machine, 1), (chips, 2), (load, 3), (sessions, 4), (buttons, 5) }
                .ToList().ForEach(c => Place(c.Element, row, c.Column));
            return gridRow;
        }
    }

    void PaintServerRow(ServerGridRow row, ServerRowView view)
    {
        row.Endpoint = view.Endpoint;
        row.Dot.Fill = view.Dot switch { ServerDot.Ok => DotOk, ServerDot.Wait => DotWait, _ => DotBad };
        row.Name.Text = view.Machine;
        row.State.Text = view.State;
        // The chips change only with the server's Welcome, so they are made again only when the words differ.
        var words = new[] { view.Os }.Concat(view.Labels).ToList();
        if (!row.Chips.Children.OfType<Border>().Select(b => ((TextBlock)b.Child).Text).SequenceEqual(words))
        {
            row.Chips.Children.Clear();
            row.Chips.Children.Add(Chip(view.Os, os: true));
            view.Labels.ToList().ForEach(label => row.Chips.Children.Add(Chip(label, os: false)));
        }
        view.Readings.Match(
            levels =>
            {
                row.Meter.Show(levels, view.Busy);
                row.Meter.Element.Visibility = Visibility.Visible;
                row.NoReading.Visibility = Visibility.Collapsed;
            },
            () =>
            {
                row.Meter.Element.Visibility = Visibility.Collapsed;
                row.NoReading.Text = view.NoReading;
                row.NoReading.Visibility = Visibility.Visible;
            });
        row.Sessions.Text = view.Sessions;
        row.Sessions.Opacity = view.Readings.HasValue ? 1 : 0.5;
        row.PairAgain.Visibility = view.PairAgain ? Visibility.Visible : Visibility.Collapsed;
    }

    // An OS chip is outlined, a label chip washed in violet, as in the mockup.
    static Border Chip(string text, bool os) => new()
    {
        Child = new TextBlock { Text = text, FontSize = 12 },
        Padding = new Thickness(7, 0, 7, 1),
        Margin = new Thickness(0, 1, 4, 1),
        CornerRadius = new CornerRadius(9),
        Background = os ? Brushes.Transparent : LabelChipWash,
        BorderBrush = os ? OsChipRim : Brushes.Transparent,
        BorderThickness = new Thickness(os ? 1 : 0),
    };

    // --- the Add a server form ---------------------------------------------------------------------------------------------

    void OnRemoteAddServer(object s, RoutedEventArgs e) => OpenPairForm("");

    void OpenPairForm(string endpoint)
    {
        pairFormOpen = true;
        if (endpoint.Length > 0) RemoteServerBox.Text = endpoint;
        ShowRemote();
        (endpoint.Length > 0 ? RemoteCodeBox : RemoteServerBox).Focus();
    }

    void OnRemotePairCancel(object s, RoutedEventArgs e)
    {
        pairFormOpen = false;
        RemoteCodeBox.Text = "";
        ShowRemote();
    }

    // The outcome, good or bad, shows in the grid through Changed; only an attempt that could not start is a dialog. The
    // form closes once the attempt has started; a failure opens nothing again, but its line says why.
    void OnRemotePair(object s, RoutedEventArgs e) =>
        remote?.BeginPair(RemoteServerBox.Text, RemoteCodeBox.Text)
            .Tap(() =>
            {
                RemoteCodeBox.Text = "";
                pairFormOpen = false;
                ShowRemote();
            })
            .TapError(Complain);

    // --- This PC as a server ------------------------------------------------------------------------------------------------

    // The role switch. The link host follows the setting; the server's own status arrives through Changed.
    void OnRemoteServerToggled(object s, RoutedEventArgs e)
    {
        manager.SetRemoteServer(RemoteServerOnBox.IsChecked == true).TapError(Complain);
        if (RemoteServerPanel is not null) RemoteServerPanel.Visibility = manager.State.RemoteServer ? Visibility.Visible : Visibility.Collapsed;
    }

    // An empty box clears the folder; a relative path is refused by the setter. Either way the box then shows what is stored.
    void OnApplyRemoteRepos(object s, RoutedEventArgs e)
    {
        manager.SetReposFolder(OrNull(RemoteReposBox.Text)).TapError(Complain);
        RemoteReposBox.Text = manager.State.ReposFolder ?? "";
    }

    void OnApplyRemoteWorkRoot(object s, RoutedEventArgs e)
    {
        manager.SetRemoteWorkRoot(OrNull(RemoteWorkRootBox.Text)).TapError(Complain);
        RemoteWorkRootBox.Text = manager.State.RemoteWorkRoot ?? "";
    }

    static string? OrNull(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    // Applies address and port together. An address left on the default choice is stored as "none", so the server keeps
    // following the Tailscale address if it appears later; any other pick is pinned.
    void OnApplyRemoteListen(object s, RoutedEventArgs e)
    {
        var picked = (RemoteAddressBox.SelectedItem as ComboBoxItem)?.Tag as string;
        var defaultPick = ListenAddresses.Default(ListenAddresses.Candidates(ListenAddresses.OnThisMachine()))
            .Match(a => a.ToString(), () => null!);
        var address = manager.State.RemoteListenAddress is null && picked == defaultPick ? null : picked;

        (int.TryParse(RemotePortBox.Text.Trim(), out var port)
                ? manager.SetRemoteListen(address, port)
                : Result.Failure("Use a port from 1024 to 65535."))
            .TapError(Complain);
        RemotePortBox.Text = (manager.State.RemotePort ?? LinkEndpoint.DefaultPort).ToString();
    }

    void OnRemoteShowCode(object s, RoutedEventArgs e) =>
        remote?.NewPairingCode()
            .Tap(c => RemoteCodeText.Text = $"{c.Code}  for {c.Endpoint}, valid until {c.Until.ToLocalTime():HH:mm}")
            .TapError(Complain);

    void OnRemoteForget(object s, RoutedEventArgs e) =>
        remote?.Forget().TapError(Complain);

    // --- the server's labels as chips (`remote labels`) ---------------------------------------------------------------------
    //
    // One chip per label with its ✕, then a small box and "+ Add". A label goes out in the server's Welcome, so the link host
    // restarts its listener on a change and the paired PCs see it once they reconnect, in a few seconds. Rebuilt only when
    // the stored labels change, so a word being typed in the box survives every repaint.

    IReadOnlyList<string> shownLabels = [];
    bool labelsBuilt;
    TextBox? labelBox;

    void ShowLabels()
    {
        var labels = manager.State.RemoteLabels ?? [];
        if (labelsBuilt && labels.SequenceEqual(shownLabels)) return;
        labelsBuilt = true;
        shownLabels = labels.ToList();

        RemoteLabelsPanel.Children.Clear();
        labels.ToList().ForEach(label =>
        {
            var remove = new Button
            {
                Content = "✕",
                FontSize = 10,
                Padding = new Thickness(4, 0, 4, 0),
                MinHeight = 0,
                MinWidth = 0,
                Margin = new Thickness(4, 0, 0, 0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                ToolTip = $"Remove the label {label}",
            };
            remove.Click += (_, _) => SetLabels((manager.State.RemoteLabels ?? []).Where(l => l != label));
            RemoteLabelsPanel.Children.Add(new Border
            {
                Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center }, remove } },
                Padding = new Thickness(8, 0, 2, 0),
                Margin = new Thickness(0, 0, 6, 4),
                CornerRadius = new CornerRadius(10),
                Background = LabelChipWash,
                VerticalAlignment = VerticalAlignment.Center,
            });
        });
        labelBox = new TextBox { Width = 90, Margin = new Thickness(0, 0, 6, 4), FontSize = 12, ToolTip = "A new label, like gpu" };
        labelBox.KeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter) return;
            AddTypedLabels();
            e.Handled = true;
        };
        var add = new Button { Content = "+ Add", FontSize = 12, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 0, 4) };
        add.Click += (_, _) => AddTypedLabels();
        RemoteLabelsPanel.Children.Add(labelBox);
        RemoteLabelsPanel.Children.Add(add);
    }

    // The box's words (commas or spaces between, as `remote labels` takes them) join the stored labels.
    void AddTypedLabels()
    {
        var typed = (labelBox?.Text ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (typed.Length == 0) return;
        if (SetLabels((manager.State.RemoteLabels ?? []).Concat(typed)) && labelBox is not null) labelBox.Text = "";
    }

    // The setter refuses a word that is not one label (a space, a slash); the chips then show what is stored.
    bool SetLabels(IEnumerable<string> labels)
    {
        var set = manager.SetRemoteLabels(labels).TapError(Complain).IsSuccess;
        ShowLabels();
        return set;
    }
}
