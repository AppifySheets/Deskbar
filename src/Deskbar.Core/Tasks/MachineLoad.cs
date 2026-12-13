using System.Collections.Immutable;
using System.Globalization;
using CSharpFunctionalExtensions;

namespace Deskbar.Core.Tasks;

// THE MACHINE-BUSY HOLD (Deskbar task c454d19a). Petre, 2026-11-29: "also add throttling - if cpu average exceeds 80% for
// some time, new sessions should be queued", then "is the throttling on, which stops new claude sessions or even pauses
// existing if cpu / memory usage is high?" and "build it". On 2026-11-28 the PC ran short of memory twice with nine sessions
// working, and two tasks stopped their test runs for it.
//
// This class decides ONE thing: whether the machine is busy now. ClaudeSessions feeds it the bar's own load readings
// (Deskbar.Windows' SystemStats, one sample a second: CPU as Task Manager's % Processor Time, memory as the share of RAM
// in use), and while it says busy:
//   * the pace (UsagePace, PaceMode.Busy) is 0 for Deskbar's own work, so task starts, subtasks, resumes, the keeper's
//     limit resumes, the wrap_up and held wakes and Deskbar's own messages all wait in the queue the pace already uses.
//     It is the pace's input, not a second gate beside it. Petre's own clicks and comments are never held, as before;
//   * running background sessions are asked, once per busy spell, to finish their step and wait (BusyPause).
//
// SUSTAINED, AND IT DOES NOT FLAP. Busy means the AVERAGE over the last Window (2 minutes by default) is at or above the
// threshold; it ends only when the average over the same window is under a LOWER one (CPU 20 points lower, memory 5).
// Both thresholds and the window are Petre's settings (AppState.MachineBusy*, Manage's box, `machine-busy`).
//
// THE NUMBERS ARE MEASURED, NOT GUESSED (typeperf, one sample a second for three minutes on 2026-11-30, 11:55, on the
// 32-thread, 64 GB PC this runs on, with Petre working and several sessions open). The CPU figures below are % Processor
// Utility, which the bar read until Deskbar task 1ebbfdac moved it to % Processor Time, Task Manager's figure since 2025.
// On a boosting CPU the time share reads lower (43% against 72% on 2026-12-12), so the same load now averages lower and an
// 80% two-minute average is, if anything, a later and surer sign of saturation than before:
//   * CPU averaged 18%; a single second went past 100% (Processor Utility counts turbo) and six seconds passed 60%, but
//     the highest 15-second average was 47%, the highest 30-second one 31% and the highest 60-second one 22%. A build's
//     burst is seconds long, so a two-minute average sees through it, and 80% over two minutes means the machine is
//     really saturated. Release at 60%: well above the 18-31% of normal work, far enough under 80 not to flap.
//   * Memory had 33-38 GB of 64 free (about 45% in use); commit stayed at 23-30% of its 192 GB limit. The 2026-11-28
//     low-memory events came with vmmemWSL (up to 15 GB), test hosts, Edge and VS Code together; 90% of RAM in use (about
//     6 GB free) is where Windows starts paging hard, so that trips it, and 85% releases it.
//   * The sample is too short to hold a busy spell; the readings it gives are the baseline the thresholds sit above. The
//     trace records each spell (when it starts and ends, and the averages) so the numbers can be checked against real
//     spells later, and BusyPause's trace records whether the CPU fell after the sessions were asked to wait.
//
// SAMPLES THAT DO NOT COVER THE WINDOW decide nothing: right after Deskbar starts, or after the PC slept (the samples
// before the gap are older than the window and drop out), the state stays as it was until a whole window has been seen.
// Right after a start "as it was" is only the empty start, so MachineLoadState.Measured says whether a window has been seen
// at all, and the soft pause's carry-on waits for it (BusyPause, Deskbar task d2952322).
//
// A PURE CLASS: the samples and the settings in, the state out. ClaudeSessions.MachineBusy.cs keeps the state.

/// <summary>One load reading: CPU and memory in use, each 0..100.</summary>
public sealed record LoadSample(DateTimeOffset At, double Cpu, double Memory);

/// <summary>Petre's settings for the machine-busy hold (AppState.MachineBusy*).</summary>
/// <param name="On">Hold Deskbar's work while the machine is busy (on by default).</param>
/// <param name="Cpu">The CPU average, in percent, at or above which the machine is busy.</param>
/// <param name="Memory">The memory-in-use average, in percent, at or above which the machine is busy.</param>
/// <param name="Minutes">The window the averages are taken over.</param>
public sealed record BusySettings(bool On, int Cpu, int Memory, int Minutes)
{
    /// <summary>The CPU average the machine must fall under before it is no longer busy.</summary>
    public int CpuRelease => Math.Max(0, Cpu - MachineLoad.CpuGap);

