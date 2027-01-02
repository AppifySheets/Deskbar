using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// Windows: listing, moving, and the window icon menu. See RemoteControl.cs for the shared parts.
public sealed partial class RemoteControl
{
    ControlReply Windows() =>
        Success(manager.KnownWindows.Select(DescribeWindow));

    object DescribeWindow(WindowInfo w) => new
    {
        hwnd = Hex(w.Handle),
        title = w.Title,
        originalTitle = manager.OriginalTitle(w.Handle).GetValueOrDefault(),
        process = w.ProcessName,
        pid = w.ProcessId,
        workspace = manager.WorkspaceOf(w.Handle).Map(ws => ws.Name).GetValueOrDefault(),
    };

    // All-or-nothing on the SELECTORS: if any --title or --hwnd finds no window, nothing moves. A partial
    // move would leave the caller to work out what happened from the JSON, and the common cause of a
    // miss is a window that is still opening, where the right answer is "not yet" (exit 3, which --wait
    // retries) rather than half the job.
    //
    // The workspace is created only once there is something to put in it, so a wrong title passed with
    // --create does not leave an empty workspace on the bar.
    //
    // Each window goes through AssignWindow, the door a drag on the bar uses, so a remote move unpins,
    // teaches placement memory, and takes you along when it is the window you are in.
    ControlReply Move(MoveRequest request)
    {
        var windows = manager.KnownWindows;
        var unmatched = request.Handles.Where(h => windows.All(w => w.Handle != h)).Select(Hex)
            .Concat(request.Titles.Where(t => !windows.Any(w => TitleContains(w, t))).Select(t => $"title:{t}"))
            .ToList();
        if (unmatched.Count > 0)
            return new ControlReply(ControlReply.NothingMatched,
                $"No window matched {string.Join(", ", unmatched)}. Nothing was moved. `windows` lists what is open.");

        var chosen = windows
            .Where(w => request.Handles.Contains(w.Handle) || request.Titles.Any(t => TitleContains(w, t)))
            .ToList();

        // A TASK'S SESSION MOVING WINDOWS (Deskbar task 683b662c, Tasks/OwnWorkspace.cs). The client sends the caller's
        // session with `move` (ControlArguments.CarriesCallerSession), so the windows a session moves are noted as its
        // task's own (WorkspaceManager.NoteTaskWindow), and a move aimed at the task's workspace lands in the task's own
        // workspace instead while it has one (OwnWorkspace.Redirect). A move from outside a session, or from a session on
        // no open task, is the plain move it always was.
        var callerTask = caller is { } session && tasks is { } service ? service.Board.TaskOf(session) : Maybe<TaskItem>.None;
        return Ensure(request.Workspace, request.Create, request.Placement).Map(found =>
                callerTask.Bind(task => OwnWorkspace.Redirect(task, found.Workspace.Id, id => manager.State.Workspaces.Any(w => w.Id == id)))
                    .Bind(own => manager.State.Workspaces.TryFirst(w => w.Id == own))
                    .Map(own => found with { Workspace = own })
                    .GetValueOrDefault(found))
            .Match(
            found =>
            {
                callerTask.Tap(task => chosen.ForEach(w => manager.NoteTaskWindow(w.Handle, task.Id)));
                var outcomes = chosen
                    .Select(w => (Window: w, Result: manager.AssignWindow(w.Handle, found.Workspace.Id, allowFollow: !request.NoFollow)))
                    .ToList();
                var failed = outcomes.Where(o => o.Result.IsFailure).ToList();
                return new ControlReply(failed.Count == 0 ? ControlReply.Ok : ControlReply.Failed, Serialize(new
                {
                    created = found.Created,
                    workspace = Describe(found.Workspace.Id),
                    moved = outcomes.Where(o => o.Result.IsSuccess).Select(o => new { hwnd = Hex(o.Window.Handle), title = o.Window.Title }),
                    failed = failed.Select(o => new { hwnd = Hex(o.Window.Handle), title = o.Window.Title, error = o.Result.Error }),
                }));
            },
            ControlReply.Fail);
    }

