using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE MACHINE LOAD AS THE MANAGER READS IT (Deskbar task 42c36ad7, the user: "give yourself the ability to see load
// figures"). On 2026-12-04 the manager answered three questions about why sessions were paused or idle and could not say
// whether Deskbar still counted the machine as busy: the board it reads (`task overview`, `task show`) carried no load
// figure, no threshold, and nothing that gathered the tasks the machine-busy hold (MachineLoad, BusyPause) was holding.
// Its permission rules let it run the shim's `task` verbs and nothing else, so `machine-busy status` was out of reach.
//
// Rather than open a second allow rule, the overview it already reads opens with two lines from here:
//
//   machine: not busy | CPU 68%, memory 67% over the last 2 min | busy at CPU 80% or memory 90%, calm again under CPU 60% and memory 85%
//   held for the machine: 94b4a204 start waits; a535cefa paused, waits for the calm
//
// The first says whether the hold is on and holding, the averages it decides by, and the thresholds both ways (the spell
// ends only when BOTH averages are under their release, MachineLoad.Next). The second names every open task the hold
// keeps back, by the same 8-character id the overview's lines start with, and how:
//   * "asked to finish its step": told mid-turn to stop after its step (BusyPause's Pause), its turn still running;
//   * "paused, waits for the calm": its turn ended on the pause, its task carries BusyPause.Line; once calm, "paused, calm
//     now, its carry-on waits its turn", since carry-ons go one at a time and only while the usage lets work go;
//   * "told to carry on, waits for the calm": the calm came and the carry-on went out (BusyPause.CarryOnLine), and the
//     machine got busy again before it landed, so the reason the poll writes after the line is "machine busy"
//     (CarryOnWait, task f60e7e6f). A carry-on waiting behind the cap or the usage is not listed: those hold it, not the
//     machine, and the Inbox puts it under "Waiting for a slot" or "Usage limit";
//   * "start waits" / "resume waits": a start or resume Deskbar queued while the pace was 0 for the machine, its line
//     "Waits to start: machine busy" (UsagePace.QueuedReason's PaceMode.Busy words).
// Everything but the first comes from the tasks' status lines, which are the hold's record; the first lives only in the
// App's memory (ClaudeSessions.busyTold), so the App hands its task ids over in MachineLoadNow.
//
// `machine-busy status` carries the same list as JSON (RemoteControl.MachineBusy.cs).

/// <summary>
/// The load as the App's ClaudeSessions last averaged it: the CPU and memory in use (0..100) over the window, when the
/// current busy spell began (none while calm or off), why it is busy in words, and the open tasks whose working session
/// was asked to finish its step and wait (the pause sent, the turn not over yet).
/// </summary>
public sealed record MachineLoadNow(double Cpu, double Memory, Maybe<DateTimeOffset> BusySince, string Why, IReadOnlyList<Guid> AskedToPause);

/// <summary>One open task the machine-busy hold keeps back, and how (see MachineLoadReport's header).</summary>
public sealed record HeldForMachine(Guid TaskId, string Title, string How);

public static class MachineLoadReport
{
    // What a queued start's or resume's line says after the queue's own words (ClaudeSessions.StartQueuedLine and
    // ResumeQueuedLine, which are UsagePace.StartQueuedLine and ResumeQueuedLine) while the machine holds it.
    const string BusyReason = "machine busy";

    /// <summary>Every open task the hold keeps back, in the board's order, with how (see the header).</summary>
    /// <param name="busy">Whether a busy spell is on now: a paused task on a calm machine waits for its carry-on instead.</param>
    public static IReadOnlyList<HeldForMachine> Held(IEnumerable<TaskItem> tasks, IReadOnlyCollection<Guid> askedToPause, bool busy) =>
        tasks.Where(task => task.IsOpen)
            .Select(task => How(task, askedToPause, busy).Map(how => new HeldForMachine(task.Id, task.Title, how)))
            .Where(held => held.HasValue)
            .Select(held => held.Value)
            .ToList();

    // The status line first: it is the record, and a task asked to pause whose line already says more is described by it.
    // A line that is another hold's record (the reserve stop's, the user's own hold; BusyPause.OtherRecord) is not the
    // machine's: BusyPause never marks over it, so a landed pause can sit under it for as long as the reserve lasts (review).
    static Maybe<string> How(TaskItem task, IReadOnlyCollection<Guid> askedToPause, bool busy)
    {
        var line = task.StatusLine ?? "";
        bool Starts(string text) => line.StartsWith(text, StringComparison.Ordinal);
        // After the calm the carry-on goes one at a time, paced, and waits while the usage lets nothing go (BusyPause.Plan's
        // mayCarryOn): "waits for the calm" would then read wrong beside a "not busy" line (task d2952322's question).
        if (Starts(BusyPause.Line)) return busy ? "paused, waits for the calm" : "paused, calm now, its carry-on waits its turn";
        // A carry-on (the machine's or the reserve's) is the machine's only while the reason written after it is the busy
        // machine (CarryOnWait, task f60e7e6f): once calm, one waiting behind the cap or the usage is held by those.
        if (CarryOnWait.CarryOnOf(line).HasValue)
            return CarryOnWait.HeldBy(line, CarryOnHold.Machine) ? "told to carry on, waits for the calm" : Maybe<string>.None;
        // Claude Code stopped its background command for low memory (Deskbar task c8277135): it waits for memory, not the CPU.
        if (Starts(BusyPause.ReapLine)) return "command stopped for low memory, waits for memory";
        if (Starts(UsagePace.StartQueuedLine + BusyReason)) return "start waits";
        if (Starts(UsagePace.ResumeQueuedLine + BusyReason)) return "resume waits";
        if (BusyPause.OtherRecord(line)) return Maybe<string>.None;
        return askedToPause.Contains(task.Id) ? "asked to finish its step" : Maybe<string>.None;
    }

    /// <summary>
    /// Whether a task's status line is the machine-busy hold's record (task 635f96d2): the Inbox gives such a task the
    /// machine's chip and its "Machine busy" section, and the Claude card counts it apart from the usage limit.
    /// </summary>
    /// <param name="readsQueue">Whether Deskbar reads Claude's activity: only then is a queued line taken back once it went.</param>
    // THE SAME LINES How reads above, so the panel and the manager's overview name the same tasks: a pause that landed
    // (BusyPause.Line), a carry-on the busy machine holds again (CarryOnWait, task f60e7e6f), a command stopped for low memory waiting for
    // room (BusyPause.ReapLine: memory is the machine too), and a start or resume queued with the machine's words. Only the
    // record counts here, never "asked to finish its step": that session's turn still runs, so its line spins as working.
    // The queued half only with a session list (`readsQueue`), for the reason InboxMarks.WaitsForLimit gives: ClaudeSessions'
    // poll takes those lines back, and without it a leftover line would keep the mark for good.
    public static bool WaitsForMachine(string? statusLine, bool readsQueue)
    {
        var line = statusLine ?? "";
        bool Starts(string text) => line.StartsWith(text, StringComparison.Ordinal);
        return Starts(BusyPause.Line) || CarryOnWait.HeldBy(line, CarryOnHold.Machine) || Starts(BusyPause.ReapLine)
            || readsQueue && (Starts(UsagePace.StartQueuedLine + BusyReason) || Starts(UsagePace.ResumeQueuedLine + BusyReason));
    }

    /// <summary>
    /// The two lines `task overview` opens with (see the header): the load against the thresholds, then the tasks held.
    /// </summary>
    /// <param name="settings">Petre's machine-busy settings (AppState.BusySettings).</param>
    /// <param name="now">The load now, or none in a copy of Deskbar that has read no load yet.</param>
    /// <param name="held">The tasks the hold keeps back (Held).</param>
    /// <param name="zone">The zone a spell's start is shown in (Petre's local).</param>
    public static string OverviewLines(BusySettings settings, Maybe<MachineLoadNow> now, IReadOnlyList<HeldForMachine> held, TimeZoneInfo zone)
    {
        var state = !settings.On ? "hold off, Deskbar's work never waits for the load"
            : now.Bind(load => load.BusySince).Map(since =>
                $"busy since {TimeZoneInfo.ConvertTime(since, zone).ToString("HH:mm", CultureInfo.InvariantCulture)}, "
                + "Deskbar's own starts, resumes and messages wait"
                + now.Map(load => load.Why).Where(why => why.Length > 0).Map(why => $" ({why})").GetValueOrDefault(""))
            .GetValueOrDefault("not busy");
        var figures = now
            .Map(load => Inv($"CPU {load.Cpu:0}%, memory {load.Memory:0}% over the last {settings.Minutes} min"))
            .GetValueOrDefault("no load readings yet");
        var thresholds = Inv($"busy at CPU {settings.Cpu}% or memory {settings.Memory}%, calm again under CPU {settings.CpuRelease}% and memory {settings.MemoryRelease}%");
        var heldLine = held.Count == 0 ? "none"
            : string.Join("; ", held.Select(h => $"{h.TaskId.ToString()[..8]} {h.How}"));
        return $"machine: {state} | {figures} | {thresholds}\nheld for the machine: {heldLine}";
    }

    static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
