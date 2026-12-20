using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// PARKED WORKSPACES (Deskbar task 878ffef8, WorkspaceManager.Parking.cs): one per group ("iam.ge group gets one, deskbar
// another"), one below a workspace in no group, never from a throwaway, left out of the switcher, and a proper workspace
// once renamed. The machine TaskWorkspaceTests uses: workspaces on fake desktops, the first one in front.
public class ParkingWorkspaceTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeStore store = new();

    static readonly Group IamGe = new(Guid.NewGuid(), "iam.ge");

    readonly Workspace portal = new(Guid.NewGuid(), "portal", Guid.NewGuid()) { GroupId = IamGe.Id };
    readonly Workspace api = new(Guid.NewGuid(), "api", Guid.NewGuid()) { GroupId = IamGe.Id };
    readonly Workspace mail = new(Guid.NewGuid(), "Mail", Guid.NewGuid());
    readonly Workspace other = new(Guid.NewGuid(), "Other", Guid.NewGuid());

    WorkspaceManager Started(IReadOnlyList<Workspace>? workspaces = null, IReadOnlyList<Group>? groups = null)
    {
        var all = workspaces ?? [portal, api, mail, other];
        all.ToList().ForEach(w => desktops.Desktops.Add(new DesktopInfo(w.DesktopId!.Value, w.Name)));
        store.Stored = AppState.Empty with { Workspaces = [.. all], Groups = [.. groups ?? [IamGe]] };
        desktops.CurrentDesktopId = all[0].DesktopId!.Value;
        var manager = new WorkspaceManager(desktops, monitor, new FakeTitles(), store);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    static Workspace Parking(WorkspaceManager manager, Guid from)
    {
        var parking = manager.ParkingFor(from);
        Assert.True(parking.IsSuccess, parking.IsFailure ? parking.Error : "");
        return parking.Value;
    }

    [Fact]
    public void A_group_gets_one_parked_workspace_as_its_last_row_shared_by_its_members()
    {
        var manager = Started();

        var fromPortal = Parking(manager, portal.Id);
        var fromApi = Parking(manager, api.Id);

        Assert.Equal(fromPortal.Id, fromApi.Id);
        Assert.Equal(["portal", "api", "iam.ge parked", "Mail", "Other"], manager.State.Workspaces.Select(w => w.Name));
        var stored = manager.State.Workspaces.Single(w => w.Id == fromPortal.Id);
        Assert.True(stored.Parking);
        Assert.True(stored.BrokenOut);
        Assert.Equal(IamGe.Id, stored.GroupId);
        Assert.True(manager.IsParking(stored.Id));
        Assert.False(manager.IsParking(portal.Id));
    }

    [Fact]
    public void Another_group_gets_its_own()
    {
        var deskbar = new Group(Guid.NewGuid(), "Deskbar");
        var bar = other with { GroupId = deskbar.Id };
        var manager = Started([portal, api, mail, bar], [IamGe, deskbar]);

        var iam = Parking(manager, portal.Id);
        var ours = Parking(manager, bar.Id);

        Assert.NotEqual(iam.Id, ours.Id);
        Assert.Equal("Deskbar parked", ours.Name);
        Assert.Equal(deskbar.Id, ours.GroupId);
    }

    [Fact]
    public void A_workspace_in_no_group_gets_one_right_below_it_and_no_group_is_made()
    {
        var manager = Started();

        var made = Parking(manager, mail.Id);

        Assert.Equal(["portal", "api", "Mail", "Mail parked", "Other"], manager.State.Workspaces.Select(w => w.Name));
        Assert.Null(made.GroupId);
        Assert.Equal(mail.Id, made.BrokenOutFrom);
        Assert.Single(manager.State.Groups);
        // Found again for the same workspace, and not taken by another ungrouped one.
        Assert.Equal(made.Id, Parking(manager, mail.Id).Id);
        Assert.NotEqual(made.Id, Parking(manager, other.Id).Id);
    }

    [Fact]
    public void Nothing_parks_from_a_parked_or_a_throwaway_workspace()
    {
        var breakOut = other with { BrokenOut = true };
        var manager = Started([portal, api, mail, breakOut]);
        var parked = Parking(manager, portal.Id);

        Assert.True(manager.ParkingFor(parked.Id).IsFailure);
        Assert.True(manager.ParkingFor(breakOut.Id).IsFailure);
        Assert.True(manager.ParkingFor(Guid.NewGuid()).IsFailure);
    }

    [Fact]
    public void A_renamed_parked_workspace_is_a_proper_one_and_the_next_park_makes_a_new_one()
    {
        var manager = Started();
        var parked = Parking(manager, portal.Id);

        Assert.True(manager.RenameWorkspace(parked.Id, "Reading").IsSuccess);

        var renamed = manager.State.Workspaces.Single(w => w.Id == parked.Id);
        Assert.False(renamed.Parking);
        Assert.False(renamed.BrokenOut);
        Assert.NotEqual(parked.Id, Parking(manager, portal.Id).Id);
    }

    [Fact]
    public void The_switcher_leaves_a_parked_workspace_out_unless_it_is_in_front()
    {
        var manager = Started();
        var parked = Parking(manager, portal.Id);

        Assert.DoesNotContain(manager.ByRecentUse().Ordered, w => w.Id == parked.Id);

        desktops.CurrentDesktopId = parked.DesktopId!.Value;
        var inFront = manager.ByRecentUse();
        Assert.Contains(inFront.Ordered, w => w.Id == parked.Id);
        Assert.Equal(parked.Id, inFront.Ordered[inFront.CurrentIndex].Id);
    }
}
