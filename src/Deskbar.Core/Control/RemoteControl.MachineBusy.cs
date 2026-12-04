using System.Globalization;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core.Control;

// THE MACHINE-BUSY HOLD's remote twins (Deskbar task c454d19a; MachineLoad and BusyPause in Core, AppState.MachineBusy*):
//   * `machine-busy on|off`: Manage's "Hold Deskbar's work while the machine is busy" box.
//   * `machine-busy` or `machine-busy status`: the settings, and the hold now in words (the averages, whether it holds,
//     what the last soft pause did to the CPU), from ClaudeSessions through TaskSessionCommands.MachineBusyNow.
//   * `machine-busy-cpu <percent>`, `machine-busy-memory <percent>`, `machine-busy-minutes <n>`: the thresholds and the
//     window, the boxes beside it. Without a value each says what is set; a word that is no whole number is refused with
//     the usage line, and one outside the range by the manager (WorkspaceManager.SetMachineBusy*).
//   * `machine-busy status` also lists `holding`, every open task the hold keeps back and how (task 42c36ad7,
//     MachineLoadReport); `task overview` opens with the same in two lines, for the manager, which may run only `task` verbs.
public sealed partial class RemoteControl
{
    ControlReply MachineBusySetting(string word) =>
        word.ToLowerInvariant() switch
        {
            "on" or "true" or "yes" => Reply(Result.Success().Tap(() => manager.SetMachineBusy(true)), DescribeMachineBusy),
            "off" or "false" or "no" => Reply(Result.Success().Tap(() => manager.SetMachineBusy(false)), DescribeMachineBusy),
            "status" => Success(DescribeMachineBusy()),
            _ => ControlReply.Fail(ControlUsage.LineFor("machine-busy")),
        };

    ControlReply MachineBusyNumber(string command, string value, Func<int, Result> set) =>
        int.TryParse(value.TrimEnd('%'), NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? Reply(set(n), DescribeMachineBusy)
            : ControlReply.Fail(ControlUsage.LineFor(command));

    object DescribeMachineBusy()
    {
        var settings = manager.State.BusySettings;
        return new
        {
            machineBusy = settings.On ? "on" : "off",
            cpu = settings.Cpu,
            cpuRelease = settings.CpuRelease,
            memory = settings.Memory,
            memoryRelease = settings.MemoryRelease,
            minutes = settings.Minutes,
            now = taskSessions?.MachineBusyNow().GetValueOrDefault("no load readings in this copy of Deskbar")
                ?? "no load readings in this copy of Deskbar",
            // Task 42c36ad7: every open task the hold keeps back, and how (MachineLoadReport.Held).
            holding = (tasks is { } service ? HeldForMachine(service) : []).Select(held => new { task = held.TaskId.ToString()[..8], title = held.Title, how = held.How }).ToArray(),
        };
    }

    // The load now, from the app (none in a copy that reads no load).
    Maybe<MachineLoadNow> LoadNow() => taskSessions?.MachineLoadNow() ?? Maybe<MachineLoadNow>.None;

    // The tasks the machine-busy hold keeps back, in the board's order.
    IReadOnlyList<HeldForMachine> HeldForMachine(TaskService service) => HeldForMachine(service, LoadNow());

    IReadOnlyList<HeldForMachine> HeldForMachine(TaskService service, Maybe<MachineLoadNow> load) =>
        MachineLoadReport.Held(service.Board.Pile(), load.Map(now => now.AskedToPause).GetValueOrDefault([]),
            // Busy only while the hold is on and a spell runs: a paused task on a calm machine waits for its carry-on.
            manager.State.BusySettings.On && load.Map(now => now.BusySince.HasValue).GetValueOrDefault(false));

    // `task overview`'s opening lines (task 42c36ad7): the load against the thresholds, then the tasks held for it.
    string MachineLoadLines(TaskService service) =>
        MachineLoadReport.OverviewLines(manager.State.BusySettings, LoadNow(), HeldForMachine(service), TimeZoneInfo.Local);
}
