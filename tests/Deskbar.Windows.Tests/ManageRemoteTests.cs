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

// Manage's "Claude sessions on another PC" section (ManageWindow.Remote.cs), against the real window and a fake link: what
// could break is the wiring, the statuses reaching the text and the buttons reaching the link and the settings.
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

    // The rows ShowServers builds, one per server: each row's Unpair button (if any) and its status line.
    static IReadOnlyList<StackPanel> Rows(ManageWindow window) =>
        Named<StackPanel>(window, "RemoteServersPanel").Children.OfType<StackPanel>().ToList();

    // The Unpair buttons on show (a row keeps its button, collapsed, while its server is not paired).
    static IReadOnlyList<Button> UnpairButtons(ManageWindow window) =>
        Rows(window).SelectMany(r => r.Children.OfType<Button>()).Where(b => b.Visibility == Visibility.Visible).ToList();

    static IReadOnlyList<string> Lines(ManageWindow window) => Rows(window).SelectMany(r => r.Children.OfType<TextBlock>()).Select(t => t.Text).ToList();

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

        Assert.Equal(Visibility.Visible, Named<StackPanel>(window, "RemotePairRow").Visibility);
        Assert.Empty(UnpairButtons(window));
        Assert.Equal(["Not paired with a server."], Lines(window));

        Named<TextBox>(window, "RemoteServerBox").Text = "127.0.0.1:47821";
        Named<TextBox>(window, "RemoteCodeBox").Text = "ABCDE-FGHJK";
        Click(Named<Button>(window, "RemotePairButton"));

        Assert.Equal([("127.0.0.1:47821", "ABCDE-FGHJK")], link.Pairs);
        window.Close();
    });

    // A refused client (the server forgot it, its certificate changed, or it speaks another protocol) is told "Pair again",
    // so the boxes to pair again with have to be there, beside Unpair, which still clears the dead pairing.
    [Fact]
    public void Refused_shows_the_pair_boxes_beside_unpair() => StaThread.Run(() =>
    {
        var link = new FakeLink { Servers = One(new(LinkState.Refused, "100.88.1.2:47821", Problem: "The server no longer knows this PC. Pair again.")) };
        var window = new ManageWindow(Built(), compatibilityMode: false, remote: link);

        Assert.Equal(Visibility.Visible, Named<StackPanel>(window, "RemotePairRow").Visibility);
        Assert.Single(UnpairButtons(window));
        Assert.Equal(["Refused: The server no longer knows this PC. Pair again."], Lines(window));

        Named<TextBox>(window, "RemoteServerBox").Text = "100.88.1.2:47821";
        Named<TextBox>(window, "RemoteCodeBox").Text = "ABCDE-FGHJK";
        Click(Named<Button>(window, "RemotePairButton"));
        Assert.Equal([("100.88.1.2:47821", "ABCDE-FGHJK")], link.Pairs);
        window.Close();
    });

    [Fact]
    public void Paired_shows_unpair_and_the_status_line_and_the_role_box_drives_the_setting() => StaThread.Run(() =>
    {
        var link = new FakeLink { Servers = One(new(LinkState.Connected, "100.88.1.2:47821", "WINSERVER", "2.6.190", DateTimeOffset.Now)) };
        var manager = Built();
        var window = new ManageWindow(manager, compatibilityMode: false, remote: link);

        Assert.Equal(Visibility.Collapsed, Named<StackPanel>(window, "RemotePairRow").Visibility);
        Assert.StartsWith("Connected to WINSERVER, Deskbar 2.6.190.", Assert.Single(Lines(window)));
        Click(Assert.Single(UnpairButtons(window)));
        // The button names its server by id, so two servers sharing a machine name stay apart.
        Assert.Equal([ServerId.ToString("D")], link.Unpaired);

        // The server rows are disabled while the role is off, and the box switches the stored setting.
        Assert.False(Named<StackPanel>(window, "RemoteServerPanel").IsEnabled);
        Named<CheckBox>(window, "RemoteServerOnBox").IsChecked = true;
        Assert.True(manager.State.RemoteServer);
        Assert.True(Named<StackPanel>(window, "RemoteServerPanel").IsEnabled);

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

        Assert.Equal(2, Rows(window).Count);
        Assert.Equal("Connecting to 100.88.1.3:47821…", Lines(window)[1]);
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
}