    /// <summary>The memory average the machine must fall under before it is no longer busy.</summary>
    public int MemoryRelease => Math.Max(0, Memory - MachineLoad.MemoryGap);

    /// <summary>The window as a span.</summary>
    public TimeSpan Window => TimeSpan.FromMinutes(Minutes);
}

/// <summary>What the machine-busy hold knows: the samples of the last window, and since when it is busy.</summary>
/// <param name="Samples">The readings of the last window, oldest first.</param>
/// <param name="BusySince">When the current busy spell began; none while not busy.</param>
/// <param name="Why">In words, while busy: which average is over its threshold.</param>
/// <param name="Measured">
/// Whether a whole window has been seen since this state began (Deskbar's start). Until then "not busy" is not a
/// measurement, only the empty start: on 2026-12-04 a Deskbar restart at 11:51, mid-spell with the CPU at 82%, read as calm
/// at once, and the soft pause told four waiting sessions to carry on into a machine that was busy again two minutes
/// later (Deskbar task d2952322). It stays true for good once set, also across a gap after sleep.
/// </param>
public sealed record MachineLoadState(ImmutableQueue<LoadSample> Samples, Maybe<DateTimeOffset> BusySince, string Why, bool Measured = false)
{
    /// <summary>
    /// Whether readings are coming in but have not yet covered a whole window since the start, so whether the machine is
    /// busy is not known yet. False with no samples at all: a Deskbar that reads no load (compatibility mode) never
    /// measures, and must not hold anything for that. False too once the readings have been silent for a whole window
    /// (the counters failed or the stream ended before the first window filled, review of the branch): a measurement that
    /// will never finish must not hold the carry-ons for good.
    /// </summary>
    public bool Measuring(DateTimeOffset now, TimeSpan window) =>
        !Measured && !Samples.IsEmpty && now - Samples.Last().At < window;

    /// <summary>Nothing seen yet.</summary>
    public static MachineLoadState Empty { get; } = new(ImmutableQueue<LoadSample>.Empty, Maybe<DateTimeOffset>.None, "");

    /// <summary>Whether the machine is busy now.</summary>
    public bool Busy => BusySince.HasValue;

    /// <summary>The CPU average over the samples held; none without samples.</summary>
    public Maybe<double> Cpu => Samples.IsEmpty ? Maybe<double>.None : Samples.Average(sample => sample.Cpu);

    /// <summary>The memory average over the samples held; none without samples.</summary>
    public Maybe<double> Memory => Samples.IsEmpty ? Maybe<double>.None : Samples.Average(sample => sample.Memory);
}

public static class MachineLoad
{
    /// <summary>The CPU threshold until Petre sets one (see the header for the measurement).</summary>
    public const int DefaultCpu = 80;

    /// <summary>The memory threshold until Petre sets one.</summary>
    public const int DefaultMemory = 90;

    /// <summary>The window until Petre sets one, in minutes.</summary>
    public const int DefaultMinutes = 2;

    /// <summary>How far under the CPU threshold the average must fall before the spell ends.</summary>
    public const int CpuGap = 20;

    /// <summary>How far under the memory threshold the average must fall before the spell ends.</summary>
    public const int MemoryGap = 5;

    /// <summary>The settings' ranges, which Manage and the pipe check (anything outside is refused).</summary>
    public const int MinCpu = 30, MaxCpu = 100, MinMemory = 50, MaxMemory = 99, MinMinutes = 1, MaxMinutes = 30;

    // The samples must span this share of the window before they decide anything: samples come a second apart, so a
    // full window's first sample is about a second younger than the window itself.
    const double Covered = 0.9;

