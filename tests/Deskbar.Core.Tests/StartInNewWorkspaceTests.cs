using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core.Tests;

// Ctrl+click on a taskbar pin (Deskbar task 4a37f370, WorkspaceManager.StartInNewWorkspace.cs): a throwaway workspace
// right below the one in front, a switch into it, and only then the start. The start is a fake that records how many
// switches had been made when it ran, as LinkWorkspaceTests does for the browser.
[Trait("Category", "WindowsOnly")]
public class StartInNewWorkspaceTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly List<int> switchesAtStart = [];

    DateTimeOffset time = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

    WorkspaceManager Started()
    {
        var manager = new WorkspaceManager(desktops, monitor, titles, store, clock: () => time, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    Func<Guid, Result> Start(bool fails = false) => _ =>
    {
        switchesAtStart.Add(desktops.Switches.Count);
        return fails ? Result.Failure("could not start") : Result.Success();
    };

    // The manager follows the current desktop from Windows' change notification, so a switch is both halves.
    void StandOn(WorkspaceManager manager, string workspace)
    {
        desktops.CurrentDesktopId = DesktopOf(manager, workspace);
        desktops.CurrentChangedSubject.OnNext(desktops.CurrentDesktopId);
    }

    static Guid DesktopOf(WorkspaceManager manager, string workspace) =>
        manager.State.Workspaces.Single(w => w.Name == workspace).DesktopId!.Value;

    [Fact]
    public void The_new_workspace_goes_below_the_one_in_front_as_a_throwaway_and_the_start_comes_after_the_switch()
    {
        var manager = Started();
        manager.AddWorkspace("Mail");
        manager.AddWorkspace("Other");
        StandOn(manager, "Mail");

        var made = manager.StartInNewWorkspace("Microsoft Edge", Start());

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.Equal(["Mail", "Microsoft Edge", "Other"], manager.State.Workspaces.Select(w => w.Name));
        var stored = manager.State.Workspaces.Single(w => w.Id == made.Value.Id);
        Assert.True(stored.BrokenOut);
        Assert.Equal(made.Value.DesktopId, desktops.Switches.Last());
        // The start ran with the switch into the new workspace already made, so its window opens there.
        Assert.True(switchesAtStart.Single() > 0 && desktops.Switches[switchesAtStart.Single() - 1] == made.Value.DesktopId);
    }

    [Fact]
    public void A_start_that_fails_takes_the_workspace_away_again()
    {
        var manager = Started();
        manager.AddWorkspace("Mail");
        manager.AddWorkspace("Other");
        StandOn(manager, "Mail");

        var made = manager.StartInNewWorkspace("Microsoft Edge", Start(fails: true));

        Assert.True(made.IsFailure);
        Assert.Equal(["Mail", "Other"], manager.State.Workspaces.Select(w => w.Name));
    }

    // A taken name is made free, as a break-out's is.
    [Fact]
    public void A_name_already_taken_is_made_free()
    {
        var manager = Started();
        manager.AddWorkspace("Mail");
        manager.AddWorkspace("Outlook");
        StandOn(manager, "Mail");

        var made = manager.StartInNewWorkspace("Outlook", Start());

        Assert.True(made.IsSuccess, made.IsFailure ? made.Error : "");
        Assert.NotEqual("Outlook", made.Value.Name);
        Assert.Equal(2, manager.State.Workspaces.Count(w => w.Name.StartsWith("Outlook", StringComparison.Ordinal)));
    }
}
