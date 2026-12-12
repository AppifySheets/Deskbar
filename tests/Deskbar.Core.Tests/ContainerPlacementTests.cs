using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// #132. Petre, after a reboot: "i restarted the computer and taskspaces with it, now i have all
// vscode windows in one of the workspaces", and the fix he asked for: "for vscode, take TaskSpaces
// for the current one, is that the token? attribute TaskSpaces to the correct workspace".
//
// WHY nothing else could place these windows. Seven VS Code windows are one process started with no
// arguments, so RosterIdentity is identical for all of them, and placement memory deliberately
// stands down when another live window shares the identity (SharedIdentityPlacementTests pins that
// rule, and it is right). The folder in the title is the only per-window signal there is, which is
// what TitleToken extracts and what these tests wire to placement.
//
// TWO RULINGS from Petre, both of which these tests exist to hold in place:
//
//   * A folder is learned ONLY when he moves a window by hand. Learning from wherever a window
//     happens to be sitting was rejected for a concrete reason: at the moment he reported this, all
//     seven windows were sitting in one workspace, so observation would have memorised exactly the
//     mess being fixed.
//   * The folder BEATS the roster for that window. The token names one window; the roster names the
//     app. The more specific answer wins, and the roster still answers for a bare editor with no
//     folder open at all.
[Trait("Category", "WindowsOnly")]
public class ContainerPlacementTests
{
    const string CodePath = @"C:\Users\p\AppData\Local\Programs\Microsoft VS Code\Code.exe";

    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();

    Workspace taskSpaces = null!;
    Workspace framework = null!;

    // A VS Code window: one process, no arguments, so every one of these is the SAME identity. The
    // title is the only thing that differs, which is the whole point.
    static WindowInfo Code(nint hwnd, string title) =>
        new(new WindowHandle(hwnd), 21176, "Code", CodePath, title, $"\"{CodePath}\" ");

    const string LoadedTaskSpaces = "WorkspaceManager.cs - TaskSpaces - Visual Studio Code";
    const string LoadedDice = "seed.ts - dice-to-seed - Visual Studio Code";
    const string Bare = "Visual Studio Code";

    WorkspaceManager Started(params WindowInfo[] alreadyOpen) => Started(activator: null, alreadyOpen);

