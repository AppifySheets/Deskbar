using System.Text.Json;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Control;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;

namespace Deskbar.Core.Tests;

// Petre: "expose all the commands that are available via context menu", "moving existing workspaces,
// renaming, etc."
//
// One test per menu command at least, each checking the STATE the command left behind rather than only
// its reply, because the reply is built from the state and a test of the reply alone could pass on a
// command that changed nothing.
//
//   row 1  Main            (holds a VS Code window)
//   row 2  [EC]  Services, Alta2PG, UI
//   row 3  Personal
[Trait("Category", "WindowsOnly")]
public class RemoteControlMenuTests
{
    readonly FakeDesktops desktops = new();
    readonly FakeMonitor monitor = new();
    readonly FakeTitles titles = new();
    readonly FakeStore store = new();
    readonly FakeActivator activator = new();

    readonly Group ec = new(Guid.NewGuid(), "EC");

    static readonly WindowInfo Code =
        new(new WindowHandle(0x10), 700, "Code", @"C:\apps\Code.exe", "main.cs - wt-login - Visual Studio Code", null);

    WorkspaceManager Started()
    {
        Workspace W(string name, Group? group = null) => new(Guid.NewGuid(), name, Guid.NewGuid()) { GroupId = group?.Id };
        var workspaces = new[] { W("Main"), W("Services", ec), W("Alta2PG", ec), W("UI", ec), W("Personal") };
        workspaces.ToList().ForEach(w => desktops.Desktops.Add(new DesktopInfo(w.DesktopId!.Value, w.Name)));
        desktops.WindowPlacements[Code.Handle] = workspaces[0].DesktopId!.Value;
        monitor.InitialWindows.Add(Code);
        store.Stored = AppState.Empty with { Workspaces = workspaces, Groups = [ec] };

        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242, activator: activator);
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    static ControlReply Run(WorkspaceManager manager, params string[] args) => new RemoteControl(manager).Execute(args);

    static JsonElement Json(ControlReply reply) => JsonDocument.Parse(reply.Output).RootElement;

    static IReadOnlyList<string> Order(WorkspaceManager manager) => manager.State.Workspaces.Select(w => w.Name).ToList();

    static Workspace Named(WorkspaceManager manager, string name) => manager.State.Workspaces.Single(w => w.Name == name);

    static void Ok(ControlReply reply) => Assert.True(reply.ExitCode == ControlReply.Ok, reply.Output);

    // --- workspace row menu ------------------------------------------------------------------

    [Fact]
    public void Rename_renames_and_case_does_not_matter_for_the_old_name()
    {
        var manager = Started();

        Ok(Run(manager, "rename", "personal", "Home"));

        Assert.Equal(["Main", "Services", "Alta2PG", "UI", "Home"], Order(manager));
    }

    [Fact]
    public void Rename_refuses_a_name_another_workspace_has()
    {
        var manager = Started();

        var reply = Run(manager, "rename", "Personal", "main");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("Personal", Order(manager));
    }

    // Among peers, as the menu's moves are: an ungrouped row passes the whole EC box in one step.
    [Fact]
    public void Reorder_up_moves_an_ungrouped_row_past_a_whole_group()
    {
        var manager = Started();

        var reply = Run(manager, "reorder", "Personal", "up");

        Ok(reply);
        Assert.Equal(["Main", "Personal", "Services", "Alta2PG", "UI"], Order(manager));
        Assert.Equal(2, Json(reply).GetProperty("row").GetInt32());
    }

    [Fact]
    public void Reorder_inside_a_group_stays_inside_it()
    {
        var manager = Started();

        Ok(Run(manager, "reorder", "UI", "top"));

        Assert.Equal(["Main", "UI", "Services", "Alta2PG", "Personal"], Order(manager));
        Assert.Equal(ec.Id, Named(manager, "UI").GroupId);
    }

    [Theory]
    [InlineData("end", new[] { "Services", "Alta2PG", "UI", "Personal", "Main" })]
    [InlineData("3", new[] { "Services", "Alta2PG", "UI", "Personal", "Main" })]
    [InlineData("down", new[] { "Services", "Alta2PG", "UI", "Main", "Personal" })]
    public void Reorder_to_end_to_a_position_or_down(string where, string[] expected)
    {
        var manager = Started();

        Ok(Run(manager, "reorder", "Main", where));

        Assert.Equal(expected, Order(manager));
    }

