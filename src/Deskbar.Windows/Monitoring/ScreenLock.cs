using Microsoft.Win32;

namespace Deskbar.Windows.Monitoring;

// WHETHER THE SCREEN IS LOCKED, for the relay of tasks' questions to the phone (Deskbar task 7290502b,
// ManagerWakes.Relay). The user picked "away" as no keyboard or mouse for 30 minutes OR the screen locked: Win+L on the
// way out should send questions to the phone at once, not half an hour later.
//
// SystemEvents.SessionSwitch reports SessionLock and SessionUnlock for this user's session. Built on the UI thread (an STA
// thread), SystemEvents shares that thread for its window, so the event arrives there; were it ever built elsewhere it
// would come on SystemEvents' own thread, so the flag is a volatile bool either way, read by ManagerActions.Tick. Nothing is known before the first event, so a Deskbar started on a locked screen
// reads "not locked" until the next lock, and the 30 minute idle rule still covers that case.
public sealed class ScreenLock : IDisposable
{
    volatile bool locked;

    public ScreenLock() => SystemEvents.SessionSwitch += OnSwitch;

    /// <summary>Whether this user's session was locked by the last lock or unlock seen.</summary>
    public bool Locked => locked;

    void OnSwitch(object sender, SessionSwitchEventArgs e) =>
        locked = e.Reason switch
        {
            SessionSwitchReason.SessionLock => true,
            SessionSwitchReason.SessionUnlock => false,
            _ => locked,
        };

    // SystemEvents holds a static reference to every handler, so the handler is taken off on dispose.
    public void Dispose() => SystemEvents.SessionSwitch -= OnSwitch;
}
