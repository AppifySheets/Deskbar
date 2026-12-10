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
        public LinkStatus Client { get; set; } = new(LinkState.NotPaired);
        public Subject<Unit> Gone { get; } = new();
        public IObservable<Unit> Changed => Gone;
        public Maybe<PairAttempt> LastPair { get; set; }
        public List<(string Endpoint, string Code)> Pairs { get; } = [];
        public int Unpaired, Forgotten;

        public Result<(string Code, string Endpoint, DateTimeOffset Until)> NewPairingCode() =>
            Result.Success(("ABCDE-FGHJK", "100.88.1.2:47821", DateTimeOffset.Now.AddMinutes(10)));
        public Result BeginPair(string endpoint, string code) { Pairs.Add((endpoint, code)); return Result.Success(); }
        public Result Unpair() { Unpaired++; return Result.Success(); }
        public Result Forget() { Forgotten++; return Result.Success(); }

        // Manage does not send app messages; these only satisfy the interface.
        public IObservable<LinkMessage> FromClient { get; } = new Subject<LinkMessage>();
        public Task<Result> ToClient(LinkMessage message) => Task.FromResult(Result.Failure("not connected"));
        public IObservable<LinkMessage> FromServer { get; } = new Subject<LinkMessage>();
        public Task<Result> ToServer(LinkMessage message) => Task.FromResult(Result.Failure("not connected"));
    }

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
        Assert.Equal(Visibility.Collapsed, Named<Button>(window, "RemoteUnpairButton").Visibility);
        Assert.Equal("Not paired with a server.", Named<TextBlock>(window, "RemoteClientText").Text);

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
        var link = new FakeLink { Client = new(LinkState.Refused, "100.88.1.2:47821", Problem: "The server no longer knows this PC. Pair again.") };
        var window = new ManageWindow(Built(), compatibilityMode: false, remote: link);

        Assert.Equal(Visibility.Visible, Named<StackPanel>(window, "RemotePairRow").Visibility);
        Assert.Equal(Visibility.Visible, Named<Button>(window, "RemoteUnpairButton").Visibility);
        Assert.Equal("Refused: The server no longer knows this PC. Pair again.", Named<TextBlock>(window, "RemoteClientText").Text);

        Named<TextBox>(window, "RemoteServerBox").Text = "100.88.1.2:47821";
        Named<TextBox>(window, "RemoteCodeBox").Text = "ABCDE-FGHJK";
        Click(Named<Button>(window, "RemotePairButton"));
        Assert.Equal([("100.88.1.2:47821", "ABCDE-FGHJK")], link.Pairs);
        window.Close();
    });

    [Fact]
    public void Paired_shows_unpair_and_the_status_line_and_the_role_box_drives_the_setting() => StaThread.Run(() =>
    {
        var link = new FakeLink { Client = new(LinkState.Connected, "100.88.1.2:47821", "WINSERVER", "2.6.190", DateTimeOffset.Now) };
        var manager = Built();
        var window = new ManageWindow(manager, compatibilityMode: false, remote: link);

        Assert.Equal(Visibility.Collapsed, Named<StackPanel>(window, "RemotePairRow").Visibility);
        Assert.StartsWith("Connected to WINSERVER, Deskbar 2.6.190.", Named<TextBlock>(window, "RemoteClientText").Text);
        Click(Named<Button>(window, "RemoteUnpairButton"));
        Assert.Equal(1, link.Unpaired);

        // The server rows are disabled while the role is off, and the box switches the stored setting.
        Assert.False(Named<StackPanel>(window, "RemoteServerPanel").IsEnabled);
        Named<CheckBox>(window, "RemoteServerOnBox").IsChecked = true;
        Assert.True(manager.State.RemoteServer);
        Assert.True(Named<StackPanel>(window, "RemoteServerPanel").IsEnabled);

        Click(Named<Button>(window, "RemoteShowCodeButton"));
        Assert.StartsWith("ABCDE-FGHJK  for 100.88.1.2:47821, valid until ", Named<TextBlock>(window, "RemoteCodeText").Text);
        window.Close();
    });
}