    [Fact]
    public void Reorder_refuses_a_direction_it_does_not_know()
    {
        var manager = Started();

        var reply = Run(manager, "reorder", "Main", "sideways");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Equal("Main", Order(manager)[0]);
    }

    // A pinned workspace gets an item on every strip that takes you in, and back out (FloatingBar.WorkspaceJumps.cs).
    [Fact]
    public void Pin_and_unpin_a_workspace()
    {
        var manager = Started();

        var pinned = Run(manager, "pin-workspace", "Personal");
        Ok(pinned);
        Assert.True(Json(pinned).GetProperty("pinned").GetBoolean());
        Assert.True(Named(manager, "Personal").Pinned);

        var unpinned = Run(manager, "unpin-workspace", "Personal");
        Ok(unpinned);
        Assert.False(Json(unpinned).GetProperty("pinned").GetBoolean());
        Assert.False(Named(manager, "Personal").Pinned);
    }

    // `jump` from elsewhere goes in, and replies with where it landed.
    [Fact]
    public void Jump_over_the_pipe()
    {
        var manager = Started();

        var landed = Run(manager, "jump", "Personal");
        Ok(landed);
        Assert.Equal("Personal", Json(landed).GetProperty("name").GetString());
        Assert.Equal(Named(manager, "Personal").DesktopId, desktops.Switches.Last());
    }

    [Fact]
    public void Fold_and_unfold_a_row()
    {
        var manager = Started();

        var folded = Run(manager, "fold", "Main");
        Ok(folded);
        Assert.True(Json(folded).GetProperty("folded").GetBoolean());
        Assert.True(Named(manager, "Main").Folded);

        Ok(Run(manager, "unfold", "Main"));
        Assert.False(Named(manager, "Main").Folded);
    }

    [Fact]
    public void Fold_and_unfold_a_group()
    {
        var manager = Started();

        var folded = Run(manager, "group-fold", "ec");
        Ok(folded);
        Assert.True(Json(folded).GetProperty("folded").GetBoolean());
        Assert.True(manager.State.Groups.Single().Folded);

        Ok(Run(manager, "group-unfold", "ec"));
        Assert.False(manager.State.Groups.Single().Folded);
    }

    // The whole box moves, among the bar's top-level rows, and its members keep their order inside it.
    [Fact]
    public void Group_reorder_moves_the_whole_group()
    {
        var manager = Started();

        Ok(Run(manager, "group-reorder", "ec", "top"));
        Assert.Equal(["Services", "Alta2PG", "UI", "Main", "Personal"], Order(manager));

        Ok(Run(manager, "group-reorder", "ec", "end"));
        Assert.Equal(["Main", "Personal", "Services", "Alta2PG", "UI"], Order(manager));

        Ok(Run(manager, "group-reorder", "ec", "up"));
        Assert.Equal(["Main", "Services", "Alta2PG", "UI", "Personal"], Order(manager));

        Ok(Run(manager, "group-reorder", "ec", "1"));
        Assert.Equal(["Services", "Alta2PG", "UI", "Main", "Personal"], Order(manager));
    }

    [Fact]
    public void Group_reorder_refuses_a_place_it_cannot_read()
    {
        var reply = Run(Started(), "group-reorder", "ec", "sideways");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("up, down, top, end", reply.Output);
    }

    [Theory]
    [InlineData("aqua", "#19D3B5")]
    [InlineData("teal", "#19D3B5")] // a retired name, as the vivid colour it became
    [InlineData("#a1b2c3", "#A1B2C3")]
    [InlineData("none", "none")]
    [InlineData("default", null)]
    public void Color_takes_a_palette_name_a_hex_none_or_default(string given, string? stored)
    {
        var manager = Started();
        Run(manager, "color", "Main", "amber");

        Ok(Run(manager, "color", "Main", given));

        Assert.Equal(stored, Named(manager, "Main").Color);
    }

