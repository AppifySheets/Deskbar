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

        // Paired means a stored key exists: the client is dialling, connected, or refused. Unpair shows whenever one does.
        // The Server and Code boxes show whenever pairing is the next step: before any pairing, and while Refused, whose
        // status line ends "Pair again." (the server forgot this PC, its certificate changed, or the protocols differ).
        // Refused is the one state with both: Pair replaces the dead pairing, Unpair just clears it.
        var paired = link.Client.State is LinkState.Connecting or LinkState.Connected or LinkState.Refused;
        var canPair = link.Client.State is not (LinkState.Connecting or LinkState.Connected);
        RemotePairRow.Visibility = canPair ? Visibility.Visible : Visibility.Collapsed;
        RemoteUnpairButton.Visibility = paired ? Visibility.Visible : Visibility.Collapsed;
        RemoteClientText.Text = LinkStatusText.Describe(link.Client, now);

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

    void OnRemoteUnpair(object s, RoutedEventArgs e) =>
        remote?.Unpair().TapError(Complain);

    void OnRemoteShowCode(object s, RoutedEventArgs e) =>
        remote?.NewPairingCode()
            .Tap(c => RemoteCodeText.Text = $"{c.Code}  for {c.Endpoint}, valid until {c.Until.ToLocalTime():HH:mm}")
            .TapError(Complain);

    void OnRemoteForget(object s, RoutedEventArgs e) =>
        remote?.Forget().TapError(Complain);
}