    // With an activator, for the one test that ends processes (Restart all); the rest run as compatibility
    // mode does, with none.
    WorkspaceManager Started(IWindowActivator? activator, params WindowInfo[] alreadyOpen)
    {
        taskSpaces = new Workspace(Guid.NewGuid(), "TaskSpace", Guid.NewGuid());
        framework = new Workspace(Guid.NewGuid(), "framework", Guid.NewGuid());
        new[] { taskSpaces, framework }.ToList()
            .ForEach(w => desktops.Desktops.Add(new DesktopInfo(w.DesktopId!.Value, w.Name)));
        desktops.CurrentDesktopId = framework.DesktopId!.Value; // where the reboot left him
        store.Stored = AppState.Empty with { Workspaces = [taskSpaces, framework] };
        monitor.InitialWindows.AddRange(alreadyOpen);

        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242, activator: activator);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    static void Appears(FakeMonitor monitor, WindowInfo window) =>
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Appeared, window));

    static void Retitled(FakeMonitor monitor, WindowInfo window) =>
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.TitleChanged, window));

    static void Closed(FakeMonitor monitor, WindowInfo window) =>
        monitor.Subject.OnNext(new WindowEvent(WindowEventKind.Disappeared, window));

    // --- learning -----------------------------------------------------------------------------

    [Fact]
    public void Moving_a_window_by_hand_teaches_where_its_folder_lives()
    {
        var manager = Started();
        Appears(monitor, Code(0x901, LoadedTaskSpaces));

        Assert.True(manager.AssignWindow(new WindowHandle(0x901), taskSpaces.Id).IsSuccess);

        var home = Assert.Single(store.Stored.ContainerHomes);
        Assert.Equal("Code", home.ProcessName);
        Assert.Equal("TaskSpaces", home.Token);
        Assert.Equal(taskSpaces.Id, home.WorkspaceId);
    }

    // Petre, overruling the by-hand-only rule I argued for: "why not learn their positions from where
    // they are, not when they're moved. they are in the correct places now", then "it should take a
    // snapshot of where windows are, rather than where they're moved."
    //
    // He is right, and the objection I raised is answered by ORDERING rather than abandoned. A snapshot
    // on its own would memorise a reboot pile; a snapshot that needs a position to survive two sweeps
    // cannot, because the container tier corrects a window the moment it appears. The test below
    // (Correcting_a_pile_beats_learning_it) is the one that holds that race in place.
    //
    // ALREADY OPEN when the app started, and that qualifier is the later ruling below: a window that
    // opens while the app is watching only teaches once it has been moved (see
    // Where_a_window_happens_to_open_is_not_where_it_lives).
    [Fact]
    public void A_window_that_stays_put_teaches_where_its_folder_lives()
    {
        // Sitting in framework, seen, known, drawn in that row. Nobody dragged it through the bar.
        var manager = Started(Code(0x902, LoadedTaskSpaces));
        desktops.WindowPlacements[new WindowHandle(0x902)] = framework.DesktopId!.Value;

        manager.SnapshotContainerHomes();
        manager.SnapshotContainerHomes();

        var home = Assert.Single(store.Stored.ContainerHomes);
        Assert.Equal("TaskSpaces", home.Token);
        Assert.Equal(framework.Id, home.WorkspaceId);
    }

    // One sweep is a glance, not an answer: a window mid-drag, or parked somewhere for a minute, would
    // otherwise rewrite where its folder lives.
    [Fact]
    public void One_sweep_is_not_enough_for_a_position_to_be_believed()
    {
        var manager = Started(Code(0x903, LoadedTaskSpaces));
        desktops.WindowPlacements[new WindowHandle(0x903)] = framework.DesktopId!.Value;

        manager.SnapshotContainerHomes();
        Assert.Empty(store.Stored.ContainerHomes);

        // ...and a position that moved in between starts its two sweeps over.
        desktops.WindowPlacements[new WindowHandle(0x903)] = taskSpaces.DesktopId!.Value;
        manager.SnapshotContainerHomes();
        Assert.Empty(store.Stored.ContainerHomes);

        manager.SnapshotContainerHomes();
        Assert.Equal(taskSpaces.Id, Assert.Single(store.Stored.ContainerHomes).WorkspaceId);
    }

    // Two windows with the same folder open in different workspaces have no single answer, so the
    // snapshot declines rather than picking one. Same reasoning that governs placement memory and the
    // launched-by tier: nothing happens rather than a coin toss.
    [Fact]
    public void A_folder_open_in_two_workspaces_at_once_teaches_nothing()
    {
        var manager = Started(Code(0x904, LoadedTaskSpaces), Code(0x905, LoadedTaskSpaces));
        desktops.WindowPlacements[new WindowHandle(0x904)] = framework.DesktopId!.Value;
        desktops.WindowPlacements[new WindowHandle(0x905)] = taskSpaces.DesktopId!.Value;

        manager.SnapshotContainerHomes();
        manager.SnapshotContainerHomes();

        Assert.Empty(store.Stored.ContainerHomes);
    }

    // A window on a desktop no workspace owns is somewhere else, not at home.
    [Fact]
    public void A_window_outside_every_workspace_teaches_nothing()
    {
        var manager = Started(Code(0x906, LoadedTaskSpaces));
        desktops.WindowPlacements[new WindowHandle(0x906)] = Guid.NewGuid(); // a plain, unnamed desktop

        manager.SnapshotContainerHomes();
        manager.SnapshotContainerHomes();

        Assert.Empty(store.Stored.ContainerHomes);
    }

    // Petre: "rider jumped to services, why?", then "it had a title that belongs to freight, didn't it?"
    //
    // It did, and the app had learned otherwise. Days earlier he was standing in Services when Rider
    // opened the freight solution (repos\freight.ge, whose solution is called app.srline.ge). Nothing
    // had ever taught that container, so nothing corrected the window, and sixteen seconds later the
    // snapshot recorded "rider64/app.srline.ge lives in Services". Today a Rider window for it opened
    // while he stood in freight, and the container tier took it to Services.
    //
    // The ordering argument above only protects a container that already has a home. For one with no
    // home, where a window OPENS is wherever he happened to be standing, which is not a choice. So a
    // window that opened while the app was watching teaches nothing until it has been moved.
    static WindowInfo Rider(nint hwnd, string title) =>
        new(new WindowHandle(hwnd), 61504, "rider64", @"C:\JetBrains\Rider\bin\rider64.exe", title, null);

    [Fact]
    public void Where_a_window_happens_to_open_is_not_where_it_lives()
    {
        var manager = Started();

        // Standing in TaskSpace (Services, on his machine); Rider opens the solution there.
        desktops.WindowPlacements[new WindowHandle(0x930)] = taskSpaces.DesktopId!.Value;
        Appears(monitor, Rider(0x930, "app.srline.ge – Startup.cs"));

        // Far more than the two sweeps a settled position needs: it was there all afternoon.
        Enumerable.Range(0, 5).ToList().ForEach(_ => manager.SnapshotContainerHomes());

        Assert.Empty(store.Stored.ContainerHomes);
    }

    // ...whereas a move is a statement, whoever made it. A drag through the bar already teaches at once;
    // this is the move the app never sees (Task View, Win+Ctrl+arrows), which the snapshot exists for.
    [Fact]
    public void A_window_moved_after_it_opened_teaches_where_it_went()
    {
        var manager = Started();
        desktops.WindowPlacements[new WindowHandle(0x931)] = taskSpaces.DesktopId!.Value;
        Appears(monitor, Rider(0x931, "app.srline.ge – Startup.cs"));
        manager.SnapshotContainerHomes();

        desktops.WindowPlacements[new WindowHandle(0x931)] = framework.DesktopId!.Value;
        manager.SnapshotContainerHomes();
        manager.SnapshotContainerHomes();

        Assert.Equal(framework.Id, Assert.Single(store.Stored.ContainerHomes).WorkspaceId);
    }

    // Once moved, the window is an ordinary one: taking it BACK to where it opened is a choice too.
    [Fact]
    public void Moving_a_window_back_to_where_it_opened_teaches_that()
    {
        var manager = Started();
        desktops.WindowPlacements[new WindowHandle(0x932)] = taskSpaces.DesktopId!.Value;
        Appears(monitor, Rider(0x932, "app.srline.ge – Startup.cs"));
        manager.SnapshotContainerHomes();

        desktops.WindowPlacements[new WindowHandle(0x932)] = framework.DesktopId!.Value;
        manager.SnapshotContainerHomes();
        desktops.WindowPlacements[new WindowHandle(0x932)] = taskSpaces.DesktopId!.Value;
        manager.SnapshotContainerHomes();
        manager.SnapshotContainerHomes();

        Assert.Equal(taskSpaces.Id, Assert.Single(store.Stored.ContainerHomes).WorkspaceId);
    }

    // The app restarts far more often than a Rider window closes: crashes, updates, a relaunch by hand.
    // A restarted app sees every window as "already open", and those ARE learned from where they sit,
    // so if it forgot which ones it had watched open, the first restart would learn today's mistake
    // after all. Which windows opened under watch is kept in state.json for that reason.
    [Fact]
    public void A_restart_still_knows_which_windows_only_opened_where_they_are()
    {
        var manager = Started();
        desktops.WindowPlacements[new WindowHandle(0x933)] = taskSpaces.DesktopId!.Value;
        Appears(monitor, Rider(0x933, "app.srline.ge – Startup.cs"));
        manager.SnapshotContainerHomes();

        // Restart: same window, same process, still sitting where it opened.
        var reopened = new FakeMonitor();
        reopened.InitialWindows.Add(Rider(0x933, "app.srline.ge – Startup.cs"));
        var restarted = new WorkspaceManager(desktops, reopened, new FakeTitles(), store, ownProcessId: 4242);
        Assert.True(restarted.Start().IsSuccess);

        Enumerable.Range(0, 5).ToList().ForEach(_ => restarted.SnapshotContainerHomes());

        Assert.Empty(store.Stored.ContainerHomes);
    }

    // Window handles are recycled. After a reboot the same number can belong to another process
    // entirely, and that window was genuinely open before the app started, so it is learned as usual.
    [Fact]
    public void A_recycled_handle_does_not_inherit_the_record()
    {
        var manager = Started();
        desktops.WindowPlacements[new WindowHandle(0x934)] = taskSpaces.DesktopId!.Value;
        Appears(monitor, Rider(0x934, "app.srline.ge – Startup.cs"));
        manager.SnapshotContainerHomes();

        // Another process, same hwnd, open before this start.
        var reopened = new FakeMonitor();
        reopened.InitialWindows.Add(Code(0x934, LoadedTaskSpaces));
        var restarted = new WorkspaceManager(desktops, reopened, new FakeTitles(), store, ownProcessId: 4242);
        Assert.True(restarted.Start().IsSuccess);

        restarted.SnapshotContainerHomes();
        restarted.SnapshotContainerHomes();

        Assert.Equal(taskSpaces.Id, Assert.Single(store.Stored.ContainerHomes).WorkspaceId);
        Assert.Empty(store.Stored.OpenedWindows);
    }

    // Not every new window arrives as an event. Measured on Petre's machine: about one in nine reached
    // the app through RepairWindowList's adoption instead (330 adoptions against 2,610 arrivals,
    // eight of them VS Code windows), and a window opened minimised to test this one did exactly that.
    // An adopted window may be new or hours old, and the app cannot tell which, so it is treated as one
    // that only opened where it is: the cost of being wrong that way is a window that teaches once it
    // is moved, where the cost the other way is the wrong home this whole ruling is about.
    [Fact]
    public void A_window_the_repair_sweep_finds_teaches_nothing_until_moved()
    {
        var manager = Started();

        // Missed as an event; the five-second repair finds it.
        desktops.WindowPlacements[new WindowHandle(0x936)] = taskSpaces.DesktopId!.Value;
        monitor.InitialWindows.Add(Rider(0x936, "app.srline.ge – Startup.cs"));
        manager.RepairWindowList();

        Enumerable.Range(0, 5).ToList().ForEach(_ => manager.SnapshotContainerHomes());

        Assert.Empty(store.Stored.ContainerHomes);
    }

    // A closed window's record goes with it, or state.json would collect one for every window ever opened.
    [Fact]
    public void Closing_a_window_forgets_where_it_opened()
    {
        var manager = Started();
        desktops.WindowPlacements[new WindowHandle(0x935)] = taskSpaces.DesktopId!.Value;
        Appears(monitor, Rider(0x935, "app.srline.ge – Startup.cs"));
        manager.SnapshotContainerHomes();
        Assert.Single(store.Stored.OpenedWindows);

        Closed(monitor, Rider(0x935, "app.srline.ge – Startup.cs"));

        Assert.Empty(store.Stored.OpenedWindows);
    }

    // THE RACE, and the reason a snapshot is safe at all. A reboot puts every window in one workspace;
    // the container tier corrects them as they appear; the snapshot only ever sees the corrected state.
    // If this ever fails, the snapshot has started memorising exactly the mess #132 was about.
    [Fact]
    public void Correcting_a_pile_beats_learning_it()
    {
        var manager = Started();

        // Taught, however that happened: this folder lives in TaskSpace.
        Appears(monitor, Code(0x907, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x907), taskSpaces.Id).IsSuccess);
        Assert.Equal(taskSpaces.Id, Assert.Single(store.Stored.ContainerHomes).WorkspaceId);
        Closed(monitor, Code(0x907, LoadedTaskSpaces));

        // The reboot: a new window, dumped on whatever desktop was current.
        desktops.WindowPlacements[new WindowHandle(0x917)] = framework.DesktopId!.Value;
        Appears(monitor, Code(0x917, LoadedTaskSpaces));

        // Corrected on arrival, so both sweeps agree on TaskSpace and the home survives.
        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x917)]);
        manager.SnapshotContainerHomes();
        manager.SnapshotContainerHomes();

        Assert.Equal(taskSpaces.Id, Assert.Single(store.Stored.ContainerHomes).WorkspaceId);
    }

    // The same race in the other order: Deskbar restarting into a pile, where the windows never pass
    // through OnAppeared at all. RestorePlacements has to correct them, which is why the container tier
    // is exempt from SafeToRestore -- otherwise a window sitting in a workspace would be left there and
    // the next two sweeps would learn it.
    [Fact]
    public void Restarting_into_a_pile_takes_the_windows_home()
    {
        var manager = Started();
        Appears(monitor, Code(0x908, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x908), taskSpaces.Id).IsSuccess);
        Closed(monitor, Code(0x908, LoadedTaskSpaces));

        // Restart, with the editor already open and its window piled in framework.
        var reopened = new FakeMonitor();
        reopened.InitialWindows.Add(Code(0x918, LoadedTaskSpaces));
        desktops.WindowPlacements[new WindowHandle(0x918)] = framework.DesktopId!.Value;
        var restarted = new WorkspaceManager(desktops, reopened, new FakeTitles(), store, ownProcessId: 4242);
        Assert.True(restarted.Start().IsSuccess);

        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x918)]);
    }

    // Moving the same folder somewhere else replaces the answer rather than adding a second one. A
    // folder lives in one place, and two homes for one token would be a coin toss.
    [Fact]
    public void Teaching_the_same_folder_twice_keeps_only_the_later_answer()
    {
        var manager = Started();
        Appears(monitor, Code(0x903, LoadedTaskSpaces));

        Assert.True(manager.AssignWindow(new WindowHandle(0x903), taskSpaces.Id).IsSuccess);
        Assert.True(manager.AssignWindow(new WindowHandle(0x903), framework.Id).IsSuccess);

        var home = Assert.Single(store.Stored.ContainerHomes);
        Assert.Equal(framework.Id, home.WorkspaceId);
    }

    // Two folders of the SAME app are two independent answers. This is the case the roster cannot
    // express at all, and the reason the whole feature exists.
    [Fact]
    public void Two_folders_of_one_app_live_in_two_workspaces()
    {
        var manager = Started();
        Appears(monitor, Code(0x904, LoadedTaskSpaces));
        Appears(monitor, Code(0x905, LoadedDice));

        Assert.True(manager.AssignWindow(new WindowHandle(0x904), taskSpaces.Id).IsSuccess);
        Assert.True(manager.AssignWindow(new WindowHandle(0x905), framework.Id).IsSuccess);

        Assert.Equal(taskSpaces.Id, store.Stored.ContainerHomes.Single(h => h.Token == "TaskSpaces").WorkspaceId);
        Assert.Equal(framework.Id, store.Stored.ContainerHomes.Single(h => h.Token == "dice-to-seed").WorkspaceId);
    }

    // --- placing ------------------------------------------------------------------------------

    [Fact]
    public void A_window_that_reopens_with_a_known_folder_goes_home()
    {
        var manager = Started();
        Appears(monitor, Code(0x906, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x906), taskSpaces.Id).IsSuccess);
        Closed(monitor, Code(0x906, LoadedTaskSpaces));

        // The reboot: a new hwnd, opened on whatever desktop he happened to be standing on.
        Appears(monitor, Code(0x916, LoadedTaskSpaces));

        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x916)]);
    }

    // Petre, 2026-11-07: "check why vscode windows didn't go to their corresponding deskbars". VS Code
    // restored five windows with a folder open and no editor tab, so each was titled with the folder
    // alone, "hris.ifc.ge - Visual Studio Code", and the tier read that as no folder at all. The
    // windows stayed piled on whichever desktop was current although every folder had a learned home.
    [Fact]
    public void A_window_restored_with_no_editor_open_still_goes_home()
    {
        var manager = Started();
        Appears(monitor, Code(0x921, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x921), taskSpaces.Id).IsSuccess);
        Closed(monitor, Code(0x921, LoadedTaskSpaces));

        // The restart brings back more than one editor, as it did on his machine (eleven). With another
        // live window sharing the identity the roster stands down, so the folder is the ONLY thing that
        // can place this window; with one window alone the roster would answer and hide the bug.
        desktops.WindowPlacements[new WindowHandle(0x924)] = framework.DesktopId!.Value;
        Appears(monitor, Code(0x924, LoadedDice));

        // Same folder, no tab, dumped on framework where he happened to be standing.
        desktops.WindowPlacements[new WindowHandle(0x922)] = framework.DesktopId!.Value;
        Appears(monitor, Code(0x922, "TaskSpaces - Visual Studio Code"));

        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x922)]);
    }

    // The other half, and the limit of the fix: a folder nobody has taught yet, shown with no tab
    // open, is indistinguishable from a file opened with no folder. It must teach nothing, or a file
    // name would become a home. It is learned the ordinary way once a tab puts the folder second.
    [Fact]
    public void A_folder_only_title_for_an_unknown_folder_teaches_nothing()
    {
        var manager = Started();
        Appears(monitor, Code(0x923, "notes.txt - Visual Studio Code"));

        Assert.True(manager.AssignWindow(new WindowHandle(0x923), taskSpaces.Id).IsSuccess);

        Assert.Empty(store.Stored.ContainerHomes);
    }

    // Petre, when TitleToken was first written: "so i open vscode, then i load a folder in it, that
    // should take it to the correct workspace." A window exists before its folder has loaded, so the
    // title change is the only moment the folder can be acted on.
    //
    // The middle assertion is the one that shaped the code. A bare editor window is placed AT ONCE by
    // the roster, so by the time the folder loads the window already has a membership -- and every
    // other tier here refuses to touch a placed window. If the container tier did the same, the answer
    // would always arrive too late to be used. So it is the one tier allowed to correct a placement,
    // once per folder.
    [Fact]
    public void A_folder_loaded_after_the_window_opened_still_takes_it_home()
    {
        var manager = Started();

        // Taught: this folder lives in TaskSpace.
        Appears(monitor, Code(0x907, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x907), taskSpaces.Id).IsSuccess);
        Closed(monitor, Code(0x907, LoadedTaskSpaces));

        // Taught separately: the APP lives in framework. A bare window, so no folder is learned.
        Appears(monitor, Code(0x908, Bare));
        // Workspace memory is opt-in per app (PlacementMemory.For), and the bare window below needs it.
        Assert.True(manager.RememberWorkspace(new WindowHandle(0x908), true).IsSuccess);
        Assert.True(manager.AssignWindow(new WindowHandle(0x908), framework.Id).IsSuccess);
        Closed(monitor, Code(0x908, Bare));

        // Opens bare, so the roster answers and puts it in framework. Correct, and not the end of it.
        Appears(monitor, Code(0x917, Bare));
        Assert.Equal(framework.DesktopId, desktops.WindowPlacements[new WindowHandle(0x917)]);

        Retitled(monitor, Code(0x917, LoadedTaskSpaces));

        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x917)]);
    }

    // The precedence ruling. The roster says Code.exe lives in framework; the folder says this
    // window's project lives in TaskSpace. The folder is about this window, so it wins.
    [Fact]
    public void The_folder_beats_what_the_roster_says_about_the_app()
    {
        var manager = Started();

        // Taught the folder first...
        Appears(monitor, Code(0x908, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x908), taskSpaces.Id).IsSuccess);
        Closed(monitor, Code(0x908, LoadedTaskSpaces));

        // ...then taught the APP, with a window that has no folder open at all. AddEntry strips the
        // identity from every other workspace, so the roster now says framework and only framework.
        Appears(monitor, Code(0x909, Bare));
        Assert.True(manager.AssignWindow(new WindowHandle(0x909), framework.Id).IsSuccess);
        Closed(monitor, Code(0x909, Bare));

        Appears(monitor, Code(0x919, LoadedTaskSpaces));

        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x919)]);
    }

    // ...and the other half of that: with no folder to go on, the roster is still the answer. The
    // token tier must not swallow the case placement memory was built for.
    [Fact]
    public void With_no_folder_open_the_roster_still_places_the_window()
    {
        var manager = Started();
        Appears(monitor, Code(0x910, Bare));
        // Workspace memory is opt-in per app (PlacementMemory.For); this test is about what it does once given.
        Assert.True(manager.RememberWorkspace(new WindowHandle(0x910), true).IsSuccess);
        Assert.True(manager.AssignWindow(new WindowHandle(0x910), framework.Id).IsSuccess);
        Closed(monitor, Code(0x910, Bare));

        Appears(monitor, Code(0x920, Bare));

        Assert.Equal(framework.DesktopId, desktops.WindowPlacements[new WindowHandle(0x920)]);
    }

    // A folder placement is about ONE WINDOW, so it must not claim the app for that workspace.
    // RosterAdd strips an identity from every other workspace, and that is precisely the mechanism
    // behind "i'm starting the edge browser and it immediately goes to personal": an inference about
    // one window must never rewrite what Petre taught the app by hand. Same reasoning as #94.
    [Fact]
    public void Going_home_does_not_move_the_app_in_the_roster()
    {
        var manager = Started();
        Appears(monitor, Code(0x911, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x911), taskSpaces.Id).IsSuccess);
        Closed(monitor, Code(0x911, LoadedTaskSpaces));

        Appears(monitor, Code(0x912, Bare));
        Assert.True(manager.AssignWindow(new WindowHandle(0x912), framework.Id).IsSuccess);
        Closed(monitor, Code(0x912, Bare));

        Appears(monitor, Code(0x921, LoadedTaskSpaces));

        // Placed in TaskSpace by its folder, and the roster still says the APP lives in framework.
        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x921)]);
        Assert.Empty(store.Stored.Inventory.GetValueOrDefault(taskSpaces.Id, []));
        Assert.Single(store.Stored.Inventory.GetValueOrDefault(framework.Id, []));
    }

    // --- the rename trap ----------------------------------------------------------------------

    // Petre's own rename rule is `ProcessName Code -> VSC`, so every VS Code window on his machine is
    // titled exactly "VSC" on screen and the folder is nowhere to be seen. The ledger already shows
    // what that costs: it holds an entry reading OriginalTitle "VSC", a rename recorded against a
    // title the app had itself rewritten.
    //
    // So the folder has to be taken from the title the APP wrote, at the moment it writes it, and our
    // own short name must never be mistaken for a folder.
    [Fact]
    public void Our_own_short_name_is_never_learned_as_a_folder()
    {
        var manager = Started();

        // Renamed by APP, which is the rule he actually has: keyed on the process, so it covers every
        // VS Code window and survives every title rewrite.
        Appears(monitor, Code(0x913, Bare));
        Assert.True(manager.RenameApp(new WindowHandle(0x913), "VSC").IsSuccess);
        Assert.Equal("VSC", titles.Titles[new WindowHandle(0x913)]);

        // VS Code then loads the folder and writes its own title. We note the folder and re-apply.
        Retitled(monitor, Code(0x913, LoadedTaskSpaces));
        // ...which produces a NAMECHANGE carrying OUR name back at us. It is not a folder.
        Retitled(monitor, Code(0x913, "VSC"));

        Assert.True(manager.AssignWindow(new WindowHandle(0x913), taskSpaces.Id).IsSuccess);

        var home = Assert.Single(store.Stored.ContainerHomes);
        Assert.Equal("TaskSpaces", home.Token);
    }

    // The other half of the rename trap, and the one a crash leaves behind. A run that DIES -- a real
    // crash, or a forced kill -- never restores the titles it wrote, so the window keeps our short name
    // while the next run starts with an empty ledger and no way to know it was ours. Petre lost two
    // runs to that today.
    //
    // It only became dangerous when a bare title started counting as a container: an RDM window still
    // wearing "RDP" would otherwise be learned as a session called RDP, and that wrong home would
    // stick. The rename RULES are the memory the ledger has lost, so they answer instead.
    [Fact]
    public void A_title_left_behind_by_a_dead_run_is_not_a_container()
    {
        taskSpaces = new Workspace(Guid.NewGuid(), "TaskSpace", Guid.NewGuid());
        framework = new Workspace(Guid.NewGuid(), "framework", Guid.NewGuid());
        new[] { taskSpaces, framework }.ToList()
            .ForEach(w => desktops.Desktops.Add(new Abstractions.DesktopInfo(w.DesktopId!.Value, w.Name)));
        desktops.CurrentDesktopId = framework.DesktopId!.Value;
        store.Stored = AppState.Empty with
        {
            Workspaces = [taskSpaces, framework],
            RenameRules = [new Rules.RenameRule(Rules.RuleMatchKind.ProcessName, "RemoteDesktopManager", "RDP")],
        };

        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);

        // The window comes back from a killed run already wearing the short name.
        var stranded = new WindowInfo(new WindowHandle(0x920), 5150, "RemoteDesktopManager",
            @"C:\RDM\RemoteDesktopManager.exe", "RDP", @"""C:\RDM\RemoteDesktopManager.exe""");
        Appears(monitor, stranded);

        Assert.True(manager.AssignWindow(stranded.Handle, taskSpaces.Id).IsSuccess);

        Assert.Empty(store.Stored.ContainerHomes);
    }

    // Petre: "my rdp keeps jumping across spaces... that jumping should not happen mid-flight",
    // "after minutes of the app / window being open".
    //
    // RDM's dashboard holds every session in one window and names the active one in its title, so
    // clicking a tab announced a different container and the tier moved the window to that session's
    // home. One window, no new information, and his desktop changing underneath him.
    //
    // So a tabbed app gets ONE look per window rather than one per container. A session window opened
    // externally is unaffected: it is born with its session in the title, so its first look is the one
    // that places it.
    [Fact]
    public void Switching_tabs_does_not_walk_a_window_between_workspaces()
    {
        taskSpaces = new Workspace(Guid.NewGuid(), "TaskSpace", Guid.NewGuid());
        framework = new Workspace(Guid.NewGuid(), "framework", Guid.NewGuid());
        new[] { taskSpaces, framework }.ToList()
            .ForEach(w => desktops.Desktops.Add(new Abstractions.DesktopInfo(w.DesktopId!.Value, w.Name)));
        desktops.CurrentDesktopId = framework.DesktopId!.Value;
        store.Stored = AppState.Empty with
        {
            Workspaces = [taskSpaces, framework],
            // Two sessions, two different homes -- the shape that made the window ping-pong.
            ContainerHomes =
            [
                new ContainerHome("RemoteDesktopManager", "i7-petre", taskSpaces.Id),
                new ContainerHome("RemoteDesktopManager", "app.rurua.ge", framework.Id),
            ],
        };

        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);

        WindowInfo Rdm(string title) => new(new WindowHandle(0x921), 5151, "RemoteDesktopManager",
            @"C:\RDM\RemoteDesktopManager.exe", title, @"""C:\RDM\RemoteDesktopManager.exe""");

        // Opens on the i7-petre tab and is placed by it, which is the feature working.
        Appears(monitor, Rdm("Remote Desktop Manager [i7-petre]"));
        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x921)]);

        // He clicks another session. Same window, minutes later.
        Retitled(monitor, Rdm("Remote Desktop Manager [app.rurua.ge]"));

        Assert.Equal(taskSpaces.DesktopId, desktops.WindowPlacements[new WindowHandle(0x921)]);
    }

    // --- housekeeping -------------------------------------------------------------------------

    // A home pointing at a workspace that no longer exists would move a window to a desktop nothing
    // draws. Deleting the workspace forgets its folders, in the same breath as its roster and rules.
    [Fact]
    public void Deleting_a_workspace_forgets_the_folders_that_lived_in_it()
    {
        var manager = Started();
        Appears(monitor, Code(0x914, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x914), taskSpaces.Id).IsSuccess);
        Closed(monitor, Code(0x914, LoadedTaskSpaces));

        Assert.True(manager.RemoveWorkspace(taskSpaces.Id).IsSuccess);
        Assert.Empty(store.Stored.ContainerHomes);

        // And a window with that folder is left alone rather than moved somewhere arbitrary.
        Appears(monitor, Code(0x924, LoadedTaskSpaces));
        Assert.False(desktops.WindowPlacements.ContainsKey(new WindowHandle(0x924)));
    }

    // Titles change constantly -- every file you open in VS Code rewrites one -- and each one is a
    // chance to re-issue a move. That matters more than it sounds: moving a window that has focus
    // takes Windows to that desktop, so a tier that can fire twice can bounce the desktop with no
    // input at all. Petre has reported exactly that once already (#94's guard exists for it).
    [Fact]
    public void A_window_is_taken_home_once_per_folder_however_often_its_title_changes()
    {
        var manager = Started();
        Appears(monitor, Code(0x915, LoadedTaskSpaces));
        Assert.True(manager.AssignWindow(new WindowHandle(0x915), taskSpaces.Id).IsSuccess);
        Closed(monitor, Code(0x915, LoadedTaskSpaces));

        // The app itself lives in framework, so a bare window opens there and the folder loading really
        // does have somewhere to move it. Without this the window would open in its home already, and
        // the test would pass by measuring nothing.
        Appears(monitor, Code(0x916, Bare));
        // Workspace memory is opt-in per app (PlacementMemory.For), and the bare window below needs it.
        Assert.True(manager.RememberWorkspace(new WindowHandle(0x916), true).IsSuccess);
        Assert.True(manager.AssignWindow(new WindowHandle(0x916), framework.Id).IsSuccess);
        Closed(monitor, Code(0x916, Bare));

        // Counting starts after it has opened, so what is measured is the container tier alone rather
        // than the roster placement that happens the moment a bare window appears.
        Appears(monitor, Code(0x925, Bare));
        Assert.Equal(framework.DesktopId, desktops.WindowPlacements[new WindowHandle(0x925)]);

        var moves = 0;
        desktops.OnMoveWindow = (w, _) => { if (w == new WindowHandle(0x925)) moves++; };

        Retitled(monitor, Code(0x925, LoadedTaskSpaces));
        Retitled(monitor, Code(0x925, "README.md - TaskSpaces - Visual Studio Code"));
        Retitled(monitor, Code(0x925, "build.cs - TaskSpaces - Visual Studio Code"));

        Assert.Equal(1, moves);
    }

    // --- restart all --------------------------------------------------------------------------
    //
    // Petre: "can you bring back all vscode windows as they are in workspaces, with a restart all button?"
    // The layout as it stands is learned BEFORE the processes are ended, because a dead window has no desktop
    // to read: the fake OS here forgets every placement the moment the app is ended, and the home is written
    // all the same. Unlike the sweep, one look is enough and a window that merely opened here counts, since
    // the click is the statement that this layout is the right one. Then the exe is started again bare, in
    // its own folder, which is what lets VS Code restore its session.
    [Fact]
    public void Restart_learns_where_each_window_sits_before_ending_the_app_and_starts_it_bare()
    {
        var activator = new FakeActivator();
        var manager = Started(activator);
        Appears(monitor, Code(0x931, LoadedTaskSpaces));
        Appears(monitor, Code(0x932, LoadedDice));
        desktops.WindowPlacements[new WindowHandle(0x931)] = taskSpaces.DesktopId!.Value;
        desktops.WindowPlacements[new WindowHandle(0x932)] = framework.DesktopId!.Value;
        activator.WhenEnded = () => desktops.WindowPlacements.Clear();
        var launched = new List<ProgramLaunch>();

        var outcome = manager.RestartApp(new WindowHandle(0x931), launch =>
        {
            launched.Add(launch);
            return Result.Success<int?>(1);
        });

        Assert.True(outcome.IsSuccess, outcome.IsFailure ? outcome.Error : "");
        Assert.Equal(
            [("TaskSpaces", taskSpaces.Id), ("dice-to-seed", framework.Id)],
            store.Stored.ContainerHomes.Select(h => (h.Token, h.WorkspaceId)).ToList());
        Assert.Equal([(new WindowHandle(0x931), true)], activator.Ended);
        Assert.Equal([new WindowHandle(0x931)], activator.Awaited);
        Assert.Equal(CodePath, Assert.Single(launched).Program);
        Assert.Empty(launched.Single().Arguments);
        Assert.Equal(@"C:\Users\p\AppData\Local\Programs\Microsoft VS Code", launched.Single().WorkingDirectory);
    }

    // The frame host owns the window of every Store app, so "restart all" would end them all and start the
    // helper bare. Refused before anything is learned or ended.
    [Fact]
    public void Restart_is_refused_for_a_frame_host_window_and_ends_nothing()
    {
        var activator = new FakeActivator();
        var host = new WindowInfo(new WindowHandle(0x951), 4242, "ApplicationFrameHost",
            @"C:\Windows\System32\ApplicationFrameHost.exe", "Calculator", null);
        var manager = Started(activator, host);
        var launched = false;

        var outcome = manager.RestartApp(host.Handle, _ => { launched = true; return Result.Success<int?>(1); });

        Assert.True(outcome.IsFailure);
        Assert.Empty(activator.Ended);
        Assert.False(launched);
        Assert.Empty(store.Stored.ContainerHomes);
    }

    // The same shared frame, the same mistake: a rename rule keyed on ApplicationFrameHost would name every Store
    // app at once. Refused, and no rule is recorded.
    [Fact]
    public void Rename_app_is_refused_for_a_frame_host_window_and_records_no_rule()
    {
        var host = new WindowInfo(new WindowHandle(0x952), 4242, "ApplicationFrameHost",
            @"C:\Windows\System32\ApplicationFrameHost.exe", "Calculator", null);
        var manager = Started(new FakeActivator(), host);
        var rulesBefore = manager.State.RenameRules.Count;

        var outcome = manager.RenameApp(host.Handle, "Calc");

        Assert.True(outcome.IsFailure);
        Assert.Equal(rulesBefore, manager.State.RenameRules.Count);
    }

    // A folder open in two workspaces at once teaches nothing, on a restart as on the sweep: there is no
    // single answer, and the windows that come back are placed by whatever was already known.
    [Fact]
    public void Restart_does_not_learn_a_folder_that_is_open_in_two_workspaces()
    {
        var activator = new FakeActivator();
        var manager = Started(activator);
        Appears(monitor, Code(0x941, LoadedTaskSpaces));
        Appears(monitor, Code(0x942, LoadedTaskSpaces));
        desktops.WindowPlacements[new WindowHandle(0x941)] = taskSpaces.DesktopId!.Value;
        desktops.WindowPlacements[new WindowHandle(0x942)] = framework.DesktopId!.Value;

        Assert.True(manager.RestartApp(new WindowHandle(0x941), _ => Result.Success<int?>(1)).IsSuccess);

        Assert.Empty(store.Stored.ContainerHomes);
    }
}
