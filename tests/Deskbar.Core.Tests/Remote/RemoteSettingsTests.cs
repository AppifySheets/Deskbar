using System.Text.Json;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests.Remote;

// The remote link's persisted settings (AppState.Remote*, MachineId) and the WorkspaceManager setters behind Manage's
// boxes and the `remote` commands. Plan: docs/superpowers/plans/2026-12-07-remote-sessions-link.md, task 6.
public sealed class RemoteSettingsTests
{
    static WorkspaceManager Manager() => new(new FakeDesktops(), new FakeMonitor(), new FakeTitles(), new FakeStore());

    [Fact]
    public void An_old_state_file_has_the_role_off()
    {
        var state = JsonSerializer.Deserialize<AppState>("{}")!;

        Assert.False(state.RemoteServer);
        Assert.Null(state.RemotePort);
        Assert.Null(state.RemoteWorkRoot);
        Assert.Null(state.RemoteListenAddress);
        Assert.Null(state.MachineId);
    }

    [Fact]
    public void A_relative_work_root_is_refused() =>
        Assert.Equal("Give a full path, like D:\\work.", Manager().SetRemoteWorkRoot("work").Error);

    [Fact]
    public void A_relative_repos_folder_is_refused() =>
        Assert.Equal("Give a full path, like D:\\work.", Manager().SetReposFolder("repos").Error);

    [WindowsFact]
    public void A_full_work_root_is_stored_and_null_clears_it()
    {
        var manager = Manager();

        Assert.True(manager.SetRemoteWorkRoot(@"D:\work").IsSuccess);
        Assert.Equal(@"D:\work", manager.State.RemoteWorkRoot);
        Assert.True(manager.SetRemoteWorkRoot(null).IsSuccess);
        Assert.Null(manager.State.RemoteWorkRoot);
    }

    [Fact]
    public void The_machine_id_is_made_once()
    {
        var manager = Manager();

        var first = manager.MachineId();

        Assert.Equal(first, manager.MachineId());
        Assert.Equal(first, manager.State.MachineId);
    }

    [Fact]
    public void A_port_below_1024_is_refused() =>
        Assert.Equal("Use a port from 1024 to 65535.", Manager().SetRemoteListen(null, 80).Error);

    [Fact]
    public void An_address_that_is_not_an_ip_is_refused() =>
        Assert.Equal("That is not an IP address.", Manager().SetRemoteListen("not-an-ip", null).Error);

    [Fact]
    public void A_good_address_and_port_are_stored()
    {
        var manager = Manager();

        Assert.True(manager.SetRemoteListen("100.64.0.1", 50000).IsSuccess);
        Assert.Equal("100.64.0.1", manager.State.RemoteListenAddress);
        Assert.Equal(50000, manager.State.RemotePort);
    }

    // An unchanged address and port must not persist, or the link host (which watches StateChanged) would see a pulse
    // for nothing; a real change must pulse, which proves the count below is measuring something.
    [Fact]
    public void Setting_the_same_listen_address_and_port_again_does_not_persist()
    {
        var manager = Manager();
        manager.SetRemoteListen("100.64.0.1", 50000);
        var pulses = 0;
        using var subscription = manager.StateChanged.Subscribe(_ => pulses++);

        Assert.True(manager.SetRemoteListen("100.64.0.1", 50000).IsSuccess);
        Assert.Equal(0, pulses);

        manager.SetRemoteListen("100.64.0.2", 50000);
        Assert.True(pulses > 0);
    }

    [Fact]
    public void Turning_the_role_on_is_stored()
    {
        var manager = Manager();

        manager.SetRemoteServer(true);

        Assert.True(manager.State.RemoteServer);
    }
}
