using System.Text.Json;
using System.Text.Json.Serialization;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Tests.Tasks;

// PROJECTS BECAME THE BAR'S GROUPS (Deskbar task 715d31b6). Settings used to keep a list of projects; a state.json from
// before still holds it under "Projects" (AppState.LegacyProjects), and Migrated() has to move everything that hung off an
// old project's id (open in the Inbox, snooze, assistant record, wake memory, do-next list) to the id of the group it
// became, or those would silently vanish on the first start after the upgrade.
public class ProjectsOntoGroupsTests
{
    static readonly DateTimeOffset Until = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);

    // A bar with groups "GPH" (two members) and "Deskbar" (one), plus a loose workspace, and an old project list: "Gepha"
    // (a different name than its group, matched through the two workspaces they share), "Deskbar" (matched by name) and
    // "Infra" (no group at all). Everything keyed by the old ids.
    sealed record Rig(AppState State, Guid GphGroup, Guid DeskbarGroup, Guid OldGepha, Guid OldDeskbar, Guid OldInfra);

    static Rig Build()
    {
        var gphGroup = Guid.NewGuid();
        var deskbarGroup = Guid.NewGuid();
        var (oldGepha, oldDeskbar, oldInfra) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var web = new Workspace(Guid.NewGuid(), "web", Guid.NewGuid()) { GroupId = gphGroup };
        var api = new Workspace(Guid.NewGuid(), "api", Guid.NewGuid()) { GroupId = gphGroup };
        var bar = new Workspace(Guid.NewGuid(), "Deskbar", Guid.NewGuid()) { GroupId = deskbarGroup };
        var infra = new Workspace(Guid.NewGuid(), "infra", Guid.NewGuid());
        var record = new ManagerRecord("session", new DateOnly(2026, 12, 19));
        var state = AppState.Empty with
        {
            Workspaces = [web, api, bar, infra],
            Groups = [new Group(gphGroup, "GPH"), new Group(deskbarGroup, "Deskbar")],
            LegacyProjects =
            [
                new TaskProject(oldGepha, "Gepha", [web.Id, api.Id]),
                new TaskProject(oldDeskbar, "Deskbar", [bar.Id]),
                new TaskProject(oldInfra, "Infra", [infra.Id]),
            ],
            InboxOpenProjects = [oldGepha, oldInfra],
            ProjectSnoozes = new Dictionary<Guid, ProjectSnooze>
            {
                [oldGepha] = new(Until, Weekends: true, AppliedUntil: Until, AppliedAt: Until.AddDays(-1)),
                [oldInfra] = new(Until),
            },
            Assistants = new Dictionary<Guid, ManagerRecord> { [oldGepha] = record, [oldDeskbar] = record, [oldInfra] = record },
            ProjectNext = new Dictionary<Guid, ProjectNext> { [oldDeskbar] = new("Ship 2.7", Until), [oldInfra] = new("Patch", Until) },
        };
        return new Rig(state, gphGroup, deskbarGroup, oldGepha, oldDeskbar, oldInfra);
    }

    // The keys move to the groups' ids, by name where the names agree and by shared workspaces where they do not, and the
    // project no group matches is dropped with everything that hung off it. Protects: data keyed by a dead id.
    [Fact]
    public void What_hung_off_an_old_project_moves_to_its_group_and_an_unmatched_project_is_dropped()
    {
        var rig = Build();

        var migrated = rig.State.Migrated();

        Assert.Null(migrated.LegacyProjects);
        Assert.Equal([rig.GphGroup], migrated.InboxOpenProjects);
        Assert.Equal([rig.GphGroup], migrated.ProjectSnoozes!.Keys);
        // The assistants' records are not carried (their session folders are named by the old ids), see the next tests.
        Assert.Empty(migrated.Assistants!);
        Assert.Equal([rig.DeskbarGroup], migrated.ProjectNext!.Keys);
        Assert.Equal("Ship 2.7", migrated.ProjectNext[rig.DeskbarGroup].Text);
        // The new projects are the two groups, under the groups' own names.
        Assert.Equal(["GPH", "Deskbar"], migrated.Projects.Select(p => p.Name));
    }

    // The snooze comes over with its applied marks: its tasks still carry the old id, and the sweep re-marks them first
    // (TaskBoard.RemarkProjectSleepers), so clearing the marks would make the sweep take every open task again and put back
    // to sleep one the user woke by hand. Protects: a hand-woken task falling asleep again after the upgrade.
    [Fact]
    public void A_snooze_keeps_its_settings_and_its_applied_marks()
    {
        var rig = Build();

        var snooze = rig.State.Migrated().ProjectSnoozes![rig.GphGroup];

        Assert.Equal(Until, snooze.Until);
        Assert.True(snooze.Weekends);
        Assert.Equal(Until, snooze.AppliedUntil);
        Assert.Equal(Until.AddDays(-1), snooze.AppliedAt);
    }

    // A record names a Claude session that runs in a folder named by the OLD id, so it cannot follow the group. Entries under
    // legacy ids are dropped; an entry under any other key is not an old project's and stays. Protects: a group's assistant
    // resuming in the wrong folder, and the pass-through of keys that are not legacy.
    [Fact]
    public void Assistants_and_watches_under_old_ids_are_dropped_and_other_keys_stay()
    {
        var rig = Build();
        var record = new ManagerRecord("kept", new DateOnly(2026, 12, 19));
        var state = rig.State with
        {
            Assistants = rig.State.Assistants!.Append(new(rig.GphGroup, record)).ToDictionary(kv => kv.Key, kv => kv.Value),
        };

        var migrated = state.Migrated();

        Assert.Equal([rig.GphGroup], migrated.Assistants!.Keys);
        Assert.Equal("kept", migrated.Assistants[rig.GphGroup].SessionId);
        Assert.Empty(migrated.AssistantWatches ?? new Dictionary<Guid, AssistantWatch>());
    }

    // An OLDER build always wrote "Projects": [], so its save brings back an EMPTY LegacyProjects next to maps this build
    // keyed by group ids. Migrating that must leave every map alone; a migration keeping only mapped keys wiped every
    // group's snooze, open state and do-next on the next start. This is the bug this protects against.
    [Fact]
    public void An_empty_legacy_list_beside_group_keyed_maps_changes_no_map()
    {
        var rig = Build();
        var record = new ManagerRecord("session", new DateOnly(2026, 12, 19));
        var snooze = new ProjectSnooze(Until, Weekends: true, AppliedUntil: Until, AppliedAt: Until);
        var state = rig.State with
        {
            LegacyProjects = [],
            InboxOpenProjects = [rig.GphGroup],
            ProjectSnoozes = new Dictionary<Guid, ProjectSnooze> { [rig.GphGroup] = snooze },
            Assistants = new Dictionary<Guid, ManagerRecord> { [rig.GphGroup] = record },
            ProjectNext = new Dictionary<Guid, ProjectNext> { [rig.DeskbarGroup] = new("Ship", Until) },
        };

        var migrated = state.Migrated();

        Assert.Equal([rig.GphGroup], migrated.InboxOpenProjects);
        Assert.Equal(snooze, migrated.ProjectSnoozes![rig.GphGroup]);
        Assert.Equal([rig.GphGroup], migrated.Assistants!.Keys);
        Assert.Equal("Ship", migrated.ProjectNext![rig.DeskbarGroup].Text);
    }

    // When the group's id already holds an entry and an old project maps onto it too, the entry already under the group's id
    // wins (it is newer: written by this build). Protects: an old snooze overwriting a current one.
    [Fact]
    public void On_a_clash_the_entry_already_under_the_group_id_wins()
    {
        var rig = Build();
        var current = new ProjectSnooze(Until.AddDays(7));
        var state = rig.State with
        {
            ProjectSnoozes = new Dictionary<Guid, ProjectSnooze>
            {
                // Listed first so a naive "first wins" would pick the old one.
                [rig.OldGepha] = new(Until),
                [rig.GphGroup] = current,
            },
        };

        var migrated = state.Migrated();

        Assert.Equal(current, migrated.ProjectSnoozes![rig.GphGroup]);
        Assert.Single(migrated.ProjectSnoozes);
    }

    // A group's id in InboxFoldedWorkspaces was its caption folded; a project is folded by default through InboxOpenProjects
    // now, so the old mark goes, while a plain workspace's fold stays. Protects: a group's view staying folded for good.
    [Fact]
    public void A_group_id_leaves_the_folded_list_and_a_workspace_id_stays()
    {
        var rig = Build();
        var plain = rig.State.Workspaces.Single(w => w.Name == "infra").Id;
        var state = rig.State with { InboxFoldedWorkspaces = [rig.GphGroup, plain] };

        var migrated = state.Migrated();

        Assert.Equal([plain], migrated.InboxFoldedWorkspaces);
    }

    // The migration clears LegacyProjects, so a second run does nothing and every start can call it. Protects: remapping
    // twice (the new ids are no old ids, so a second pass would drop everything).
    [Fact]
    public void Migrating_twice_gives_what_migrating_once_gives()
    {
        var once = Build().State.Migrated();

        var twice = once.Migrated();

        Assert.Equal(once.InboxOpenProjects, twice.InboxOpenProjects);
        Assert.Equal(once.ProjectSnoozes, twice.ProjectSnoozes);
        Assert.Equal(once.Assistants, twice.Assistants);
        Assert.Equal(once.ProjectNext, twice.ProjectNext);
        Assert.Null(twice.LegacyProjects);
    }

    // The old list is read from the "Projects" key, and a migrated state writes no such key (the computed Projects is never
    // stored), so a file written by this build cannot be mistaken for an old one. Protects: the key name and WhenWritingNull.
    [Fact]
    public void The_old_projects_key_is_read_into_the_legacy_list_and_never_written_back()
    {
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var id = Guid.NewGuid();
        var workspace = Guid.NewGuid();
        var json = $$"""{"Workspaces":[],"Groups":[],"Projects":[{"Id":"{{id}}","Name":"Gepha","Workspaces":["{{workspace}}"]}]}""";

        var read = JsonSerializer.Deserialize<AppState>(json, options)!;

        var legacy = Assert.Single(read.LegacyProjects!);
        Assert.Equal((id, "Gepha"), (legacy.Id, legacy.Name));
        Assert.Equal([workspace], legacy.Workspaces);
        // The computed property is not read from the file: no group, so no project.
        Assert.Empty(read.Projects);

        var written = JsonSerializer.Serialize(read.Migrated(), options);

        Assert.DoesNotContain("\"Projects\"", written);
        Assert.DoesNotContain("LegacyProjects", written);
    }
}