    // The menu's rule, unchanged: colouring a grouped row colours its group.
    [Fact]
    public void Color_on_a_grouped_workspace_colours_its_group()
    {
        var manager = Started();

        Ok(Run(manager, "color", "Alta2PG", "rust"));

        Assert.Equal("#FF5A5F", manager.State.Groups.Single().Color); // rust, retired: now coral
    }

    [Fact]
    public void Color_refuses_what_is_not_a_colour()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Failed, Run(manager, "color", "Main", "chartreuse-ish").ExitCode);
        Assert.Null(Named(manager, "Main").Color);
    }

    [Fact]
    public void Delete_removes_an_empty_workspace_and_its_desktop()
    {
        var manager = Started();
        var desktop = Named(manager, "Personal").DesktopId;

        Ok(Run(manager, "delete", "Personal"));

        Assert.DoesNotContain("Personal", Order(manager));
        Assert.DoesNotContain(desktops.Desktops, d => d.Id == desktop);
    }

    // A command cannot ask "close these?", so closing has to be said.
    [Fact]
    public void Delete_refuses_a_workspace_with_windows_unless_told_to_close_them()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Failed, Run(manager, "delete", "Main").ExitCode);
        Assert.Contains("Main", Order(manager));
        Assert.Empty(activator.Closed);

        Ok(Run(manager, "delete", "Main", "--close-windows"));
        Assert.DoesNotContain("Main", Order(manager));
        Assert.Contains(Code.Handle, activator.Closed);
    }

    [Fact]
    public void Switch_goes_to_the_workspace()
    {
        var manager = Started();

        Ok(Run(manager, "switch", "Personal"));

        Assert.Equal(Named(manager, "Personal").DesktopId, desktops.Switches[^1]);
    }

    // --- group menu ----------------------------------------------------------------------------

    [Fact]
    public void Group_create_makes_a_group_holding_its_first_workspace()
    {
        var manager = Started();

        Ok(Run(manager, "group-create", "Home", "Personal"));

        var home = manager.State.Groups.Single(g => g.Name == "Home");
        Assert.Equal(home.Id, Named(manager, "Personal").GroupId);
    }

    [Fact]
    public void Group_join_puts_the_workspace_at_the_bottom_of_the_group()
    {
        var manager = Started();

        Ok(Run(manager, "group-join", "Main", "ec"));

        Assert.Equal(["Services", "Alta2PG", "UI", "Main", "Personal"], Order(manager));
        Assert.Equal(ec.Id, Named(manager, "Main").GroupId);
    }

    [Fact]
    public void Group_leave_frees_a_member()
    {
        var manager = Started();

        Ok(Run(manager, "group-leave", "UI"));

        Assert.Null(Named(manager, "UI").GroupId);
    }

    [Fact]
    public void Group_rename_and_group_color()
    {
        var manager = Started();

        Ok(Run(manager, "group-rename", "EC", "EuroCredit"));
        Ok(Run(manager, "group-color", "EuroCredit", "steel"));

        var group = manager.State.Groups.Single();
        Assert.Equal("EuroCredit", group.Name);
        Assert.Equal("#2FB4FF", group.Color); // steel, retired: now sky
    }

    [Fact]
    public void Ungroup_frees_every_member_and_keeps_their_places()
    {
        var manager = Started();

        Ok(Run(manager, "ungroup", "EC"));

        Assert.Empty(manager.State.Groups);
        Assert.All(manager.State.Workspaces, w => Assert.Null(w.GroupId));
        Assert.Equal(["Main", "Services", "Alta2PG", "UI", "Personal"], Order(manager));
    }

    [Fact]
    public void A_group_that_does_not_exist_is_named_as_missing_with_the_ones_that_do()
    {
        var manager = Started();

        var reply = Run(manager, "group-join", "Main", "BTC");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("EC", reply.Output);
    }

    // --- unnamed desktop menu ----------------------------------------------------------------------

    [Fact]
    public void Desktops_lists_unnamed_ones_and_name_desktop_takes_the_number_it_prints()
    {
        var unnamed = new DesktopInfo(Guid.NewGuid(), "Desktop 6");
        var manager = Started();
        desktops.Desktops.Add(unnamed);

        var listed = Json(Run(manager, "desktops")).EnumerateArray().ToList();
        var row = listed.Single(d => d.GetProperty("id").GetGuid() == unnamed.Id);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("workspace").ValueKind);

        Ok(Run(manager, "name-desktop", row.GetProperty("number").GetInt32().ToString(), "Scratch"));

        Assert.Equal(unnamed.Id, Named(manager, "Scratch").DesktopId);
    }

    // --- window icon menu --------------------------------------------------------------------------

    [Fact]
    public void Rename_window_and_restore_title()
    {
        var manager = Started();

        Ok(Run(manager, "rename-window", "0x10", "Editor"));
        Assert.Equal("Editor", titles.Titles[Code.Handle]);

        Ok(Run(manager, "restore-title", "0x10"));
        Assert.Equal(Code.Title, titles.Titles[Code.Handle]);
    }

    [Fact]
    public void Rename_app_renames_by_process()
    {
        var manager = Started();

        Ok(Run(manager, "rename-app", "0x10", "VS"));

        Assert.Equal("VS", titles.Titles[Code.Handle]);
    }

    [Fact]
    public void Rename_pattern_makes_a_rule_that_renames_matching_windows()
    {
        var manager = Started();

        Ok(Run(manager, "rename-pattern", "*wt-login*", "Login"));

        Assert.Equal("Login", titles.Titles[Code.Handle]);
    }

    [Fact]
    public void Name_by_folder_on_and_off()
    {
        var manager = Started();

        Ok(Run(manager, "name-by-folder", "0x10", "on"));
        Assert.True(manager.NamesByFolder("Code"));

        Ok(Run(manager, "name-by-folder", "0x10", "off"));
        Assert.False(manager.NamesByFolder("Code"));
    }

    [Fact]
    public void Pin_and_unpin()
    {
        var manager = Started();

        Ok(Run(manager, "pin", "0x10"));
        Assert.Contains(Code.Handle, desktops.PinnedWindows);

        Ok(Run(manager, "unpin", "0x10"));
        Assert.DoesNotContain(Code.Handle, desktops.PinnedWindows);
    }

    // Close asks the window; Force close ends its process; Close all ends every process of its exe (Petre:
    // "right clicking an app should have close and force close", "so i can kill all vscode or edge processes").
    [Fact]
    public void Close_force_close_and_close_all()
    {
        var manager = Started();

        Ok(Run(manager, "close-window", "0x10"));
        Assert.Equal([Code.Handle], activator.Closed);
        Assert.Empty(activator.Ended);

        Ok(Run(manager, "force-close", "0x10"));
        Ok(Run(manager, "close-all", "0x10"));
        Assert.Equal([(Code.Handle, false), (Code.Handle, true)], activator.Ended);
    }

    // Compatibility mode has no activator: the menu's close items are refused rather than doing nothing.
    [Fact]
    public void Without_an_activator_closing_is_refused()
    {
        desktops.Desktops.Add(new DesktopInfo(Guid.NewGuid(), "Main"));
        monitor.InitialWindows.Add(Code);
        var manager = new WorkspaceManager(desktops, monitor, titles, store, ownProcessId: 4242);
        Assert.True(manager.Start().IsSuccess);

        Assert.True(manager.CloseWindow(Code.Handle).IsFailure);
        Assert.True(manager.ForceCloseWindow(Code.Handle).IsFailure);
        Assert.True(manager.CloseAllOfApp(Code.Handle).IsFailure);
    }

    // Restart all (Petre: "can you bring back all vscode windows as they are in workspaces, with a restart all
    // button?"): every process of the exe ended and waited for, then the exe started again bare, in its own
    // folder, so VS Code restores the windows it had. The launch is the composition root's, the one `start` uses.
    [Fact]
    public void Restart_app_ends_every_process_waits_for_them_and_starts_the_exe_again()
    {
        var manager = Started();
        var launched = new List<ProgramLaunch>();
        var control = new RemoteControl(manager, launch: program =>
        {
            launched.Add(program);
            return Result.Success<int?>(900);
        });

        Ok(control.Execute(["restart-app", "0x10"]));

        Assert.Equal([(Code.Handle, true)], activator.Ended);
        Assert.Equal([Code.Handle], activator.Awaited);
        Assert.Equal(@"C:\apps\Code.exe", Assert.Single(launched).Program);
        Assert.Empty(launched.Single().Arguments);
        Assert.Equal(@"C:\apps", launched.Single().WorkingDirectory);
    }

    // A build with no launcher refuses before ending anything: the processes gone and nothing started would
    // be worse than either half alone.
    [Fact]
    public void Without_a_launcher_restart_is_refused_before_anything_is_ended()
    {
        var manager = Started();

        var reply = Run(manager, "restart-app", "0x10");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Empty(activator.Ended);
    }

    [Fact]
    public void A_handle_no_window_has_is_refused()
    {
        var manager = Started();

        Assert.Equal(ControlReply.Failed, Run(manager, "rename-window", "0x999", "x").ExitCode);
    }

    // --- bar, and the command line itself ----------------------------------------------------------

    [Fact]
    public void Bar_minimize_and_restore_go_to_whatever_the_app_handed_in()
    {
        var manager = Started();
        var asked = new List<bool>();
        var control = new RemoteControl(manager, visible => { asked.Add(visible); return Result.Success(); });

        Ok(control.Execute(["bar", "minimize"]));
        Ok(control.Execute(["bar", "restore"]));

        Assert.Equal([false, true], asked);
    }

    // Detaching the stats is the app's business (a window of its own), handed in like the bar's toggle.
    [Fact]
    public void Stats_detach_and_attach_go_to_whatever_the_app_handed_in()
    {
        var manager = Started();
        var asked = new List<bool>();
        var control = new RemoteControl(manager, setStatsDetached: detached => { asked.Add(detached); return Result.Success(); });

        Ok(control.Execute(["stats", "detach"]));
        Ok(control.Execute(["stats", "attach"]));

        Assert.Equal([true, false], asked);
        Assert.Equal(ControlReply.Failed, control.Execute(["stats", "sideways"]).ExitCode);
        Assert.Equal([true, false], asked);
    }

    // The bar's arrange mode, handed in like the stats detach: on and off go to the app's callback, and the reply says
    // which way the mode ended up.
    [Fact]
    public void Arrange_on_and_off_over_the_pipe()
    {
        var asked = new List<bool>();
        var control = new RemoteControl(Started(), setArranging: on => { asked.Add(on); return Result.Success(); });

        var on = control.Execute(["arrange", "on"]);
        var off = control.Execute(["arrange", "off"]);
        Ok(on);
        Ok(off);

        Assert.Equal([true, false], asked);
        Assert.True(Json(on).GetProperty("arranging").GetBoolean());
        Assert.False(Json(off).GetProperty("arranging").GetBoolean());
        // A word that is neither is a usage error and asks the bar nothing.
        Assert.Equal(ControlReply.Failed, control.Execute(["arrange", "sideways"]).ExitCode);
        Assert.Equal([true, false], asked);
    }

    // The tasks window's twin (docs/superpowers/specs/2026-11-22-tasks-board-design.md, "The window"; every window action
    // has a pipe twin): show and hide go to the app's callback, anything else is a usage error that asks it nothing.
    [Fact]
    public void Tasks_window_show_and_hide_over_the_pipe()
    {
        var asked = new List<bool>();
        var control = new RemoteControl(Started(), setTasksWindow: shown => { asked.Add(shown); return Result.Success(); });

        var show = control.Execute(["tasks-window", "show"]);
        var hide = control.Execute(["tasks-window", "hide"]);
        Ok(show);
        Ok(hide);

        Assert.Equal([true, false], asked);
        Assert.True(Json(show).GetProperty("shown").GetBoolean());
        Assert.False(Json(hide).GetProperty("shown").GetBoolean());
        Assert.Equal(ControlReply.Failed, control.Execute(["tasks-window", "sideways"]).ExitCode);
        Assert.Equal([true, false], asked);
    }

    // Task 12 (Ruling 28): the window's List / Matrix switch has its twin too. It is a setting (AppState.TasksMatrix),
    // remembered, so it works whether or not the window is open, and a copy with no window still keeps it.
    [Fact]
    public void Tasks_window_list_and_matrix_set_the_remembered_view()
    {
        var manager = Started();
        var control = new RemoteControl(manager, setTasksWindow: _ => Result.Success());
        Assert.False(manager.State.TasksMatrix);

        var matrix = control.Execute(["tasks-window", "matrix"]);
        Ok(matrix);
        Assert.True(manager.State.TasksMatrix);
        Assert.True(Json(matrix).GetProperty("matrix").GetBoolean());

        Ok(control.Execute(["tasks-window", "list"]));
        Assert.False(manager.State.TasksMatrix);
        Assert.Contains(ControlUsage.All, c => c.Verb == "tasks-window" && c.Arguments == "show|hide|inbox|list|matrix|stats");
    }

    // Task 740a2231: `tasks-window inbox` is the switch's Inbox button's twin, remembered with the panel's state; list and
    // matrix leave the Inbox as their buttons do. Nothing else of the panel's state moves. A fresh profile is already on
    // the Inbox (the default since task 43a11881), so the List is picked first.
    [Fact]
    public void Tasks_window_inbox_is_remembered_and_list_or_matrix_leave_it()
    {
        var manager = Started();
        var control = new RemoteControl(manager, setTasksWindow: _ => Result.Success());
        Assert.True((manager.State.TasksPanel ?? TasksPanelState.Default).Inbox);
        Ok(control.Execute(["tasks-window", "list"]));
        Assert.False(manager.State.TasksPanel!.Inbox);

        var inbox = control.Execute(["tasks-window", "inbox"]);
        Ok(inbox);
        Assert.True(manager.State.TasksPanel!.Inbox);
        Assert.True(Json(inbox).GetProperty("inbox").GetBoolean());
        Assert.Equal(TasksPanelState.Default.Width, manager.State.TasksPanel!.Width);

        Ok(control.Execute(["tasks-window", "matrix"]));
        Assert.False(manager.State.TasksPanel!.Inbox);
        Assert.True(manager.State.TasksMatrix);

        Ok(control.Execute(["tasks-window", "inbox"]));
        Ok(control.Execute(["tasks-window", "list"]));
        Assert.False(manager.State.TasksPanel!.Inbox);
        Assert.False(manager.State.TasksMatrix);
    }

    // Task 521d2b07: `tasks-window stats` is the Stats switch's twin, through the app's callback; a copy with no panel refuses.
    [Fact]
    public void Tasks_window_stats_opens_the_stats_view()
    {
        var asked = 0;
        var control = new RemoteControl(Started(), showTasksStats: () => { asked++; return Result.Success(); });
        var reply = control.Execute(["tasks-window", "stats"]);
        Ok(reply);
        Assert.Equal(1, asked);
        Assert.True(Json(reply).GetProperty("stats").GetBoolean());
        Assert.Equal(ControlReply.Failed, new RemoteControl(Started()).Execute(["tasks-window", "stats"]).ExitCode);
    }

    // Whole-PR review, minor 5: a bare `tasks-window` prints its own usage line, not the whole usage.
    [Fact]
    public void A_bare_tasks_window_prints_its_own_usage_line()
    {
        var reply = new RemoteControl(Started(), setTasksWindow: _ => Result.Success()).Execute(["tasks-window"]);

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Equal("usage: deskbar.cmd tasks-window show|hide|inbox|list|matrix|stats\n"
            + "usage: deskbar.cmd tasks-window sort own|longest|recent|costliest|cheapest", reply.Output.Trim().ReplaceLineEndings("\n"));
    }

    // Task b6afd4f1: `tasks-window sort <how>` is the twin of the List's Cost and Age headers and the Inbox's Sort menu,
    // remembered with the panel's state; a word it does not know prints the usage and changes nothing.
    [Fact]
    public void Tasks_window_sort_is_remembered_and_refuses_an_unknown_word()
    {
        var manager = Started();
        var control = new RemoteControl(manager, setTasksWindow: _ => Result.Success());

        var reply = control.Execute(["tasks-window", "sort", "costliest"]);
        Ok(reply);
        Assert.Equal(Deskbar.Core.Tasks.TaskSort.CostliestFirst, manager.State.TasksPanel!.Sort);
        Assert.Equal("costliest", Json(reply).GetProperty("sort").GetString());

        Ok(control.Execute(["tasks-window", "sort", "longest"]));
        Assert.Equal(Deskbar.Core.Tasks.TaskSort.LongestFirst, manager.State.TasksPanel!.Sort);

        Assert.Equal(ControlReply.Failed, control.Execute(["tasks-window", "sort", "dearest"]).ExitCode);
        Assert.Equal(Deskbar.Core.Tasks.TaskSort.LongestFirst, manager.State.TasksPanel!.Sort);

        Ok(control.Execute(["tasks-window", "sort", "own"]));
        Assert.Equal(Deskbar.Core.Tasks.TaskSort.Own, manager.State.TasksPanel!.Sort);
    }

    [Fact]
    public void Tasks_window_refuses_without_a_window()
    {
        var control = new RemoteControl(Started());

        Assert.Equal(ControlReply.Failed, control.Execute(["tasks-window", "show"]).ExitCode);
    }

    [Fact]
    public void Arrange_refuses_when_the_bar_cannot_be_reached()
    {
        var control = new RemoteControl(Started());

        Assert.Equal(ControlReply.Failed, control.Execute(["arrange", "on"]).ExitCode);
        Assert.Equal(ControlReply.Failed, control.Execute(["arrange", "off"]).ExitCode);
    }

    [Fact]
    public void Stats_refuses_without_a_window()
    {
        var control = new RemoteControl(Started());

        Assert.Equal(ControlReply.Failed, control.Execute(["stats", "detach"]).ExitCode);
        Assert.Equal(ControlReply.Failed, control.Execute(["stats", "attach"]).ExitCode);
    }

    // Docking is a setting (Manage's checkbox, off by default); `bar dock|undock` flips it, and the bar
    // follows the setting on its own.
    [Fact]
    public void Bar_dock_and_undock_flip_the_docking_setting()
    {
        var manager = Started();
        Assert.False(manager.State.DockBar);

        Ok(Run(manager, "bar", "dock"));
        Assert.True(manager.State.DockBar);

        Ok(Run(manager, "bar", "undock"));
        Assert.False(manager.State.DockBar);
    }

    // `dump` is the tray's "Save debug dump" from outside: it writes the same file and answers its path, so an
    // agent can read the file back. Writing it is the app's business, handed in like the bar's toggle.
    [Fact]
    public void Dump_answers_the_path_of_the_file_the_app_wrote()
    {
        var control = new RemoteControl(Started(), dump: () => Result.Success(@"C:\dumps\deskbar-dump.txt"));

        var reply = control.Execute(["dump"]);

        Ok(reply);
        Assert.Equal(@"C:\dumps\deskbar-dump.txt", Json(reply).GetProperty("file").GetString());
    }

    [Fact]
    public void Dump_reports_why_the_file_could_not_be_written()
    {
        var failing = new RemoteControl(Started(), dump: () => Result.Failure<string>("disk full"));
        var unwired = new RemoteControl(Started());

        Assert.Equal(ControlReply.Failed, failing.Execute(["dump"]).ExitCode);
        Assert.Contains("disk full", failing.Execute(["dump"]).Output);
        Assert.Equal(ControlReply.Failed, unwired.Execute(["dump"]).ExitCode);
    }

    [Fact]
    public void A_known_command_with_the_wrong_arguments_prints_its_own_usage_line()
    {
        var manager = Started();

        var reply = Run(manager, "rename", "only-one-argument");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        // Written the way it is typed through the batch file, with no `ctl`: following it literally must
        // not send "ctl ctl".
        Assert.Contains("usage: deskbar.cmd rename <workspace> <new name>", reply.Output);
    }

    // The brief was every menu command. This pins that help lists them all, so a command added to the
    // dispatch without a line in ControlUsage is caught here rather than by a confused agent.
    [Fact]
    public void Help_lists_every_command()
    {
        var help = Run(Started(), "help").Output;

        Assert.All(
            ["workspaces", "windows", "desktops", "create", "move", "rename", "reorder", "fold",
             "unfold", "color", "delete", "switch", "tile", "untile", "even", "reset-grid", "keep-space", "group-create", "group-join", "group-leave", "group-rename",
             "group-color", "group-fold", "group-unfold", "group-reorder", "ungroup", "name-desktop", "rename-window", "rename-app", "rename-pattern",
             "name-by-folder", "restore-title", "pin", "unpin", "close-window", "force-close", "close-all", "restart-app", "bar",
             "stats", "arrange", "window-lines", "window-list", "collapsed-click", "full-screen", "task", "tasks-window", "goal", "claude-skill", "claude-tasks", "claude-resume", "claude-hook", "bookmark", "dump"],
            verb => Assert.Contains($"\n  {verb}", help));
    }

    // The split window lines setting's remote twin (AppState.SplitWindowLines). Petre: "make this a setting,
    // enabled by default": a fresh state is split, `whole` turns it off, `split` back on, anything else is a usage
    // error that changes nothing.
    [Fact]
    public void Window_lines_turns_the_split_off_and_on()
    {
        var manager = Started();
        Assert.True(manager.State.SplitWindowLines);

        Ok(Run(manager, "window-lines", "whole"));
        Assert.False(manager.State.SplitWindowLines);

        Ok(Run(manager, "window-lines", "split"));
        Assert.True(manager.State.SplitWindowLines);

        Assert.Equal(ControlReply.Failed, Run(manager, "window-lines", "sideways").ExitCode);
        Assert.True(manager.State.SplitWindowLines);
    }

    // The window list's place, remote twin of the menu choice (AppState.WindowListPlace): `screens` is the strip
    // along the top of every screen, `row` the current workspace's expanded row.
    [Fact]
    public void Window_list_screens_sets_the_place()
    {
        var manager = Started();

        Ok(Run(manager, "window-list", "screens"));

        Assert.Equal(WindowListPlace.Screens, manager.State.WindowListPlace);
    }

    [Fact]
    public void Window_list_row_sets_the_place()
    {
        var manager = Started();
        Ok(Run(manager, "window-list", "bottom"));
        Assert.Equal(WindowListPlace.Bottom, manager.State.WindowListPlace);

        Ok(Run(manager, "window-list", "row"));

        Assert.Equal(WindowListPlace.Row, manager.State.WindowListPlace);
    }

    // An unknown word is a usage error naming the command's own line, and changes nothing.
    [Fact]
    public void Window_list_with_an_unknown_word_fails_with_its_usage_line()
    {
        var manager = Started();
        var before = manager.State.WindowListPlace;

        var reply = Run(manager, "window-list", "sideways");

        Assert.Equal(ControlReply.Failed, reply.ExitCode);
        Assert.Contains("window-list row|bottom|screens", reply.Output);
        Assert.Equal(before, manager.State.WindowListPlace);
    }

    // The collapsed bar click setting's remote twin (AppState.CollapsedBarSwitchesWhole). Petre: "make this
    // default, config option to disable": a fresh state clicks the bar as a whole, `icon` turns it off, `bar` back
    // on, anything else is a usage error that changes nothing.
    [Fact]
    public void Collapsed_click_turns_the_whole_bar_click_off_and_on()
    {
        var manager = Started();
        Assert.True(manager.State.CollapsedBarSwitchesWhole);

        Ok(Run(manager, "collapsed-click", "icon"));
        Assert.False(manager.State.CollapsedBarSwitchesWhole);

        Ok(Run(manager, "collapsed-click", "bar"));
        Assert.True(manager.State.CollapsedBarSwitchesWhole);

        Assert.Equal(ControlReply.Failed, Run(manager, "collapsed-click", "sideways").ExitCode);
        Assert.True(manager.State.CollapsedBarSwitchesWhole);
    }

    // The full-screen setting's remote twin (AppState.FloatingBarOverFullScreen). Petre: "can we always hide it?",
    // then "i may want to have that as an option": a fresh state steps aside, `top` keeps the bar on top, `step`
    // goes back, anything else is a usage error that changes nothing.
    [Fact]
    public void Full_screen_keeps_the_bar_on_top_and_back()
    {
        var manager = Started();
        Assert.False(manager.State.FloatingBarOverFullScreen);

        Ok(Run(manager, "full-screen", "top"));
        Assert.True(manager.State.FloatingBarOverFullScreen);

        Ok(Run(manager, "full-screen", "step"));
        Assert.False(manager.State.FloatingBarOverFullScreen);

        Assert.Equal(ControlReply.Failed, Run(manager, "full-screen", "sideways").ExitCode);
        Assert.False(manager.State.FloatingBarOverFullScreen);
    }
}
