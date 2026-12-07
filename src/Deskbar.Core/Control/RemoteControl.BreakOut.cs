using CSharpFunctionalExtensions;

namespace Deskbar.Core.Control;

// The break-out's two doors as pipe commands (every menu command has a remote twin, CLAUDE.md; the move itself is
// WorkspaceManager.BreakOut.cs, Deskbar task 5cdf68d4). Both make a workspace right below the one in front, move the
// windows there and switch to it, and reply with the new workspace as `workspaces` describes it.
//
//   break-out <hwnd>            the window icon menu's "Break out to a new workspace": one window
//   break-out-screen <screen>   the screen strip's button: every window of the workspace in front on that screen
//                               (the display number `keep-clear` lists)
public sealed partial class RemoteControl
{
    ControlReply BreakOut(string hwnd) =>
        WindowAt(hwnd).Match(
            w => BreakOutReply(manager.BreakOutWindow(w.Handle)),
            ControlReply.Fail);

    ControlReply BreakOutScreen(string screen) =>
        int.TryParse(screen, out var number)
            ? BreakOutReply(manager.BreakOutScreen(number))
            : ControlReply.Fail(ControlUsage.LineFor("break-out-screen"));

    ControlReply BreakOutReply(Result<Domain.Workspace> made) =>
        made.IsSuccess ? Success(Describe(made.Value.Id)) : ControlReply.Fail(made.Error);
}
