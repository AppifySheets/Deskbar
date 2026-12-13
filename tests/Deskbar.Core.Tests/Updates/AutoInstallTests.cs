using Deskbar.Core.Persistence;
using Deskbar.Core.Updates;
using Xunit;

namespace Deskbar.Core.Tests.Updates;

// Installing updates by themselves (AutoInstall, AppState.AutoUpdate): off unless asked for, direct build only, and a
// restart only while the user is away.
public class AutoInstallTests
{
    [Fact]
    public void It_is_off_until_the_owner_asks_for_it() =>
        Assert.False(AppState.Empty.AutoUpdate);

    [Fact]
    public void It_applies_only_to_a_direct_build_whose_owner_asked()
    {
        Assert.True(AutoInstall.Applies(autoUpdate: true, packaged: false, testBuild: false));
        Assert.False(AutoInstall.Applies(autoUpdate: false, packaged: false, testBuild: false));
        // The Store installs its own updates, and an exe built from source is never updated.
        Assert.False(AutoInstall.Applies(autoUpdate: true, packaged: true, testBuild: false));
        Assert.False(AutoInstall.Applies(autoUpdate: true, packaged: false, testBuild: true));
    }

    [Fact]
    public void It_restarts_only_once_the_user_has_been_away_long_enough()
    {
        Assert.False(AutoInstall.MayRestart(true, true, AutoInstall.AwayFor - TimeSpan.FromSeconds(1), holding: false));
        Assert.True(AutoInstall.MayRestart(true, true, AutoInstall.AwayFor, holding: false));
        // GetLastInputInfo failing reads as MaxValue, which counts as away.
        Assert.True(AutoInstall.MayRestart(true, true, TimeSpan.MaxValue, holding: false));
    }

    [Fact]
    public void It_never_restarts_while_something_holds_work_a_restart_would_lose() =>
        Assert.False(AutoInstall.MayRestart(true, true, TimeSpan.MaxValue, holding: true));

    [Fact]
    public void Unticking_either_box_while_an_update_waits_stops_the_restart()
    {
        Assert.False(AutoInstall.MayRestart(autoUpdate: false, checkForUpdates: true, TimeSpan.MaxValue, holding: false));
        Assert.False(AutoInstall.MayRestart(autoUpdate: true, checkForUpdates: false, TimeSpan.MaxValue, holding: false));
    }
}
