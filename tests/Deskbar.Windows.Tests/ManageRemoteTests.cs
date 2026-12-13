using System.Reactive;
using System.Reactive.Subjects;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core;
using Deskbar.Core.Persistence;
using Deskbar.Core.Remote;

namespace Deskbar.Windows.Tests;

// Manage's Servers tab (ManageWindow.Remote.cs, .Overflow.cs, .RunOn.cs; server-first placement PR 4, layout B), against
// the real window and a fake link: what could break is the wiring, the statuses reaching the text and the buttons reaching
// the link and the settings.
public class ManageRemoteTests
{
    sealed class FakeLink : IRemoteLink
    {
        public LinkStatus Server { get; set; } = new(LinkState.Off);
        public IReadOnlyList<ServerLink> Servers { get; set; } = [];
        public Maybe<string> PairingsProblem { get; set; } = Maybe<string>.None;
        public Subject<Unit> Gone { get; } = new();
        public IObservable<Unit> Changed => Gone;
        public Maybe<PairAttempt> LastPair { get; set; }
        public List<(string Endpoint, string Code)> Pairs { get; } = [];
        public List<string> Unpaired { get; } = [];
        public int Forgotten;

        public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() =>
            Result.Success(("ABCDE-FGHJK", "100.88.1.2:47821", DateTimeOffset.Now.AddMinutes(10)));
        public Result BeginPair(string endpoint, string code) { Pairs.Add((endpoint, code)); return Result.Success(); }
        public Result Unpair(string server) { Unpaired.Add(server); return Result.Success(); }
        public Result Forget() { Forgotten++; return Result.Success(); }

        // Manage does not send app messages; these only satisfy the interface.
        public IObservable<LinkMessage> FromClient { get; } = new Subject<LinkMessage>();
        public Task<Result> ToClient(LinkMessage message) => Task.FromResult(Result.Failure("not connected"));
        public IObservable<ServerMessage> FromServer { get; } = new Subject<ServerMessage>();
        public Task<Result> ToServer(Guid server, LinkMessage message) => Task.FromResult(Result.Failure("not connected"));
    }

    static readonly Guid ServerId = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");

    // One paired server with this status, as the link lists it.
    static IReadOnlyList<ServerLink> One(LinkStatus status) => [new ServerLink(ServerId, "WINSERVER", status)];

    // The Servers card's grid (ShowServers): each server's state line (the line under its name), or with none the one line
    // that says so.
    static Grid ServersGrid(ManageWindow window) => Named<Grid>(window, "RemoteServersGrid");

    static IReadOnlyList<string> Lines(ManageWindow window) =>
        ServersGrid(window).Children.OfType<FrameworkElement>()
            .SelectMany(e => e is StackPanel p ? p.Children.OfType<TextBlock>() : e is TextBlock t ? [t] : [])
            .Where(t => Equals(t.Tag, ManageWindow.ServerStateTag) || Equals(t.Tag, "no-server"))
            .Select(t => t.Text).ToList();

    // The buttons on show in the grid with this caption, in row order.
    static IReadOnlyList<Button> Buttons(ManageWindow window, string caption) =>
        ServersGrid(window).Children.OfType<StackPanel>().SelectMany(p => p.Children.OfType<Button>())
            .Where(b => (string)b.Content == caption && b.Visibility == Visibility.Visible).ToList();

    static IReadOnlyList<Button> UnpairButtons(ManageWindow window) => Buttons(window, "Unpair");