    // START A PROGRAM THERE (see WorkspaceManager.StartedFor for how its window is recognised and why).
    //
    // In this order, and each step is load-bearing:
    //   1. the workspace, created if asked, BEFORE anything starts, so a refused name starts nothing;
    //   2. the expectation, by program name, BEFORE the launch, so a window that appears while the shell is
    //      still starting the program (it can pump messages) is already expected;
    //   3. the launch, and then the process id, which also claims every window of the processes below it;
    //   4. a failed launch withdraws the expectation, so nothing of that name is claimed for a launch that
    //      never happened.
    //
    // The reply comes back as soon as the program has started, not when its window appears: the window is the
    // program's to open, which can take seconds, and the pipe answers on the UI thread.
    ControlReply Start(StartRequest request) =>
        launch is not { } starter
            ? ControlReply.Fail("This copy of Deskbar cannot start programs.")
            : Ensure(request.Workspace, request.Create, request.Placement).Match(
                // The expect, start, note, withdraw sequence lives in WorkspaceManager.StartIn, shared with quick
                // find's launch rows. The program is expected under its own exe name.
                found => manager.StartIn(found.Workspace.Id, new QuickFind.LaunchTarget(request.Launch, request.Launch.Program), starter).Match(
                    processId => Success(new
                    {
                        created = found.Created,
                        workspace = Describe(found.Workspace.Id),
                        started = request.Launch.Program,
                        pid = processId,
                        expectingFor = $"{WorkspaceManager.ExpectationLifetime.TotalSeconds:0} s",
                    }),
                    ControlReply.Fail),
                ControlReply.Fail);

    // Matched case-insensitively against what the window says now AND what it said before a rename
    // rule shortened it: the folder name an agent knows is usually only in the latter.
    bool TitleContains(WindowInfo window, string text) =>
        window.Title.Contains(text, StringComparison.OrdinalIgnoreCase)
        || manager.OriginalTitle(window.Handle).Map(t => t.Contains(text, StringComparison.OrdinalIgnoreCase)).GetValueOrDefault(false);

    // --- the window icon menu -------------------------------------------------------------------

    // Every one of these replies with the window as it reads afterwards, which for a rename is the
    // quickest way to see whether the new name took.
    ControlReply OnWindow(string hwnd, Func<WindowInfo, Result> act) =>
        WindowAt(hwnd).Match(
            w => Reply(act(w), () => manager.KnownWindows.TryFirst(k => k.Handle == w.Handle)
                .Map(DescribeWindow).GetValueOrDefault(new { hwnd = Hex(w.Handle), closed = true })),
            ControlReply.Fail);

    ControlReply RenameWindow(string hwnd, string name) => OnWindow(hwnd, w => manager.RenameWindow(w.Handle, name));

    ControlReply RenameApp(string hwnd, string name) => OnWindow(hwnd, w => manager.RenameApp(w.Handle, name));

    ControlReply RestoreTitle(string hwnd) => OnWindow(hwnd, w => manager.RestoreTitle(w.Handle));

    // Close, Force close and Close all. The reply is the window as it reads afterwards, which right after a
    // close is usually still the window: closing is the app's to finish, and the window list catches up.
    ControlReply CloseWindow(string hwnd) => OnWindow(hwnd, w => manager.CloseWindow(w.Handle));

    ControlReply ForceClose(string hwnd) => OnWindow(hwnd, w => manager.ForceCloseWindow(w.Handle));

    ControlReply CloseAll(string hwnd) => OnWindow(hwnd, w => manager.CloseAllOfApp(w.Handle));

    // Restart all. The launch is the composition root's (ProgramStarter), the same one `start` uses, and a
    // build without one refuses up front: ending every process and then starting nothing would be the worst
    // of both halves.
    ControlReply RestartApp(string hwnd) =>
        launch is null
            ? ControlReply.Fail("This build cannot start programs, so it cannot restart one.")
            : OnWindow(hwnd, w => manager.RestartApp(w.Handle, launch));

    ControlReply Pin(string hwnd, bool pin) =>
        OnWindow(hwnd, w => pin ? manager.PinWindow(w.Handle) : manager.UnpinWindow(w.Handle));

