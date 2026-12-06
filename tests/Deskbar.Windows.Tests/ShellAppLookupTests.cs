using CSharpFunctionalExtensions;
using Deskbar.Windows.Shell;

namespace Deskbar.Windows.Tests;

// An installed app is started through Explorer as shell:AppsFolder\<id> (ShellTaskbarPins.LaunchApp), and Explorer
// given an id nothing carries opens the Documents folder instead of failing (Deskbar task 034342b8: "opening outlook
// in personal opens documents folder", a bookmark of an Outlook PWA that had been uninstalled). So LaunchApp asks the
// shell first. These tests ask the real shell, and none of them starts anything: the only LaunchApp call here is for
// an id the lookup refuses before Explorer is reached.
public class ShellAppLookupTests
{
    // An id shaped like a packaged app's (family!app), which no package on any machine carries.
    const string MadeUp = "Deskbar.Tests.NoSuchApp_0000000000000!App";

    [Fact]
    public void An_app_id_nothing_installed_carries_is_gone() =>
        Assert.True(ShellTaskbarPins.IsGoneApp(MadeUp));

    // File Explorer's own AppUserModelID, present on every Windows: the lookup must not turn away a real app, or every
    // pinned app and App bookmark would stop starting.
    [Fact]
    public void An_installed_app_is_not_gone() =>
        Assert.False(ShellTaskbarPins.IsGoneApp("Microsoft.Windows.Explorer"));

    [Fact]
    public void Starting_a_gone_app_fails_with_its_name_instead_of_opening_Explorer()
    {
        // The guard first: were the lookup ever to stop recognising the made-up id, LaunchApp would really start Explorer
        // (a Documents window on whatever desktop runs the tests). Failing here instead starts nothing.
        Assert.True(ShellTaskbarPins.IsGoneApp(MadeUp));

        var started = ShellTaskbarPins.LaunchApp(MadeUp, "Outlook");

        Assert.True(started.IsFailure);
        Assert.StartsWith("Outlook is not installed on this PC any more", started.Error);
    }
}
