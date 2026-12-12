using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// "CLAUDE SESSIONS ON ANOTHER PC" in Manage's Settings tab (docs/superpowers/specs/2026-12-07-remote-sessions-design.md,
// plan task 8). Two independent halves, as on the link itself: "This PC" is the client that pairs with a server, the box
// "Run Claude sessions for another PC" turns this PC into that server. Every handler is a thin adapter onto
// WorkspaceManager's setters (the settings) or IRemoteLink (pairing); the link host follows the settings by itself.
//
// The link's Changed stream fires on POOL threads with its locks held, so the subscription only hops to the UI thread with
// BeginInvoke (never Invoke) and reads the statuses from the properties there. A 30 s timer redraws as well, so "last
// heard 2 min ago" keeps moving while nothing changes. Nothing sessions-related runs over the link yet (step 2 of the design).
//
// This PC may be paired with several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md, PR 1):
// each gets its own row, an Unpair button above its status line, built in code because the list changes. With one server
// the section looks exactly as it did with one client line.
public partial class ManageWindow
{
    readonly IRemoteLink? remote;

    // How often the status lines are redrawn when the link says nothing, so relative times stay true.
    static readonly TimeSpan RemoteRedrawEvery = TimeSpan.FromSeconds(30);

    // Fills the boxes once and starts keeping the status lines fresh. The section is hidden when no link was passed in
    // (the tests that build this window without App).
    void StartRemote()
    {
        if (remote is not { } link)
        {
            RemoteSection.Visibility = Visibility.Collapsed;
            return;
        }

        RemoteReposBox.Text = manager.State.ReposFolder ?? "";
        RemoteWorkRootBox.Text = manager.State.RemoteWorkRoot ?? "";
        RemotePortBox.Text = (manager.State.RemotePort ?? LinkEndpoint.DefaultPort).ToString();
        FillRemoteAddresses();
        ShowRemote();

        var changes = link.Changed.Subscribe(_ => Dispatcher.BeginInvoke(ShowRemote));
        var timer = new DispatcherTimer { Interval = RemoteRedrawEvery };
        timer.Tick += (_, _) => ShowRemote();
        timer.Start();
        Closed += (_, _) =>
        {
            changes.Dispose();
            timer.Stop();
        };
    }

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

        // The Server and Code boxes show whenever pairing is the next step: before any pairing, and while a server is
        // Refused, whose status line ends "Pair again." (the server forgot this PC, its certificate changed, or the
        // protocols differ), or has a problem. Pairing a further server beside connected ones goes through `remote pair`
        // for now: showing the boxes then would change how the one-server section looks, which PR 1 must not.
        var servers = link.Servers;
        var canPair = servers.Count == 0 || servers.Any(s => s.Status.State is not (LinkState.Connecting or LinkState.Connected));
        RemotePairRow.Visibility = canPair ? Visibility.Visible : Visibility.Collapsed;
        ShowServers(link, servers, now);