    ControlReply NameByFolder(string hwnd, string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => OnWindow(hwnd, w => manager.NameWindowsByFolder(w.Handle, true)),
            "off" or "false" or "no" => OnWindow(hwnd, w => manager.NameWindowsByFolder(w.Handle, false)),
            _ => ControlReply.Fail(ControlUsage.LineFor("name-by-folder")),
        };

    // The icon menu's "Remember <app>'s workspace" (WorkspaceManager.RememberWorkspace): workspace memory is
    // opt-in per app, and this turns it on or off for the app owning the window. On also records the
    // window's current workspace as the one to remember.
    ControlReply RememberWorkspace(string hwnd, string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => OnWindow(hwnd, w => manager.RememberWorkspace(w.Handle, true)),
            "off" or "false" or "no" => OnWindow(hwnd, w => manager.RememberWorkspace(w.Handle, false)),
            _ => ControlReply.Fail(ControlUsage.LineFor("remember-workspace")),
        };

    // The icon menu's "Split <app> windows last" (WorkspaceManager.SetSplitLast): the three latest windows of the app
    // owning the window are split only when no other tile is free (Tiler.SplitLast.cs). Per app, like workspace memory.
    ControlReply SplitLast(string hwnd, string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => OnWindow(hwnd, w => manager.SetSplitLast(w.Handle, true)),
            "off" or "false" or "no" => OnWindow(hwnd, w => manager.SetSplitLast(w.Handle, false)),
            _ => ControlReply.Fail(ControlUsage.LineFor("split-last")),
        };

    // The icon menu's "Pin here" / "Unpin" (Tiler.Lock.cs): a pinned tile keeps its exact rectangle while the other
    // tiles of its screen are laid out around it. `command` is the name it came in by (`pin-tile`, or its old name
    // `lock-tile`), so a wrong argument is answered with that command's own usage line. The Tiler refuses a window that
    // is not a tile, and that refusal is the reply.
    ControlReply LockTile(string hwnd, string onOff, string command) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => OnWindow(hwnd, w => SetTileLocked(w.Handle, true)),
            "off" or "false" or "no" => OnWindow(hwnd, w => SetTileLocked(w.Handle, false)),
            _ => ControlReply.Fail(ControlUsage.LineFor(command)),
        };

    Result SetTileLocked(WindowHandle window, bool on) =>
        setTileLocked is null ? Result.Failure("Tiling is not running.") : setTileLocked(window, on);

    // The icon menu's "Float this window" and the arrival label's Undo (Tiler.Float.cs): on takes the window out of
    // tiling until it closes or a drag by hand docks it (Tiler.Float.cs, DockFloating), off lets it tile again. The Tiler refuses to float a window that is not a tile.
    ControlReply Float(string hwnd, string onOff) =>
        onOff.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => OnWindow(hwnd, w => SetFloating(w.Handle, true)),
            "off" or "false" or "no" => OnWindow(hwnd, w => SetFloating(w.Handle, false)),
            _ => ControlReply.Fail(ControlUsage.LineFor("float")),
        };

    Result SetFloating(WindowHandle window, bool on) =>
        setFloating is null ? Result.Failure("Tiling is not running.") : setFloating(window, on);

    // The four tile shortcuts' twin (Tiler.Jump.cs). Nothing that way is an answer, not a refusal: hwnd is null then. Only
    // the four words count, so a number, which Enum.TryParse would take, gets the usage line.
    ControlReply TileJump(string direction) =>
        TileShortcuts.Directions.TryFirst(d => d.ToString().Equals(direction, StringComparison.OrdinalIgnoreCase)).Match(
            to => TileJump(to),
            () => ControlReply.Fail(ControlUsage.LineFor("tile-jump")));

    ControlReply TileJump(Tiling.TileDirection direction)
    {
        var found = jumpToTile is null
            ? Result.Failure<Maybe<WindowHandle>>("Tiling is not running.")
            : jumpToTile(direction);
        return Reply(found, () => new { hwnd = found.Value.Map(w => $"0x{w.Value:X}").GetValueOrDefault() });
    }

    // Names no window, so there is no window to describe: the reply echoes the rule that was made.
    ControlReply RenamePattern(string pattern, string name) =>
        Reply(manager.RenameByPattern(pattern, name), () => new { pattern, name });
}
