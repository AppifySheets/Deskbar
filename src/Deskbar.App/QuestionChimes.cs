using System.Collections.Immutable;
using System.Reactive;
using System.Reactive.Linq;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE QUESTION CHIME, PLAYED (Deskbar-reports #12, "Can we have a mild beep when the session has a question/waiting for
// me?"). Core's QuestionChime decides when; this watches the task board and the permission questions and plays the sound.
//
// WHEN IT LOOKS: on every TaskService.Changed (an ask, a status, a snooze running out, all go through it) and every
// PermissionDesk.Changed (a permission question coming or going). Both are merged and throttled for Settle, so the
// several pulses one ask makes (status, question, thread) are one look. A throttle rather than Sample: Sample runs its
// timer several times a second for the life of the app whether or not anything changed, a throttle only after a change.
// The board does not change without pause for long, so the look it waits for comes. The look runs on the UI thread, where
// every task change runs, so the board and the permission list are read where they are written.
//
// It looks whether or not the box is ticked, so the chime always knows what is already waiting: ticking the box, or a
// restart, never rings for questions that were open before (QuestionChime's header has every rule).
//
// THE SOUND: Windows' own "Notification.Default" (Settings > System > Sound > "Notification"), played asynchronously
// through PlaySound with SND_ALIAS and SND_SYSTEM, so it follows the user's sound scheme and plays at the mixer's "System
// sounds" volume, and a user who set that sound to "(None)" hears nothing. Deskbar ships no sound file of its own: the
// report asked for a mild beep, and the system's notification sound is the one the user already lives with. SND_NODEFAULT
// and no fallback on purpose: when the alias plays nothing (set to "(None)", no sound device) the user hears nothing,
// never a louder default beep in its place. A failure is only traced.
internal sealed class QuestionChimes
{
    // How long the pulses of one change settle before the look.
    static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    readonly TaskService tasks;
    readonly PermissionDesk permissions;
    readonly Func<bool> on;
    readonly Action<string>? trace;
    QuestionChime chime = QuestionChime.Start;

    QuestionChimes(TaskService tasks, PermissionDesk permissions, Func<bool> on, Action<string>? trace)
    {
        this.tasks = tasks;
        this.permissions = permissions;
        this.on = on;
        this.trace = trace;
    }

    /// <summary>
    /// Starts watching for the life of the app. <paramref name="on"/> is read at each ring (AppState.QuestionSound), so a
    /// change in Manage holds from the next question on.
    /// </summary>
    public static QuestionChimes Watch(TaskService tasks, PermissionDesk permissions, Dispatcher dispatcher, Func<bool> on,
        Action<string>? trace)
    {
        var chimes = new QuestionChimes(tasks, permissions, on, trace);
        // The first look, now: it only learns what is already waiting (QuestionChime.Start).
        chimes.Look();
        tasks.Changed
            .Merge(Observable.FromEvent(h => permissions.Changed += h, h => permissions.Changed -= h).Select(_ => Unit.Default))
            .Throttle(Settle)
            .ObserveOn(new DispatcherSynchronizationContext(dispatcher))
            .Subscribe(_ => chimes.Look());
        return chimes;
    }

    // One look: what waits now against what waited before, and the sound if Core says so and the box is ticked.
    void Look()
    {
        var (next, ring) = chime.After(QuestionChime.Waiting(tasks.Board),
            // A question this PC relays to the paired client is drawn and chimed there, not here (hosted cards plan, R8).
            permissions.All.Where(p => p.RelayId is null || p.IsCopy).Select(p => p.Slot).ToImmutableHashSet(StringComparer.Ordinal), DateTimeOffset.UtcNow);
        chime = next;
        if (!ring || !on()) return;
        var played = PlaySound("Notification.Default", 0, SndAlias | SndAsync | SndNoDefault | SndSystem);
        trace?.Invoke($"question chime: a task started waiting on you, {(played ? "sound played" : "PlaySound played nothing")}");
    }

    const uint SndAsync = 0x0001, SndNoDefault = 0x0002, SndAlias = 0x00010000, SndSystem = 0x00200000;

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, EntryPoint = "PlaySoundW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PlaySound(string sound, nint module, uint flags);
}