    static WorkspaceManager Built()
    {
        var manager = new WorkspaceManager(new PulsingDesktops { CurrentId = Guid.NewGuid() }, new StubMonitor(), new StubTitles(), new StubStore { Stored = AppState.Empty });
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    static T Named<T>(ManageWindow window, string name) => (T)window.FindName(name)!;

    static void Click(ButtonBase button) => button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void Unpaired_shows_the_pair_boxes_and_pair_hands_them_to_the_link() => StaThread.Run(() =>
    {
        var link = new FakeLink();
        var window = new ManageWindow(Built(), compatibilityMode: false, remote: link);

        Assert.Equal(Visibility.Visible, Named<Border>(window, "RemotePairRow").Visibility);
        Assert.Empty(UnpairButtons(window));
        Assert.Equal(["Not paired with a server."], Lines(window));

        Named<TextBox>(window, "RemoteServerBox").Text = "127.0.0.1:47821";
        Named<TextBox>(window, "RemoteCodeBox").Text = "ABCDE-FGHJK";
        Click(Named<Button>(window, "RemotePairButton"));

        Assert.Equal([("127.0.0.1:47821", "ABCDE-FGHJK")], link.Pairs);
        window.Close();
    });

    // A refused client (the server forgot it, its certificate changed, or it speaks another protocol) is told "Pair again":
    // its row has that button beside Unpair, and it opens the Add a server form filled in with the server's address.
    [Fact]
    public void Refused_offers_pair_again_which_fills_in_the_form() => StaThread.Run(() =>
    {
        var link = new FakeLink { Servers = One(new(LinkState.Refused, "100.88.1.2:47821", Problem: "The server no longer knows this PC. Pair again.")) };
        var window = new ManageWindow(Built(), compatibilityMode: false, remote: link);

        Assert.Equal(Visibility.Collapsed, Named<Border>(window, "RemotePairRow").Visibility);
        Assert.Single(UnpairButtons(window));
        Assert.Equal(["Refused: The server no longer knows this PC. Pair again."], Lines(window));

        Click(Assert.Single(Buttons(window, "Pair again")));
        Assert.Equal(Visibility.Visible, Named<Border>(window, "RemotePairRow").Visibility);
        Assert.Equal("100.88.1.2:47821", Named<TextBox>(window, "RemoteServerBox").Text);
        Named<TextBox>(window, "RemoteCodeBox").Text = "ABCDE-FGHJK";
        Click(Named<Button>(window, "RemotePairButton"));
        Assert.Equal([("100.88.1.2:47821", "ABCDE-FGHJK")], link.Pairs);
        // The attempt has started: the form closes, and the row tells how it goes.
        Assert.Equal(Visibility.Collapsed, Named<Border>(window, "RemotePairRow").Visibility);
        window.Close();
    });

    [Fact]
    public void Add_a_server_opens_the_form_and_cancel_closes_it() => StaThread.Run(() =>
    {
        var link = new FakeLink { Servers = One(new(LinkState.Connected, "100.88.1.2:47821", "WINSERVER", "2.6.190", DateTimeOffset.Now)) };
        var window = new ManageWindow(Built(), compatibilityMode: false, remote: link);

        Assert.Equal(Visibility.Collapsed, Named<Border>(window, "RemotePairRow").Visibility);
        Click(Named<Button>(window, "RemoteAddServerButton"));
        Assert.Equal(Visibility.Visible, Named<Border>(window, "RemotePairRow").Visibility);
        Click(Named<Button>(window, "RemotePairCancel"));
        Assert.Equal(Visibility.Collapsed, Named<Border>(window, "RemotePairRow").Visibility);
        window.Close();
    });

    [Fact]
    public void Paired_shows_unpair_and_the_status_line_and_the_role_box_drives_the_setting() => StaThread.Run(() =>
    {
        var link = new FakeLink { Servers = One(new(LinkState.Connected, "100.88.1.2:47821", "WINSERVER", "2.6.190", DateTimeOffset.Now)) };
        var manager = Built();
        var window = new ManageWindow(manager, compatibilityMode: false, remote: link);

        Assert.Equal(Visibility.Collapsed, Named<Border>(window, "RemotePairRow").Visibility);
        Assert.Equal("Connected, last heard just now", Assert.Single(Lines(window)));
        Click(Assert.Single(UnpairButtons(window)));
        // The button names its server by id, so two servers sharing a machine name stay apart.
        Assert.Equal([ServerId.ToString("D")], link.Unpaired);

        // The server's settings are hidden while the role is off, and the switch drives the stored setting.
        Assert.Equal(Visibility.Collapsed, Named<StackPanel>(window, "RemoteServerPanel").Visibility);
        Named<CheckBox>(window, "RemoteServerOnBox").IsChecked = true;
        Assert.True(manager.State.RemoteServer);
        Assert.Equal(Visibility.Visible, Named<StackPanel>(window, "RemoteServerPanel").Visibility);

        Click(Named<Button>(window, "RemoteShowCodeButton"));
        Assert.StartsWith("ABCDE-FGHJK  for 100.88.1.2:47821, valid until ", Named<TextBlock>(window, "RemoteCodeText").Text);
        window.Close();
    });

    // Several servers (docs/superpowers/specs/2026-12-12-server-first-placement-design.md): a row per server, each with its
    // own Unpair, which drops that server and no other.
    [Fact]
    public void Two_servers_get_a_row_each_and_each_unpair_names_its_own() => StaThread.Run(() =>
    {
        var second = Guid.NewGuid();
        var link = new FakeLink
        {
            Servers =
            [
                new ServerLink(ServerId, "WINSERVER", new(LinkState.Connected, "100.88.1.2:47821", "WINSERVER", "2.6.190", DateTimeOffset.Now)),
                new ServerLink(second, "LINUXBOX", new(LinkState.Connecting, "100.88.1.3:47821")),
            ],
        };
        var window = new ManageWindow(Built(), compatibilityMode: false, remote: link);

        Assert.Equal(2, Lines(window).Count);
        Assert.Equal("Connecting", Lines(window)[1]);
        Click(UnpairButtons(window)[1]);
        Assert.Equal([second.ToString("D")], link.Unpaired);
        window.Close();
    });

    [Fact]
    public void Pairings_that_cannot_be_read_show_why() => StaThread.Run(() =>
    {
        var link = new FakeLink { PairingsProblem = "Could not read the stored pairing: in use" };
        var window = new ManageWindow(Built(), compatibilityMode: false, remote: link);

        Assert.Equal(["Could not read the stored pairing: in use"], Lines(window));
        Assert.Empty(UnpairButtons(window));
        window.Close();
    });

    // "Run sessions on": a stored setting is a row whose dropdown shows it, and a pick stores the new word, as `remote run-on`.
    [Fact]
    public void Run_sessions_on_shows_a_stored_folder_and_a_pick_stores_it() => StaThread.Run(() =>
    {
        var manager = Built();
        Assert.True(manager.SetSessionHost(@"E:\repos\freight", "here").IsSuccess);
        var link = new FakeLink { Servers = One(new(LinkState.Connected, "100.88.1.2:47821", "WINSERVER", "2.6.190", DateTimeOffset.Now)) };
        var window = new ManageWindow(manager, compatibilityMode: false, remote: link);

        var box = Assert.Single(Named<Grid>(window, "RunOnGrid").Children.OfType<ComboBox>());
        Assert.Equal("here", ((PlacementChoice)((ComboBoxItem)box.SelectedItem).Tag).Word);
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(i => i.Tag is PlacementChoice { Word: "WINSERVER" });
        Assert.Equal("WINSERVER", SessionHosting.Of(manager.State.SessionHosts, @"E:\repos\freight"));

        // Auto drops the stored setting, but the row stays while Manage is open (review of PR 4).
        box = Assert.Single(Named<Grid>(window, "RunOnGrid").Children.OfType<ComboBox>());
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().Single(i => i.Tag is PlacementChoice { Word: "auto" });
        Assert.Null(manager.State.SessionHosts);
        link.Gone.OnNext(Unit.Default);
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Single(Named<Grid>(window, "RunOnGrid").Children.OfType<ComboBox>());
        window.Close();
    });

    // The overflow card: an unset line reads as the gate it copies; Set stricter and Apply store a number, Reset clears it.
    [Fact]
    public void An_overflow_line_is_set_stricter_and_reset() => StaThread.Run(() =>
    {
        var manager = Built();
        var link = new FakeLink();
        var window = new ManageWindow(manager, compatibilityMode: false, remote: link);
        var grid = Named<Grid>(window, "OverflowGrid");
        Assert.Contains(grid.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<TextBlock>()),
            t => t.Text == $"Same as the busy hold ({manager.State.BusySettings.Memory}%)");
        // The memory line is the second: Set stricter, a number, Apply.
        var stricter = grid.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<Button>()).Where(b => (string)b.Content == "Set stricter").ToList();
        Click(stricter[1]);
        var box = grid.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<StackPanel>()).SelectMany(p => p.Children.OfType<TextBox>()).ElementAt(1);
        box.Text = "75";
        // A repaint (a link change, the 30 s timer) leaves a number typed and not yet applied alone (review of PR 4).
        link.Gone.OnNext(Unit.Default);
        window.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        Assert.Equal("75", box.Text);
        var apply = grid.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<StackPanel>()).SelectMany(p => p.Children.OfType<Button>()).Where(b => (string)b.Content == "Apply").ElementAt(1);
        Click(apply);
        Assert.Equal(75, manager.State.OverflowMemory);
        var reset = grid.Children.OfType<Grid>().SelectMany(g => g.Children.OfType<StackPanel>()).SelectMany(p => p.Children.OfType<Button>()).Where(b => (string)b.Content == "Reset").ElementAt(1);
        Click(reset);
        Assert.Null(manager.State.OverflowMemory);
        window.Close();
    });

    // The server's labels as chips: typed and added as `remote labels` sets them.
    [Fact]
    public void A_label_typed_on_the_server_card_is_stored() => StaThread.Run(() =>
    {
        var manager = Built();
        var window = new ManageWindow(manager, compatibilityMode: false, remote: new FakeLink());
        var panel = Named<WrapPanel>(window, "RemoteLabelsPanel");

        panel.Children.OfType<TextBox>().Single().Text = "GPU, big";
        Click(panel.Children.OfType<Button>().Single(b => (string)b.Content == "+ Add"));
        Assert.Equal(["gpu", "big"], manager.State.RemoteLabels);
        window.Close();
    });
}