    /// <summary>The state after one more sample (see the header).</summary>
    public static MachineLoadState Next(MachineLoadState state, LoadSample sample, BusySettings settings)
    {
        var from = sample.At - settings.Window;
        var samples = ImmutableQueue.CreateRange(state.Samples.Where(s => s.At > from && s.At <= sample.At).Append(sample));
        // Measured once the samples have covered a window (MachineLoadState.Measured), worked out before the switch below
        // so that turning the hold off does not leave it unmeasured for good.
        var covered = sample.At - samples.Peek().At >= settings.Window * Covered;
        var held = state with { Samples = samples, Measured = state.Measured || covered };
        // Turned off: never busy, but the samples are still kept, so turning it on again decides at once.
        if (!settings.On) return held with { BusySince = Maybe<DateTimeOffset>.None, Why = "" };
        if (!covered) return held;
        var cpu = samples.Average(s => s.Cpu);
        var memory = samples.Average(s => s.Memory);
        var over = Over(cpu, memory, settings);
        if (!state.Busy)
            return over.Count > 0 ? held with { BusySince = sample.At, Why = Words(over, settings) } : held;
        var calm = cpu < settings.CpuRelease && memory < settings.MemoryRelease;
        if (calm) return held with { BusySince = Maybe<DateTimeOffset>.None, Why = "" };
        // Still busy: the reason follows the averages (CPU may have calmed while memory stays high, or the other way).
        var still = over.Count > 0 ? over
            : Over(cpu, memory, settings with { Cpu = settings.CpuRelease, Memory = settings.MemoryRelease });
        return held with { Why = Words(still, settings) };
    }

    // Which averages are at or over the given thresholds, as words.
    static IReadOnlyList<string> Over(double cpu, double memory, BusySettings settings) =>
        new[]
        {
            cpu >= settings.Cpu ? Inv($"the CPU averaged {cpu:0}%") : null,
            memory >= settings.Memory ? Inv($"memory in use averaged {memory:0}%") : null,
        }.OfType<string>().ToList();

    static string Words(IReadOnlyList<string> over, BusySettings settings) =>
        $"{string.Join(" and ", over)} over the last {Minutes(settings.Minutes)}";

    static string Minutes(int minutes) => minutes == 1 ? "minute" : $"{minutes} minutes";

    /// <summary>
    /// What the pace is told (its Busy input): the reason while busy, none otherwise. "the machine is busy: the CPU
    /// averaged 91% over the last 2 minutes".
    /// </summary>
    public static Maybe<string> Hold(MachineLoadState state) =>
        state.Busy ? Maybe.From($"the machine is busy: {state.Why}") : Maybe<string>.None;

    /// <summary>The trace's line when a spell begins or ends.</summary>
    public static string TraceLine(MachineLoadState state, BusySettings settings) =>
        state.Busy
            ? $"machine busy: {state.Why}; Deskbar's own work waits until the CPU is under {settings.CpuRelease}% and memory under {settings.MemoryRelease}%"
            : Inv($"machine busy: over, the CPU averaged {state.Cpu.GetValueOrDefault():0}% and memory {state.Memory.GetValueOrDefault():0}% over the last {Minutes(settings.Minutes)}");

    // CALM ENOUGH TO CLIMB FASTER (Deskbar task b4030bec). Petre, 2026-12-12, with the CPU at 26% and eight sessions told
    // to carry on still waiting: "when a machine busy signal is sent to claude sessions, it should lift sooner - no machine
    // load and tasks are stopped". The spell itself ended about a minute after the last paused session stopped (the trace
    // of 14:12, 14:28 and 14:46 that day); what kept them waiting was the pace's climb back, one slot a minute
    // (UsagePace.RampAfterBusy), nine minutes from 0 to 10 whatever the load did. The pace now climbs faster
    // (UsagePace.CalmRiseEvery) while this says the load of the last CalmWindow is under BOTH release thresholds, the
    // same numbers that end a spell. So the live load gates the climb instead of the clock alone: a carry-on that starts
    // a build pushes the short average back over the line within seconds, and the climb drops back to one a minute.

    /// <summary>How far back <see cref="Calm"/> looks: short, so it sees the load the carry-ons bring back.</summary>
    public static readonly TimeSpan CalmWindow = TimeSpan.FromSeconds(20);

    // A reading older than this is no reading of now (the bar stopped sampling, the PC slept): not calm.
    static readonly TimeSpan CalmFresh = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Whether the load of the last <see cref="CalmWindow"/> is under both release thresholds while the hold is on and the
    /// machine is not busy (see the comment above). False without fresh samples covering most of that window, so a gap in
    /// the readings never speeds anything up.
    /// </summary>
    public static bool Calm(MachineLoadState state, BusySettings settings, DateTimeOffset now)
    {
        if (!settings.On || state.Busy || state.Samples.IsEmpty || now - state.Samples.Last().At > CalmFresh) return false;
        var recent = state.Samples.Where(sample => sample.At > now - CalmWindow).ToList();
        return recent.Count > 0
            && recent[^1].At - recent[0].At >= CalmWindow * Covered * 0.8
            && recent.Average(sample => sample.Cpu) < settings.CpuRelease
            && recent.Average(sample => sample.Memory) < settings.MemoryRelease;
    }

    static string Inv(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
