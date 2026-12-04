using CSharpFunctionalExtensions;

namespace Deskbar.Core.Control;

// The screen strip menu's "Keep new windows off this screen" and its list of allowed apps, as pipe commands (every menu
// command has a remote twin, CLAUDE.md). WorkspaceManager.KeptClear.cs has the rule and Domain/KeptClearScreen.cs
// Petre's words (task c32c28bc).
//
//   keep-clear                              every connected screen: its number, monitor, whether it is kept clear,
//                                           and the apps allowed on it
//   keep-clear <screen> on|off              mark or unmark a screen
//   keep-clear <screen> allow|disallow <app>  add or remove an allowed app (a process name, "Teleprompter")
public sealed partial class RemoteControl
{
    ControlReply KeepClearList() => Success(manager.KeptClearOverview()
        .Select(s => new { screen = s.Screen, monitor = s.MonitorId, keptClear = s.KeptClear, allowed = s.Allowed })
        .ToList());

    ControlReply KeepClear(string screen, string onOff) =>
        !int.TryParse(screen, out var number)
            ? ControlReply.Fail(ControlUsage.LineFor("keep-clear"))
            : onOff.ToLowerInvariant() switch
            {
                "on" or "true" or "yes" => Reply(manager.SetKeptClear(number, true), () => Describe(number)),
                "off" or "false" or "no" => Reply(manager.SetKeptClear(number, false), () => Describe(number)),
                _ => ControlReply.Fail(ControlUsage.LineFor("keep-clear")),
            };

    ControlReply KeepClearApp(string screen, string verb, string app) =>
        !int.TryParse(screen, out var number) || string.IsNullOrWhiteSpace(app)
            ? ControlReply.Fail(ControlUsage.LineFor("keep-clear"))
            : verb.ToLowerInvariant() switch
            {
                "allow" => Reply(manager.SetAllowedOnScreen(number, app.Trim(), true), () => Describe(number)),
                "disallow" => Reply(manager.SetAllowedOnScreen(number, app.Trim(), false), () => Describe(number)),
                _ => ControlReply.Fail(ControlUsage.LineFor("keep-clear")),
            };

    // The screen as it stands after the change, so the reply shows what took.
    object Describe(int number) =>
        manager.KeptClearOverview().Where(s => s.Screen == number)
            .Select(s => (object)new { screen = s.Screen, monitor = s.MonitorId, keptClear = s.KeptClear, allowed = s.Allowed })
            .TryFirst()
            .GetValueOrDefault(new { screen = number });
}