        // A failed pairing changes nothing in the client's status, so it gets a line of its own. A success needs none:
        // the status line above then reads Connected.
        RemotePairResult.Text = link.LastPair.Where(a => !a.Succeeded).Match(a => $"Pairing with {a.Endpoint} failed: {a.Text}", () => "");
        RemotePairResult.Visibility = RemotePairResult.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // The server half. Setting IsChecked raises the toggle handler, which writes nothing for an unchanged value.
        var on = manager.State.RemoteServer;
        RemoteServerOnBox.IsChecked = on;
        RemoteServerPanel.IsEnabled = on;
        RemoteServerText.Text = LinkStatusText.Describe(link.Server, now);
        RemoteForgetButton.Visibility = link.Server.PeerMachine is not null ? Visibility.Visible : Visibility.Collapsed;
        if (!on) RemoteCodeText.Text = "";
    }

    // One row per paired server: its Unpair button, then its status line, each placed and padded as the single button and
    // line were in the XAML. Paired means a stored key exists: the server is being dialled, is connected, or refused it,
    // and Unpair shows for each such one (Refused is the one state with the pair boxes too: Pair replaces the dead pairing,
    // Unpair just clears it). With no server, one line: "Not paired", or why the stored pairings could not be read.
    //
    // The rows are rebuilt only when the set of servers changes. Otherwise each row's line and button are updated in place:
    // ShowRemote runs on every Changed and every 30 s, and a button replaced between press and release loses the click.
    void ShowServers(IRemoteLink link, IReadOnlyList<ServerLink> servers, DateTimeOffset now)
    {
        var ids = servers.Select(s => s.Id).ToList();
        if (!ids.SequenceEqual(shownServers) || RemoteServersPanel.Children.Count == 0)
        {
            RemoteServersPanel.Children.Clear();
            (ids.Count > 0 ? ids.Select(id => Maybe.From(id)) : [Maybe<Guid>.None])
                .Select(ServerRow).ToList()
                .ForEach(row => RemoteServersPanel.Children.Add(row));
            shownServers = ids;
        }

        var rows = RemoteServersPanel.Children.OfType<StackPanel>().ToList();
        if (servers.Count == 0)
            Fill(rows[0], LinkStatusText.Describe(link.PairingsProblem.Match(
                problem => new LinkStatus(LinkState.Problem, Problem: problem),
                () => new LinkStatus(LinkState.NotPaired)), now), paired: false);
        else
            servers.Zip(rows).ToList().ForEach(p => Fill(p.Second, LinkStatusText.Describe(p.First.Status, now),
                paired: p.First.Status.State is LinkState.Connecting or LinkState.Connected or LinkState.Refused));
    }

    // The server ids the rows were last built for (UI thread).
    IReadOnlyList<Guid> shownServers = [];

    // A row: an Unpair button (for a server; it unpairs by id, since two servers may share a machine name), then the line.
    StackPanel ServerRow(Maybe<Guid> server)
    {
        var row = new StackPanel();
        server.Tap(id =>
        {
            var button = new Button { Content = "Unpair", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(60, 6, 0, 0), Padding = new Thickness(12, 0, 12, 0) };
            button.Click += (_, _) => remote?.Unpair(id.ToString("D")).TapError(Complain);
            row.Children.Add(button);
        });
        row.Children.Add(new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(60, 6, 0, 0) });
        return row;
    }

    static void Fill(StackPanel row, string text, bool paired)
    {
        row.Children.OfType<Button>().ToList().ForEach(b => b.Visibility = paired ? Visibility.Visible : Visibility.Collapsed);
        row.Children.OfType<TextBlock>().ToList().ForEach(t => t.Text = text);
    }

    // The role switch. The link host follows the setting; the server's own status arrives through Changed.
    void OnRemoteServerToggled(object s, RoutedEventArgs e)
    {
        manager.SetRemoteServer(RemoteServerOnBox.IsChecked == true).TapError(Complain);
        if (RemoteServerPanel is not null) RemoteServerPanel.IsEnabled = manager.State.RemoteServer;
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

    // The outcome, good or bad, shows in the status lines through Changed; only an attempt that could not start is a dialog.
    void OnRemotePair(object s, RoutedEventArgs e) =>
        remote?.BeginPair(RemoteServerBox.Text, RemoteCodeBox.Text)
            .Tap(() => RemoteCodeBox.Text = "")
            .TapError(Complain);

    void OnRemoteShowCode(object s, RoutedEventArgs e) =>
        remote?.NewPairingCode()
            .Tap(c => RemoteCodeText.Text = $"{c.Code}  for {c.Endpoint}, valid until {c.Until.ToLocalTime():HH:mm}")
            .TapError(Complain);

    void OnRemoteForget(object s, RoutedEventArgs e) =>
        remote?.Forget().TapError(Complain);
}
