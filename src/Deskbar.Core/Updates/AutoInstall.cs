namespace Deskbar.Core.Updates;

// Installing updates by themselves (AppState.AutoUpdate, a box in Manage under "Check GitHub for new versions"). OFF by
// default: until now the app never replaced itself without a yes, and a copy only starts doing so when its owner ticks
// the box.
//
// What the box changes, and what it leaves alone:
//   - WHICH releases: none of that. UpdateCadence still decides which release is due (at most one ordinary release a
//     day, a critical one at once, every release for a copy that asked for every release). A release the cadence would
//     have offered is installed instead of offered; one it holds back is held back either way.
//   - HOW: downloaded quietly beside the running exe (UpdateService.DownloadAsync, no progress window), then the same
//     handover the offer's "Update" button runs, but only once nobody has touched the keyboard or mouse for AwayFor.
//     A restart takes the bar and its strips away for a few seconds, which is harmless to someone away from the desk
//     and an interruption to someone using it. Until then the tray menu carries "Restart to update to ..." for anyone
//     who wants it now.
//   - WHERE: the direct build only. The Store copy is updated by the Store (Store packaging design:
//     docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md), and a test build, an exe built from source,
//     is never updated at all (TestBuild).
//
// The rules live here, in Core, so they are tested without a dispatcher, a network or an idle machine; the App only
// wires them up (App.InstallWhenAway).
public static class AutoInstall
{
    // How long without keyboard or mouse input counts as away. Long enough that a pause to read or think does not get the
    // bar pulled out from under someone, short enough that a copy left alone over lunch or overnight is updated by the
    // time its owner is back.
    public static readonly TimeSpan AwayFor = TimeSpan.FromMinutes(3);

    // Whether a release the cadence says to offer is installed by itself instead. All three must hold: the owner asked
    // for it, this copy is the direct build (the Store installs its own), and it is not a test build.
    public static bool Applies(bool autoUpdate, bool packaged, bool testBuild) =>
        autoUpdate && !packaged && !testBuild;

    // Whether a downloaded update may restart Deskbar now. Only while both boxes are still ticked (either can be unticked
    // while an update waits, and then the restart is left to the tray menu item), only once the user has been away for
    // AwayFor, and never while something holds work a restart would lose (`holding`, the App's list of them: a modal
    // dialog, the new-task window or its draft, starts waiting in memory, a start on its way to a server, a full-screen
    // or presentation app, which is someone watching or presenting without touching the keyboard).
    // GetLastInputInfo's failure reads as TimeSpan.MaxValue (InputActivity), which counts as away: the worst a wrong
    // "away" can do is restart a copy that was about to be restarted anyway.
    public static bool MayRestart(bool autoUpdate, bool checkForUpdates, TimeSpan sinceLastInput, bool holding) =>
        autoUpdate && checkForUpdates && sinceLastInput >= AwayFor && !holding;
}
