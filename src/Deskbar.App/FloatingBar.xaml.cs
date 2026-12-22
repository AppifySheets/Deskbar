using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Shapes;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Bookmarks;
using Deskbar.Core.Domain;
using Deskbar.Core.Geometry;
using Deskbar.Core.Overview;
using Deskbar.Core.Persistence;
using Deskbar.Core.Rules;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Activation;
using Deskbar.Windows.Dialogs;
using Deskbar.Windows.Monitoring;

namespace Deskbar.App;

// Task 11 (spec §Floating icon bar): a small always-on-top, borderless, translucent
// bar showing ONLY app icons, one compact row per group (📌 Pinned first when
// non-empty; then EVERY workspace; then unbound desktops that have windows -- fix
// round 6, Petre: "show tabs from all workspaces", and his windows largely live on the
// unbound "Main" desktop, so the original workspaces-only design showed him a single
// row). Click an icon -> JumpTo (switch workspace if needed, then
// focus). No text, no roster (not-running) entries, no drag-and-drop of WINDOWS onto
// it -- only the bar's own background is draggable, to reposition itself. A glanceable
// jump surface, not a manager (spec, explicitly).
//
// One instance lives for the app's lifetime, created lazily on first show and then
// toggled via ShowBar()/HideBar() from the tray menu (App.xaml.cs) -- unlike
// SwitcherPanel it is not summon/dismiss-on-focus-loss; once shown it sits on screen
// until explicitly hidden.
public partial class FloatingBar : Window
{
    // UI Automation sees this window and nothing inside it, so WPF stops walking its element tree after every
    // layout pass (QuietAutomation.cs has the measurement: 1.45 s freezes on a busy machine).
    protected override System.Windows.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new QuietWindowPeer(this);

    readonly WorkspaceManager manager;
    readonly WindowActivator activator = new();
    IDisposable? subscription;

    // Task 11 fix round 3 (reviewer, Petre: "can't drag it"): the screen-coordinate
    // press point, set on PreviewMouseLeftButtonDown and cleared on release or once a
    // drag actually starts. Null means "no press in progress" -- same sentinel pattern
    // as WindowGroupsView.SetupDragSource's dragStart.
    Point? dragStart;

    public FloatingBar(WorkspaceManager manager)
    {
        this.manager = manager;
        // The default needs this bar (its dispatcher, its error box), so it is set here rather than by an
        // initializer; the tests' initializer replaces it afterwards.
        RestartExplorer = RestartExplorerOffThread;
        InitializeComponent();

        // Start, search, the tray, quick settings, the bell and the clock (FloatingBar.Shell.cs). Built once
        // here, never by a rebuild.
        BuildShellStrip();

        // The now-playing line above the pins (FloatingBar.Media.cs), empty and hidden until a player appears.
        BuildNowPlaying();

        // ...and the stats line above it (FloatingBar.Stats.cs), hidden until the first sample.
        BuildStats();

        // ...and the Deskbar Pro reminder above that (FloatingBar.ProReminder.cs), hidden until the App says it is due.
        BuildProReminder();

        // ...and the task list at the top of the footer (FloatingBar.TaskList.cs), hidden until the App hands over the
        // task service.
        BuildTaskList();

        // A right-click on bare background, which docking made most of the bar (see BuildBarMenu).
        BuildBarMenu();

        // Icons fade to grey as their windows go unused (FloatingBar.Aging.cs), aged in place every minute.
        StartAging();
        StartWorkspaceTimes();

        // Petre: "my window has gotten quite too large... shrink by twenty percent."
        //
        // LayoutTransform, NOT RenderTransform, and that is the whole trick. A RenderTransform
        // scales the pixels but leaves the element's measured size alone, so this window --
        // which is SizeToContent -- would draw a smaller bar inside a full-size window, with a
        // margin of dead translucent space around it. LayoutTransform participates in measure,
        // so the window itself actually shrinks.
        //
        // Applied once here rather than on every rebuild: a live change would have to re-run
        // edge snapping and the work-area clamp mid-flight, which is a lot of machinery for a
        // value that gets set once. Editing it in state.json takes effect on the next start.
        var scale = BarScaling.Clamp(manager.State.BarScale);
        if (Math.Abs(scale - 1.0) > 0.001) Root.LayoutTransform = new ScaleTransform(scale, scale);

        // A width the user dragged in a previous session (Petre: "make the floatingwindow
        // resizeable in width and persist it in settings"). Null -- every state.json written
        // before this existed, and every fresh install -- leaves the bar exactly as it was:
        // SizeToContent in both axes, rows wrapping at the fixed five icons.
        //
        // Clamped on the way in rather than trusted: state.json is hand-editable, and a width
        // below the info line's own would clip it with no way to drag it back.
        // Through StoredPlacement rather than State.FloatingBar directly, so a width chosen on THIS
        // monitor layout comes back with the position chosen on it (#150). A bar widened at the desk
        // has no business being that wide on a laptop screen.
        if (StoredPlacement()?.Width is { } stored) ApplyWidth(Math.Max(MinimumWidth, stored));

        // Readjust when monitors are added, removed or resized (#150). Subscribed here, on the
        // dispatcher thread that owns this window, and released when it closes.
        WatchDisplayLayout();

        // Starts dim, because at startup the pointer is wherever the user left it and almost never
        // on a bar that has just appeared. Waiting for the first MouseLeave instead would show a
        // fully opaque bar until the pointer happened to cross it once.
        Opacity = IdleOpacity;
        PreviewKeyDown += OnArrangePreviewKeyDown; // Esc ends arrange mode (FloatingBar.Arrange.cs)
        LostMouseCapture += OnArrangeLostCapture;  // ...and losing the mouse cancels a row drag (FloatingBar.ArrangeDrag.cs)
        // The surface layers follow the rows after every layout pass (FloatingBar.Surface.cs).
        LayoutUpdated += (_, _) => PlaceSurfaces();
        // ...and a docked bar whose rows are taller than the screen keeps the row in front in view (BarRowsPanel.cs).
        // The rows panel counts what is out of sight by the bar's own rows, a group's rows one each.
        Rows.RowsInside = RowElements;
        LayoutUpdated += (_, _) => KeepCurrentRowInView();
        // ...and a docked bar's frost follows the wallpaper and the bar's place (FloatingBar.Frost.cs).
        WatchFrost();
        MouseEnter += (_, _) => UpdateFade();
        MouseLeave += (_, _) => UpdateFade();

        // The expanded rows' hold (see RebuildCore, where it is applied): taken when the pointer arrives,
        // released when it leaves.
        MouseEnter += (_, _) =>
        {
            if (!hoveringBar && ClickTrace.On) ClickTrace.Write("hold taken: pointer on the bar");
            hoveringBar = true;
            if (liveListTarget is { } live) heldExpanded.Add(live);
        };
        MouseLeave += (_, _) => ReleaseHeldRows();
        // Leaving the window takes the pointer out of the docked edge strip too (see EdgeRowAt).
        MouseLeave += (_, _) => EdgeHover(new Point(-1, -1), dockedEdge);
        releaseGrace.Tick += (_, _) => ReleaseHeldRowsNow();

        // See foregroundZoom: what a title-bar drag needs to know about the window before the drag began.
        foregroundZoomSampler.Tick += (_, _) => SampleForegroundZoom();
        foregroundZoomSampler.Start();
        Closed += (_, _) => { foregroundZoomSampler.Stop(); releaseGrace.Stop(); headerDragWatch.Stop(); };

        // The grace, and then the slow fade (#46). One-shot: Stop() first, so a fade that is
        // interrupted and later restarted always gets the full grace rather than whatever was left of
        // the last countdown.
        fadeDelay.Tick += (_, _) =>
        {
            fadeDelay.Stop();
            // Re-checked rather than assumed: ten seconds is long enough for the pointer to have
            // come back, or for a context menu to have opened, since the countdown began.
            if (IsMouseOver || HoldsFullStrength) return;
            fading = true;
            // Cleared when the fade actually lands, so `fading` means "on its way down" and never
            // outlives the animation. Nothing breaks if it did -- the brighten path clears it too
            // -- but a flag that says something untrue is how the next bug gets built on top.
            Animate(IdleOpacity, (int)BarFading.ClampDurationMs(manager.State.BarFadeDurationMs),
                onCompleted: () => fading = false);
        };

        Rebuild();
        // Live-refresh while visible, same pattern as WindowGroupsView.Bind: windows
        // opening/closing (manual script item 36) must update the bar without Petre
        // having to toggle it off and on.
        subscription = manager.StateChanged.Subscribe(_ => Dispatcher.Invoke(() =>
        {
            // Settings first, and not only for tidiness: the appearance pulse from a Settings slider
            // carries no window news at all, so if this came second a rebuild would run for nothing
            // before the visible part happened.
            ApplyAppearance();
            // The docking setting, followed here so every way of changing it (Settings, the remote
            // command) reaches the bar the same way.
            FollowDockSetting();
            // The stats line goes while the stats are detached into their own window, and comes back with them
            // (FloatingBar.Stats.cs). Here so it happens on the pulse, not at the next sample.
            ApplyStatsVisibility();
            // The Manager button's unread dot: a wake sets it and opening the manager clears it, both by saving the state.
            PaintManagerDot();
            // RebuildWanted, not IsVisible: with the window list on the screens a hidden bar still fills the strips
            // (FloatingBar.Strips.cs).
            if (RebuildWanted) Rebuild();
        }));

        // Petre: "Same as before, edge icon shows up instead of [the] music icon, it never
        // changes. when you restarted the app, it seems that it picked up the correct
        // YouTube music icon."
        //
        // The reason it never changed, and the false premise two earlier fixes rested on:
        // THE BAR HAS NO PERIODIC REBUILD. It rebuilds on window EVENTS only -- the 5s sweep
        // calls Resync (which emits events just for drift) and ReapplyRenames (which pulses
        // nothing at all). IconCache's own comment claimed rebuilds happen "at least every
        // 5s"; they do not.
        //
        // A loading PWA therefore got exactly ONE probe -- the rebuild caused by its own
        // Appeared event, when its icon is still blank -- and on a quiet machine nothing ever
        // asked again, so the browser placeholder stayed for the life of the window.
        //
        // This is that missing clock, and it is deliberately self-stopping: it runs only while
        // some window is still without an icon of its own, which is a few seconds after a PWA
        // launches and never otherwise. Idle cost is one bool per tick, then it turns itself
        // off. Driving it from the existing 1s topmost timer was the alternative and was
        // rejected: that one runs forever and this concern has a natural end.
        //
        // It asks the pending windows itself and redraws only when one of them stopped being pending, rather than
        // redrawing on every tick and letting the redraw do the asking. Petre: "language button needs to be clicked
        // twice". The trace showed why: some window that never draws an icon of its own kept the watch running for
        // its full two-minute deadline after every start, so the bar rebuilt once a second, at 200 to 740 ms a time
        // over RDP at 250%, a click that landed in one waited, and the second click ran right behind it.
        iconWatch.Tick += (_, _) =>
        {
            if (!IconCache.HasPendingIcons || !RebuildWanted)
            {
                iconWatch.Stop();
                return;
            }
            var arrived = IconCache.ProbePending();
            if (arrived == 0) return;
            if (ClickTrace.On) ClickTrace.Write($"icon watch: {arrived} window(s) settled their icon, rebuilding");
            Rebuild();
        };
        // A store app's icon arrives on a pool thread, so the bar is woken from there and redraws on its own thread.
        // Rebuild guards its own re-entrancy. If the bar is hidden, the next rebuild takes the answer.
        Action hostedIcon = () => Dispatcher.BeginInvoke(new Action(() => { if (RebuildWanted) Rebuild(); }));
        IconCache.HostedIconArrived += hostedIcon;
        Closed += (_, _) => IconCache.HostedIconArrived -= hostedIcon;
        // appBar.Remove gives the docked strip back on a normal exit. A crash is covered by the shell
        // itself, which was measured reclaiming a dead app bar's strip within a second (see AppBar).
        Closed += (_, _) => { iconWatch.Stop(); fadeDelay.Stop(); subscription?.Dispose(); settleWatch?.Dispose(); appBar?.Remove(); seamBar?.Remove(); };
        // ...and the tasks panel hears that the strip went and that no more notices will come (see Strip).
        Closed += (_, _) => CompleteStrip();
    }

    // --- fading while the pointer is elsewhere ---------------------------------------
    //
    // Petre: "when i leave the floating window i want it to fade away, still be visible, but much
    // dimmer, so i can see what's behind it better."
    //
    // On the WINDOW's opacity rather than on the content's, so the translucent background dims
    // with everything else -- dimming only the icons would leave the dark panel behind them at
    // full strength, which is most of what is actually in the way.
    //
    // Unlike the row-order freeze, this needs none of that feature's hit-test discipline: rebuilds
    // destroy rows, but the window itself outlives every one of them, so its own MouseEnter and
    // MouseLeave cannot be raised by anything but a pointer genuinely arriving or leaving.
    // READ FROM STATE on every use rather than captured once, which is what makes the Settings tab's
    // slider take effect while you are dragging it (#151). It used to be a readonly field set in the
    // constructor, so even a hand-edited state.json needed a restart to be seen.
    //
    // Costs a dictionary-free property read on a path that runs a few times a second at most. The
    // alternative -- caching it and invalidating on StateChanged -- is a second copy of a value that
    // has one home, for no measurable gain.
    double IdleOpacity => RestingOpacity(manager.State.DockBar, manager.State.BarIdleOpacity);

    // DOCKED, the bar never dims. Petre: "dimming should turn off in docked mode". Dimming exists so you can
    // see what a floating bar covers, and a docked bar covers nothing: the shell has reserved its strip, so
    // windows are laid out beside it, never under it. Fading it would only make a taskbar harder to read.
    //
    // Done by making the resting strength 1.0 rather than by a check in the fade logic: UpdateFade already
    // treats "at or below the resting strength" as nothing to do, and ApplyAppearance, which runs on every
    // state pulse, moves a settled bar to the new resting strength. So docking brightens the bar and
    // undocking lets it dim again, with no second path. Keyed on the SETTING rather than on the appbar being
    // registered, so it follows the checkbox even in the moment before the dock itself lands.
    internal static double RestingOpacity(bool docked, double? configured) =>
        docked ? 1.0 : BarFading.Clamp(configured);

    // Instant on the way in, gentle on the way out. Reaching for the bar should feel like it was
    // already there; leaving should not flicker as the pointer clips a corner on its way past.
    // Petre: "delay 10 seconds, then dim gradually" (#46).
    //
    // The first version dimmed the instant the pointer left, over 180ms, and that turned out to be
    // the wrong shape: the bar is glanceable chrome, and the moment just after you stop pointing
    // at it is precisely when you are still reading it. So it now holds full strength for a while
    // and then goes down slowly enough that the change is never what catches your eye.
    //
    // Brightening stays instant, which is the asymmetry that was right the first time: reaching
    // for the bar should feel like it was already there.
    const int BrightenMs = 60;

    // Ten seconds of grace, then four of fading. "Gradually" was left open in the issue, so these
    // were a starting point chosen to be lived with rather than a measurement -- and consts, "until
    // Petre has an opinion about the numbers". He has one now, which is that they are his to set, so
    // both live in state.json and are read on every use (#151). BarFading holds the defaults and the
    // rails; the values above them here are gone rather than duplicated.

    // Three cases where the bar is in use without being touched, and dimming any of them would
    // hide the very thing being looked at:
    //
    //   * A switch gesture is in flight. Win+Ctrl+Tab is a KEYBOARD gesture -- the pointer is
    //     nowhere near the bar by definition -- and the amber candidate ring it paints is the
    //     entire feedback for it.
    //   * A window is being dragged between rows. The OLE loop owns the mouse, the pointer is
    //     over another row, and the bar is the drop target being aimed at.
    //   * A context menu is open. The menu is its own window, so the pointer standing in it
    //     counts as having left the bar -- which would fade the row the menu belongs to.
    // ...and while a note is being typed into the task list's box (FloatingBar.TaskList.cs): a bar fading away under
    // the text being typed would be in the way of exactly what it was asked to do.
    internal bool HoldsFullStrength => candidate is not null || draggingWindow || openMenu?.IsOpen == true || TaskListAdding || TaskEditing;

    bool draggingWindow;
    ContextMenu? openMenu;

    // A context menu is its own window, so a pointer standing in it has -- as far as WPF is
    // concerned -- left the bar, which would fade the very row the menu was opened on.
    //
    // The menu itself is remembered rather than a flag being set, because the flag could get
    // stuck: menus belong to elements that every rebuild throws away, and a menu destroyed with
    // its owner is not guaranteed to raise Closed. Asking the remembered menu whether it IsOpen
    // cannot get stuck the same way -- a menu that went away answers no.
    //
    // Shared by both menus on this surface (the icons' and the workspace rows'), which is the
    // whole reason it is a method rather than two lines inside IconMenu: a second menu that forgot
    // to call it would fade the bar out from under itself the moment it opened.
    void HoldFadeWhileOpen(ContextMenu menu)
    {
        menu.Opened += (_, _) => { openMenu = menu; UpdateFade(); };
        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(openMenu, menu)) openMenu = null;
            UpdateFade();
            // Serve whatever the menu held off (#77). Rebuild defers while a menu is open, because
            // rebuilding destroys the row the menu is positioned against and WPF then closes it --
            // so this is the moment the postponed news is finally allowed through.
            FlushDeferredRebuild();
            // A menu holds the expanded rows the way the bar itself does, so if the pointer has left the
            // bar by the time it closes, this is when they are let go (see ReleaseHeldRows).
            ReleaseHeldRows();
        };
    }

    // Waiting out the ten seconds. A timer rather than DoubleAnimation.BeginTime, which was the
    // obvious way and does not survive contact with this surface: a delayed animation has not
    // moved the property yet, so "am I already on my way down?" cannot be answered by reading
    // Opacity -- and UpdateFade is called from the 1s heartbeat, from every rebuild, and from
    // every hold changing. Each of those would have restarted a BeginTime animation, and the bar
    // would simply never dim. The timer makes "a fade is pending" a thing that can be ASKED.
    readonly System.Windows.Threading.DispatcherTimer fadeDelay = new();

    // ...and its other half: an animation in flight has to be distinguishable from a settled one,
    // because a fade that is halfway down is neither bright nor idle, and treating it as "not yet
    // dimmed" would restart the ten seconds on the next heartbeat -- leaving the bar stuck at
    // whatever grey it had reached, forever.
    bool fading;

    // What makes the Settings tab's sliders worth having (#151). The issue named this as the actual
    // work: "the bar reads its settings at construction, so a naive Settings tab would need 'restart
    // to apply', which is unacceptable for an opacity slider."
    //
    // UpdateFade cannot do this job, and the reason is its own correctness. It returns early when the
    // bar is "already dim" -- Opacity <= IdleOpacity -- which is exactly the state a slider leaves it
    // in when the new value is BRIGHTER than the old one. So dragging towards opaque would do nothing
    // until the pointer next crossed the bar.
    //
    // Only when the bar is settled and idle. Mid-fade, mid-hover or while something holds it bright,
    // the value is already on its way somewhere and the next transition picks the new number up on its
    // own. Brightening speed for the move, because this is a preview and it has to answer at once.
    void ApplyAppearance()
    {
        // Docked means full strength, whatever the fade was doing. The usual guard below would leave a fade
        // already under way to land at its OLD target, and docking from Settings happens with the pointer off
        // the bar, which is exactly when a fade is likely to be running (see RestingOpacity).
        if (manager.State.DockBar && (fading || fadeDelay.IsEnabled || Opacity < 1.0 - 0.001))
        {
            fadeDelay.Stop();
            fading = false;
            Animate(1.0, BrightenMs);
            return;
        }

        if (fading || IsMouseOver || HoldsFullStrength || fadeDelay.IsEnabled) return;
        if (Math.Abs(Opacity - IdleOpacity) < 0.001) return;
        Animate(IdleOpacity, BrightenMs);
    }

    void UpdateFade()
    {
        if (IsMouseOver || HoldsFullStrength)
        {
            // Cancels both a pending fade and one already under way. Re-entering mid-fade is the
            // common case -- the fade is four seconds long now -- and it has to feel like the bar
            // was never going anywhere.
            fadeDelay.Stop();
            if (!fading && Opacity >= 1.0 - 0.001) return;
            fading = false;
            Animate(1.0, BrightenMs);
            return;
        }

        // Already dim, already fading, or already counting down: all three mean "there is nothing
        // new to start", and saying so here is what makes UpdateFade safe to call from anywhere.
        if (fading || fadeDelay.IsEnabled || Opacity <= IdleOpacity + 0.001) return;
        // Set here rather than once in the constructor, so a grace changed on the Settings tab applies
        // to the next countdown instead of the next session (#151).
        fadeDelay.Interval = TimeSpan.FromSeconds(BarFading.ClampGraceSeconds(manager.State.BarFadeGraceSeconds));
        fadeDelay.Start();
    }

    // BeginAnimation rather than assigning Opacity: an animation that is still running owns the
    // property, and a plain assignment underneath it would be overwritten mid-flight.
    void Animate(double target, int milliseconds, Action? onCompleted = null)
    {
        var animation = new System.Windows.Media.Animation.DoubleAnimation(target, TimeSpan.FromMilliseconds(milliseconds));
        if (onCompleted is not null) animation.Completed += (_, _) => onCompleted();
        BeginAnimation(OpacityProperty, animation);
    }

    // 1s, matching IconCache's own probe interval: ticking faster would just be throttled
    // there and rebuild the bar for nothing.
    readonly System.Windows.Threading.DispatcherTimer iconWatch =
        new() { Interval = TimeSpan.FromSeconds(1) };

    // Called both at startup (App.OnStartup, when persisted state says Visible: true)
    // and from the tray toggle. Rebuilds unconditionally first: StateChanged may have
    // fired while hidden (the subscription above skips rebuilds whenever !IsVisible),
    // so without this the bar could flash stale content the instant it reappears.
    // Persists right after positioning so Visible=true and the (possibly clamped)
    // position always land together.
    public void ShowBar()
    {
        Minimized = false; // before Save() below, which persists this as Visible
        ClickTrace.Write("bar restore");

        // The first show of a docked bar re-checks its screen once the desk has settled, and holds its saves until
        // then (CheckDockAfterStart below has why). Decided before anything is placed or saved, and what this show is
        // about to read is noted now, before PositionFromState acts on it.
        var firstShow = !checkedAfterStart;
        checkedAfterStart = true;
        holdingStartSaves = firstShow && dockedEdge is null && manager.State.DockBar;
        var read = ClickTrace.On ? DescribeStartRead() : "";

        // Whether the re-check got armed. The finally below lets go of the hold whenever it did not, a throw on the way
        // included, so the saves can never stay held for the rest of the run with nothing coming to release them.
        var armed = false;
        try
        {
            Rebuild();
            Show();

            // Docked when it was minimized: dock again, keeping the floating position it already holds.
            // Running the floating placement first would place a full-height window and then remember THAT
            // as where the bar floats.
            if (dockedEdge is { } current)
                DockTo(current).TapError(error => ClickTrace.Write($"dock on restore failed: {error}"));
            else
            {
                PositionFromState();
                // Docking switched on in settings: dock, from the floating position just restored, which is
                // what DockTo keeps for undocking. A dock that fails leaves the bar floating, which is a
                // working bar, so the failure is traced rather than shown.
                if (manager.State.DockBar)
                    DockToEdge().TapError(error => ClickTrace.Write($"dock on show failed: {error}"));
            }

            // On screen and floating (DockBar off, the default, or a dock that failed): the tasks panel hears it and docks
            // by the floating rule. A dock above has announced itself instead, and this then says nothing (AnnounceFloating).
            AnnounceFloating();

            // Docked by this first show: the re-check is armed and the saves stay held until it runs. Anything else (a
            // floating bar, a dock that failed, a restore) lets go of the hold, so this Save persists as it always did.
            if (holdingStartSaves && Docked)
            {
                CheckDockAfterStart();
                armed = true;
            }
        }
        finally
        {
            if (!armed) holdingStartSaves = false;
        }
        Save();

        // What this show read, and where the window ended up (task 7ee9ed58): one line per show, so a start that docks
        // on the wrong screen names the cause in the trace instead of leaving it to a guess.
        if (ClickTrace.On) TraceShownPlacement(read);
    }

    // Petre (2026-11-26, task 7ee9ed58): "deskbar restarted and went to another screen, docked". Measured in the
    // trace: an update restart at 13:18:51 docked the bar on the primary screen's right edge (3477..3840) while every
    // start before it that morning docked it on the left screen's inner edge (-363..0), its remembered spot, with
    // both screens attached each time. The same had happened three times before (15:16, 19:35, 19:47), always on
    // the first dock after a start and never in the same run's later re-docks.
    //
    // What put it there is not settled. Undocking at 13:19:21 sent the bar to a floating spot at the primary's left
    // edge, so the start's placement itself had already been computed on the primary; and the trace shows the left
    // screen missing from Windows' monitor list at times while both screens were attached (hundreds of "save
    // skipped, the desk is changing: settled 0,0,3840,2160" lines, a settle that read the desk as the primary alone).
    // A start that reads the monitors in such a moment places the bar on the primary, and the dock takes the screen
    // the window is on.
    //
    // While the app runs, that case is handled: a display change arms layoutSettling, and the settle
    // (ReadjustToDisplayLayout) sends a docked bar that is off its remembered screen back to it. A start has no
    // display change, so nothing looked again and the wrong dock stayed until Petre moved it by hand. So the first
    // show arms the same settle: 1.2 s later, with the desk read afresh, a bar docked off its remembered screen goes
    // back to it, and a bar already on it is docked again where it is, which the shell's own notices do many times
    // a minute anyway. Only a docked bar: a floating one is where it was put, and re-placing it a moment after the
    // start would fight a drag begun in that moment.
    //
    // The saves are held until the settle has run (holdingStartSaves, read by Save). Without that the wrong start
    // undoes its own repair: the dock and ShowBar both save, on the desk now attached, so the primary spot would be
    // written as this desk's remembered dock, and the settle would then find the bar exactly where "remembered" says
    // and leave it (found by review before this shipped). Held, the remembered spot is still the one from before the
    // start when the settle compares against it. Nothing is lost by holding: the settle's own dock saves.
    void CheckDockAfterStart()
    {
        layoutSettling.Stop();
        layoutSettling.Start();
    }

    // Set by the first ShowBar, so only the first show arms CheckDockAfterStart. That is the start, or, for a bar
    // that started minimized, its first restore from the taskbar button, where the check costs one rebuild and a
    // re-dock in place and does no harm.
    bool checkedAfterStart;

    // True from the first show of a docked bar until the re-check above has run: Save writes nothing meanwhile.
    // Cleared by SettleLayout just before the readjustment, so the readjustment's own saves land.
    bool holdingStartSaves;

    // What a show is about to read, taken before it places anything: the desk attached, the desk the bar last settled
    // on (the constructor's read, until a settle replaces it), and the stored placement with where it came from ("this
    // desk" is a placement saved for these monitors, exactly or a desk that only shifted; "any desk" is the fallback
    // to the last position on any layout). Only built while tracing.
    string DescribeStartRead()
    {
        var layout = LayoutKey();
        var own = manager.BarPlacementFor(layout).GetValueOrDefault();
        var placed = own ?? manager.State.FloatingBar;
        var spot = placed is null
            ? "none"
            : $"{placed.Left:0.#},{placed.Top:0.#} right {placed.Right?.ToString("0.#") ?? "-"} edge {placed.DockedEdge ?? "-"}";
        return $"desk {layout}, settled {settledLayout}, placement from {(own is null ? "any desk" : "this desk")} {spot}";
    }

    // One line per show: what it read (DescribeStartRead), whether it docked, the screen the window ended up on, and
    // whether its saves are held for the re-check.
    void TraceShownPlacement(string read)
    {
        var screen = ScreenOf(new WindowInteropHelper(this).Handle).Map(r => Describe(r)).GetValueOrDefault("none");
        ClickTrace.Write($"bar shown: {read}, docked {dockedEdge ?? "no"}, window on screen {screen}"
                         + (holdingStartSaves ? ", saves held for the start check" : ""));
    }

    // Petre: "i can see the taskspaces app in alt+tab, can you hide it from there?"
    //
    // XAML's ShowInTaskbar="False" was already set and is NOT enough, which is worth spelling
    // out because it looks like it should be. Measured on the running app: the bar's hwnd came
    // back with ex-style 0x80008 (TOPMOST | LAYERED) and an owner -- the invisible "Hidden
    // Window" WPF manufactures when ShowInTaskbar is false and there is no real Owner. That
    // keeps it off the TASKBAR, and people assume owned windows are off Alt+Tab too, but the
    // shell's rule is one step longer: it walks each visible window to its root owner, takes
    // that owner's last active popup, and lists THAT if it is visible and not a tool window.
    // Our owner is invisible and the bar is its last active popup, so the bar was listed on its
    // own account. WS_EX_TOOLWINDOW is the flag that actually ends the argument -- it is the one
    // condition in that rule we can set on ourselves.
    //
    // Harmless here for the two things it normally changes: a tool window gets a thin caption
    // (we are WindowStyle="None", so there is none) and skips the taskbar (already skipped).
    //
    // OnSourceInitialized rather than the constructor because the hwnd does not exist until the
    // HwndSource is created, and rather than App.OnStartup's EnsureHandle site because what a
    // window is belongs to the window. It still lands before the first Show(): App calls
    // EnsureHandle() on the bar to hand its handle to WindowMonitor.Ignore, and that call is
    // what runs this.
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE,
            ex | (nint)NativeMethods.WS_EX_TOOLWINDOW);
    }

    // Petre: "i want it to be on top of the taskbar, if i activate the taskbar, it hides the
    // floating window. i'm using startallback start menu".
    //
    // Topmost is a BAND, not a rank. Every topmost window lives in the same one and the most
    // recently activated sits at its top -- and the taskbar is topmost, as is StartAllBack's
    // menu (and the plain Windows 11 taskbar: same Shell_TrayWnd, same band, so this behaves
    // identically either way). Activating one therefore climbs over the bar, and WPF's
    // Topmost="True" cannot prevent it; there is no "more topmost" to ask for.
    //
    // The START MENU turns out to be in that same band too, which I had claimed it was not.
    // I told Petre twice that covering it was impossible without uiAccess (a higher z-band,
    // needing a signed exe in a protected directory) and wrote that into a PR as a known
    // limitation. Then the 1s timer below shipped and he reported "start menu is now covered".
    // The band theory was wrong: nothing was stopping us, we simply never re-asserted after the
    // menu opened. Recorded here because the false version was more plausible than the truth,
    // and the next person to hit a z-order problem should not go looking for uiAccess.
    //
    // So the bar reclaims the top of the band, on two triggers.
    //
    // WindowMonitor.ForegroundChanged is the fast one: we already hook
    // EVENT_SYSTEM_FOREGROUND, and the instant something else is activated is the most precise
    // moment to re-assert. But it is not sufficient, and Petre found exactly how: "taskbar
    // makes its way over the floating window if i click the taskbar twice". The SECOND click
    // does not change the foreground window -- the taskbar already had it -- so no event fires
    // at all, while the shell still re-raises the taskbar inside the band.
    //
    // Hence a 1s timer as well (his suggestion). The event-driven alternative would be
    // EVENT_OBJECT_REORDER, and it is worse: it fires constantly on a busy desktop, and our own
    // SetWindowPos changes z-order, so we would be feeding our own hook. One SetWindowPos per
    // second is both cheaper and impossible to make loop.
    public void ReclaimTopmost() => ReclaimTopmost(ForegroundWindow());

    // `front` is what is in front now: the real foreground, or the window a foreground event named.
    void ReclaimTopmost(nint front)
    {
        // Not while the user is dragging the bar: DragMove's native loop owns the window's
        // position, and a SetWindowPos arriving mid-drag fights it.
        if (!IsVisible || moving) return;
        // Nor while one of Deskbar's own menus is open: an open menu has no owner window, so climbing back on top would
        // cover it wherever the bar overlaps it (OwnMenus has the measurement).
        if (OwnMenus.AnyOpen) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return;
        // A full-screen window on the bar's own screen takes the bar out of the way. True when the bar has
        // stepped aside, so it does not climb back on top.
        if (StepAsideIfCovered(hwnd)) return;
        // Nor while a full-screen app is up and the bar is docked: the shell has told it to step out of
        // the way (see OnFullScreenApp), and climbing back on top every second would undo that.
        if (fullScreenAppOpen) return;
        // The tray's hidden-icons flyout, open over the bar: the bar goes just behind it (StepBelowOverflow).
        // 0 is Windows saying there is no foreground window for a moment, not an answer to act on.
        if (front != 0) overflowInFront = IsTrayOverflow(front) ? front : 0;
        if (StepBelowOverflow(hwnd)) return;
        // SWP_NOACTIVATE is the load-bearing flag: without it this would yank focus off
        // whatever was just clicked -- including the taskbar the user was reaching for.
        NativeMethods.SetWindowPos(hwnd, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        // Then any of Deskbar's own tooltips back over the bar: a tooltip's popup has no owner window, so the climb just
        // covered it wherever the bar overlaps it (task d4695a97, OwnToolTips).
        OwnToolTips.Lift();
    }

    // --- stepping aside for a full-screen window ------------------------------------------------------
    //
    // The bar re-asserts HWND_TOPMOST on every foreground change and every second, so it sits OVER a
    // full-screen movie: the player raises itself over the bar on every pause, and the bar puts itself
    // back on top a moment later. Measured on Windows 11 build 26300, two screens (3840x2160 at 0,0 and
    // 1920x1080 at 3840,0), with a video player full screen on the 4K one: the bar flickered, the
    // player's full-screen window having the rectangle EXACTLY the monitor's (0,0,3840,2160) and
    // IsZoomed being FALSE.
    //
    // So the bar steps BELOW the window that covers its screen instead of fighting it for the top of the
    // band. It steps aside: it is not hidden, not minimised and not moved. The bar is still there, one step
    // down, and it comes back the moment the covering window leaves.
    //
    // On by default. #295 first shipped it as an opt-in box in Settings, off by default, and Petre, looking at
    // the floating bar over a full-screen video in Edge: "can we always hide it?", then "it's hidden in docked
    // mode". Docked, the shell's own full-screen notice moves the bar out of the band (OnFullScreenApp);
    // this gives the floating bar the same behaviour, and since task b488e2e9 the docked bar asks this too
    // (see StepAsideIfCovered).
    // Then "i may want to have that as an option", "in the rightclick": the bar's right-click menu flips it
    // (AppState.FloatingBarOverFullScreen, in AddBarItems), with `full-screen step|top` as its remote twin.
    //
    // No exception for a bar the user has just pressed or dragged: a bar dropped on the covered screen steps
    // below the full-screen window within a second, as if it had been there all along. An exception "until the
    // user clicks back into the full-screen window" was tried and failed on the owner's machine: a middle drag
    // does not activate the bar, so the player never LEFT the foreground, there was no "back" to wait for, and
    // the bar went on fighting the player on every pause. The owner: it should "adopt the settings" of the
    // screen "as soon as it got dragged in it".
    //
    // With the bar kept on top, a player that raises itself on a pause can still cover it until the next
    // re-assert. Do not "fix" that by making the bar an OWNED window of the player (SetWindowLongPtr
    // GWLP_HWNDPARENT), even though that is the one way that does not blink. It was built (#295) and it works, because an
    // owned window always sits above its owner, but measured on build 26300 a cross-process owner ATTACHES
    // the two threads' input queues, exactly as AttachThreadInput does: the owned thread's GetGUIThreadInfo
    // reported the owner's active and focus windows while owned, and its own again once released. So the
    // player and Deskbar's UI thread, which runs the bar, Settings and the control pipe, would share one input
    // state: a hung player can stall input to all of Deskbar, and a busy Deskbar the player's keys. Re-asserting
    // topmost every 100 ms and stripping the player's WS_EX_TOPMOST every 15 ms were measured too, and both
    // still blinked.

    // Whether the bar is currently sitting below a covering window.
    bool steppedAside;

    // Whether the bar should step aside right now, and the putting of it below the covering window when it
    // should. True when the bar has stepped aside, so ReclaimTopmost does not climb back on top.
    bool StepAsideIfCovered(nint hwnd)
    {
        // Not when the user keeps the floating bar on top. Docked, always: the bar is an app bar then, like a
        // screen strip, and the shell's full-screen notice alone was not enough for either. A screen strip sat
        // over a full-screen Remote Desktop window (task b488e2e9, ScreenStrip.StepBelowCover has the story):
        // the notice was never traced while it was up, and even when it comes, leaving the topmost band puts
        // the bar ABOVE an ordinary full-screen window (Remote Desktop, a browser in F11), not behind it. The
        // docked bar answered the notice the same way, so it is asked here too, and the notice still keeps
        // it out of the band (ReclaimTopmost) while nothing on its own screen covers it.
        var covered = (Docked || !manager.State.FloatingBarOverFullScreen)
            ? TopLevelWindows.CoveringWindow(hwnd) ?? nint.Zero
            : nint.Zero;

        if (covered == nint.Zero)
        {
            // The screen is not covered: the full-screen window left full screen, closed, was minimised,
            // or another window came up on that screen.
            BackOnTop();
            return false;
        }

        // Out of the topmost band, and just BELOW the covering window.
        //
        // A topmost covering window (a video player in full screen) needs only the first call: leaving the
        // band puts the bar below every topmost window, the player among them. An ordinary one (a browser
        // in full screen) needs the second as well, because leaving the band puts the bar at the TOP of
        // the ordinary band -- above the browser -- and only putting it directly behind the browser puts
        // it where it belongs.
        NativeMethods.SetWindowPos(hwnd, HWND_NOTOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        if (!TopLevelWindows.IsTopmost(covered))
            NativeMethods.SetWindowPos(hwnd, covered, 0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

        if (!steppedAside)
        {
            steppedAside = true;
            ClickTrace.Write($"step aside for {covered:X} class={TopLevelWindows.ClassOf(covered)}");
        }
        return true;
    }

    // The bar is on top again, and the trace says so once: only on the change, never on every tick.
    void BackOnTop()
    {
        if (!steppedAside) return;
        steppedAside = false;
        ClickTrace.Write("step aside: back on top");
    }

    // --- docked to a screen edge ------------------------------------------------------------------
    //
    // Petre: "can i dock the app floating window like taskbar, to the side of the screen, and have
    // windows respect it?", then "instead of the taskbar, always visible". Docked, the bar is an app bar
    // (see AppBar for what was measured before any of this was written): a full-height strip on the left
    // or right edge of its screen that Windows takes out of the work area, so maximized windows, Snap and
    // new windows stay clear of it.
    //
    // What changes while docked, and why each:
    //   * The window is the full height of the screen and as wide as the bar, with the bar's background
    //     all the way down, so it reads as one strip. Rows stay at the top.
    //   * It cannot be MOVED (left drag, middle drag): its place is the edge, and moving a reserved strip
    //     would leave the reservation behind. Undock to move it.
    //   * Its WIDTH can still be dragged, and the reservation follows when the drag ends.
    //   * Minimizing it to its taskbar button gives the strip back; restoring docks it again.
    //   * A full-screen app (a video, a game) makes it step out of the topmost band until it closes.
    //   * A display change docks it again on whatever screen it is on, with the shell's fresh answer.
    //
    // The floating position is kept while docked (see Save), so undocking puts the bar back where it
    // floated before.

    // "left" or "right" while docked, null while floating. A string because that is what is persisted
    // (FloatingBarState.DockedEdge) and nothing else needs it to be more. Or "seam": across the line between
    // two screens (see DockAcrossSeam).
    string? dockedEdge;

    // The second reservation of a seam dock, on the other screen. A window can register one app bar, so this
    // half belongs to a hidden helper window of its own (seamHolder): never shown, so no window list sees it.
    AppBar? seamBar;
    HwndSource? seamHolder;

    public bool Docked => dockedEdge is not null;

    // Docked across the seam between two screens (see DockAcrossSeam). In this mode every row MIRRORS its left
    // edge onto the right half, so each screen sees a whole bar of its own. Petre, on first seeing it:
    // "captions on both sides for workspaces in split screen mode", "these accents also on both monitors". The
    // caption, the rail, a group's line and a group's name are drawn again where the right half begins. And
    // "no minimize button in split screen": a bar split across two screens has nowhere sensible to shrink to.
    bool AcrossSeam => dockedEdge == "seam";

    // `twin` placed where the right half of `host`'s width begins, over `rows` grid rows of it, without
    // touching hit testing anywhere the twin itself does not reach. The halves are equal, as the lanes are.
    static UIElement AtRightHalf(UIElement twin, int rows = 1)
    {
        var holder = new Grid();
        holder.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        holder.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(twin, 1);
        holder.Children.Add(twin);
        if (rows > 1) Grid.SetRowSpan(holder, rows);
        return holder;
    }

    AppBar? appBar;

    // --- announcing the strip, for the tasks panel ------------------------------------------------
    //
    // The shell places a NEWER app bar registration inside an older one on the same edge, so the tasks panel stays
    // inside the bar only while it registers after the bar, every time the bar's app bar registers (spec
    // 2026-11-23-tasks-panel-design.md, "Keeping the bar outside"). This is how the panel hears of it: one notice per
    // change of the bar's strip, emitted on the UI thread, synchronously, after the window has been moved into the
    // rectangle the shell granted. Rx rather than an event, as the bar's other outward notices (LayoutSettled).
    //
    // A dock's notice goes out only once DockTo has cleared `docking` (see FlushStripNotice), so a subscriber may call
    // back into the bar synchronously, a DockTo included, without the re-entry guard swallowing it, and an exception
    // a subscriber throws does not leave `docking` set.
    //
    // It emits:
    //   * after a dock (DockTo, DockAcrossSeam) whose app bar registered afresh (AppBar.RegisteredOnLastDock; for a
    //     seam dock, either of its two). That covers the dock guard (KeepDockedStrip removes, then docks), Explorer
    //     restarting (AppBar.Hook clears Registered, the re-dock registers), and docking after undock or minimize;
    //   * after a dock whose edge or screen differs from the last one announced, even without a fresh registration:
    //     a display change can move the docked bar to another screen while its registration stands;
    //   * with Edge null and Gone false when the bar is on screen and floats (AnnounceFloating): undocking
    //     (UndockFromEdge), the display-layout readjustment letting go before it docks again (LetGoOfStrip), and every
    //     show that leaves it floating (ShowBar: the first show with DockBar off, a restore while floating). The panel
    //     docks by the floating rule;
    //   * with Edge null and Gone true when the bar goes away (AnnounceGone): MinimizeToTaskbar and the bar closing,
    //     whatever the last notice's edge. The panel hides. See BarStrip.
    //   Neither repeats itself: a floating notice is not sent after a floating one, nor a gone one after a gone one.
    //
    // It NEVER emits for a re-dock on the same edge and screen that did not register: the shell's position-changed
    // re-ask (OnShellMovedStrips) and the end of a width drag. That is the loop breaker. The panel's own Remove and
    // Dock send ABN_POSCHANGED to every app bar, the bar answers by docking again, and if that re-dock were announced
    // the panel would re-register again, which sends another notice, for ever. A width drag changes only where the
    // bar's inner edge is, and the shell tells the panel that itself, through the same position notice.
    //
    // REPLAYS the last notice to a new subscriber. The App and the tasks panel subscribe after the bar may already have
    // docked or been shown floating at startup (ShowBar, DockToEdge), and the panel waits for a notice before it docks;
    // with a plain Subject that first notice was gone and the panel would wait until the next registration, an Explorer
    // restart or a dock guard repair (or for ever, for a bar that floats). Replaying it is safe for the order: the
    // bar's registration it describes is already older than anything the panel registers next. A late subscriber after
    // close gets the closing gone notice and the completion.
    //
    // Completed when the bar closes (see the Closed handler, which lets go first). Handed out through AsObservable,
    // so no caller can cast it back to the subject and push into it.
    readonly ReplaySubject<BarStrip> strip = new(1);

    internal IObservable<BarStrip> Strip => strip.AsObservable();

    // The last notice sent, for the "differs from the last one" rule and for letting go once. Null until the first dock.
    BarStrip? lastStrip;

    // The notice a dock decided on, held until DockTo's `finally` has cleared `docking` (see FlushStripNotice).
    (BarStrip Notice, string Why)? pendingStrip;

    // WHETHER to send is decided in ONE place, BarStripNotices.Next in Core, with a test per case (BarStripNoticesTests):
    // the three methods below only gather what the window knows (where it docked, whether it registered, where it is)
    // and send what the rule answers. Keep it that way: a new reason to announce goes into the rule and its tests, never
    // into a condition here.

    // After a dock: queued when the app bar registered afresh, or when the edge or the screens differ from the last
    // notice (the loop breaker, see above, is the rule's). `grantedMiddle` stands in for the window's own middle only if
    // GetWindowRect cannot read it.
    void QueueDockNotice(string edge, WindowRect screen, Maybe<WindowRect> seamRight, bool registeredAfresh, nint hwnd, int grantedMiddle) =>
        BarStripNotices.Next(lastStrip,
                new BarStripEvent.Docked(edge, screen, seamRight, MiddleXOf(hwnd).GetValueOrDefault(grantedMiddle), registeredAfresh))
            .Tap(next => pendingStrip = (next, registeredAfresh ? "registered" : "moved"));

    // Sends the queued dock notice, once DockTo is out of its `docking` section. Skipped while `docking` is still set,
    // which only a DockTo nested inside another one could see; the outer DockTo flushes on its own way out.
    void FlushStripNotice()
    {
        if (docking || pendingStrip is not { } pending) return;
        pendingStrip = null;
        Announce(pending.Notice, pending.Why);
    }

    // THE BAR IS ON SCREEN AND FLOATS (BarStrip: Edge null, Gone false): the tasks panel docks by the floating rule, on
    // the edge of this screen nearer the bar's middle. Sent whenever the bar is visible, not minimized and not docked,
    // and the last notice was not already this one: on undocking (UndockFromEdge), on the display readjustment letting
    // go before it docks again (LetGoOfStrip), and on every show that leaves the bar floating (ShowBar: the first show
    // at start with DockBar off, which is the default, and a restore from minimize while floating). Without the last
    // two a bar that never docked never said anything, and a requested panel could never open.
    //
    // The screen is the one the bar is on now, read from the window; the last notice's when the window cannot be read,
    // and nothing at all when there is neither. The middle likewise, then the screen's own middle.
    //
    // A floating bar dragged elsewhere later sends nothing, so the panel stays on the edge it took when the bar started
    // floating: accepted (Petre always docks the bar; the coordinator's ruling in task 5's report).
    void AnnounceFloating()
    {
        if (!IsVisible || Minimized || Docked) return;
        var hwnd = new WindowInteropHelper(this).Handle;
        BarStripNotices.Next(lastStrip, new BarStripEvent.Floating(ScreenOf(hwnd), MiddleXOf(hwnd)))
            .Tap(next => Announce(next, "floats"));
    }

    // THE BAR WENT AWAY (BarStrip: Edge null, Gone true): minimized (MinimizeToTaskbar) or closing (CompleteStrip). The
    // panel gives its strip back and hides until the bar is on screen again. Sent whenever the last notice was not
    // already a gone one, WHATEVER its edge: a floating bar going away must take a panel docked by the floating rule
    // with it, as much as a docked bar. Nothing when nothing was ever announced: the panel has no place yet then.
    // Built from the last notice, never from the window, whose handle may be going.
    void AnnounceGone(string why) =>
        BarStripNotices.Next(lastStrip, BarStripEvent.Gone.Instance).Tap(next => Announce(next, why));

    // Never called with `docking` set (dock notices go through FlushStripNotice, let-go notices are sent outside DockTo).
    // The shell's position notices a subscriber's own Remove and Dock cause are queued (OnShellMovedStrips) and come
    // back as plain re-docks, which are not announced.
    void Announce(BarStrip next, string why)
    {
        lastStrip = next;
        if (ClickTrace.On)
            ClickTrace.Write($"strip: {why}, edge {next.Edge ?? "none"}, screen {Describe(next.Screen)}"
                             + $"{next.SeamRight.Map(r => $", seam right {Describe(r)}").GetValueOrDefault("")}, middle x {next.MiddleX}");
        strip.OnNext(next);
    }

    // The bar closing: the strip goes with it (the Closed handler removes both app bars), so a docked bar says so before
    // the stream ends. Built from the last notice, never from the window, whose handle is being destroyed.
    void CompleteStrip()
    {
        AnnounceGone("gone (closing)");
        strip.OnCompleted();
    }

    static Maybe<int> MiddleXOf(nint hwnd) =>
        hwnd != 0 && NativeMethods.GetWindowRect(hwnd, out var rect) ? (rect.Left + rect.Right) / 2 : Maybe<int>.None;

    static Maybe<WindowRect> ScreenOf(nint hwnd)
    {
        if (hwnd == 0) return Maybe<WindowRect>.None;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        return NativeMethods.GetMonitorInfo(NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST), ref info)
            ? AsWindowRect(info.rcMonitor)
            : Maybe<WindowRect>.None;
    }

    static WindowRect AsWindowRect(NativeMethods.RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);
    static WindowRect AsWindowRect(AppBar.Rect r) => new(r.L, r.T, r.R, r.B);
    static string Describe(WindowRect r) => $"{r.Left},{r.Top} to {r.Right},{r.Bottom}";

    // Where the bar floated before it was docked, so Save can keep persisting THAT while docked and
    // undocking can return to it. Null while floating.
    FloatingBarState? floatingBeforeDock;

    // Set by the shell's full-screen notification while docked; stops ReclaimTopmost.
    bool fullScreenAppOpen;

    // Re-entrancy guard: docking moves the window, and the shell answers moves with notifications that
    // ask us to dock again.
    bool docking;

    // Docking is a SETTING (AppState.DockBar, off by default; Petre: "make this a config setting and
    // disable by default"), set in Settings or with `deskbar.cmd bar dock|undock`. The bar follows it
    // whenever the state pulses, and only while it is on screen: a minimized bar has given its strip back
    // and docks again when it is restored (see ShowBar).
    void FollowDockSetting()
    {
        if (!IsVisible || Minimized) return;
        if (manager.State.DockBar && !Docked)
            DockToEdge().TapError(error => ClickTrace.Write($"dock failed: {error}"));
        else if (!manager.State.DockBar && Docked)
            UndockFromEdge();
        // Docked, but across the seam when the setting says one edge, or the other way round.
        else if (Docked && (dockedEdge == "seam") != WantsSeam())
            (WantsSeam() ? DockTo("seam") : DockOffSeam()).TapError(error => ClickTrace.Write($"dock failed: {error}"));
    }

    // The seam is wanted, and there is one: a single screen, or none beside the bar's, docks on an edge instead.
    bool WantsSeam() =>
        manager.State.DockAcrossScreens && new WindowInteropHelper(this).Handle is var hwnd && hwnd != 0 && SeamOf(hwnd) is not null;

    // Off the seam: step onto the right-hand screen first, at the seam, then dock to that screen's left edge.
    // Straddling it exactly, which screen Windows calls the bar's own is a coin toss, and the other answer would
    // send it to the far side of the left screen.
    Result DockOffSeam()
    {
        if (SeamOf(new WindowInteropHelper(this).Handle) is { } seam) Left = seam.Right.L / seam.RightScale;
        var docked = DockTo("left");
        // ...and drawn again without the mirrored half once it ends.
        Rebuild();
        return docked;
    }

    // Docks to the edge it was docked on last time, if that is remembered, otherwise to whichever side of
    // its screen the bar is nearer to, so a bar parked at the right edge docks right without being asked.
    Result DockToEdge()
    {
        if (Docked) return Result.Success();
        if (WantsSeam()) return DockTo("seam");
        if (StoredPlacement()?.DockedEdge is ("left" or "right") and var remembered) return DockTo(remembered);
        if (MonitorBounds(Left, Top) is not { } screen) return Result.Failure("Could not tell which screen the bar is on.");
        var middle = Left + ActualWidth / 2;
        return DockTo(middle > (screen.Left + screen.Right) / 2 ? "right" : "left");
    }

    Result UndockFromEdge()
    {
        if (!Docked) return Result.Success();
        ReleaseStrip();
        PositionFrom(floatingBeforeDock ?? StoredPlacement());
        floatingBeforeDock = null;
        // Announced only now that the window is back at its floating spot, so the notice's MiddleX is where the bar
        // floats and the panel takes the edge nearer THAT (BarStrip.Gone false, the floating rule), not the edge the
        // bar has just left.
        AnnounceFloating();
        Save();
        return Result.Success();
    }

    // Everything undocking does apart from choosing where the bar goes and saving it. Split out for the
    // display-layout readjustment, which lets go of the old strip only to dock again at the spot this desk
    // remembers: a save in between would write the bar as FLOATING on this desk and wipe the very edge it is
    // about to read back.
    internal void LetGoOfStrip()
    {
        ReleaseStrip();

        // The strip is gone and the window is floating-sized again: the tasks panel hears it (see Strip). The caller is
        // the display-layout readjustment, which docks again right after this; that dock registers afresh and is
        // announced in turn, and the panel, answering on its dispatcher, acts on that newer notice. Gone false: the
        // bar is still on screen (BarStrip.Gone).
        AnnounceFloating();
    }

    // The work of letting go, without the notice: UndockFromEdge announces only after it has put the window back at its
    // floating spot, so the notice carries where the bar floats.
    void ReleaseStrip()
    {
        // The task list folds back to three lines first of all, before the strip goes and before SizeToContent changes
        // (either can lay the window out at once), so every layout from here on has the floating bar's height and the
        // position the undock saves is not clamped against the docked list's (review I-1 of 187cf4a).
        FoldTaskListForFloating();
        appBar?.Remove();
        seamBar?.Remove();
        var wasAcross = AcrossSeam;
        dockedEdge = null;
        if (wasAcross) Dispatcher.BeginInvoke(Rebuild);
        fullScreenAppOpen = false;
        SetCorners(8);
        BarContent.Margin = new Thickness(0);

        // Back to following its content in height; the width stays the one chosen. Put back from chosenWidth, because
        // the live Width is the strip's, which a scale change may have moved off the chosen one.
        SizeToContent = SizeToContent.Height;
        Height = double.NaN;
        if (chosenWidth is { } chosen) Width = chosen;
        UpdateLayout();
    }

    // The shell saying something on an edge moved, so the strip is asked for again. Queued, because the
    // notice arrives inside the shell's own message. Not during a width drag: the strip follows the new
    // width once, when the drag ends (see the mouse-up), and a re-dock in the middle put the window back
    // under the pointer.
    //
    // ONE RE-DOCK QUEUED AT A TIME (Deskbar task 1160895f). The shell sends these in bursts (an RDP reconnect, a
    // resolution change, every other app bar re-asking), and each notice used to queue its own re-dock. A burst faster
    // than the re-docks drain filled the UI thread's posted-message queue: on IT-PC094 on 2026-12-14 the bar's UI thread
    // stayed busy for ten minutes (the control pipe said "busy", hosted comments waited) and then died with
    // Win32Exception 1816, "Not enough quota", inside a re-dock. A notice that arrives while a re-dock is still queued
    // adds nothing: that re-dock reads the shell's answer when it runs, which is after this notice. The flag is cleared
    // before the dock, so a notice the dock itself causes queues the next one, as before.
    void OnShellMovedStrips()
    {
        if (shellRedockQueued)
        {
            shellNoticesFolded++;
            return;
        }
        shellRedockQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            shellRedockQueued = false;
            if (shellNoticesFolded > 0 && ClickTrace.On) ClickTrace.Write($"dock: {shellNoticesFolded} shell notice(s) folded into one re-dock");
            shellNoticesFolded = 0;
            if (dockedEdge is { } e && resizing is null) DockTo(e);
        }));
    }

    // Whether a re-dock for the shell's position notice is queued, and how many notices it absorbed (for the trace).
    bool shellRedockQueued;
    int shellNoticesFolded;

    // Reserves the strip and moves the window into it. Also the way to RE-dock, after a width drag, a
    // display change or a notification that something else on the edge moved.
    //
    // The work is DockInside; this wrapper sends the notice it queued (see Strip) only after DockInside's `finally` has
    // cleared `docking`, so a subscriber that calls back into the bar is never swallowed by the re-entry guard.
    Result DockTo(string edge)
    {
        var docked = DockInside(edge);
        FlushStripNotice();
        return docked;
    }

    Result DockInside(string edge)
    {
        if (docking) return Result.Success();
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return Result.Failure("The bar has no window yet.");

        docking = true;
        try
        {
            // Captured once, on the way in: a re-dock must not overwrite it with docked geometry.
            if (!Docked) floatingBeforeDock = FloatingState();

            appBar ??= new AppBar(hwnd,
                onPositionChanged: OnShellMovedStrips,
                onFullScreen: OnFullScreenApp);

            // KeepDockedStrip gives the shell a moment from here before it judges the work area.
            lastDocked = DateTime.UtcNow;

            if (edge == "seam") return DockAcrossSeam(hwnd);
            // An edge dock has one reservation; a seam dock's other half goes.
            seamBar?.Remove();

            // The shell works in physical pixels, WPF in DIPs; the monitor's own DPI converts between
            // them, for the reason MonitorBounds gives (a window-scoped DPI can be stale).
            var monitor = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return Result.Failure("Could not read the bar's screen.");
            NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpiX, out var dpiY);
            var scaleX = dpiX / 96.0;
            var scaleY = dpiY / 96.0;

            // The chosen width, never the window's live one (see chosenWidth for the drift that caused).
            var widthDips = DockedWidth();
            var granted = appBar.Dock(edge == "left" ? AppBar.Edge.Left : AppBar.Edge.Right,
                new AppBar.Rect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom),
                (int)Math.Round(widthDips * scaleX));
            ClickTrace.Write($"dock: {edge}, registered={appBar.Registered}, granted {granted.L},{granted.T} to {granted.R},{granted.B}");

            dockedEdge = edge;
            anchorRight = null;
            anchorBottom = null;
            SetCorners(0);
            // An edge dock is one screen's height: no seam inset (see SeamSpan).
            BarContent.Margin = new Thickness(0);

            // Manual in both axes: the height is the screen's now, not the content's.
            SizeToContent = SizeToContent.Manual;
            // Onto this screen's scale first: the DIPs below are this screen's, and WPF reads them at the WINDOW's
            // scale, so a bar still at another screen's scale docked a screen-width off (ScaleHop has the numbers).
            TakeScaleOf(monitor, granted.L / scaleX, granted.T / scaleY);
            Left = granted.L / scaleX;
            Top = granted.T / scaleY;
            Width = (granted.R - granted.L) / scaleX;
            Height = (granted.B - granted.T) / scaleY;

            Save();
            // The window is in the granted strip now: queue the tasks panel's notice, if this dock is news; DockTo sends
            // it once `docking` is cleared (see Strip).
            QueueDockNotice(edge, AsWindowRect(info.rcMonitor), Maybe<WindowRect>.None, appBar.RegisteredOnLastDock, hwnd,
                (granted.L + granted.R) / 2);
            return Result.Success();
        }
        finally
        {
            docking = false;
        }
    }

    // ACROSS THE SEAM between two screens. Petre: "let's try docking it so that it shows in the middle of the two
    // monitors", "so left half is on the left, right on the right, as an option". The bar's rows already split
    // into one lane per screen, screen 1's on the left: straddling the line between the screens puts each lane
    // on its own screen.
    //
    // Two reservations, half the bar's width each: the right screen's LEFT edge (this window's app bar) and the
    // left screen's RIGHT edge (the helper's), so windows on both screens keep clear of it. The window itself
    // spans both strips. Measured on his desk first: two 3840 x 2160 screens side by side at x = 0, both at
    // 150%, so the window draws at one scale. Screens at different scales are not corrected for here.
    Result DockAcrossSeam(nint hwnd)
    {
        if (SeamOf(hwnd) is not { } seam) return Result.Failure("There is no second screen beside this one to dock between.");

        seamHolder ??= new HwndSource(new HwndSourceParameters("Deskbar seam")
        {
            WindowStyle = unchecked((int)0x80000000), // WS_POPUP, and never WS_VISIBLE
            ExtendedWindowStyle = 0x80,               // WS_EX_TOOLWINDOW
            Width = 0,
            Height = 0,
        });
        seamBar ??= new AppBar(seamHolder.Handle,
            onPositionChanged: OnShellMovedStrips,
            onFullScreen: OnFullScreenApp);

        var widthDips = DockedWidth();
        var right = appBar!.Dock(AppBar.Edge.Left, seam.Right, (int)Math.Round(widthDips / 2 * seam.RightScale));
        var left = seamBar.Dock(AppBar.Edge.Right, seam.Left, (int)Math.Round(widthDips / 2 * seam.LeftScale));

        var wasAcross = AcrossSeam;
        dockedEdge = "seam";
        anchorRight = null;
        anchorBottom = null;
        SetCorners(0);
        SizeToContent = SizeToContent.Manual;

        // From the left strip's outer edge to the right strip's, and as tall as BOTH strips together, with the
        // content kept to the height they share (see SeamSpan).
        var span = SeamSpan(left.T, left.B, right.T, right.B);
        var scale = seam.RightScale;
        Left = left.L / scale;
        Top = span.WindowTop / scale;
        Width = (right.R - left.L) / scale;
        Height = (span.WindowBottom - span.WindowTop) / scale;
        // Divided by the bar's own scale as well as the screen's: BarContent sits inside Root, and BarScale is a
        // LayoutTransform on Root, so a margin set here is shrunk with everything else. Without it the inset fell
        // short by that factor and the bottom strip ran past the shorter screen's edge, the clock's date line off
        // the screen (Petre: "time is really misaligned", "it's not visible", "it goes beyond the screen edge").
        var barScale = BarScaling.Clamp(manager.State.BarScale);
        BarContent.Margin = new Thickness(0, span.InsetTop / scale / barScale, 0, span.InsetBottom / scale / barScale);
        ClickTrace.Write($"dock: across the seam, left strip {left.L}..{left.R}, right strip {right.L}..{right.R}");

        Save();
        // The rows mirror their left edge in this mode, so they are drawn again the first time it starts.
        if (!wasAcross) Rebuild();
        // Both strips are reserved and the window spans them: queue the tasks panel's notice, if this dock is news;
        // DockTo sends it once `docking` is cleared (see Strip). Fresh when EITHER half registered, because the panel
        // docks inside the right half and must follow any new registration on the seam. The screen is the seam's
        // left-hand one, SeamRight the screen the panel docks on.
        QueueDockNotice("seam", AsWindowRect(seam.Left), Maybe.From(AsWindowRect(seam.Right)),
            appBar.RegisteredOnLastDock || seamBar.RegisteredOnLastDock, hwnd, (left.L + right.R) / 2);
        return Result.Success();
    }

    // SCREENS THAT ARE NOT LEVEL. Petre: "when monitors aren't exactly aligned and i have the deskbar in the
    // middle.. you know what needs to happen". Each screen's strip is reserved for that screen's whole height (an
    // app bar on a left or right edge always is), so a bar only as tall as the height the screens SHARE left an
    // empty reserved band above or below it on whichever screen reaches further. So:
    //
    //   * the window spans from the higher top to the lower bottom, so the bar's background fills both strips,
    //     and no reserved space is left bare (the part of the window beside a screen that does not reach there
    //     is simply not on any screen, and nothing draws it);
    //   * the content (header, rows, the strip at the foot) is inset to the shared height, so Start, the rows,
    //     the clock and the pins are on screen on BOTH screens, never half off one of them.
    //
    // In physical pixels. Level screens give insets of zero, which is the layout this had before.
    internal static (int WindowTop, int WindowBottom, int InsetTop, int InsetBottom) SeamSpan(int leftTop, int leftBottom, int rightTop, int rightBottom)
    {
        var windowTop = Math.Min(leftTop, rightTop);
        var windowBottom = Math.Max(leftBottom, rightBottom);
        var sharedTop = Math.Max(leftTop, rightTop);
        var sharedBottom = Math.Min(leftBottom, rightBottom);
        return (windowTop, windowBottom, sharedTop - windowTop, windowBottom - sharedBottom);
    }

    // The two screens meeting nearest the bar: the bar's own and the one sharing its left or right edge (with
    // some height in common), in physical pixels, each with its scale. Null on one screen, or none beside it.
    (AppBar.Rect Left, AppBar.Rect Right, double LeftScale, double RightScale)? SeamOf(nint hwnd)
    {
        var screens = new List<(nint Handle, NativeMethods.RECT Bounds)>();
        NativeMethods.EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref NativeMethods.RECT _, nint _) =>
        {
            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (NativeMethods.GetMonitorInfo(monitor, ref info)) screens.Add((monitor, info.rcMonitor));
            return true;
        }, 0);

        var mine = NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST);
        if (screens.FirstOrDefault(s => s.Handle == mine) is not { Handle: not 0 } me) return null;
        NativeMethods.GetWindowRect(hwnd, out var bar);
        var middle = (bar.Left + bar.Right) / 2;

        bool SideBySide(NativeMethods.RECT a, NativeMethods.RECT b) => a.Right == b.Left && a.Top < b.Bottom && b.Top < a.Bottom;
        var pairs = screens.Where(s => SideBySide(s.Bounds, me.Bounds)).Select(s => (Left: s, Right: me))
            .Concat(screens.Where(s => SideBySide(me.Bounds, s.Bounds)).Select(s => (Left: me, Right: s)))
            .OrderBy(p => Math.Abs(p.Right.Bounds.Left - middle))
            .ToList();
        if (pairs.Count == 0) return null;

        var (leftScreen, rightScreen) = pairs[0];
        static double ScaleOf(nint monitor)
        {
            NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpi, out _);
            return dpi / 96.0;
        }
        static AppBar.Rect Of(NativeMethods.RECT r) => new(r.Left, r.Top, r.Right, r.Bottom);
        return (Of(leftScreen.Bounds), Of(rightScreen.Bounds), ScaleOf(leftScreen.Handle), ScaleOf(rightScreen.Handle));
    }

    // Out of the topmost band while a full-screen app is up, back in when it closes. Only meaningful
    // while docked, which is the only time the shell sends it.
    void OnFullScreenApp(bool open)
    {
        // Kept for the debug dump and traced, so a report of the bar over a fullscreen window can be told apart:
        // did the shell never say so, or did it say so and the bar stayed on top anyway (FloatingBar.Diagnostics.cs).
        RememberFullScreenNotice(open);
        fullScreenAppOpen = open;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return;
        // Behind the window covering the bar's screen when there is one: HWND_NOTOPMOST alone puts the bar
        // above an ordinary full-screen window (see StepAsideIfCovered).
        if (StepAsideIfCovered(hwnd)) return;
        NativeMethods.SetWindowPos(hwnd, open ? HWND_NOTOPMOST : NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
    }

    static readonly nint HWND_NOTOPMOST = -2;

    // Whether the shell last said a full-screen app is up on the docked bar's screen (OnFullScreenApp). Read by the
    // manager's panel while it covers (TasksPanel.BarFullScreen, task 4c4a78ce): it registers nothing, so the shell never
    // tells it, and it docks on the bar's screen, so the bar's word is the one that applies to it.
    internal bool FullScreenAppOpen => fullScreenAppOpen;

    // The bar's floating geometry as it would be saved, for keeping it while docked.
    FloatingBarState FloatingState() => new(Left, Top, !Minimized)
    {
        Right = anchorRight,
        Bottom = anchorBottom,
        Width = chosenWidth ?? (double.IsNaN(Width) ? null : Width),
    };

    // Petre: "the bar shouldn't be hidden, it should be impossible to hide that floating bar,
    // that's the app."
    //
    // HideBar() and its OnHideClick handler lived here and were deleted, on the ruling that the
    // bar "is crucial for the app's design" and that a hidden bar with no way back would look like
    // data loss. That reasoning is intact and is why minimizing is NOT the old hide coming back:
    // what was missing then was the way back, and the taskbar button is it (#173). Petre:
    // "i want ability to minimize the floating bar, which gets minimized in every workspace as an
    // item in the taskbar" -- the "in every workspace" half is the whole difference, and App
    // delivers it by pinning the stand-in across desktops.
    //
    // The bar does not know what a stand-in is. It hides itself, remembers that it is hidden, and
    // raises an event; App owns the window that holds the button, because that window has to be
    // registered with WindowMonitor.Ignore and pinned, and neither is the bar's business -- the
    // same division that keeps ReclaimTopmost's subscription in App.

    // Raised by the button on the bar and by the menu item, so both gestures run one path.
    public event Action? MinimizeRequested;

    // Whether the bar is standing behind its taskbar button. Read by Save(), which persists it, and
    // by App at startup to decide which of the two states to start in.
    public bool Minimized { get; private set; }

    // Hide, and record it. NOT Close and NOT a new window: the handle has to survive, because it is
    // the one WindowMonitor.Ignore was given at startup and the one ReclaimTopmost addresses.
    // Persisting immediately rather than on exit means a crash or a kill leaves the state Petre
    // actually chose, which is the same reason ShowBar persists the moment it positions.
    public void MinimizeToTaskbar()
    {
        if (Minimized) return;
        Minimized = true;
        ClickTrace.Write("bar minimize");
        ClearInfo(); // a popup is its own window: hiding the bar does not take it with it
        // A hidden bar must not keep its strip: that would be an empty band nothing can be put in. The
        // edge is remembered (dockedEdge stays set and is saved), and ShowBar docks it again.
        appBar?.Remove();
        seamBar?.Remove();
        // The panel closes with the strip and reopens when ShowBar docks again, which registers afresh and is announced
        // (see Strip). A bar minimized while floating says so too: a panel docked by the floating rule goes with it.
        AnnounceGone("gone (minimized)");
        Hide();
        Save();
    }

    void OnMinimizeClick(object sender, RoutedEventArgs e) => MinimizeRequested?.Invoke();

    // Hands the bar's command strip to whoever is building the pinned row, detaching it from
    // wherever it currently hangs first -- an element has exactly one parent in WPF, and adding a
    // still-parented one throws.
    //
    // Moved rather than rebuilt, because these two buttons are declared in XAML with their handlers,
    // their names and, in the back button's case, state that RebuildCore refreshes rather than
    // recreates. Rebuilding them per row would mean re-wiring all of that on every rebuild, and
    // rebuilds happen many times a minute on this bar.
    //
    // What moves is the whole header line (BarHeader): Start and search on its left (FloatingBar.Shell.cs),
    // these two commands on its right, in one Grid so the pair can never end up in different rows.
    UIElement TakeBarCommands()
    {
        // A Panel when it hangs where the XAML declared it; a Decorator, the pinned row's header slot, once a rebuild
        // has placed it (SwapInRows).
        if (BarHeader.Parent is Panel parent) parent.Children.Remove(BarHeader);
        if (BarHeader.Parent is Decorator slot) slot.Child = null;
        return BarHeader;
    }

    // The end of a rebuild (task c1640d1f): the new rows and the titled list replace the old ones, and the header moves
    // from the old pinned row into the new one's slot, all in one step with nothing in between that could pump a
    // message, so a frame shows either the old bar or the new one and never a bar without rows. The see-through band
    // starts under the new pinned row from here on (FloatingBar.Surface.cs); until here it kept to the old one, which
    // was still on show.
    void SwapInRows(IReadOnlyList<UIElement> rows, IReadOnlyList<UIElement> list, Border headerSlot)
    {
        Rows.Children.Clear();
        CurrentList.Children.Clear();
        headerSlot.Child = TakeBarCommands();
        rows.ToList().ForEach(row => Rows.Children.Add(row));
        list.ToList().ForEach(item => CurrentList.Children.Add(item));
        pinnedRowBox = builtPinnedRowBox;
    }

    // Starting up into the minimized state, which is NOT MinimizeToTaskbar with the hiding left out.
    // Nothing is persisted here on purpose: the flag in the file is already false, and Save() writes
    // the POSITION alongside it, which this early would be the position of a window that has never
    // been laid out. The bar is SizeToContent, so its width is 0 until the first layout pass and its
    // right and bottom anchors are computed from that width -- saving here would quietly replace the
    // position Petre chose with one derived from nothing.
    public void AdoptMinimizedState() => Minimized = true;

    // Task 11 fix round 3 (reviewer, Petre: "can't drag it"): the ORIGINAL design put
    // the drag handler on the Border alone, betting on it having bare background to
    // grab -- but the bar is nearly all icon Buttons with only 6px of Padding around
    // them, so there was almost no pixel left to press-and-drag from. Fixed by wiring
    // drag at the WINDOW level instead: these Preview* (tunnelling) handlers see every
    // press/move/release anywhere in the window BEFORE any icon Button's own (bubbling)
    // Click processing, including presses that start ON an icon -- "drag from
    // anywhere, clicks still work" (spec ask). This replaces the old
    // Border.MouseLeftButtonDown handler outright (removed) rather than keeping both:
    // the window-level mechanism already covers the Border's own bare-background case
    // too, so a second, narrower mechanism would be pure redundancy.
    //
    // Records the press point but does NOT set e.Handled -- a row LABEL button must still
    // arm normally on press (matches WindowDragSource's PreviewMouseLeftButtonDown, which
    // does the same for row-drag).
    //
    // ...EXCEPT on icons. Once icons became drag sources for MOVING WINDOWS between rows
    // (Petre: "i also want to be able to drag them around across tabs"), one left-drag
    // gesture could no longer mean both "move the bar" and "move this window" -- so the
    // gesture is split by WHERE it starts: on an icon it drags the window; anywhere else
    // (row labels, the padding around them, the separators, the info line) it still drags
    // the bar, which is what made round 3's "drag from anywhere" fix work in the first
    // place. Ignoring the press here is what keeps OnPreviewMouseMove below from starting
    // a bar-move that would fight the icon's own DoDragDrop for the same mouse.
    // Petre, twice: "clicking another workspace... doesn't take me there", then after the first
    // round of fixes, "it's better than before, but it still doesn't work sometimes."
    //
    // The first round treated symptoms -- it raised the drag threshold so ordinary jitter stopped
    // crossing it. That made the failure rarer without removing it, because the real problem is
    // structural: a row was BOTH a click target and a handle for dragging the bar, so every press
    // on one was a gesture the bar had to guess the meaning of. Any guess has a wrong case, and
    // the wrong case here silently eats the click -- DragMove's native loop swallows the mouse-up,
    // so no Click is ever raised.
    //
    // So the guessing is gone. A press inside the ROWS is only ever a click; the bar is dragged
    // from the surfaces that are not click targets -- the frame, the separator band above the
    // info line, and the info line itself, which spans most of the width. That is a real loss
    // ("drag labels to move" was a documented gesture) and it is worth it: switching workspaces
    // is the thing this bar exists for, and it now cannot fail.
    //
    // The icon exclusion below predates all this and stays for a different reason: a press on an
    // icon drags the WINDOW between workspaces.
    // Petre: "can't drag it", then "maybe make draggable with ctrl+drag".
    //
    // His answer is better than the two this went through. Excluding rows made clicks reliable
    // and left the bar hard to grab; a bigger threshold made both merely probable. A MODIFIER
    // settles it outright: the two gestures stop overlapping, so neither has to be guessed at
    // from movement. Ctrl+drag moves the bar from anywhere at all -- rows, labels, icons -- and a
    // press without Ctrl can only ever be what the thing under it does.
    //
    // Plain drag still works on the surfaces that are not click targets, so the discoverable way
    // to move the bar (grab its edge, or the info line that says so) survives alongside the
    // deliberate one.
    void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Stage 1 of the click trace (#48). The SOURCE type matters as much as the fact of a
        // press: it says which element the release will be delivered to, and two of the three
        // known ways to lose a click turn on that.
        if (ClickTrace.On)
            ClickTrace.Write($"press source={e.OriginalSource.GetType().Name} icon={StartedOnIcon(e.OriginalSource)} clickTarget={StartedOnClickTarget(e.OriginalSource)} rebuilding={rebuilding} pending={rebuildRequested}");

        // A new press: nothing has claimed it yet, and no row owns it until the row's own
        // tunnelling handler (wired in GroupRow) runs a moment later, further down this route.
        pressConsumedByChild = false;
        pressedRowKey = null;

        // ...and a new press means the stray release a finished drag leaves behind is no longer coming:
        // it arrives straight after the drag, before any press. Cleared here because the row's release
        // handler, the only other place that clears it, never sees a drag whose release went nowhere.
        // The trace caught exactly that (#48, sixth visit): a drag onto GPH at 11:04:27 left this set, a
        // click on a footer button did not clear it, and the next workspace click, 2m22s later, was
        // refused as "afterDrag=True" with no drag anywhere near it. The retry worked.
        dragJustFinished = false;

        // This press takes the foreground from whatever shell flyout was open, which closes it. Noted before
        // any Click runs, so Start's own button can tell "close it" from "open it" (FloatingBar.Shell.cs).
        NoteBarPressed();

        // Set HERE, beside the trace line, and not at the end of this method: the question it answers is
        // "did this window see the button go down", and the resize branch below returns without reaching
        // the end. A press on a resize grip that left this false would make the release after it look
        // orphaned, and an orphan release switches workspace -- so the honest reading is the only safe one.
        pressSeen = true;

        // A press in either side strip resizes instead of doing anything else at all -- checked
        // FIRST, and returning, so the same press cannot also arm a bar-drag below.
        if (ResizeSideAt(e.GetPosition(this)) is { } side)
        {
            NativeMethods.GetCursorPos(out var cursor);
            resizing = (side, cursor.X, Width, Left);
            // `moving` suppresses BOTH the 1s topmost re-assert and OnSizeChanged's growth
            // anchor. The anchor is the one that matters: it exists to hold the right edge still
            // while the bar grows, which is precisely what a left-edge resize must be allowed to
            // break, and without this the two would fight over Left on every mouse move.
            moving = true;
            CaptureMouse();
            e.Handled = true;
            return;
        }

        // Arrange mode (FloatingBar.Arrange.cs): from here on a press on a ROW never switches it, toggles a fold or
        // arms a bar drag, so nothing below runs for it. This sits AFTER the bookkeeping above, which the row and icon
        // release handlers read, and after the resize branch, which stays available (it is not row business, and a
        // press the mode ate there would leave the resize cursor over an edge that does nothing). A press on a row or
        // a group header is where a drag of that row begins (ArmArrangeDrag, FloatingBar.ArrangeDrag.cs). A press
        // anywhere else (the header line, the footer) is not stopped and carries on below as usual.
        if (SwallowedWhileArranging(e, "press"))
        {
            ArmArrangeDrag(e);
            return;
        }

        // A press in the docked edge strip is remembered by the row it was beside (see EdgeRowAt); the
        // release decides. It still arms nothing else: docked, the bar does not move. Not while arranging: the
        // strip stands for a row, and a row is not a switch target then, so the press is remembered as beside none.
        EdgePress(e.GetPosition(this), arranging ? null : dockedEdge);

        dragStart = Keyboard.Modifiers.HasFlag(ModifierKeys.Control)
                    || !(StartedOnIcon(e.OriginalSource) || StartedOnClickTarget(e.OriginalSource))
            ? PointToScreen(e.GetPosition(this))
            : null;
    }

    // Petre, a third time: "i still sometimes click on a workspace and it doesn't switch."
    //
    // MEASURED, not reasoned about -- a throwaway WPF app driven by real SendInput, reproducing
    // one row (a Grid with a bubbling mouse-up handler, holding chrome-less Buttons). Four
    // gestures out of seven did NOTHING AT ALL: no Button Click, and no row switch either.
    //
    //   press blank row -> release over an icon      dead
    //   press an icon   -> release over blank row    dead
    //   press the label -> release over blank row    dead
    //   press blank row -> release over the label    dead
    //
    // Two facts combine, and neither is visible from the row's own code:
    //
    //   1. ButtonBase.OnMouseLeftButtonUp sets e.Handled = true UNCONDITIONALLY (for any
    //      ClickMode but Hover) -- including the case where it decides NOT to raise Click,
    //      which is every release whose press began somewhere else. It consumes the event and
    //      gives nothing back.
    //   2. MouseLeftButtonUp is a DIRECT routed event. It does not travel. WPF sends the
    //      bubbling MouseUp along the real route and each element on the way re-raises a Direct
    //      MouseLeftButtonUp on ITSELF -- and stops doing so once the event is handled. So a
    //      release consumed at an icon means the row's MouseLeftButtonUp is never raised at all.
    //
    // Which is why `container.MouseLeftButtonUp += ...` could not work, and why AddHandler with
    // handledEventsToo on that same event would not have fixed it either: there is no event
    // left to hear. The row listens on the BUBBLING MouseUp instead, which travels the whole
    // route regardless of Handled -- and which is also the route mouse CAPTURE builds, so the
    // two press-a-child-and-drift-off cases are covered by the same handler.
    //
    // A row is mostly icons with a ~10px label in the right gutter, and an ordinary click drifts
    // a pixel or two, so this fired constantly. It was never the drag gesture: moving the bar
    // onto Ctrl+drag left every one of these dead, which is exactly what Petre saw next.
    //
    // Two pieces of state make the row handler safe to run on every release:
    //
    //   pressedRowKey        -- the row the press STARTED in. A release only switches for the
    //                           row that was pressed, so dragging across rows commits to none.
    //   pressConsumedByChild -- set when an icon or label Button actually raised Click for this
    //                           press. Click is raised while the bubbling MouseUp is still at
    //                           the child, so the flag is always set before the row reads it. A
    //                           clean icon click therefore jumps to the window and does NOT
    //                           also switch the workspace.
    //
    // Both are reset on every press, above.
    bool pressConsumedByChild;

    // A drag has just given the mouse back, so the release that follows belongs to it rather than to a
    // click. See onDragFinished, where it is set, and the row's release handler and the next press, which
    // clear it.
    bool dragJustFinished;

    // Whether the press for the release now being handled ever reached this window, and its complement.
    // Written in the window's own tunnelling handlers, which are first on both routes, so every handler
    // further along can trust them. See OnPreviewMouseLeftButtonUp for what an orphan release means and
    // why it is acted on rather than discarded.
    bool pressSeen;
    bool orphanRelease;

    // The row's KEY, not the row's container object, and that is the whole point (#48).
    //
    // This used to hold the container and compare it with ReferenceEquals, which is the trap this
    // codebase has already paid for once with the amber candidate ring: state that has to outlive a
    // rebuild cannot live on the things a rebuild destroys. A rebuild between a press and its
    // release swaps every row container out, so the release arrives at a BRAND NEW object standing
    // in exactly the same place, showing exactly the same workspace -- and the reference comparison
    // called that a different row and threw the click away. The trace shows it: "row-up ...
    // ourPress=False" with no drag anywhere near it.
    //
    // The identity of a row is its groupKey. It survives the rebuild, so the click does too. A real
    // drag across rows still commits to nothing, because those are genuinely different keys.
    string? pressedRowKey;

    // Called by the icon and label Buttons from their own Click handlers.
    void MarkPressConsumed() => pressConsumedByChild = true;

    // Anything whose press must reach a click handler intact: the rows (every one of them
    // switches workspace, by label or by bare area) and the back button, which sits on the info
    // line and would otherwise be the one click target on a drag surface.
    internal bool StartedOnClickTarget(object source)
    {
        for (var node = source as DependencyObject; node is not null; node = ParentOf(node))
            // ShellFooter too: its clock and buttons sit outside Rows, and a press on them that armed a bar
            // drag instead would move the bar by a pixel or two on every click.
            if (ReferenceEquals(node, Rows) || ReferenceEquals(node, BackButton) || ReferenceEquals(node, ShellFooter)) return true;
        return false;
    }

    // Walks up from whatever element the press actually hit (an Image inside a Button
    // template, usually) looking for one of our tagged icon buttons. VisualTreeHelper
    // rather than the logical tree: the press lands on template-generated visuals, which
    // the logical tree does not connect to the Button.
    internal static bool StartedOnIcon(object source)
    {
        for (var node = source as DependencyObject; node is not null; node = ParentOf(node))
            if (node is FrameworkElement { Tag: IconTag }) return true;
        return false;
    }

    // One step up from anything a press can land on, and the reason both walks above go through it
    // rather than calling VisualTreeHelper directly.
    //
    // Petre: "it crashed." Pressing the info line's own hint text killed the app outright:
    //
    //   System.InvalidOperationException: 'System.Windows.Documents.Run' is not a Visual or Visual3D
    //      at System.Windows.Media.VisualTreeHelper.GetParent(DependencyObject reference)
    //      at FloatingBar.StartedOnIcon(Object source)
    //
    // The info line is a TextBlock built out of Run inlines, and a Run is a ContentElement, not a
    // Visual. VisualTreeHelper.GetParent does not politely return null for one of those -- it
    // throws -- and an exception out of a mouse handler on the dispatcher takes the process with
    // it. It had been possible for as long as the info line has had Runs in it; nobody had reason
    // to press that text until the rows around it started moving.
    //
    // Text does not live in the visual tree, so the logical parent is the only way out of it: a
    // Run's logical parent is its TextBlock, which IS a Visual, and the walk carries on normally
    // from there. Neither caller wants to STOP at a Run -- an icon is never made of text -- they
    // just need to get past it.
    static DependencyObject? ParentOf(DependencyObject node) =>
        node is Visual or System.Windows.Media.Media3D.Visual3D
            ? VisualTreeHelper.GetParent(node)
            : LogicalTreeHelper.GetParent(node);

    // Marks an icon Button for StartedOnIcon above. A private const string compared by
    // value (pattern-matched, so a null Tag can never match).
    const string IconTag = "icon";

    // Clears a finished press so a later, unrelated move never measures distance from
    // a stale point -- same hardening WindowGroupsView.SetupDragSource applies to its
    // own dragStart (pitfall #2 in that file's comments).
    void OnPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        // The half of the #48 trace that was missing, and the one that splits the remaining cases
        // in two. Today a lost click leaves a "press" line with no "row-up" after it, and that is
        // ambiguous: the release may have arrived at the bar and been declined somewhere before the
        // row, or it may never have reached this window at all (the pointer left the bar, another
        // window took it, a modal loop ate it).
        //
        // This is the window's own tunnelling handler, so it is FIRST on the route: if a release is
        // delivered to the bar in any form, this line is written. A "press" with no "up" after it
        // therefore means the release genuinely never got here -- which is a different bug from a
        // release that got here and went nowhere, and needs a different fix.
        // AN ORPHAN RELEASE: the button came up on the bar without the matching press ever arriving.
        //
        // The fourth and fifth mechanisms behind #48 both look like this in the log, and Petre could
        // finally reproduce them: "i clicked personal workspace and it didn't take me there", twice, and
        // "even icon clicking is still not working sometimes". Both times the log holds an `up` with no
        // `press` before it, 0.35 to 0.46s after a workspace switch.
        //
        // That timing is the explanation. A switch animates for a few hundred milliseconds, and the app
        // activates a window on the arriving desktop as it lands (see RestoreLastActive), so the bar is
        // no longer the foreground window. A press during that window is eaten before it reaches us --
        // by the shell's switch, or as the click that reactivates the bar. Nothing here can prevent it.
        //
        // So the release is honoured on its own. Both flags a normal click relies on are stale by
        // definition in this case -- pressedRowKey and pressConsumedByChild describe the click BEFORE the
        // one that went missing -- which is why the row previously either did nothing or switched to
        // wherever the last press happened to be. pressConsumedByChild is cleared here so that only a
        // handler running for THIS release can set it, which is what lets an icon still win over its row.
        orphanRelease = !pressSeen;
        pressSeen = false;
        if (orphanRelease) pressConsumedByChild = false;

        if (ClickTrace.On)
            ClickTrace.Write($"up source={e.OriginalSource.GetType().Name} clickTarget={StartedOnClickTarget(e.OriginalSource)} " +
                             $"pressedRow={pressedRowKey ?? "none"} orphan={orphanRelease}");

        dragStart = null;
        if (resizing is not null)
        {
            resizing = null;
            moving = false;
            ReleaseMouseCapture();
            // Finished exactly like a move does: the user has chosen a geometry, so snap to any
            // edge it now reaches and re-derive the growth anchor from where it ended up -- a bar
            // widened away from the right edge grows leftwards from a different x than before.
            //
            // Docked, the strip is reserved again at the new width instead, once, when the drag ends:
            // re-reserving on every mouse move would make every maximized window on the screen reflow
            // with it.
            if (dockedEdge is { } edge) Report(DockTo(edge));
            else
            {
                SnapToEdges();
                Save();
            }
        }
        // Arrange mode, the other half of the stop in OnPreviewMouseLeftButtonDown: after the orphan bookkeeping above
        // and after a resize in progress has been finished (a resize begun before the mode must not be left captured).
        // The release of a row drag drops it where the preview was last drawn (ArrangeRelease, FloatingBar.ArrangeDrag.cs).
        // A release on anything that is not a row carries on below, so the header's and the footer's buttons get theirs.
        else if (SwallowedWhileArranging(e, "release")) ArrangeRelease();
        // A release in the docked edge strip, beside the row its press was beside, switches to that row's
        // workspace (see EdgeRowAt). Not after a drag: that release belongs to the drag. Not while arranging either: no
        // row is a switch target then.
        else if (!dragJustFinished && !arranging) EdgeRelease(e.GetPosition(this), dockedEdge);
        FlushDeferredRebuild();
    }

    // Serve any rebuild that was postponed while a mouse button was down (see Rebuild).
    //
    // Queued rather than run inline, and that matters on the mouse-up path: that is a PREVIEW
    // handler, so the Button's own Click has not been raised yet, and rebuilding there would
    // destroy the Button an instant before it fires -- which is the very bug the deferral exists
    // to prevent.
    void FlushDeferredRebuild()
    {
        if (!rebuildRequested || rebuilding) return;
        rebuildRequested = false;
        Dispatcher.BeginInvoke(new Action(() => { if (RebuildWanted) Rebuild(); }));
    }

    // Petre: "drag and drop doesn't work now."
    //
    // It did work -- the window moved -- but the bar never redrew, so nothing appeared to happen.
    // The deferral above was flushed only from the mouse-up handler, and a drag has no mouse-up
    // to flush from: DoDragDrop runs a modal OLE loop that intercepts the terminating click as a
    // native message, so WPF never turns it into a routed event at all (WindowDragSource
    // documents this at length -- it is the same fact that stops a dragged icon raising Click).
    // The pending rebuild then sat there until some unrelated window event happened along.
    //
    // So the flush no longer depends on an event that may never arrive. Called from the same 1s
    // heartbeat that re-asserts topmost, it bounds staleness at one second for EVERY way a
    // mouse-up can go missing, not just the one that was noticed.
    public void FlushIfIdle()
    {
        // Belt and braces for the hover freeze, on the same principle as the flush below: a
        // release that depends on a MouseLeave arriving is a release that can fail to happen.
        // The pointer can end up off a frozen row with no leave event at all -- the container is
        // destroyed by a rebuild mid-move, the bar is hidden, another window takes the mouse --
        // and a freeze nobody clears would pin that row's order for the rest of the session.
        // This bounds every one of those at one second.
        if (hoveredRow is { } stale) ReleaseRowIfPointerLeft(stale.Key);

        // Same belt and braces for the fade. Every input it reads can change without an event
        // reaching this window -- a menu dismissed by clicking another application, a drag that
        // ended somewhere else -- and the cost of missing one is a bar stuck bright, which is
        // exactly the thing being fixed. Cheap: UpdateFade returns immediately unless the answer
        // has actually changed.
        UpdateFade();

        if (Mouse.LeftButton == MouseButtonState.Pressed) return;
        // An open menu holds the same way a held mouse button does (#77): flushing here would
        // rebuild the rows out from under it and close it, which is precisely what the deferral in
        // Rebuild exists to prevent. Its own Closed handler flushes instead.
        if (openMenu?.IsOpen == true) return;
        // And a drag in flight holds for the same reason (#147). Without this the new deferral
        // would only bound the blinking at one second instead of stopping it: this heartbeat would
        // cheerfully serve the pulse Rebuild just postponed, tearing the rows down mid-drag exactly
        // as before. Note that the pressed check above does NOT cover it -- during a drag the OLE
        // loop owns the mouse and Mouse.LeftButton reads whatever WPF last saw. onDragFinished
        // flushes instead.
        if (draggingWindow) return;
        FlushDeferredRebuild();
    }

    // --- hover freeze ---------------------------------------------------------------
    //
    // Petre: "when an app becomes the top app, if i press on it in the workspace, it moves to the
    // first position, which is good, but i want that position changing to happen after i've left
    // the floating window with a mouse... so that i can minimize it back if i didn't want to use
    // it and am testing what it is." Then, on scope: on leaving THE ROW, not the bar.
    //
    // The ordering rule itself is pure and lives in RowOrderFreeze (with its own tests and its
    // own reasoning). This is the half that cannot be pure: which row the pointer is in.
    //
    // One slot, because one row is hovered at a time. Keyed by groupKey rather than by the row's
    // rowKey: rowKey is null for unbound-desktop rows, and an unbound desktop IS the current
    // desktop on Petre's machine most of the time -- which makes it exactly the row that sorts by
    // z-order and therefore the one that needs holding.
    // RowKey rides along for the hover ring (#41): the freeze is keyed by groupKey, which every row
    // has, while the rings are keyed by the workspace id, which only workspace rows have. Carrying
    // both means the ring needs no second piece of hover state to drift out of step with this one.
    (string Key, Guid? RowKey, IReadOnlyList<WindowHandle> Order)? hoveredRow;

    // Marks a row container for HoveredRowKey below. A dedicated type rather than the bare string:
    // icon Buttons already carry Tag = IconTag, so a walk up the tree looking for "any string Tag"
    // would stop at the icon and report "icon" as the row key -- releasing the freeze the instant
    // the pointer touched the very icons it exists to hold still.
    // `Switch` is the row's own switch, for the docked edge strip (see EdgeRowAt): null on a row that has
    // no destination (the pinned row, the titled list at the bottom, Unplaced) and on the current row.
    // `Current`: the row of the workspace you are in, which the rows keep in view when they scroll (BarRowsPanel).
    sealed record RowTag(string Key, Func<Result>? Switch = null, bool Current = false);

    // After every layout pass: while the rows overflow a docked bar and scroll (BarRowsPanel.cs, Deskbar task 6f2f02d7),
    // a switch to another workspace, or a change in how much they overflow, scrolls the row in front into view. The walk
    // for that row runs only while they overflow; otherwise the panel is told so, and the next overflow starts fresh.
    void KeepCurrentRowInView()
    {
        if (Rows.Overflow <= 0)
        {
            Rows.KeepInView(null, null);
            return;
        }
        var current = RowElements().FirstOrDefault(row => row.Tag is RowTag { Current: true });
        Rows.KeepInView(current, (current?.Tag as RowTag)?.Key);
    }

    void EnterRow(string groupKey, Guid? rowKey, IReadOnlyList<WindowRow> displayed)
    {
        // Re-entering the row we are already holding -- which happens every time a rebuild swaps
        // the container out from under a stationary pointer. Keeping the ORIGINAL snapshot
        // matters: re-capturing here would be capturing the same order anyway (the row is frozen,
        // so nothing has moved), but only by luck, and the luck runs out the moment anything else
        // is allowed to reorder a frozen row.
        if (hoveredRow is { } held && held.Key == groupKey) return;

        hoveredRow = (groupKey, rowKey, RowOrderFreeze.Capture(displayed));
        // The hover ring (#41), painted at once.
        ApplyCandidate();
        // NO REBUILD any more. This used to rebuild here, so that the row just left could re-sort into the
        // z-order it had been frozen against. Rows no longer sort by z-order (WorkspaceManager.Know: first
        // seen, moved only by dragging), so there is nothing to re-sort, and the rebuild was pure cost: a
        // full overview query, a few hundred milliseconds on Petre's machine, on EVERY row the pointer
        // crossed. "i think i'm still seeing missed clicks", "maybe the ui is stuck": his trace had thirteen
        // of these rebuilds in two and a half seconds of moving the pointer down the bar, with the UI thread
        // busy for most of it, and a click that lands during one can be lost. The hover ring still follows
        // the pointer through ApplyCandidate above, which needs no rebuild.
    }

    // Deferred to the next dispatcher turn, and that is the load-bearing part of this whole
    // feature. A rebuild removes the hovered container from the tree, and WPF raises MouseLeave on
    // removal -- so acting on the event directly would unfreeze a row the pointer never left, and
    // rebuilds are most frequent precisely while the user is working in the bar. By the next turn
    // the new row exists, so asking where the pointer ACTUALLY is answers correctly.
    void LeaveRow(string groupKey) =>
        Dispatcher.BeginInvoke(new Action(() => ReleaseRowIfPointerLeft(groupKey)));

    void ReleaseRowIfPointerLeft(string groupKey)
    {
        if (hoveredRow is not { } held || held.Key != groupKey) return; // another row already owns the freeze
        if (HoveredRowKey() == groupKey) return;                        // still inside it; the container was merely rebuilt
        hoveredRow = null;
        // No rebuild: there is no z-order promotion to serve any more (see EnterRow). The hover ring is
        // repainted without one.
        ApplyCandidate();
    }

    // The icon ring's half of the same trap (#67), deferred for exactly the reason above: a
    // rebuild removes the icon from the tree and WPF raises MouseLeave on the way out, so acting
    // on the event directly would drop the ring off an icon the pointer never left -- and the ring
    // is at its most useful precisely while the bar is busy rebuilding under it.
    //
    // By the next turn the replacement icon exists and is registered, so asking whether the
    // pointer is over ANY icon showing this window answers correctly whether it was rebuilt or
    // not. Same shape as ReleaseRowIfPointerLeft, one line shorter because icons carry no freeze.
    void LeaveIcon(WindowHandle handle) => Dispatcher.BeginInvoke(new Action(() =>
    {
        if (hoveredIcon != handle) return;                                          // another icon already owns the ring
        if (iconRings.Any(i => i.Handle == handle && i.Button.IsMouseOver)) return;  // still on it; it was merely rebuilt
        hoveredIcon = null;
        ApplyCandidate();
    }));

    // Which row the pointer is actually inside, by hit test rather than by remembered events.
    string? HoveredRowKey()
    {
        if (!IsVisible || !IsMouseOver) return null;
        // ParentOf, not VisualTreeHelper directly, for the same reason the press walks do: a hit
        // test can land on text, and text is not in the visual tree (see ParentOf).
        for (var node = Rows.InputHitTest(Mouse.GetPosition(Rows)) as DependencyObject;
             node is not null;
             node = ParentOf(node))
            if (node is FrameworkElement { Tag: RowTag tag }) return tag.Key;
        return null;
    }

    // --- resizing the bar's width ---------------------------------------------------
    //
    // Petre: "make the floatingwindow resizeable in width and persist it in settings", and
    // "i want no less than 3 icons per row width".
    //
    // Hand-rolled rather than ResizeMode="CanResize", for the same reasons the middle-drag move
    // is hand-rolled: this window is WindowStyle=None + AllowsTransparency + SizeToContent, and
    // WPF's own resize chrome argues with all three -- it wants a border to grab on a window that
    // has none, and a window whose width follows its content has nothing to resize in the first
    // place. So the width becomes EXPLICIT the moment one is chosen (see ApplyWidth), and from
    // then on the rows wrap to fit it instead of at the fixed five.
    const double ResizeGrip = 4;

    // The narrowest the bar may be. The info line is what actually sets it -- a fixed 150 plus 18
    // for the ↩ button, sized when Petre asked for "3 icons wide by default", so the floor lands
    // almost exactly on his "no less than 3 icons per row" anyway. Below this WPF would simply
    // clip the info line, which is not a size, it is damage.
    //
    // Scaled, because BarScale is a LayoutTransform on the content: the window's own width is the
    // content's width times the scale.
    double MinimumWidth => (18 + 150 + 8) * BarScaling.Clamp(manager.State.BarScale);

    // What one icon occupies along a row: the 20x20 artwork, plus IconButton's 1px padding and
    // 1px border on each side. Its horizontal margin is deliberately zero (Petre: "the separation
    // between icons should be much smaller"), so this is the whole cell.
    //
    // The artwork part follows the icon size setting (IconScaling), and the 4 DIP of padding and border do not,
    // because they belong to the button, which is not scaled (see IconButton). So the wrap arithmetic
    // budgets the cells as they are actually drawn at any size. 24 at the default.
    double IconCellWidth => 20 * IconScale + 4;

    // The icon size setting, read through its clamp: 1.0 when never set. Petre: "let's also make icon sizes
    // configurable", "as a separate setting", "including icons at the bottom".
    double IconScale => IconScaling.Clamp(manager.State.IconScale);

    // ...and what one LINE of icons occupies down the row: the same 24 the cell is wide, plus
    // IconButton's 1px top and bottom margins.
    //
    // Exists as the floor for a row with NO icons (#76). Petre: a newly added workspace "appears
    // with a smaller row height", and "the bar window should grow when workspaces are added".
    //
    // The bar did grow -- height has been content-driven throughout -- but a new workspace has no
    // windows, an empty icon stack is zero pixels tall, and what was left holding the row open was
    // its 10pt label. So an empty row came out roughly half height, which read as the row being
    // squeezed in rather than as the row simply having nothing in it.
    //
    // Not a regression: empty workspace rows have been drawn since they became legitimate switch
    // and drop targets, and they have always been short. It only became obvious once workspaces
    // were being created from the bar's own menu, where the new row is the thing you are looking at.
    //
    // Follows the icon size setting the way the cell does: the artwork scales, the 6 DIP around it do not.
    double IconLineHeight => 20 * IconScale + 6;

    // ...and what the gap between two screens' lanes costs: LaneGap's fixed box. It held the monitor
    // hairline once; it carries the soft edge of the lane shade now.
    const double LaneGapWidth = 5;

    // Root's Padding, from the XAML. Content coordinates, so it is inside the BarScale transform.
    const double RootPadding = 4;

    // How much of a row is left for icons once its label has taken what it needs.
    //
    // Measured rather than assumed: labels are workspace names, so the gutter is "Work" on one row
    // and "Messaging" on the next, and a fixed reservation would either waste the difference on
    // every short name or wrap early on every long one. Measure() with infinite space asks the
    // label what it WANTS, which is exactly what the Auto column will grant it.
    //
    // Width is divided by the scale because BarScale is a LayoutTransform on Root: the window's
    // width is the content's width times the scale, and everything on this line is content.
    // The name no longer shares the line with the icons -- it is a caption above them -- so nothing is
    // reserved for it here. That is what makes every row's icon area identical, and with it the hairline's
    // position: equal halves of an equal width land on one shared middle.
    // Everything on the way in from the window's edge is subtracted, and the row's own ring is part of
    // that: it is 2px on every row (transparent unless current, so the width is paid whatever is
    // selected) and it costs the icons 4 DIP that measurement caught this arithmetic keeping. A row
    // inside a group box, or indented as a child, gives up 6 or 9 more; those are NOT subtracted here,
    // and the slack is harmless only because an icon cell is 24 wide and no lane's content can land in
    // the gap. If the cell ever shrinks, this has to learn about the group chrome too.
    //
    // The caption has moved again, from the fixed gutter on the right to a line of its own above the
    // icons (top left), so the 58 DIP that gutter took is the icons' again. Nothing on the icon line is
    // reserved for a name any more.
    double IconRoom() =>
        Width / BarScaling.Clamp(manager.State.BarScale) - RootPadding * 2 - RowRingThickness * 2;

    // The ring drawn around every row (see the `box` Border in GroupRow), named because the icon budget
    // has to know about it: it is uniform on all four sides and on all rows, so it is a constant cost
    // rather than something the current row alone pays.
    const double RowRingThickness = 2;

    internal enum ResizeSide { Left, Right }

    (ResizeSide Side, int StartCursorX, double StartWidth, double StartLeft)? resizing;

    // Which side strip a point is in, or none. Uses ActualWidth rather than Width so it works
    // before a width has ever been set, when Width is NaN (SizeToContent).
    ResizeSide? ResizeSideAt(Point point) => GripAt(point.X, point.Y, ActualWidth, ActualHeight, dockedEdge);

    // The rule itself, with everything it reads passed in, so a test can ask it directly.
    //
    // DOCKED, the edge on the screen's side has no grip. The reservation pins that edge to the screen, so a
    // drag there could only move Left, which the next re-dock puts straight back: a resize arrow offering a
    // resize that cannot happen. Petre, docked left: "when i move the mouse to the left edge, it changes to
    // resize; shouldn't when docked". The other edge keeps its grip, because a docked bar's width may still
    // be dragged and the reservation follows (see the docked section). Across the seam both edges sit
    // inside a screen, so both stay.
    internal static ResizeSide? GripAt(double x, double y, double width, double height, string? dockedEdge) =>
        y < 0 || y > height ? null
        : x >= 0 && x <= ResizeGrip && dockedEdge != "left" ? ResizeSide.Left
        : x >= width - ResizeGrip && x <= width && dockedEdge != "right" ? ResizeSide.Right
        : null;

    // --- the docked edge strip ----------------------------------------------------------------------
    //
    // Petre, docked left: "can you activate the workspace when i'm on the left edge of the screen?",
    // "which doesn't offer resize anymore?". Docked, the bar's screen-side edge IS the screen's edge, the
    // one target a pointer cannot overshoot, and until now a click there landed on the bar's padding and
    // did nothing. So the strip between that edge and a row's box counts as the row: the pointer there
    // lights the row exactly as the pointer on the row does (its own MouseEnter and MouseLeave are raised,
    // so the label, the wash and the amber ring all follow with no second hover state), and a press and
    // release there run the row's own switch. Only on an edge dock: across the seam neither edge is a
    // screen's edge, and floating the strip is the resize grip.
    //
    // The row is found by GEOMETRY (which box's vertical span holds the point) rather than by hit test,
    // because the point is on the bar's padding, where a hit test finds the bar and nothing else. The press
    // and the release are matched by the row's KEY, never its container (#48: a rebuild between the two
    // swaps the container out). Everything takes the edge as a parameter so a test can ask without docking.

    // The row beside a point in the edge strip, or null when the point is not in the strip.
    //
    // Every row BOX under Rows, not only the panel's direct children: a group's members sit inside its
    // family box (FamilyBox), one level down, and the strip beside a member names the member, not the
    // group. Petre: "should also work for grouped bars". A box is a Border whose child is a row's Grid,
    // which carries a RowTag; the family box's child is a StackPanel, so it is not one.
    internal Grid? EdgeRowAt(Point point, string? dockedEdge)
    {
        if (dockedEdge is not ("left" or "right") || point.Y < 0 || point.Y > ActualHeight) return null;
        return RowBoxes()
            .Where(box => box.IsVisible)
            // Only the part of the box on show: while the rows scroll (BarRowsPanel), a row out of sight is still laid out,
            // under the pinned row or past the rows' foot beside the task list, and must not light or switch.
            .Select(box => (Box: box, Bounds: Rows.Shown(box, box.TransformToAncestor(this).TransformBounds(new Rect(box.RenderSize)), this)))
            .Where(x => !x.Bounds.IsEmpty && point.Y >= x.Bounds.Top && point.Y < x.Bounds.Bottom)
            .Where(x => dockedEdge == "left" ? point.X >= 0 && point.X < x.Bounds.Left : point.X > x.Bounds.Right && point.X <= ActualWidth)
            .Select(x => (Grid)x.Box.Child)
            .FirstOrDefault();
    }

    // Every row's box under Rows, top-level rows and group members alike (see EdgeRowAt). Walked by the
    // bar's own SHAPE rather than the whole visual tree, because this runs on every mouse move and a row
    // holds a great many elements (every icon, its chrome, its badges) that can never be a row. The shapes,
    // all built in RebuildCore: a row is a Border around a Grid tagged RowTag; a group is a FamilyBox, a
    // Border around a StackPanel of its rows (or, across the seam, around a Grid holding that StackPanel);
    // a separator is a childless Border.
    IEnumerable<Border> RowBoxes() => Rows.Children.OfType<Border>().SelectMany(BoxesIn);

    static IEnumerable<Border> BoxesIn(Border box) => box.Child switch
    {
        Grid { Tag: RowTag } => [box],
        StackPanel members => members.Children.OfType<Border>().SelectMany(BoxesIn),
        Grid seam => seam.Children.OfType<StackPanel>().SelectMany(s => s.Children.OfType<Border>()).SelectMany(BoxesIn),
        _ => [],
    };

    // The pointer in the edge strip beside a row that can be switched to: a HAND, so the strip does not show
    // the arrow every icon shows. Petre: "change bar activation pointer", "show something else; pointer for
    // over-the-icon". The arrow means "a window", the hand "go to this workspace". Not beside the current
    // row, whose switch would go nowhere (its RowTag carries none, see GroupRow).
    internal Cursor CursorAt(Point point, string? dockedEdge) =>
        GripAt(point.X, point.Y, ActualWidth, ActualHeight, dockedEdge) is not null ? Cursors.SizeWE
        // Arranging, a row or a header is something to pick up: the move cursor (the spec's "a grip and a move cursor").
        : OnArrangeSource(TranslatePoint(point, Root)) ? Cursors.SizeAll
        : EdgeRowAt(point, dockedEdge)?.Tag is RowTag { Switch: not null } ? Cursors.Hand
        : Cursors.Arrow;

    // The row the strip is lighting, by key, and the key of the row a strip press landed beside.
    string? edgeHoverKey;
    string? edgePressKey;

    // Keeps the row beside the strip lit by raising the row's own enter and leave. Called on every move and
    // on leaving the window (with a point outside it). A row the pointer has REALLY moved onto gets no
    // synthetic leave, since its own leave will follow when the pointer goes; WPF then raises the real
    // enter too, and the row's handlers are idempotent, so the two sources never fight.
    internal void EdgeHover(Point point, string? dockedEdge)
    {
        var row = EdgeRowAt(point, dockedEdge);
        var key = row?.Tag is RowTag tag ? tag.Key : null;
        if (key == edgeHoverKey) return;
        if (edgeHoverKey is { } old && RowContainer(old) is { IsMouseOver: false } left)
            left.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = MouseLeaveEvent });
        edgeHoverKey = key;
        row?.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = MouseEnterEvent });
    }

    internal void EdgePress(Point point, string? dockedEdge) =>
        edgePressKey = EdgeRowAt(point, dockedEdge)?.Tag is RowTag tag ? tag.Key : null;

    // A release in the strip beside the row its press was beside runs that row's switch. True when it did.
    internal bool EdgeRelease(Point point, string? dockedEdge)
    {
        var pressed = edgePressKey;
        edgePressKey = null;
        if (pressed is null || EdgeRowAt(point, dockedEdge)?.Tag is not RowTag { Switch: { } switchTo } tag || tag.Key != pressed) return false;
        var outcome = switchTo();
        if (ClickTrace.On) ClickTrace.Write($"edge-up group={tag.Key} ok={outcome.IsSuccess}{(outcome.IsFailure ? $" error={outcome.Error}" : "")}");
        Report(outcome);
        return true;
    }

    Grid? RowContainer(string key) =>
        RowBoxes().Select(b => (Grid)b.Child).FirstOrDefault(g => g.Tag is RowTag t && t.Key == key);

    // Cursor from GetCursorPos, NOT from the event's position: the event's position is measured
    // relative to a window this very method is moving and resizing, so the delta would shrink to
    // nothing as the window caught up. Identical trap to the middle-drag move above, and it is
    // worse here -- a left-edge resize moves Left AND Width at once.
    bool Resizing()
    {
        if (resizing is not { } grip) return false;

        NativeMethods.GetCursorPos(out var cursor);
        var dpi = VisualTreeHelper.GetDpi(this);
        var travelled = (cursor.X - grip.StartCursorX) / dpi.DpiScaleX;

        // Dragging the LEFT edge holds the right edge still: the width grows by what the cursor
        // travelled leftwards, and Left follows it. Dragging the right edge is the plain case,
        // Left untouched.
        var wanted = grip.Side == ResizeSide.Left ? grip.StartWidth - travelled : grip.StartWidth + travelled;
        var width = Math.Max(MinimumWidth, MonitorBounds(Left, Top) is { } work ? Math.Min(wanted, work.Right - work.Left) : wanted);

        ApplyWidth(width);
        // From the RESTING geometry, not from the live Left: clamping the width above means the
        // cursor can outrun the edge, and deriving Left from a value that has already been
        // clamped would drift the bar a little further on every move.
        if (grip.Side == ResizeSide.Left) Left = grip.StartLeft + (grip.StartWidth - width);

        // One line per move, only while a drag is on, so a "the resize does not follow me" report can be read
        // from the log: where the pointer went, what width that asked for, and what the window really did.
        if (ClickTrace.On && NativeMethods.GetWindowRect(new WindowInteropHelper(this).Handle, out var actual))
            ClickTrace.Write($"resize {grip.Side} docked={dockedEdge ?? "no"} cursor={cursor.X} travelled={travelled:F0} wanted={wanted:F0} width={width:F0} " +
                             $"window={actual.Left},{actual.Top} to {actual.Right},{actual.Bottom}");
        return true;
    }

    // The one place the bar stops being SizeToContent in the width axis. Height stays content-driven
    // -- rows wrap, and how tall that makes the bar is not something anyone wants to drag.
    //
    // BOTH lines matter and the order does too: assigning Width while SizeToContent still owns that
    // axis changes nothing, because the content recomputes it. Internal so #120's tests can drive a
    // resize through the same entry point the drag uses, rather than reproducing this pair and drifting
    // from it.
    //
    // Except docked: there the height is the strip's, the screen's full height, and handing it back to the
    // content made a docked bar collapse to its rows on every move of a width drag and spring back to full
    // height at each re-dock. Petre: "i'm trying to resize the bar and it's kinda jumpy, doesn't follow my
    // resize". Measured mid-drag, docked right: the bar 353x1400 px on a screen 2160 tall. DockTo set the
    // height Manual already, so docked only the width moves.
    internal void ApplyWidth(double width)
    {
        if (!Docked) SizeToContent = SizeToContent.Height;
        chosenWidth = width;
        Width = width;
    }

    // THE WIDTH SOMEBODY CHOSE, in DIPs (#396), kept apart from the window's live Width. ApplyWidth is the only writer:
    // a width drag, the stored width at startup, and the fit to a narrower screen. DockTo, Save and undocking read it.
    //
    // Why not the live Width: a docked bar's Width is the strip the shell granted, divided by the screen's scale, and
    // WPF rewrites Width whenever Windows resizes the window, a DPI change included. Across an RDP round trip at another
    // scaling the two disagreed, and every re-dock read the window's own size back as the width chosen. Measured on
    // Petre's machine, 2026-11-23, coming back to the 150% console from an RDP session at 225%: the bar docked at 316 px
    // (211 DIP), and half a second later at 474 px, because Width had become 316 DIP (the trace's "geometry:
    // width=316"); he dragged it back by hand. The round trip before left it at 429 px. Each wrong width was saved,
    // so the drift outlived the session. Read from here, the strip is always this width times the screen's scale, so it
    // follows the scaling and never drifts.
    //
    // Null until a width is chosen or the bar first docks (DockedWidth then keeps the content's width, which is what a
    // first dock with no width chosen has always used).
    double? chosenWidth;

    // The width to dock at, in DIPs: the chosen one, or, for a bar that never had one, what it measures now, kept from
    // then on so the re-docks that follow do not read it back from the window either.
    internal double DockedWidth() => chosenWidth ??= double.IsNaN(Width) ? ActualWidth : Width;

    void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (Resizing()) return;
        // A row being dragged in arrange mode owns every move until it is dropped (FloatingBar.ArrangeDrag.cs).
        if (ArrangeDragMoved(e)) return;
        // Only when nothing else owns the mouse, so the cursor cannot flip to a resize arrow in
        // the middle of dragging the bar across the screen.
        if (e.LeftButton != MouseButtonState.Pressed)
            Cursor = CursorAt(e.GetPosition(this), dockedEdge);
        // The docked edge strip lights the row beside it (see EdgeRowAt).
        EdgeHover(e.GetPosition(this), dockedEdge);
        if (MiddleDragging(e)) return;
        if (e.LeftButton != MouseButtonState.Pressed || dragStart is not { } start) return;
        var current = PointToScreen(e.GetPosition(this));
        // Back to the plain system threshold. It was tripled while rows were still drag handles,
        // to stop ordinary click jitter from being read as a drag; now that a press on a row
        // never starts a drag at all (see OnPreviewMouseLeftButtonDown), the only presses
        // reaching here are on surfaces that do nothing else -- so waiting twelve pixels before
        // the bar moves would be sluggishness bought for nothing.
        if (Math.Abs(current.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(current.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        dragStart = null;

        // Docked: its place is the edge, and moving a reserved strip would leave the reservation behind.
        // Undock to move it.
        if (Docked) return;

        // If the press landed on an icon Button, ButtonBase.OnMouseLeftButtonDown
        // already called CaptureMouse() on it (same mechanism WindowGroupsView.
        // SetupDragSource documents at length). Releasing that capture before
        // DragMove() lets its own native move-loop take clean, uncontested control of
        // the mouse, and -- just as importantly -- means that Button never receives
        // the MouseLeftButtonUp DragMove()'s loop consumes, so it never raises Click
        // for this press. That IS the desired split: press-and-drag moves the bar;
        // press-and-release-in-place still reaches the icon's Click normally.
        Mouse.Capture(null);
        // `moving` suppresses ReclaimTopmost for the duration. DragMove runs a NATIVE move
        // loop that pumps messages, so the 1s topmost timer does keep ticking inside it, and a
        // SetWindowPos landing mid-drag would be fighting that loop for the same window.
        moving = true;
        try
        {
            DragMove(); // blocks until the mouse button is released
        }
        finally
        {
            moving = false;
        }
        // A drag is the user choosing a new position, so snap it to any edge it came close to
        // and re-derive the growth anchor from where it actually landed -- otherwise the next
        // window to open would yank the bar back to the anchor it had before the drag.
        SnapToEdges();
        Save(); // only draggable while shown
    }

    // Petre: "make the drag possible with middleclick as well... middledrag."
    //
    // A third way to move the bar, and the least conditional of them: the middle button does
    // nothing else anywhere on this surface, so unlike a left press it needs no modifier and no
    // exclusion list. Grab anything -- an icon, a label, the frame -- and move.
    //
    // It cannot use DragMove(), which is why this exists at all rather than being three lines in
    // the handler above: DragMove drives Windows' own move loop, and that loop is defined in
    // terms of the LEFT button. Called with the left button up it throws outright.
    //
    // So the window is moved by hand, and the arithmetic has one trap in it. Cursor position is
    // taken from GetCursorPos, NOT from PointToScreen(e.GetPosition(this)): the latter is
    // measured relative to a window that this code is simultaneously moving, so the delta would
    // shrink to nothing as the window caught up with the cursor and the bar would refuse to
    // travel. GetCursorPos is absolute and has no such feedback.
    //
    // The whole drag is in PHYSICAL pixels, and the window is moved with SetWindowPos rather than by
    // writing Left/Top. A DIP is not a fixed place on the desktop once the monitors differ in scale:
    // this used to keep the press position in DIPs and divide the cursor's travel by the window's
    // CURRENT scale, so the moment the bar crossed from a 150% screen to a 100% one and WPF rescaled
    // it, the same DIPs meant a different pixel, the next write landed on the other screen, the scale
    // flipped back, and so on (measured: 7 to 81 flips per drag, the bar up to 1600 px from the
    // cursor). A pixel is the same place on every screen. MiddleDrag has the arithmetic, and why the
    // bar is placed from where on it the cursor took hold: the crossing resizes it (332 px to 221).
    Point? middleStart;   // cursor at press, physical pixels
    MiddleDrag.Grab middleGrab;
    bool middleDragging;

    bool MiddleDragging(MouseEventArgs e)
    {
        if (e.MiddleButton != MouseButtonState.Pressed || middleStart is not { } start) return false;
        if (Docked) return false; // docked bars do not move; see the left-drag path

        NativeMethods.GetCursorPos(out var cursor);
        if (!middleDragging)
        {
            if (Math.Abs(cursor.X - start.X) < SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(cursor.Y - start.Y) < SystemParameters.MinimumVerticalDragDistance) return false;
            middleDragging = true;
            // `moving` suppresses ReclaimTopmost, whose SetWindowPos would otherwise fight these
            // moves for the same window -- the same reason the left-drag path sets it.
            moving = true;
            // Capture so the moves keep arriving even if the pointer outruns the window, which
            // it does on a fast throw across a 4K screen.
            CaptureMouse();
        }

        MoveBarTo(cursor.X, cursor.Y);
        return true;
    }

    // The window's size is read FRESH on every move, not remembered from the press: the move that
    // carries the bar onto a screen of another scale makes Windows send WM_DPICHANGED, which WPF answers
    // by resizing the window. The next move then places the resized bar from its new size, and that
    // is what stops it sliding off the cursor; nothing else here touches the window, so the two do
    // not fight over it. Internal so a test can drive it without a real mouse.
    internal void MoveBarTo(int cursorX, int cursorY)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (!NativeMethods.GetWindowRect(hwnd, out var rect)) return;
        var (left, top) = MiddleDrag.Target(middleGrab, cursorX, cursorY, rect.Right - rect.Left, rect.Bottom - rect.Top);
        NativeMethods.SetWindowPos(hwnd, nint.Zero, left, top, 0, 0,
            NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
    }

    // Records where the cursor took hold of the bar. False when Windows will not give the window's
    // rectangle, which leaves no middle drag armed. Internal for the same reason as MoveBarTo.
    internal bool GrabBarAt(int cursorX, int cursorY)
    {
        middleStart = null;
        if (!NativeMethods.GetWindowRect(new WindowInteropHelper(this).Handle, out var rect)) return false;
        middleStart = new Point(cursorX, cursorY);
        middleGrab = MiddleDrag.Press(cursorX, cursorY, rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        return true;
    }

    void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Any other button takes the foreground from an open shell flyout just as the left one does, and the left
        // one says so in OnPreviewMouseLeftButtonDown (which is why it is left out here, so it is noted once). Without
        // this a middle drag (or a right or X press) closed the tray with the bar none the wiser: the arrow stayed
        // down, and the next left click was read as "the tray was open", so it only turned the arrow up.
        if (e.ChangedButton != MouseButton.Left) NoteBarPressed();

        // Any press on an icon hides its hover card straight away (see DismissHoverCard).
        DismissHoverCard(e.OriginalSource);

        if (e.ChangedButton != MouseButton.Middle) return;
        NativeMethods.GetCursorPos(out var cursor);
        GrabBarAt(cursor.X, cursor.Y);
    }

    void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle) return;
        middleStart = null;
        if (!middleDragging) return;
        middleDragging = false;
        ReleaseMouseCapture();
        // While `moving` is still set, so the rescale a settle can cause does not wake OnSizeChanged's
        // growth anchor, which still holds the edge from before the drag.
        SettleOnOneScreen();
        moving = false;
        // Same finish as a left-drag: the user has chosen a new position, so snap to any edge it
        // landed near and re-derive the growth anchor from where it ended up.
        SnapToEdges();
        Save();
    }

    // The screens as pixels with their scale, for SettleOnOneScreen. A property only so a test can describe
    // screens a test machine does not have.
    internal Func<IReadOnlyList<MiddleDrag.Screen>> ScreensOf { get; set; } = () =>
    {
        var screens = new List<MiddleDrag.Screen>();
        NativeMethods.EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref NativeMethods.RECT _, nint _) =>
        {
            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (NativeMethods.GetMonitorInfo(monitor, ref info))
            {
                NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpi, out _);
                screens.Add(new(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom, (int)dpi));
            }
            return true;
        }, 0);
        return screens;
    };

    // A bar dropped across the border between screens of different scale goes wholly onto the one holding
    // most of it (MiddleDrag.Settle has why), in pixels, BEFORE SnapToEdges and Save: both pick the screen
    // from the bar's top-left corner in DIPs, so left straddling they would snap to the wrong screen's edges
    // and store a position that the readjustment after a change of scale clamps onto the corner's screen
    // (that clamp, in PositionFrom, is what moved the owner's bar; SnapToEdges only snaps within 20 DIPs of an
    // edge and never clamps). Wholly on one screen, the corner's screen IS the bar's screen and both are right.
    //
    // Twice at most: moving the bar fully onto a screen of another scale makes Windows rescale it, and the
    // rescaled bar may overhang again. Windows sends the rescale inside SetWindowPos and WPF answers it on the
    // spot, so the second pass sees the new size.
    internal void SettleOnOneScreen()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var moved = false;
        for (var pass = 0; pass < 2; pass++)
        {
            if (!NativeMethods.GetWindowRect(hwnd, out var rect)) break;
            if (MiddleDrag.Settle(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top, ScreensOf()) is not { } at) break;
            NativeMethods.SetWindowPos(hwnd, nint.Zero, at.Left, at.Top, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            moved = true;
        }
        // Settles any resize now, while the caller still has `moving` set, so ActualWidth is the bar's new width
        // when SnapToEdges derives the growth anchor from it.
        if (moved) UpdateLayout();
    }

    bool moving;

    // Petre's screenshot: EVERY row rendered twice (GEPHA / Sparrow / Main / Unplaced,
    // then all four again). RebuildCore below clears Rows.Children at its top and adds the
    // new rows at its bottom, and four separate facts conspire to make that gap re-entrant:
    //
    //   1. WindowMonitor hooks with WINEVENT_OUTOFCONTEXT, so its callbacks arrive on THIS
    //      thread while messages are being pumped.
    //   2. WorkspaceManager.stateChanged is a plain Rx Subject: OnNext runs subscribers
    //      synchronously, inline, on the caller's thread.
    //   3. The subscription above uses Dispatcher.Invoke, which does NOT queue when the
    //      caller is already on the dispatcher thread -- it runs the delegate immediately.
    //   4. manager.WindowsByWorkspace() makes virtual-desktop COM calls, and COM calls on
    //      an STA thread PUMP THE MESSAGE QUEUE.
    //
    // So a window appearing or vanishing during the query re-entered Rebuild: the nested
    // call cleared an already-empty panel, added its rows and returned, after which the
    // outer call appended its own rows underneath. Doubled until the next clean pulse
    // repaired it -- which is why it looked transient and healed itself.
    //
    // Pinned by FloatingBarRebuildTests in Deskbar.Windows.Tests.
    bool rebuilding;
    bool rebuildRequested;

    // A seam for the tests and nothing else (task c1640d1f): run inside RebuildCore at the last point before the new
    // rows replace the old ones, where a message pumped by a COM call could last have let WPF draw a frame. A test
    // looks at the bar from here to see what such a frame would have shown (FloatingBarRebuildTests).
    internal Action? WhileRebuilding { get; set; }

    void Rebuild()
    {
        // A pulse that arrives mid-rebuild is remembered, not executed: letting it run now
        // is precisely the doubling bug.
        if (rebuilding)
        {
            rebuildRequested = true;
            return;
        }

        // Petre: "sometimes, quite often, i'm clicking another workspace and it doesn't take me
        // there... i need to click twice, not always."
        //
        // Rebuilding throws away every row and builds new ones, so a rebuild that lands between
        // a press and its release destroys the very Button that was pressed -- and a Button that
        // no longer exists never raises Click. The press is simply lost, and the second click
        // works because nothing happens to interrupt it.
        //
        // It became likely enough to notice once the icons started re-sorting by z-order, which
        // makes almost any change of focus a reason to rebuild -- and clicking the bar changes
        // focus. The mechanism was always there; nothing pulsed often enough to expose it.
        //
        // So a rebuild is postponed while a mouse button is down over the bar, and flushed on
        // release. Deferring is safe in a way that skipping would not be: the same
        // rebuildRequested flag the re-entrancy guard uses already means "there is news to serve
        // later", and the release path below serves it.
        // ...over the bar or over a screen strip, whose tabs a rebuild throws away just the same
        // (FloatingBar.Strips.cs). The strip's release serves the deferred pulse, as the bar's does.
        if (Mouse.LeftButton == MouseButtonState.Pressed && (IsMouseOver || PointerOnStrip()))
        {
            // Traced so a redraw that waits here shows up (see FloatingBar.MinimizeTrace.cs).
            if (ClickTrace.On) ClickTrace.Write("rebuild deferred: button down over the bar");
            rebuildRequested = true;
            return;
        }

        // ...and while a ROW IS BEING DRAGGED in arrange mode (FloatingBar.ArrangeDrag.cs), from its press to its drop or
        // cancel. The guard above cannot be trusted with it: the drag holds the mouse captured, and the pointer may be
        // anywhere, off the bar included, while the rows it is measured against must stay the rows it was measured
        // against. The drop, or the cancel, serves the deferred pulse. The drop runs from the dispatcher queue after the
        // release (ArrangeRelease), and the rows stay as they were until it has run.
        // A task line's drag (FloatingBar.TaskDrag.cs) holds the rebuild back the same way: the line it measures against
        // must stay the line it was measured against, and its drop serves the deferred pulse.
        if (arrangeDrag is not null || arrangeDropQueued || TaskDragInFlight)
        {
            if (ClickTrace.On) ClickTrace.Write("rebuild deferred: arrange drag in flight");
            rebuildRequested = true;
            return;
        }

        // ...and the same deferral while a WINDOW IS BEING DRAGGED between rows (#147). Petre:
        // "blinking when dragging icons, blinking and resetting of the title at the bottom".
        //
        // The guard above cannot cover this, and the reason is the whole point: a drag runs inside
        // DoDragDrop's modal OLE loop, which takes the mouse away from WPF. Both conditions that
        // guard reads are then stale -- Mouse.LeftButton and IsMouseOver are whatever WPF last saw
        // before OLE took over -- so a window event arriving mid-drag tore every row down and built
        // new ones under the pointer. That is the blink.
        //
        // It is also the footer reset, from the same teardown: destroyed containers raise DragLeave,
        // whose handler calls ClearInfo, so the "→ move to Work, screen 2" readout snapped back to
        // the gesture hint while the drag was still in flight. And the drop highlight went with it,
        // since the container that was painted no longer existed.
        //
        // draggingWindow is set and cleared by the drag source's own callbacks, which is a fact the
        // OLE loop cannot make stale: they are raised by the loop starting and finishing, not read
        // from an input device it owns. onDragFinished serves the deferred pulse, because a drag has
        // no mouse-up to flush from.
        if (draggingWindow)
        {
            // The measurement #147 asked for, and it costs one line. Every rebuild this guard swallows
            // is one blink that used to happen, so the COUNT is the size of the bug -- and the two
            // values printed are the old guard's own conditions, read during a real drag. They name
            // which one was misreading: `mouse=Released` means the OLE loop had taken the button state
            // away from WPF, `over=False` means it had taken the hit test. Reasoning could not settle
            // that; a trace of one slow drag does.
            if (ClickTrace.On) ClickTrace.Write($"rebuild deferred: drag in flight (mouse={Mouse.LeftButton} over={IsMouseOver})");
            rebuildRequested = true;
            return;
        }

        // ...and the same deferral while a CONTEXT MENU is open (#77). Petre: the colour submenu
        // "sometimes disappears before the mouse can reach it".
        //
        // Same mechanism as the lost click, one layer up. A ContextMenu is positioned against a
        // PLACEMENT TARGET -- the row it was opened on -- and a rebuild throws every row away. WPF
        // closes a menu whose target has left the tree, so any window event arriving while someone
        // reads the menu shuts it, and the bar rebuilds on every window event. "Sometimes" is
        // exactly what that looks like from the outside: it depends on whether anything happened
        // to open, close or retitle a window in the second you were deciding.
        //
        // Deferred rather than skipped, and flushed when the menu closes -- the same
        // rebuildRequested flag the other two guards use.
        if (openMenu?.IsOpen == true)
        {
            rebuildRequested = true;
            return;
        }

        // ...and while a TASK LINE'S TITLE IS BEING EDITED in place (FloatingBar.TaskEdit.cs; review of db2b993..fa395f8,
        // Critical 1). TaskListMustWait already holds the list's PAINT back for the editor, but a rebuild that ran anyway
        // ended by painting the list, which waited and set rebuildRequested, which queued another rebuild, without end:
        // measured, no Input tick ran in two seconds. So the rebuild waits too, and EndTaskEdit serves it.
        if (editingTask is not null)
        {
            rebuildRequested = true;
            return;
        }

        // Stage 2, and the one this bug keeps coming back to: a rebuild that runs BETWEEN a press
        // and its release destroys the pressed Button, and a Button that no longer exists raises
        // no Click. The deferral above is supposed to make that impossible while a button is down
        // over the bar -- so a line here with pressed=True is the smoking gun, and its absence
        // rules the mechanism out rather than leaving it suspected for a fourth time.
        if (ClickTrace.On && Mouse.LeftButton == MouseButtonState.Pressed)
            ClickTrace.Write($"REBUILD WHILE PRESSED mouseOver={IsMouseOver}");

        rebuilding = true;
        var clock = ClickTrace.On ? System.Diagnostics.Stopwatch.StartNew() : null;
        StartPhases();
        try
        {
            RebuildCore();
            Phase("finish");
        }
        // WINDOWS REFUSED A WINDOW mid-rebuild (task c1e6c1ae; RefusedWindow has the incident). Caught HERE and not only
        // by the app's dispatcher handler, because a rebuild often runs inside an Rx subscription (the manager's
        // StateChanged, the 01:54 crash), and an exception leaving an Rx observer ends that subscription for good even
        // if the dispatcher handler then lets the app live: the bar would never hear of a change again. The rows may be
        // half replaced; the next pulse rebuilds them whole. Only a refusal the app can live through, as everywhere.
        catch (Exception refused) when (Deskbar.Windows.Diagnostics.RefusedWindow.Survivable(refused))
        {
            ClickTrace.Write($"rebuild: Windows refused a window, the next pulse tries again ({refused.Message})");
            // Most likely a window class name on the processor this thread ran on: balanced before that next pulse
            // (ClassNameSlots, task c5e9b17f).
            Deskbar.Windows.Recovery.ClassNameSlots.BalanceSoon();
        }
        finally
        {
            rebuilding = false;
            // How long the UI thread was NOT available, which is the other half of #51: a dialog
            // whose frame is up and whose contents are missing is a dialog waiting for this. Only
            // the slow ones are logged -- a rebuild is COM-heavy (one DesktopOf per known window)
            // and there are many, so logging every one would bury the interesting ones.
            if (clock is { } elapsed && elapsed.ElapsedMilliseconds >= 150)
                ClickTrace.Write($"rebuild took {elapsed.ElapsedMilliseconds}ms " +
                                 $"(query {lastQueryMs}ms, draw {elapsed.ElapsedMilliseconds - lastQueryMs}ms){SlowPhases()}");
            StopPhases();
        }

        // The task list borrows the rows' workspace names and colours, which this rebuild has just refreshed, and
        // skips any pulse that arrived while it ran, so it is painted here, once the rebuild is over and never inside
        // it (FloatingBar.TaskList.cs). A no-op when nothing it shows has changed.
        PaintTaskList();

        // The suppressed pulse still carried real news (a window opened, closed or moved),
        // so serve it -- but via BeginInvoke rather than a synchronous loop. Queuing hands
        // the message pump a turn between passes, so a title-rewriting browser cannot spin
        // the UI thread in back-to-back COM-heavy rebuilds.
        if (!rebuildRequested) return;
        rebuildRequested = false;
        Dispatcher.BeginInvoke(new Action(() => { if (RebuildWanted) Rebuild(); }));
    }

    // The last overview drawn, kept so a RE-LAYOUT can happen without asking the OS anything (#120).
    //
    // The query is what a rebuild costs, and it is not close: measured on Petre's machine, one
    // rebuild is 160-240ms, and WindowsByWorkspace makes a DesktopOf COM call per known window --
    // about thirty-five of them. A drag delivers mouse moves at 60 to 125 a second, so "rebuild on
    // every resize step" is not a slower version of this fix, it is a different and worse feature.
    //
    // Nothing about the WINDOWS changes while you drag the bar's edge. Only how they are laid out
    // does, and that is entirely a function of the width -- so the rows can be redrawn from the
    // overview already in hand.
    Core.Overview.Overview? lastOverview;

    // How long the last query took, and how long it did not have to take, for the rebuild timing
    // line below. Split out because "a rebuild is slow" is not actionable while "the query is 190ms
    // of the 200" is.
    long lastQueryMs;

    Result<Core.Overview.Overview> OverviewFor(bool fresh)
    {
        if (!fresh && lastOverview is { } cached)
        {
            lastQueryMs = 0;
            return cached;
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var overview = manager.WindowsByWorkspace().Tap(o => lastOverview = o).Tap(DumpMinimized);
        lastQueryMs = clock.ElapsedMilliseconds;
        return overview;
    }

    // #120. Petre: "when resizing the floating window in width, icons should immediately flow to the
    // second row, instead of waiting for the resize to finish and then do it, so i can determine the
    // correct width."
    //
    // The same draw as a rebuild, from the overview already held, and it exists as a separate entry
    // point because of the ONE guard it has to skip. Rebuild() defers while the left button is down
    // over the bar (#48: a rebuild between a press and its release destroys the pressed Button, which
    // then raises no Click) -- and a resize drag holds that button down for its whole length, so a
    // rebuild request would be postponed to exactly the moment this feature exists to pre-empt.
    //
    // Skipping it is safe HERE and only here, because a resize press lands on the grip rather than on
    // a row: pressedRowKey is null, so there is no pending Click to destroy. That is checked rather
    // than assumed, so a width change from anywhere else still stands down for a real press.
    void Relayout()
    {
        if (lastOverview is null) return;          // nothing drawn yet; the first rebuild will do it
        if (pressedRowKey is not null) return;     // a row press is pending -- leave its Button alone
        if (openMenu?.IsOpen == true) return;      // #77: a rebuild closes a menu whose row it destroys
        // An arrange drag holds the rows it measures against (FloatingBar.ArrangeDrag.cs); the full rebuild its drop
        // serves redraws at the new width too.
        if (arrangeDrag is not null)
        {
            rebuildRequested = true;
            return;
        }
        if (rebuilding)
        {
            rebuildRequested = true;
            return;
        }

        rebuilding = true;
        try
        {
            RebuildCore(fresh: false);
        }
        finally
        {
            rebuilding = false;
        }
        // ...and the task list after it, as Rebuild does.
        PaintTaskList();
    }

    void RebuildCore(bool fresh = true)
    {
        // The text built once and kept (clock, now playing, readout) takes the current text size here;
        // everything rebuilt below reads it as it is drawn (FloatingBar.TextSize.cs).
        ApplyTextSize();
        MinimizeButton.Visibility = AcrossSeam ? Visibility.Collapsed : Visibility.Visible;
        // The strip, the pins and the now-playing line keep everything off the seam while docked across it.
        LayOutBottomForSeam();
        // BEFORE anything is cleared, and the other half of the same rule: the back button reads
        // the MRU rather than the overview, so a failed query (a transient desktop-enumeration
        // failure, for instance while Explorer restarts) must not also leave the button pointing at a
        // workspace we have since left.
        RefreshBackButton();
        // Same fact, same moment, same source (#155). The trail and the back button must never
        // disagree about where "back" is, and the only way to guarantee that is to derive both from
        // one reading of the MRU on one rebuild.
        RefreshHistoryTrail();
        Phase("prepare");

        // THE QUERY RUNS BEFORE THE OLD ROWS ARE TOUCHED. It used to run after the clear, so a failed
        // query left an empty bar: no rows and no header (the header is placed by TakeBarCommands inside the
        // build below), while the stats strip stayed. A query that fails now changes nothing: the rows, the
        // header, the lists and the bookkeeping stay exactly as they were, and the next rebuild that works
        // redraws them. The query may pump messages (see `rebuilding`), which is fine: the guard holds
        // across the whole method, and nothing has been cleared yet for a nested call to trip over.
        var queried = OverviewFor(fresh);
        Phase("query");
        if (queried.IsFailure)
        {
            if (ClickTrace.On) ClickTrace.Write($"rebuild kept the old rows: overview query failed: {queried.Error}");
            return;
        }

        // The window list on the screens and the bar behind its taskbar button: only the strips are filled, the
        // bar's own rows wait for ShowBar's rebuild (FloatingBar.Strips.cs). Still inside this rebuild's guard.
        // Not on a relayout (`fresh` false), for the reason given where the full rebuild fills them below.
        if (StripsAlone)
        {
            if (fresh) FillStripsAlone(queried.Value);
            // The strips' frost (FloatingBar.StripFrost.cs) rides on the bar's frost check, which a full rebuild
            // schedules through ApplySurfaceSetting below. A minimized bar never gets there and has no moves of its
            // own, so without this a new strip, or Settings' see-through box or blur slider, would wait for the
            // one-minute watch.
            ScheduleFrost();
            return;
        }

        // Where every row and icon is NOW, before they are thrown away, so the new ones can glide from there
        // when this rebuild expands or collapses a row (FloatingBar.Motion.cs). Only a rebuild that draws
        // takes one: a skipped rebuild moves nothing, so there is nothing to glide.
        var before = TakeLayoutSnapshot();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, () => GlideIfExpansionChanged(before));
        // THE OLD ROWS STAY ON SHOW UNTIL THE NEW ONES ARE BUILT (task c1640d1f, Petre: "selecting a window flashes the
        // entire bar so that everything blinks"). Rows and CurrentList used to be cleared right here, and the build
        // below reaches other processes before it adds anything back: the focus rings (a ring's frame is a window,
        // pinned to every desktop through the virtual-desktop COM API), the sound and tab activity, the taskbar pins,
        // the strips. A COM call on this STA thread pumps messages, and one of them can be WPF's own render, which then
        // drew the bar with no rows, no header and no pinned apps. Measured with a screen probe on his docked bar: about
        // 140 ms of bare frost on a switch to another window, then the rows again. So the panels are swapped in one
        // step at the end (see SwapInRows), and the header with them (see headerSlot).
        //
        // The bookkeeping below is still forgotten here, at the top: it only paints the rows, and the rows it points at
        // are the ones being replaced. A frame drawn mid-build shows the old rows with their paint as it stands.
        headerDropTargets.Clear();    // re-registered by every row as it is built (see GroupRow)
        ForgetArrangeTargets();       // ...and so are the rows an arrange drag picks up and aims at (FloatingBar.ArrangeDrag.cs)
        ForgetAgingIcons();           // the aging overlays belong to the rows about to be replaced
        ForgetDrawnFades();           // ...and the fade each workspace row was drawn at (FloatingBar.Recency.cs)
        ForgetWindowFits();          // ...and the maximized and tile badges (FloatingBar.WindowState.cs)
        ForgetWorkspaceTimes();       // ...and so do the captions' time marks
        ForgetWorkspaceAccents();     // ...and the rows' colours, kept for the task list (FloatingBar.Tasks.cs)
        // The rows these pointed at have just been thrown away, so every entry is now a Border
        // that is no longer in the tree. Repopulated as the new rows are built.
        rowRings.Clear();
        iconRings.Clear();
        monitorLines.Clear();
        currentRow = null;
        ClearInfo();

        // A geometry dump once the layout has settled, behind the trace marker and only when it differs
        // from the last one (see DumpRowGeometry).
        if (ClickTrace.On)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, DumpRowGeometry);
        queried.Tap(overview =>
        {
            if (ClickTrace.On) DumpBands(overview);
            // The windows in front on a screen other than their row's active or landing window, for the quieter
            // marker (FrontsElsewhere, FloatingBar.Marker.cs), worked out before any icon below is built.
            frontsElsewhere = FrontsElsewhere.Of(overview);
            // ...and the same windows' outlines on the screen itself, with the focused one (FloatingBar.FocusRing.cs).
            ShowFocusRings(overview);
            // ...and the band behind the rows, see-through or flat as Settings says (FloatingBar.Surface.cs).
            ApplySurfaceSetting();
            // The blink runs only while some row is asking (FloatingBar.Asking.cs).
            SyncAsking(overview);

            // Tab counts and the sound ring (FloatingBar.Activity.cs): which windows are sounding is worked out
            // here, before any icon below is built, so every icon and pin of this rebuild agrees about it.
            NoteActivity(overview);
            Phase("activity");

            // The dock line's markers: which taskbar pins have a window here, and which only elsewhere
            // (FloatingBar.Pins.cs). Its buttons are not rebuilt, only repainted.
            PaintPins(overview);
            Phase("pins");

            // A window whose desktop cannot be found is in the Unplaced row, and the commonest reason is that it
            // has just closed and its close event never arrived (Petre: "i closed youtube music and it kept
            // lingering"). So ask the manager to drop the dead ones now rather than at the 5s sweep. Posted, not
            // run inline: dropping a window pulses a rebuild, and this is the middle of one.
            if (overview.OtherDesktops.Any(d => d.DesktopId == Guid.Empty && d.Windows.Count > 0))
                Dispatcher.BeginInvoke(manager.DropDeadWindows);

            var allRows = overview.Pinned
                .Concat(overview.Workspaces.SelectMany(w => w.Running))
                .Concat(overview.OtherDesktops.SelectMany(d => d.Windows))
                .ToList();

            // Rank -> display number: the bar's lanes, one per screen, in reading order, and #89's drop
            // targeting. The ranks come from the overview, which numbers EVERY attached screen in reading
            // order (OverviewBuilder), so a screen with no windows keeps its lane. A window can only report
            // the rank of a screen it is on, though, so an idle screen is filled in from Overview.Screens
            // at the same position the builder gave it: its index in MonitorArrangement.ReadingOrder.
            // Without that, all windows on the right screen meant one lane, and the right screen's icons
            // started at the row's left edge (Petre: "beeper is on the right screen, workspace shows on
            // the left"). With no screen layout (compatibility mode, the older tests) only the windows'
            // own ranks are known, which is what this was before.
            var fromWindows = allRows
                .Where(r => r.Monitor.HasValue && r.MonitorRank.HasValue)
                .GroupBy(r => r.MonitorRank!.Value)
                .ToDictionary(g => g.Key, g => g.First().Monitor!.Value);
            var fromScreens = overview.Screens is { Count: > 0 } screens
                ? MonitorArrangement.ReadingOrder(screens).Select((monitor, rank) => (Monitor: monitor, Rank: rank))
                : [];
            monitorByRank = fromScreens
                .Where(s => !fromWindows.ContainsKey(s.Rank))
                .Select(s => KeyValuePair.Create(s.Rank, s.Monitor))
                .Concat(fromWindows)
                .ToDictionary(x => x.Key, x => x.Value);

            // Lanes and markers are decided ONCE per rebuild, across every row, so the whole bar agrees:
            // deciding per row would let a workspace whose windows share a screen drop its lanes while its
            // neighbour kept them, which reads as a rendering fault. A machine with one display needs no
            // marker at all: there is no "which monitor" to answer.
            // Two or more attached screens always get them, even when every window happens to sit on one
            // screen: dropping them then is what put a right-screen window at the left of its row.
            showMonitorMarkers = monitorByRank.Values
                .Concat(allRows.Where(r => r.Monitor.HasValue).Select(r => r.Monitor!.Value))
                .Distinct()
                .Skip(1)
                .Any();

            // Task 11 fix round 5 (Petre: "the rows are indistinguishable... i want to
            // tell which workspace i'm going to"): build the rows into a list first
            // (rather than adding straight to Rows.Children) so a hairline Separator
            // can be interleaved BETWEEN them below -- none before the first row, none
            // trailing after the last.
            var groupRows = new List<UIElement>();

            // Task 12: rendered UNCONDITIONALLY, empty or not. Dropping a window here is
            // the only way to pin one from the bar, so the old `Pinned.Count > 0` guard
            // was self-defeating: with nothing pinned there was no row, with no row there
            // was no drop target, and so the first window could never be pinned. Exactly
            // the trap fix round 6 removed for empty workspaces, whose labels are likewise
            // kept as legitimate targets rather than hidden as dead chrome.
            //
            // NO visual label at all now. Petre: "remove the pin icon and have those buttons at the
            // right." The caption cell holds the bar's two commands instead, and the row is still
            // the pinned one to everything that matters: the icon tooltips say "Pinned · window
            // title", the drop readout says "move to Pinned", and the container carries both its
            // RowTag and an accessible name of "Pinned".
            // Kept for the current workspace's titled list, which shows the pinned windows too (see
            // GroupRow). Set before any row is built, every rebuild, so it can never describe an older
            // overview than the rows being drawn from it.
            pinnedNow = overview.Pinned;

            // The pinned workspaces' and the previous workspace's items, worked out once for this rebuild: the titled
            // list ends with them (GroupRow) and the taskbar buttons follow them (below). Set before any row is
            // built, for the reason pinnedNow is.
            jumpsNow = (overview, JumpsFor(overview));

            // The workspace (or unnamed desktop) you are on: whose windows the titled list shows.
            var liveTarget = overview.Workspaces.FirstOrDefault(w => w.IsCurrent)?.Workspace.Id
                ?? overview.OtherDesktops.FirstOrDefault(d => d.IsCurrent && d.DesktopId != Guid.Empty)?.DesktopId;
            liveListTarget = liveTarget;
            // The header's tiling button follows the workspace you are on (FloatingBar.Tiling.cs).
            UpdateTileButtons(overview.Workspaces.FirstOrDefault(w => w.IsCurrent)?.Workspace);

            // WHICH ROWS ARE EXPANDED, when rows expand (AppState.ExpandCurrentWorkspace): the current one,
            // plus, while the pointer is over the bar, every row that has been expanded since it arrived.
            // Petre: "when i activate a workspace and the active windows show under it, i want to hold the
            // position of everything until i leave the floating window", "so things aren't jumping under
            // me", and then exactly how: "clicking the workspace expands it below its current position but
            // keeps the position of the top, until i leave the floating window".
            //
            // So a click expands the clicked row AT ONCE, growing downward from where its top already is, and
            // the row that was expanded before stays expanded rather than collapsing: if it is above, its
            // collapse would pull the clicked row up under the pointer. Nothing above the pointer changes
            // height while it is on the bar. Leaving the bar (ReleaseHeldRows) collapses everything but the
            // current workspace in one step. A held workspace that has since gone away is simply not drawn.
            if (hoveringBar && liveTarget is { } live) heldExpanded.Add(live);
            var expanded = hoveringBar
                ? heldExpanded.ToHashSet()
                : liveTarget is { } only ? [only] : new HashSet<Guid>();
            bool Expanded(Guid id) => manager.State.ExpandCurrentWorkspace && expanded.Contains(id);
            NoteExpansion(manager.State.ExpandCurrentWorkspace ? expanded : []);

            // The current workspace's lane colour and the bright version of it, filled in while its row is
            // built (WorkspaceRow), for the titled list at the bottom.
            Brush? currentTint = null;
            Brush? currentAccent = null;

            // Where the header goes in the new pinned row, filled at the swap (see SwapInRows).
            var headerSlot = new Border();

            groupRows.Add(GroupRow(visualLabel: "", groupLabel: "Pinned", isCurrent: false, switchTo: null,
                    groupKey: DraggedWindow.PinnedGroupKey,
                    // The screen is honoured here now, and it has to be: with #108 the pinned row draws
                    // halves that answer, so its DragOver readout says "→ move to Pinned, screen 2" and a
                    // drop that pinned the window and ignored the screen would be the bar promising
                    // something it does not do. Pinning and which screen a window sits on are
                    // independent facts, so a drop aimed at a half states both.
                    onDrop: (h, screen) => Report(manager.PinWindow(h)
                        .Bind(() => screen is { } s ? manager.MoveWindowToMonitor(h, s) : Result.Success())),
                    overview.Pinned,
                    // #109: shorter than a workspace row, since it holds a window or two.
                    pinned: true,
                    // The bar's own two buttons, which is what this cell holds instead of the pin
                    // glyph. Taken rather than built: see TakeBarCommands. Not taken yet, though: the
                    // cell gets an empty slot, and the header moves into it only at the swap, so until
                    // then it stays in the old pinned row, on show (see SwapInRows).
                    captionContent: headerSlot));

            // Fix round 6 (Petre, screenshot showing ONE "Sparrow" row: "it does follow
            // across every workspace, but not showw all workspace tabs"). The original
            // design ("unbound desktops excluded -- it is a workspace bar", empty
            // workspaces skipped) collapsed to a single row on his machine because most
            // of his windows live on the unbound "Main" desktop. Superseded, spec
            // amended: EVERY workspace gets a row -- an empty one is just its label,
            // which since round 5 is a click-to-switch button, so it's a legitimate
            // switch target rather than dead chrome.
            // Members of a group are drawn together (#84), which means the
            // flat list is walked once and a whole group is emitted when its first member is
            // reached. Everything after that member is skipped, so a group whose members are not
            // contiguous in the list still comes out as one box.
            //
            // Order is otherwise untouched: a workspace's position still drives its lane colour
            // (WorkspacePalette by index), so this re-SEQUENCES rows without renumbering them.
            // Grouping a workspace moves where it is drawn, not what colour it is.
            var state = manager.State;
            var byGroup = overview.Workspaces.ToLookup(g => g.Workspace.GroupId);

            // The position a group takes its colour from when it has none of its own, which the state
            // answers so the switcher cannot disagree with the bar about it (AppState.ColourSlotOf).
            // Indexing State.Workspaces rather than the overview is the same number: the overview
            // builds one row per workspace, in list order.
            int ColourSlotOf(Core.Domain.Group group) => state.ColourSlotOf(group);

            // Which bookmark chips each workspace row shows (FloatingBar.Bookmarks.cs): one reading of the windows and
            // the open app ids for this whole rebuild, asked once per row in WorkspaceRow below.
            var showingBookmarks = ShowingBookmarks();

            // Petre: "make the children more apparent, maybe group them together with an outline
            // or a ring."
            //
            // So a group is drawn as ONE thing: its members go inside a single outlined box, in the
            // group's colour. (This was written when a group had a parent workspace; child workspaces
            // are gone and the box stayed.) The indent and the spine say "this row is a member"; the
            // outline says "these rows belong together", which is the question a glance
            // actually asks -- and it is the only one of the three that cannot be answered by
            // looking at a single row.
            //
            // Built per family and wrapped afterwards, rather than appended one row at a time,
            // because an outline has to be drawn around a set that already exists.
            // `group` is the group this row belongs to, or null for a row that stands on its own.
            // Everything a row inherits from its group (colour, box, name) is decided from it.
            // `boxed` says the group around this row is drawn as a box, which is where the lane tint
            // then lives: the box paints it once behind the whole group instead of every member
            // painting the same colour separately (#91). Two coats of a translucent tint make a
            // member's row darker than the box it sits in, which is the surface saying "different"
            // about rows that are the same.
            UIElement WorkspaceRow(WorkspaceGroup g, Core.Domain.Group? group, bool boxed = false)
            {
                // Recorded so ApplyCandidate can restore the white ring here when the amber
                // one moves away, without needing another overview query to ask again.
                if (g.IsCurrent) currentRow = g.Workspace.Id;

                // The row's colour, its palette slot and its own list position, worked out by RowColour
                // (FloatingBar.Strips.cs), which the screen strips' name tag also asks, so the two cannot disagree.
                var (colour, colourSlot, ownSlot) = RowColour(overview, g, group);

                // The current workspace's colour, for the titled list at the bottom of the bar (see where it is
                // built below), which wears the colour of the row it lists, shade included.
                if (g.Workspace.Id == liveTarget) currentTint = LaneTint(colour, colourSlot);
                // ...and the bright version of that colour for the bar down the list's side (see ListSpine).
                if (g.Workspace.Id == liveTarget) currentAccent = ListSpine(colour, colourSlot);
                // ...and the row's rail colour, for the task list (FloatingBar.Tasks.cs), so a task's line and the
                // row of the workspace it belongs to are one colour.
                NoteWorkspaceAccent(g.Workspace.Id, LaneAccent(colour, colourSlot >= 0 ? colourSlot : ownSlot));

                // Every member of a group is drawn as nested, indented under the group's header: the
                // group's name carries what a parent row would otherwise have said.
                var nested = group is not null;

                // How long since a window here was used, as a step from 0 (fresh) to 16 (idle), which fades this
                // row's rail, tint and name below and its icons in Aged (FloatingBar.Recency.cs). 0 on the row you
                // are on. Noted, so the aging timer can tell when the step has moved and the row needs redrawing.
                var fadeStep = NoteFade(g);
                var slot = colourSlot >= 0 ? colourSlot : ownSlot;

                // The name, plainly. The ↳ prefix that was here first is gone: Petre asked for "a
                // better representation that it's a child", and a glyph inside a label that already
                // sits in a narrow gutter is the weakest place to put it. The spine, the shared
                // colour, the indent and the group outline all say it around the row instead.
                var built = GroupRow(
                    g.Workspace.Name,
                    g.Workspace.Name, g.IsCurrent,
                    switchTo: () => manager.Switch(g.Workspace.Id),
                    groupKey: DraggedWindow.WorkspaceGroupKey(g.Workspace.Id),
                    // The screen comes from WHERE in the row it was dropped (#89), and null means
                    // the row had no split to aim at, which is the workspace-only move it always was.
                    onDrop: (h, screen) => Report(manager.AssignWindow(h, g.Workspace.Id, screen)),
                    // As they are, expanded or not (see "THE LINES of an expanded row").
                    g.Running,
                    // ACCENT RAIL style ("try b"): only the workspace you are ON is tinted; every other row
                    // sits on the bar's own dark background, and its colour is the rail down its left edge.
                    // That keeps a bar of fifteen rows calm, and makes the current one the only coloured
                    // block on it. Every member still wears the GROUP's colour rather than its own, since
                    // colour is what groups things here.
                    //
                    // ...and, since recent workspaces keep their colour (FloatingBar.Recency.cs), every workspace row
                    // stands on a PLATE: an opaque patch of the bar's base over the see-through band, with the tint mixed
                    // in (the current row's full one, a third of it on a row used lately), wearing away as the row fades
                    // until an idle row stands on the band itself and the desktop shows faintly through.
                    tint: Plate(colour, slot, fadeStep, g.IsCurrent),
                    rowKey: g.Workspace.Id,
                    // The stored fold; GroupRow decides whether the row is drawn folded right now.
                    folded: g.Workspace.Folded,
                    // A pin beside the name for a pinned workspace (FloatingBar.WorkspaceJumps.cs).
                    pinnedWorkspace: g.Workspace.Pinned,
                    nested: nested,
                    // The rail: bright on the current workspace (and on an expanded row, which is the titled
                    // list and the louder fact), the accent everywhere else, faded with the row's age: grey and faint
                    // on a workspace left alone (Petre: "let's also fade the rails on the left, so i don't get tempted
                    // to look at them"). At step 0 FadedAccent is LaneAccent's colour exactly.
                    spine: g.IsCurrent || Expanded(g.Workspace.Id)
                        ? ListSpine(colour, slot)
                        : FadedAccent(colour, slot, fadeStep),
                    fadeStep: fadeStep,
                    titledList: Expanded(g.Workspace.Id),
                    asking: g.WantsAttention,
                    // The tile mark after the name, on every tiled row and not only the one you are on (Tiling.cs).
                    // TilingGate.Acts, the Tiler's own test, so a workspace left tiled after Pro lapsed shows nothing:
                    // its flag is set but nothing arranges it.
                    tiled: Core.Tiling.TilingGate.Acts(g.Workspace, IsPro()),
                    // The workspace's bookmark chips, less the ones whose program is running (FloatingBar.Bookmarks.cs).
                    bookmarks: showingBookmarks(g.Workspace));
                // A row an arrange drag can pick up and aim at (FloatingBar.ArrangeDrag.cs).
                RegisterArrangeRow(g.Workspace.Id, group, built);
                Phase($"row {g.Workspace.Name}");
                return built;
            }

            // Walked in list order, emitting a whole group at its first member and skipping the
            // rest. A group is therefore drawn where it STARTS, which is what keeps a group's
            // position on the bar predictable while its members are reordered inside it.
            var drawn = new HashSet<Guid>();
            // ...with the pinned workspaces first, each side in list order (Petre: "i may also have multiple pinned
            // workspaces, both should go to the top"). Only the drawing moves them; WorkspaceManager.DrawnBlocks is
            // the same order, so a move, a row number and this walk agree. A pinned workspace is never in a group
            // (WorkspaceManager.SetWorkspacePinned), so this cannot tear a box open. OrderBy is stable.
            overview.Workspaces.OrderBy(entry => entry.Workspace.Pinned && entry.Workspace.GroupId is null ? 0 : 1).ToList().ForEach(entry =>
            {
                if (!drawn.Add(entry.Workspace.Id)) return;

                if (entry.Workspace.GroupId is not { } id || state.Groups.FirstOrDefault(g => g.Id == id) is not { } group)
                {
                    groupRows.Add(WorkspaceRow(entry, null));
                    return;
                }

                // MembersOf answers in list order, which is the order the box draws them.
                var members = state.MembersOf(id)
                    .Select(w => overview.Workspaces.FirstOrDefault(x => x.Workspace.Id == w.Id))
                    .Where(x => x is not null)
                    .ToList();
                members.ForEach(m => drawn.Add(m!.Workspace.Id));

                // The group's line and name fade with its FRESHEST member (FloatingBar.Recency.cs): a group you are
                // working in anywhere is a group you are working in. Every member is noted here, drawn or not, so a
                // folded group's line is redrawn too when one of its members' steps moves.
                var groupStep = members.Select(m => NoteFade(m!)).DefaultIfEmpty(0).Min();
                var groupLine = FadedAccent(group.Color, ColourSlotOf(group), groupStep);

                // A FOLDED group (Group.Folded) is its one line, plus the full row of any member that is
                // still in view: the workspace you are on, or one the pointer has opened. The same rule a
                // folded row follows, and for the same reason: folding is "I am not working in these", and
                // the moment you switch into one you are. Boxed regardless of how many rows that leaves, so
                // the group's line still runs down the left and ties the row below to the line above it.
                if (group.Folded)
                {
                    var shown = members.Where(m => m!.IsCurrent || Expanded(m.Workspace.Id)).Select(m => WorkspaceRow(m!, group, boxed: true));
                    // ArrangeBox: the box an arrange drag of the group carries and draws lines at (FloatingBar.ArrangeDrag.cs).
                    groupRows.Add(ArrangeBox(group.Id, FamilyBox([FoldedGroupLine(group, members!, groupStep), .. shown],
                        groupLine, LaneTint(group.Color, ColourSlotOf(group)), AcrossSeam)));
                    return;
                }

                // A group always gets its box: its header row carries the name, so even a group of
                // one (which CreateGroup makes routinely) is a header plus a row rather than a row that
                // looks unchanged. Every member is therefore built as boxed, which is what makes the box
                // paint the lane for the whole group instead of each row painting its own.
                var rows = members.Select(m => WorkspaceRow(m!, group, boxed: true)).ToList();

                // A group needs a header, because nothing inside it carries the name. Deliberately
                // not a switch target: there is no desktop behind it, and a row that looks clickable
                // and does nothing is worse than one that plainly is not.
                rows.Insert(0, GroupHeader(group, ColourSlotOf(group), groupStep));

                groupRows.Add(ArrangeBox(group.Id, FamilyBox(rows, groupLine, LaneTint(group.Color, ColourSlotOf(group)), AcrossSeam)));
            });

            // ...and unbound desktops with windows (OverviewBuilder already drops empty
            // ones) get rows too, labeled with the desktop's actual name; label click
            // switches to that raw desktop. The "Unplaced" catch-all (DesktopId ==
            // Guid.Empty, windows whose desktop the COM API can't resolve) is not a
            // real desktop -- no switch target exists, so its label stays plain text.
            overview.OtherDesktops
                // "Unplaced" (Guid.Empty: windows whose desktop the COM API refuses to
                // resolve) is rendered here again, REVERSING the Task 12 decision to hide it.
                //
                // That decision was justified as "bar = actionable, panel = complete": the row
                // is not a switch or drop target, so it was noise on a permanently-visible
                // surface, and the switcher panel would still show it. Both of those surfaces
                // have since been deleted at Petre's request, so the premise is gone. Leaving
                // the filter in place would mean a window the API loses track of appears in NO
                // surface at all -- exactly the Task 10 defect Petre originally reported ("i
                // don't think i see windows in the non-workspace section"), reintroduced by a
                // ruling whose reasoning no longer holds.
                //
                // A row that can only be looked at beats a window that cannot be found. Its
                // label stays non-clickable and it is still not a drop target (see below).
                .ToList()
                .ForEach(g => groupRows.Add(GroupRow(g.Name, g.Name, g.IsCurrent,
                    // Guid.Empty == the "Unplaced" catch-all: not a real desktop, so
                    // neither a switch destination nor a drop target (same rule as the
                    // switcher panel's grouped view).
                    switchTo: g.DesktopId == Guid.Empty ? null : () => manager.SwitchToDesktop(g.DesktopId),
                    groupKey: DraggedWindow.DesktopGroupKey(g.DesktopId),
                    onDrop: g.DesktopId == Guid.Empty ? null : (h, _) => Report(manager.MoveToDesktop(h, g.DesktopId)),
                    g.Windows,
                    // Same Guid.Empty rule a third time, and for the third reason: Unplaced is not a
                    // desktop, so there is nothing to name (#149).
                    desktopId: g.DesktopId == Guid.Empty ? null : g.DesktopId,
                    // Expanded into its titled list like a workspace row (see `expanded` above). An unnamed
                    // desktop has no colour, so it has no spine.
                    titledList: Expanded(g.DesktopId))));

            // THE CURRENT WORKSPACE'S WINDOWS, WITH TITLES, AT THE BOTTOM OF THE BAR. Petre: "let's try
            // showing the current workspace windows at the bottom, same as it is now but at the bottom",
            // "so workspaces don't change sizes every time i click them".
            //
            // The titled list first replaced the current workspace's own row, which made that row grow to
            // one line per window and shrink back to icons as you left it: every switch resized two rows
            // and moved everything between them. Now every workspace row stays icons and keeps its height,
            // and the list is a section of its own below the last row, the one place on the bar whose
            // height may change on a switch without moving anything else.
            //
            // Built by the same GroupRow with `titledList` set, so it is the same two columns, the same
            // pinned windows (see GroupRow), and the same click, drag and markers. It is not a row of its
            // own workspace in any other sense: no switch (you are already there), no workspace menu and no
            // current-workspace ring, since its row above already carries both. A drop on it sends the
            // window to the workspace it lists, as a drop on that row does.
            //
            // Into its own panel below Rows (see the XAML), after a separator like the one between rows.
            //
            // Only when rows do NOT expand (AppState.WindowListAtBottom, no longer the default). When they do,
            // the current workspace's own row is the list (see `expanded` above) and there is nothing to add
            // here. Petre has both to compare: "let's try both".
            //
            // Nor when the list is on the screens (WindowListPlace.Screens): the strips along the top of each screen
            // are the list then, filled just below, and the bar keeps only its icon rows.
            var list = manager.State.WindowListPlace != WindowListPlace.Bottom
                ? null
                : overview.Workspaces.FirstOrDefault(w => w.Workspace.Id == liveTarget) is { } here
                    ? GroupRow(here.Workspace.Name, here.Workspace.Name, isCurrent: false, switchTo: null,
                        groupKey: CurrentListGroupKey,
                        onDrop: (h, screen) => Report(manager.AssignWindow(h, here.Workspace.Id, screen)),
                        here.Running,
                        tint: currentTint,
                        // MADE TO STAND OUT from the rows (Petre: "make the expanded workspace stand out from the
                        // rest", and from four mockups he picked this one, then "make the left accent bar much
                        // brighter"): a bright bar in the workspace's colour down the list's left edge (see
                        // ListSpine), with the list indented beside it, drawn by the code that draws a nested
                        // row's spine.
                        spine: currentAccent,
                        titledList: true)
                    : overview.OtherDesktops.FirstOrDefault(d => d.DesktopId == liveTarget && d.DesktopId != Guid.Empty) is { } desktop
                        ? GroupRow(desktop.Name, desktop.Name, isCurrent: false, switchTo: null,
                            groupKey: CurrentListGroupKey,
                            onDrop: (h, _) => Report(manager.MoveToDesktop(h, desktop.DesktopId)),
                            desktop.Windows,
                            titledList: true)
                        : null;
            // Added at the swap below, with the rows, not here: FillStrips and FillTaskbarJumps still come first.

            // Every screen's strip gets that screen's tabs, when the list is on the screens; nothing otherwise
            // (FloatingBar.Strips.cs). Here, inside this rebuild's guard, never in a rebuild of its own.
            //
            // Only on a FRESH rebuild, never on a relayout (final review, second finding). Relayout runs this method
            // at mouse-move rate while the bar is being resized, from the overview already held, and a strip's tabs
            // do not depend on the bar's width at all: refilling them there rebuilt every tab on every screen for
            // every step of the drag, for nothing. The one thing a relayout costs the tabs: the clear above forgot
            // their ageing overlays, so they stop greying until the next fresh rebuild, which the next window event
            // brings; a minute's ageing late on a tab nobody is looking at while dragging the bar's edge.
            if (fresh) FillStrips(overview);

            // The pinned workspaces' taskbar buttons (FloatingBar.WorkspaceJumps.cs), on a fresh rebuild for the reason
            // the strips are: a relayout changes nothing they show.
            if (fresh) FillTaskbarJumps(overview, jumpsNow.Value.Jumps);

            WhileRebuilding?.Invoke();

            // THE SWAP: nothing from here to its end reaches another process, so no frame can be drawn half way.
            SwapInRows(
                groupRows.SelectMany((row, i) => i == 0 ? new[] { row } : new[] { Separator(), row }).ToList(),
                list is null ? [] : [Separator(), list],
                headerSlot);

            // Re-assert the switch candidate onto the rows that have just been built. Without
            // this, any window event arriving while the chord is held would rebuild the bar and
            // silently drop the amber ring -- the marker would vanish mid-gesture with nothing
            // to explain it. Same class of bug as the row click that used to disappear: state
            // that outlives a rebuild cannot live on the things the rebuild destroys.
            ApplyCandidate();
        });

        // Started HERE rather than when a window appears, because this is the only place that
        // knows whether the icons just drawn are real or placeholders. Stops itself on the
        // first tick where nothing is pending (see the ctor).
        if (IconCache.HasPendingIcons && !iconWatch.IsEnabled) iconWatch.Start();
        // A failed overview query never gets this far: it returns above with the old rows untouched
        // (traced there). There is no text area on this surface to report an error into, and the next
        // rebuild that works redraws.
    }

    // One line of a row's icons: one equal half per monitor, the mark on the middle between them,
    // and each half's icons packed left against it.
    //
    // Petre: "if apps are separated by monitor, let them be aligned to the left and right, not all
    // left... apps on each monitor will be left and right aligned, hairline in the middle between
    // them." Then #58, on seeing where that put things: "the right-screen icons should sit next to
    // the hairline, not drift right" -- and then, on the first attempt at it, "it's pretty bad,
    // separator has to sit in the middle."
    //
    // Both halves of that are load-bearing and the first attempt kept only one. Collapsing the gap
    // did pull the right-hand group back against the mark, but it took the mark with it: the
    // hairline then landed wherever the left-hand group happened to end, so it moved from row to
    // row and stopped reading as a boundary at all.
    //
    // A Grid rather than the StackPanel this used to be. Each monitor's group gets a STAR column,
    // which is what makes the halves equal and holds the mark between them on the middle; the
    // icons inside are aligned LEFT, which is what packs them against the mark rather than
    // carrying them to the far end of their half. Generalises past two monitors on its own -- three
    // groups are three equal thirds with a mark on each seam -- so there is no case here for "two
    // monitors" as such, which is why none is written.
    //
    // "On the middle" is a default and not a promise: a half with more icons than fit in it takes
    // the room it needs from the half that is not using it, and the mark moves with it. See the
    // MinWidth below for why that beats wrapping the overflow onto another line.
    //
    // On a bar with no width of its own (SizeToContent still owns it) the stars have no slack to
    // share and everything simply packs, which is the same thing this drew before any of it.
    // `scale` and `indent` arrive here rather than being applied to the ROW, and that is the whole
    // point of them being parameters. Petre, with a screenshot of the bar: "mid line not aligned."
    // His geometry dump named both offenders in one rebuild:
    //
    //   pinned row    zones=[screen1@5,  screen2@78]     <- scaled 0.8 as a whole (#109)
    //   nested rows   zones=[screen1@12, screen2@74]     <- indented 8 as a whole (#42)
    //   every other   zones=[screen1@5,  screen2@72]
    //
    // A row that is scaled or shifted takes its LANES with it, and the lanes are what the hairline
    // divides. The invariant this bar has been argued into three times (#70, #99, #103) is that a
    // screen's region sits at the same x on every row, so neither a smaller row nor an indented one
    // may move the grid: the icons inside it shrink, the icons inside it shift, and the lane
    // structure stays identical everywhere.
    // `washes` collects this line's FREE space (the part of each lane no icon covers, and the gap between
    // lanes) so GroupRow can light it on hover: that is where a click switches workspace.
    // `slots` collects each icon with the window it stands for, so a drop can work out which two icons
    // it landed between (see InsertionAt).
    // `isCurrent`: the line belongs to the workspace you are in, so a titled line keeps no workspace third (see
    // the split below).
    // `chips`: the bookmark chips this line ends its lanes with, keyed by the lane's RANK (GroupRow worked out which,
    // see ChipLayout; a chip that remembers a screen sits in that screen's lane), and `dividedChips` the ones that carry
    // the divider. A key with no lane of that rank on this line (FirstChipLane, or any line not laid out per screen)
    // means the first lane. Drawn after the lane's windows, in the same stack, so they sit where the wrap counted them.
    UIElement LineOf(IReadOnlyList<WindowRow> line, ISet<WindowHandle> opensGroup, string groupLabel, string groupKey, Guid? rowKey, List<UIElement> iconButtons, List<Border> washes, List<IconSlot> slots, bool isLastLine, double scale = 1.0, double indent = 0, bool titled = false, bool wholeRow = false, bool isCurrent = false, IReadOnlyDictionary<int, IReadOnlyList<Bookmark>>? chips = null, IReadOnlySet<Guid>? dividedChips = null, IReadOnlyDictionary<Guid, int>? chipOrdinals = null)
    {
        // Runs of consecutive icons that share a monitor. `opensGroup` already knows where each
        // one starts -- it is the same set the wrap arithmetic budgets a marker for -- so this
        // needs no second opinion about what a group is.
        var runs = new List<List<WindowRow>>();
        line.ToList().ForEach(r =>
        {
            if (runs.Count == 0 || opensGroup.Contains(r.Window.Handle)) runs.Add([]);
            runs[^1].Add(r);
        });

        // ONE ICON LINE TALL AT LEAST, whatever this line happens to hold, and that floor lives HERE
        // rather than on the stack of lines above it. Petre: "separator is not always uniform in
        // height."
        //
        // Measured on a real bar at its 0.9 scale, before this moved:
        //
        //   row with icons   line 23.4   mark 12.6 centred, 5.4 down from the line's top
        //   row with none    line 12.6   mark 12.6 at the top, all the slack below it
        //
        // The stroke was a constant 14 DIP (the hairline, since replaced by the lane shade), so the ink never varied. What varied is
        // that a line is as tall as its tallest child: a line holding icons has room to centre the
        // mark in, and a line holding nothing but marks is exactly as tall as one, so it sat at the
        // top of the row with the row's spare height underneath. Two neighbouring rows then drew
        // their separators at different heights, which is what the screenshot showed.
        //
        // The floor used to sit on the vertical stack of lines instead, which cannot fix this: a
        // vertical StackPanel gives its children their own desired height and keeps the slack, so
        // the row was the right height and the line inside it was not. Here it is the LINE that is
        // never shorter than an icon line, so the mark has the same space to centre in on every row
        // -- and on each line of a wrapped row, which is the same question one level down.
        //
        // Still a floor rather than a fixed height, for the reason the stack's was: a line with tall
        // content has to be free to exceed it. It also still scales with a shrunken row (#52, #109),
        // because it is inside the row's own transform.
        // Scaled with the row's ICONS, not with the row: a short row is short because what it holds is
        // smaller, and this floor is a statement about icon height. The lane columns above it are
        // untouched, which is what keeps the hairline where every other row draws it.
        var grid = new Grid { MinHeight = IconLineHeight * scale };

        // #89's drop target: the half of the line that stands for one screen. Painted behind the
        // icons rather than over them (added first, so it is the bottom of the Grid's z-order), and
        // parked outside every column until a drag arms it.
        var aim = new Border { Background = Brushes.Transparent };
        grid.Children.Add(aim);

        // Which columns each screen's half occupies, in the order they are laid out. The mark that
        // opens a group counts as part of THAT group's half, so the boundary between two screens is
        // the hairline itself -- which is the rule Petre asked for: "the drop position relative to
        // the hairline picks the monitor."
        var zones = new List<MonitorZone>();

        int AddColumn(UIElement child, GridLength width, double minWidth = 0)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width, MinWidth = minWidth });
            Grid.SetColumn(child, grid.ColumnDefinitions.Count - 1);
            grid.Children.Add(child);
            return grid.ColumnDefinitions.Count - 1;
        }

        // ONE COLUMN PER SCREEN, in reading order, whether or not this row has anything on that screen.
        //
        // The old shape was "the runs this line happens to have, then empty halves appended for the screens
        // it does not" -- and appending is what broke it. Measured on Petre's bar:
        //
        //   zones=[screen1@start, screen2@106]     a row with windows on both
        //   zones=[screen2@start, screen1@106]     a row with windows only on the RIGHT screen
        //
        // The second row put its right-screen icons on the LEFT and the left screen's empty region on the
        // right, because the missing screen was tacked on at the end instead of taking its own place. Which
        // is also why the boundary looked wrong: it was, on those rows, and only on those.
        //
        // Laid out over every known screen instead, the column structure is IDENTICAL on every row -- N
        // equal halves divided by marks -- so a screen's region is at the same x everywhere and the
        // boundary cannot wander. That is what "always in the middle" needs to be true of the layout rather
        // than of one row's contents.
        // GroupBy rather than ToDictionary: two runs on one line can only share a monitor if the icons
        // arrive out of monitor order, which they do not -- but a duplicate key here would be an
        // exception on the UI thread, and losing the second run is the milder failure of the two.
        var byMonitor = runs
            .Where(run => run[0].Monitor.HasValue)
            .GroupBy(run => run[0].Monitor!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        // The lanes of this line: a screen each when the bar is naming screens, otherwise a run each.
        // `Run` is null for a screen this row has nothing on, which is the empty droppable half (#102).
        var lanes = new List<(int Rank, Maybe<int> Monitor, List<WindowRow>? Run)>();

        if (showMonitorMarkers && monitorByRank.Count > 0)
        {
            var mapped = monitorByRank.Values.ToHashSet();
            monitorByRank.OrderBy(x => x.Key).ToList().ForEach(screen =>
                lanes.Add((screen.Key, screen.Value, byMonitor.GetValueOrDefault(screen.Value))));

            // And then every run the screen map cannot account for: a window whose monitor never
            // resolved, or one on a display that holds nothing else. They are not dropped, and
            // "dropped" is not hypothetical -- the first version of this drew only the mapped screens,
            // so a bar where NO window had a monitor rendered every row with no icons in it at all. The
            // bar tests caught exactly that.
            //
            // They go into the FIRST lane rather than into lanes of their own, and that is Petre's
            // "separator on GEPHA is in a wrong place on the second line". A lane of their own changes
            // the column count for the one line that happens to hold such a window, and his geometry
            // dump shows what that does:
            //
            //   line 0  cols=[*:74, auto:5, *:74]        zones=[screen1@start, screen2@73]
            //   line 1  cols=[*:50, auto:5, *:50, *:50]  zones=[screen1@5,     screen2@51]
            //
            // The boundary moved 22 pixels between two lines of one row, which is precisely what laying
            // every row out over every known screen exists to prevent (#39, #99, #103): a screen's
            // region has to be at the same x on every row and every line, or the hairline cannot mean
            // anything.
            //
            // The FIRST lane specifically, because that is where the rest of the row already puts them:
            // GroupRow budgets the wrap by MonitorRank, and an unresolved monitor has rank 0, so the
            // icons were already being counted against the leftmost screen's share. Anywhere else and
            // the wrap and the layout would disagree about which lane is full.
            var orphans = runs
                .Where(run => !run[0].Monitor.HasValue || !mapped.Contains(run[0].Monitor.Value))
                .SelectMany(run => run)
                .ToList();

            if (orphans.Count > 0 && lanes.Count > 0)
            {
                // A NEW list rather than adding to the run in place: that run belongs to `byMonitor`,
                // which is built from the same objects the caller still holds, and appending to it
                // would put these icons in every later line as well.
                var first = lanes[0];
                lanes[0] = first with { Run = (first.Run ?? []).Concat(orphans).ToList() };
            }
        }
        else
            runs.ForEach(run => lanes.Add((run[0].MonitorRank.GetValueOrDefault(0), run[0].Monitor, run)));

        // An EMPTY line with no screen lanes (one screen, or markers off) used to get no lanes at all, so it was
        // nothing but the drop target: a click there still reached the row's switch, but nothing lit, so it read
        // as dead. Petre, with an expanded bar's empty lines under the pointer and dark: "i want the empty area of
        // the active bar to also be highlighted", "activate the empty part of the bar". One empty lane across the
        // line makes it free space like every empty half: a wash, lit on hover, and the switch.
        if (lanes.Count == 0) lanes.Add((0, Maybe<int>.None, null));

        // Which lane (by its index on this line) each chip goes to: the lane of its rank when the line is laid out per
        // screen, else the first. A lane with bookmark chips and no window still needs its stack to hold them, so it gets
        // an empty run instead of being drawn as an empty half. A new tuple, as for the orphans above.
        var perScreen = showMonitorMarkers && monitorByRank.Count > 0;
        var chipsAt = (rowKey is not null && chips is not null ? chips : new Dictionary<int, IReadOnlyList<Bookmark>>())
            .Where(entry => entry.Value.Count > 0)
            .GroupBy(entry => perScreen ? Math.Max(0, lanes.FindIndex(lane => lane.Rank == entry.Key)) : 0)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Bookmark>)g.SelectMany(entry => entry.Value).ToList());
        chipsAt.Keys.Where(at => lanes[at].Run is null).ToList()
            .ForEach(at => lanes[at] = lanes[at] with { Run = [] });
        var laneIndex = 0;

        // SHADED LANES instead of a hairline between them. Petre: "let's also separate the two halves not
        // by hairline but make them ringed", then, seeing the rings, "no, rings are too much", "softer
        // separation", and from five mockups he picked the shade step: every other screen's lane is a
        // shade darker than the row's tint, and nothing is drawn at all. The row simply changes tone where
        // the screen changes.
        //
        // ALTERNATING by rank (1, 3, ... are shaded), so on two screens the right half is the darker one
        // and a third screen goes back to the row's own tint rather than getting darker still.
        //
        // Only on the screens branch above, and only with two or more screens: one lane is the whole row
        // and has nothing to be told apart from.
        var shadeLanes = showMonitorMarkers && monitorByRank.Count > 1;
        static bool Shaded(int rank) => rank % 2 == 1;

        // Painted per LINE, in the lane's own column, so a wrapped row's shade runs unbroken down every
        // line (the lines are stacked edge to edge) and cannot drift from the icons whatever the lane
        // widths resolve to. Inserted at the BOTTOM of the line's z-order, under #89's drop `aim`, so a
        // drag's highlight still paints over the shade instead of being darkened by it.
        void AddShade(int column, Brush brush, CornerRadius corners = default)
        {
            var shade = new Border { Background = brush, CornerRadius = corners, IsHitTestVisible = false };
            Grid.SetColumn(shade, column);
            grid.Children.Insert(0, shade);
        }

        var firstLane = true;
        var previousShaded = false;
        // Ranks are unique on the screens branch, the only one that shades, so this names the rightmost lane.
        var lastRank = lanes.Count > 0 ? lanes[^1].Rank : -1;
        lanes.ForEach(lane =>
        {
            // The gap divides, so it belongs to the screen it precedes and never to the first one: the
            // leftmost lane starts at the row's edge ("there should be no padding in the beginning of the
            // icons if it's on the first monitor"). It used to carry the hairline; now it carries the shade's
            // soft edge (see below), and it stays an element because the drop targeting (#89) and the
            // geometry dump both read a lane's start from it.
            FrameworkElement? mark = lane.Rank > 0 && showMonitorMarkers ? LaneGap() : null;
            var firstColumn = mark is null ? -1 : AddColumn(mark, GridLength.Auto);
            // The gap is the very middle of the middle, so it lights up with the free space either side.
            if (mark is Border gap) washes.Add(gap);

            // The tone changes ACROSS the gap rather than at a hard edge, which is most of what makes this
            // the soft option: a 5 DIP gradient from the previous lane's shade to this one's.
            var shaded = shadeLanes && Shaded(lane.Rank);
            if (shadeLanes && mark is not null && shaded != previousShaded)
                AddShade(firstColumn, shaded ? ShadeFadeIn : ShadeFadeOut);

            // The lane's own shade, with the row's bottom-right corner rounded when this lane ends the row
            // on its last line, so the shade follows the row's shape instead of squaring its corner off.
            void ShadeLane(int column)
            {
                if (shaded)
                    AddShade(column, LaneShade, new CornerRadius(0, 0, isLastLine && lane.Rank == lastRank ? 2 : 0, 0));
            }

            if (lane.Run is { } run)
            {
                // A nested row's indent lives HERE, inside the leftmost lane, rather than on the row:
                // see the note on this method. The icons start further in, which is all the indent
                // was ever meant to say, and the lane it starts in is the same width as everyone
                // else's.
                // A titled row's line holds one window that fills its column, so a Grid that stretches it;
                // an icon row's line holds a strip of fixed-size icons, so a horizontal StackPanel.
                Panel stack = titled ? new Grid() : new StackPanel { Orientation = Orientation.Horizontal };
                run.ForEach(r =>
                {
                    var button = IconButton(groupLabel, groupKey, r, rowKey, wholeRow);
                    if (titled && button is Button item) Titled(item, r);
                    // The row's shrink, applied per ICON. A LayoutTransform rather than a smaller
                    // icon size: the icon's own pixels come from a cache keyed by size, and asking
                    // for a second size per row would double that cache to make a row shorter.
                    if (scale is not 1.0 && button is FrameworkElement scaled)
                        scaled.LayoutTransform = new ScaleTransform(scale, scale);
                    iconButtons.Add(button);
                    if (button is FrameworkElement placed) slots.Add(new IconSlot(placed, r));
                    stack.Children.Add(button);
                    if (button is Button icon)
                        iconRings.Add(new IconRing(icon, rowKey, r.Window.Handle, r.IsActive, r.WillActivate, Glows(r), Fronted(r)));
                });

                // The bookmark chips, after the lane's windows (FloatingBar.Bookmarks.cs). Counted with the icons for
                // the row's hover (iconButtons), so the free-space wash goes dark over a chip as over an icon: a click
                // there opens the bookmark, it does not switch. Never in `slots`, which places a dropped WINDOW
                // between two windows, nor in iconRings, which rings windows.
                if (rowKey is { } workspaceId && chipsAt.TryGetValue(laneIndex, out var laneChips))
                    laneChips.ToList().ForEach(chip =>
                    {
                        var button = ChipButton(workspaceId, chip, dividedChips?.Contains(chip.Id) == true,
                            ordinal: chipOrdinals is not null && chipOrdinals.TryGetValue(chip.Id, out var ordinal) ? ordinal : null);
                        if (scale is not 1.0) button.LayoutTransform = new ScaleTransform(scale, scale);
                        iconButtons.Add(button);
                        stack.Children.Add(button);
                    });

                // THE FIRST SCREEN'S ICONS START AT THE LEFT AND EVERY LATER SCREEN'S ARE PUSHED RIGHT, so
                // whatever room the lanes do not use collects in the MIDDLE of the row, and that middle is
                // the place to click to switch workspace. Petre, once the caption left the right-hand
                // gutter and with it the one big target on the row that was never an icon: "arrange icons
                // on the second screen to the right, push them to the right and leave a bit of space in the
                // middle", then "so the middle line is the clicking area", and from the mockups, the
                // version where it lights up on hover.
                //
                // This reverses #58 ("the right-screen icons should sit next to the hairline, not drift
                // right"), and knowingly: that was about keeping a screen's icons next to the mark that
                // named them, and there is no mark any more, only the shade.
                //
                // Nothing is RESERVED for the middle. At Petre's width a lane is about 80 DIP and holds
                // three 24 DIP icons, so a full row still keeps about 20 DIP in the middle; reserving more
                // than the slack would cost every busy row an icon per line. On a third screen the middle
                // lane is pushed right too, which puts its spare room next to the first screen's.
                //
                // EXCEPT docked across two screens (AcrossSeam), where each half is a bar of its own with its
                // caption and rail mirrored at its left. Petre: "icons on the split aligned on the left, so
                // expanding them doesn't mess up everything": pushed right, a row's icons on the right screen
                // jumped from the far edge to the seam whenever the row expanded into its titled lines, which
                // start at the left. Aligned left, an icon and its titled line begin at the same place.
                var pushRight = showMonitorMarkers && lane.Rank > 0 && !AcrossSeam;

                // A DockPanel so the free part of the lane is an ELEMENT of its own: the icons dock to their
                // side and `free` fills what is left, which is exactly the area that lights up on hover.
                // A wash behind the whole lane would light up behind the icons too, and a hover that
                // shows through an icon advertises a click the icon does not perform.
                // Rounded at the ends that meet icons or the row's edge, square where it meets a gap: the
                // two lanes' free parts and the gap between them light up together, so each line's
                // highlight is ONE rounded pill with no notch at the seams. Petre: "make the highlight with
                // rounded edges a bit".
                var free = new Border
                {
                    Background = Brushes.Transparent,
                    CornerRadius = pushRight
                        ? WashCorners(left: firstLane, right: true)
                        : WashCorners(left: true, right: lane.Rank == lastRank),
                };
                DockPanel.SetDock(stack, pushRight ? Dock.Right : Dock.Left);
                var laneContent = new DockPanel
                {
                    LastChildFill = true,
                    // A nested row's indent lives here now, on the lane rather than on the stack, for the
                    // same reason it lived on the stack before: see the note on this method.
                    // ...and across the seam the right half's lane gives up the same indent, for its mirrored rail.
                    Margin = firstLane || AcrossSeam ? new Thickness(indent, 0, 0, 0) : default,
                };
                laneContent.Children.Add(stack);
                UIElement laneCell = laneContent;

                // A TITLED line is split for the CLICK, not for the text: its left part is the window, its
                // right side the workspace. Petre: "let's also have only the left part of the horizontal bar
                // clickable", "right side activating the workspace bar". The right side is the last THIRD of the
                // line, the window the other two. It went round once: a third first, from "maybe not the entire
                // right side half"; then half, "just don't activate it on the right half" (2.1.40); then back,
                // living with the half: "maybe a third of the line is the bar, rest is the app itself". An
                // expanded bar is one window per line, each filling its column, so before the split every click
                // on it picked a window.
                //
                // The title still runs the whole width of the line: the window's button stays stretched (see
                // Titled), and the workspace's third is a transparent zone laid OVER the button's right end.
                // Petre, of a version that trimmed the title at two thirds: "i want to see the entire width of
                // the caption", and earlier of the half split, "it still shows the app's text, but clicking
                // right side of the bar activates the bar, not that particular app". The zone is the topmost
                // hit there, so a click on it reaches the row's own switch and never the window's button, and
                // moving onto it is moving OFF the window (the button raises its leave), so the wash rule is
                // the icon line's: lit on the zone, dark on the window (see SyncHover). The wash is the zone
                // itself, translucent over the end of the title.
                //
                // This replaces 2.1.38's wash laid BEHIND the whole line, which lit under the window too and
                // could only be clicked through it. An icon line keeps its free space as it was.
                //
                // A SETTING, on by default (AppState.SplitWindowLines). Petre: "make this a setting, enabled by
                // default". Off, a window line is the window end to end, as it was before the split.
                //
                // Never on the CURRENT workspace's bar. Its third would switch to the workspace you are already
                // in, so it only took clicks away from the windows. Petre, of the current bar's lines: "currently
                // active expanded bar doesn't need that, let apps be clickable", keeping it "the way it is now for
                // non-currently active expanded bars".
                if (!titled)
                {
                    laneContent.Children.Add(free);
                    washes.Add(free);
                }
                else if (manager.State.SplitWindowLines && !isCurrent)
                {
                    var workspaceZone = new Border
                    {
                        Background = Brushes.Transparent,
                        CornerRadius = WashCorners(left: true, right: lane.Rank == lastRank),
                    };
                    washes.Add(workspaceZone);
                    var split = new Grid();
                    // Two thirds the window's, one third the workspace's.
                    split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
                    split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    Grid.SetColumnSpan(laneContent, 2);
                    Grid.SetColumn(workspaceZone, 1);
                    split.Children.Add(laneContent);
                    split.Children.Add(workspaceZone);
                    laneCell = split;
                }

                var stackColumn = AddColumn(laneCell, new GridLength(1, GridUnitType.Star));
                ShadeLane(stackColumn);
                if (firstColumn < 0) firstColumn = stackColumn;
                // No zone without a monitor: a zone is a drop target that names a screen, and there is no
                // screen to name here. The icons are still drawn, which is the part that matters.
                if (lane.Monitor.HasValue)
                    zones.Add(new MonitorZone(lane.Monitor.Value, mark, firstColumn, stackColumn - firstColumn + 1));
            }
            else
            {
                // Nothing on this screen: an empty half that is still a drop target (#102), and with no
                // hairline of its own beyond the divider above.
                // All of it is free space, so all of it lights up on hover, the same as a busy lane's
                // free part.
                var empty = new Border
                {
                    Margin = firstLane ? new Thickness(indent, 0, 0, 0) : default,
                    Background = Brushes.Transparent,
                    // Same rule as a busy lane's free part: round only the ends no gap continues past.
                    CornerRadius = WashCorners(left: firstLane, right: lane.Rank == lastRank),
                };
                washes.Add(empty);
                var emptyColumn = AddColumn(empty, new GridLength(1, GridUnitType.Star));
                // An empty screen is shaded too: it is a drop target (#102), and the shade is what shows
                // where it is now that no hairline marks its edge.
                ShadeLane(emptyColumn);
                if (firstColumn < 0) firstColumn = emptyColumn;
                if (lane.Monitor.HasValue)
                    zones.Add(new MonitorZone(lane.Monitor.Value, mark ?? empty, firstColumn, emptyColumn - firstColumn + 1));
            }

            firstLane = false;
            laneIndex++;
            previousShaded = shaded;
        });

        // Registered per LINE rather than per row, because a wrapped row can hold one screen's icons
        // above and another's below, and then "which half" is a question about the line the pointer is
        // over. A row's own drop handler picks the line first and the half second.
        // Keyed on the row's GROUP KEY, not on a workspace id, and that is #108: "dragging doesn't work
        // in the pinned row at the top of the bar." The zones were registered only for rows that HAVE a
        // workspace, so the pinned row drew a hairline and two halves that answered nothing. The trace says
        // it outright -- `drop row=Pinned zones=none`, beside `drop row=Messengers zones=[line@0-26:
        // screen1fromstart, screen2from84]` from the same session. Dragging OUT of the row worked all
        // along; what did not work was the gesture the rest of the bar teaches, dragging across the
        // hairline to send the window to the other screen.
        //
        // Every row has a group key (`pinned`, `workspace:<id>`, `desktop:<id>`, `unplaced`) and it is
        // already threaded through every one of these call sites, so the pinned row, the unbound desktops
        // and Unplaced all gain working halves for the price of the key.
        if (zones.Count > 0)
        {
            if (!monitorLines.TryGetValue(groupKey, out var lines)) monitorLines[groupKey] = lines = [];
            lines.Add(new MonitorLine(grid, aim, zones));
        }

        return grid;
    }

    // #89. Petre: "dropping the icon onto a specific monitor of another workspace", and "dropping the
    // icon onto another monitor within the current workspace -- same drag, same row: drag the icon
    // across its own row's hairline to send the window to the other screen."
    //
    // The row already draws the geography this needs: icons grouped by screen, a hairline where the
    // screen changes. So the drop does not need a new surface, only a reading of where in the row it
    // landed, and that reading is these two records.
    //
    // Held per row and rebuilt with the rows, for the reason everything else on this bar is: a
    // rebuild throws every element away, and rebuilds fire on any window event.
    sealed record MonitorZone(int Monitor, FrameworkElement? Mark, int FirstColumn, int ColumnCount);

    // An icon on a row and the window it stands for, collected while the row is built so a drop can tell
    // which icons it fell between.
    sealed record IconSlot(FrameworkElement Icon, WindowRow Row);

    // Where a drop would put the dragged window: just before or just after `Anchor`, whose icon occupies
    // `Beside` in the row's own coordinates (which is where the marker is drawn).
    // `Vertical` for a titled row, where windows are listed one above another: there "before" means above
    // and the marker is a horizontal line instead of a vertical one.
    sealed record Insertion(WindowHandle Anchor, bool After, Rect Beside, bool Vertical = false);

    // The icon a drop at `at` lands beside, on the half the drop is aimed at (`screen`, or the whole row
    // when it has only one).
    //
    // The LINE first, as the icon line nearest the pointer vertically, so a drop in the few pixels of
    // padding between lines still means the line beside it. Then, along that line, before the first icon
    // whose MIDDLE the pointer has not reached, or after the last one. Midpoints rather than edges because
    // that is the rule a slipped click needs: a few pixels of drift off an icon never passes a
    // neighbour's middle, so it comes out as "where it already was" and stays a click (#48).
    //
    // Null when that half has no icons at all: the window then goes where it would have gone anyway (the
    // end of the half), which is the only place an empty half has.
    //
    // A titled row is a LIST, one window per line, so there the rule turns on its side: the window whose
    // line the pointer is nearest, and above or below it by which half of that line the pointer is in.
    static Insertion? InsertionAt(IReadOnlyList<IconSlot> slots, FrameworkElement container, Point at, int? screen, bool vertical = false)
    {
        var placed = slots
            .Where(s => screen is null || s.Row.Monitor.HasValue && s.Row.Monitor.Value == screen)
            .Select(s => (s.Row, Bounds: BoundsIn(s.Icon, container)))
            .Where(p => p.Bounds is not null)
            .Select(p => (p.Row, Bounds: p.Bounds!.Value))
            .ToList();
        if (placed.Count == 0) return null;

        if (vertical)
        {
            var nearest = placed.MinBy(p => Math.Abs(p.Bounds.Top + p.Bounds.Height / 2 - at.Y));
            return new Insertion(nearest.Row.Window.Handle, After: at.Y > nearest.Bounds.Top + nearest.Bounds.Height / 2,
                nearest.Bounds, Vertical: true);
        }

        var nearestTop = placed.MinBy(p => Math.Abs(p.Bounds.Top + p.Bounds.Height / 2 - at.Y)).Bounds.Top;
        var line = placed.Where(p => Math.Abs(p.Bounds.Top - nearestTop) < 1).OrderBy(p => p.Bounds.Left).ToList();

        var next = line.FirstOrDefault(p => at.X < p.Bounds.Left + p.Bounds.Width / 2);
        return next.Row is not null
            ? new Insertion(next.Row.Window.Handle, After: false, next.Bounds)
            : new Insertion(line[^1].Row.Window.Handle, After: true, line[^1].Bounds);
    }

    // The insertion marker: near-white so it reads over any tint and either shade, brighter than the
    // hover wash and the drop highlight because it is the one thing to look at while dragging.
    static readonly Brush InsertMarkerBrush = Frozen(0xE6, 0xFF, 0xFF, 0xFF);
    sealed record MonitorLine(Grid Line, Border Aim, IReadOnlyList<MonitorZone> Zones);

    readonly Dictionary<string, List<MonitorLine>> monitorLines = [];

    // Rank -> display number for the screens the bar knows about. See where it is filled in.
    IReadOnlyDictionary<int, int> monitorByRank = new Dictionary<int, int>();

    // The half of the row a drop at this point is aiming at, or null for "no screen, just the
    // workspace".
    //
    // Null in three cases, and all three mean the same thing to the caller: the row shows only one
    // screen, so there is nothing to aim at; the row shows none at all; or the pointer is to the left
    // of every half, which happens over the row's own left edge.
    (MonitorLine Line, MonitorZone Zone)? Aimed(string groupKey, UIElement container, Point at)
    {
        if (!monitorLines.TryGetValue(groupKey, out var lines)) return null;

        // One screen is not a choice. Petre's own rule for this: "today's behaviour (workspace only)
        // would remain the meaning of a drop when the target row has no split to aim at."
        if (lines.SelectMany(l => l.Zones).Select(z => z.Monitor).Distinct().Count() < 2) return null;

        // The line under the pointer, or the nearest one: a row is a few pixels of padding taller
        // than its lines, and a drop in that padding still means the line beside it.
        var line = lines
            .Select(l => (Line: l, Bounds: BoundsIn(l.Line, container)))
            .Where(x => x.Bounds is not null)
            .OrderBy(x => VerticalDistance(x.Bounds!.Value, at.Y))
            .Select(x => x.Line)
            .FirstOrDefault();

        return line is not null && AimedZone(line, container, at) is { } zone ? (line, zone) : null;
    }

    int? AimedMonitor(string groupKey, UIElement container, Point at) => Aimed(groupKey, container, at)?.Zone.Monitor;

    // Every line's halves and where each one starts, in the container's own coordinates: the same numbers
    // AimedZone compares the pointer against. For the trace only (#101).
    string DescribeZones(string groupKey, UIElement container) =>
        monitorLines.TryGetValue(groupKey, out var lines)
            ? "[" + string.Join(" | ", lines.Select(line =>
                $"line@{BoundsIn(line.Line, container)?.Top:F0}-{BoundsIn(line.Line, container)?.Bottom:F0}: " +
                string.Join(", ", line.Zones.Select(z =>
                    $"screen{z.Monitor}from{(z.Mark is null ? "start" : BoundsIn(z.Mark, container)?.Left.ToString("F0") ?? "?")}")))) + "]"
            : "none";

    // The last half whose left edge the pointer has passed. A zone with no mark starts at the line's
    // own left edge, which is why its start is negative infinity rather than zero: the row is padded,
    // so the pointer can legitimately be at a smaller x than the line.
    MonitorZone? AimedZone(MonitorLine line, UIElement container, Point at) =>
        line.Zones
            .Select(zone => (zone, Start: zone.Mark is null
                ? double.NegativeInfinity
                : BoundsIn(zone.Mark, container)?.Left ?? double.PositiveInfinity))
            .Where(x => at.X >= x.Start)
            .OrderByDescending(x => x.Start)
            .Select(x => x.zone)
            .FirstOrDefault();

    // Null when the element is not (or is no longer) inside this container, which a rebuild during a
    // drag can produce: the handler on the old row is still wired up while monitorLines already holds
    // the new one's elements. A null means "cannot tell", and the drop falls back to workspace-only.
    static Rect? BoundsIn(FrameworkElement element, UIElement container)
    {
        try
        {
            return element.TransformToAncestor((Visual)container).TransformBounds(new Rect(element.RenderSize));
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    string lastBands = "";

    // Which windows the ordinal colour band grouped together, and by what key (#105). Trace only, and
    // only when it changes.
    //
    // Written because this issue has now been wrong twice in ways no reading of the code predicted, and
    // both times the fix was decided by a measurement rather than an argument. Petre, on the build that
    // groups by the picture: "now two edges don't carry the ordinal band" -- so two windows of one app
    // are landing in different families, and the only way to see why is to print the key each one got
    // beside the ordinal it ended up with.
    void DumpBands(Core.Overview.Overview overview)
    {
        var rows = overview.Workspaces
            .Select(w => (Label: w.Workspace.Name, Windows: w.Running))
            .Concat(overview.OtherDesktops.Select(d => (Label: d.Name, Windows: d.Windows)))
            .Append((Label: "Pinned", Windows: overview.Pinned));

        var bands = string.Join("\n", rows
            .Where(row => row.Windows.Count > 0)
            .Select(row => $"  band {row.Label}: " + string.Join(", ", row.Windows.Select(r =>
                $"{r.Window.Handle.Value:X}/{r.Window.ProcessName}" +
                $"/ord={(r.Ordinal.HasValue ? r.Ordinal.Value.ToString() : "-")}" +
                $"/key={IconCache.ArtworkKeyOf(r.Window.Handle, r.Window.ProcessPath, r.Window.Title) ?? "path"}"))));

        if (bands == lastBands) return;
        lastBands = bands;
        ClickTrace.Write(bands);
    }

    // The last geometry written, so an unchanged layout is not written again. The bar rebuilds on every
    // window event, which is dozens of times a minute while anyone is working, and this dump is ten lines
    // each time -- so without the comparison, turning tracing on for a lost click (which is what
    // ClickTrace is actually for) would bury that click's three lines under thousands of identical ones.
    string lastGeometry = "";

    // The measured shape of one rebuild: the bar's width, and per line the columns it was actually given
    // plus where each monitor mark sits in the bar's own coordinates. Trace only, and only on a CHANGE.
    //
    // Written because four attempts at "put the hairline in the middle" were judged by eye and two of them
    // were wrong in ways no reading of the code predicted -- a mark at seven tenths of the row, icons
    // running past the middle instead of wrapping. Both were settled here in one line of numbers.
    void DumpRowGeometry()
    {
        var geometry = $"geometry: width={Width:F0} actual={ActualWidth:F0} " +
                       $"scale={BarScaling.Clamp(manager.State.BarScale):F2} monitors={monitorByRank.Count}\n" +
                       string.Join("\n", monitorLines.SelectMany(row =>
                           row.Value.Select((line, at) =>
                           {
                               var columns = string.Join(", ", line.Line.ColumnDefinitions.Select(c =>
                                   $"{(c.Width.IsStar ? "*" : c.Width.IsAuto ? "auto" : "fixed")}:{c.ActualWidth:F0}"));
                               var marks = string.Join(", ", line.Zones.Select(z =>
                                   $"screen{z.Monitor}@{(z.Mark is null ? "start" : BoundsIn(z.Mark, this)?.Left.ToString("F0") ?? "?")}"));
                               return $"  line {at} x={BoundsIn(line.Line, this)?.Left:F0} width={line.Line.ActualWidth:F0} " +
                                      $"cols=[{columns}] zones=[{marks}]";
                           })));

        if (geometry == lastGeometry) return;
        lastGeometry = geometry;
        ClickTrace.Write(geometry);
    }

    static double VerticalDistance(Rect bounds, double y) =>
        y < bounds.Top ? bounds.Top - y : y > bounds.Bottom ? y - bounds.Bottom : 0;

    // Paints the half being aimed at and clears every other one on the row, so exactly one half is
    // ever lit. Called on every DragOver, which is why it repaints from the answer rather than
    // remembering what it lit last time: that is how a highlight gets stuck on a half the pointer left.
    void ArmAim(string groupKey, UIElement container, Point at)
    {
        if (!monitorLines.TryGetValue(groupKey, out var lines)) return;

        // ONE line, the one the pointer is on: a wrapped row can hold the same screen twice, and
        // lighting both halves would claim the window is about to go to two places.
        var aimed = Aimed(groupKey, container, at);
        lines.ToList().ForEach(line => line.Aim.Background = Brushes.Transparent);
        if (aimed is not { } hit) return;

        Grid.SetColumn(hit.Line.Aim, hit.Zone.FirstColumn);
        Grid.SetColumnSpan(hit.Line.Aim, hit.Zone.ColumnCount);
        hit.Line.Aim.Background = DropHighlight;
    }

    void ClearAim(string groupKey)
    {
        if (monitorLines.TryGetValue(groupKey, out var lines))
            lines.ToList().ForEach(line => line.Aim.Background = Brushes.Transparent);
    }

    // Group membership on the row's own menu (#83, #84). Petre: "all three live on the workspace
    // row's right-click context menu", and then "i want the bar to drive it".
    //
    // Which items appear depends on the row, so the menu never offers something that would be
    // refused. That is the same rule the rest of this menu follows: an item that does not apply to the
    // row is left off rather than shown and then rejected.
    //
    //   in a group        -> Move out of group, and Ungroup
    //   not in a group    -> New group…, and Move into group for each group that exists
    void AddGroupItems(ContextMenu menu, Guid workspaceId, Action<string, string, Action> add)
    {
        var state = manager.State;
        var group = state.GroupOf(workspaceId);

        if (group is not null)
        {
            // Folding the whole group from any member, as its colour can be set from any member (#90): a
            // member is where the pointer usually is when "not working on any of these" occurs to you.
            add(group.Folded ? "▾" : "▸", group.Folded ? $"Unfold group '{group.Name}'" : $"Fold group '{group.Name}'",
                () => Report(manager.SetGroupFolded(group.Id, !group.Folded)));
            add("⇤", "Move out of group", () => Report(manager.LeaveGroup(workspaceId)));
            // Named in the item, because "Ungroup" alone does not say what is about to dissolve and
            // this affects rows other than the one clicked.
            add("⊟", $"Ungroup '{group.Name}'", () => Report(manager.Ungroup(group.Id)));
            return;
        }

        add("⊞", "New group…", () =>
            PromptDialog.Ask("New group", "Name:", owner: this)
                .Tap(name => Report(manager.CreateGroup(name, workspaceId))));

        // Nothing to join yet, and an empty submenu reads as a broken one.
        var joinable = state.Groups.Where(g => g.Id != group?.Id).ToList();
        if (joinable.Count == 0) return;

        var into = new MenuItem { Header = "Move into group", Icon = MenuGlyph("⇥") };
        joinable.ForEach(target =>
        {
            var item = new MenuItem { Header = target.Name };
            item.Click += (_, _) => Report(manager.MoveIntoGroup(workspaceId, target.Id));
            into.Items.Add(item);
        });
        menu.Items.Add(into);
    }

    // The name of a group (#84), which has no member to carry it: "the parent is not a
    // workspace, it's only the group's name."
    //
    // NOT a switch target and not a drop target, which is the constraint the issue itself set: there
    // is no desktop behind it. A row that looks like the others and then does nothing when clicked
    // is worse than one that plainly is not clickable, so this is a label and a lane tint with no
    // icons, no hover ring and no menu of its own.
    //
    // #91: "the group header is too big -- a name-only line doesn't need anywhere near a full row's
    // height. It should cost the bar almost nothing." So it is a caption, not a row: no lane of its
    // own (the box paints one behind the whole group now), no minimum height, a smaller face than a
    // workspace label, and its line box clamped so the font's own ascent and descent cannot pad it
    // out. What is left is roughly a third of a row.
    //
    // It cannot shrink to nothing, though, and that is not a compromise: this is where the group's
    // menu lives (#84, #90), so it has to stay big enough to right-click.
    // `fadeStep`: the group's freshest member's step (FloatingBar.Recency.cs), which dims the name as its rows fade.
    UIElement GroupHeader(Core.Domain.Group group, int colourSlot, int fadeStep = 0)
    {
        // Transparent rather than untinted: a null Background would not take part in hit testing, and
        // then the right-click that reaches the group's menu would fall through to the bar.
        var header = new Grid { Background = Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // At the LEFT and in capitals with the accent rail style ("try b"), as in the mockup: the group's line
        // runs down the left edge, so its name heads that line, and capitals tell a group's name from a
        // workspace's at a glance now that there is no box around the members to do it.
        var label = new TextBlock
        {
            Text = group.Name.ToUpperInvariant(),
            FontSize = GroupHeaderFontSize - 0.5,
            FontWeight = FontWeights.Bold,
            Foreground = GroupHeaderAt(fadeStep), // dims with the group's freshest member (FloatingBar.Recency.cs)
            // The font's line box is taller than its letters, and on a caption this small that
            // difference is most of the height. Clamped to the glyphs, which is why the caption ends
            // up costing about four pixels more than the text itself.
            LineHeight = GroupHeaderFontSize + 1,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(4, 2, 4, 0),
        };
        // The grip of arrange mode (FloatingBar.Arrange.cs) before the name; the name stays the label's own Text.
        UIElement leading = label;
        if (ArrangeGrip() is { } grip)
        {
            var named = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
            named.Children.Add(grip);
            named.Children.Add(label);
            leading = named;
        }
        Grid.SetColumn(leading, 0);
        header.Children.Add(leading);

        // Across the seam, the name heads the right half too (see AcrossSeam): the two columns become equal halves.
        if (AcrossSeam)
        {
            header.ColumnDefinitions[1].Width = new GridLength(1, GridUnitType.Star);
            var twin = new TextBlock
            {
                Text = label.Text,
                FontSize = label.FontSize,
                FontWeight = label.FontWeight,
                Foreground = label.Foreground,
                LineHeight = label.LineHeight,
                LineStackingStrategy = label.LineStackingStrategy,
                VerticalAlignment = label.VerticalAlignment,
                HorizontalAlignment = label.HorizontalAlignment,
                Margin = label.Margin,
            };
            Grid.SetColumn(twin, 1);
            header.Children.Add(twin);
        }

        LazyMenu(header, menu => GroupMenu(group, menu)); // filled on the first right-click (FloatingBar.LazyMenus.cs)
        RegisterArrangeHeader(group.Id, header); // an arrange drag picks the group up here (FloatingBar.ArrangeDrag.cs)
        return header;
    }

    // The GROUP's own menu, on a group's header and on a folded group's line (FoldedGroupLine),
    // which is the only surface a folded group has.
    //
    // #84: "where Ungroup lives when the group has no workspace row of its own -- presumably the
    // group's header gets its own small context menu." It does, and it holds only the things that are
    // about the GROUP rather than about a workspace.
    //
    // Rename matters more here than it looks: this name is the only thing naming the group, and no
    // member row stands in for it.
    // internal so the arrange tests can read the menu (FloatingBarArrangeTests)
    internal ContextMenu GroupMenu(Core.Domain.Group group, ContextMenu? into = null)
    {
        var menu = into ?? new ContextMenu(); // `into`: the empty menu a lazy element already holds (FloatingBar.LazyMenus.cs)
        HoldFadeWhileOpen(menu);

        void Add(string glyph, string header, Action click)
        {
            var item = new MenuItem { Header = header, Icon = MenuGlyph(glyph) };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }

        Add("✏", "Rename group…", () => PromptDialog.Ask("Rename group", "New name:", group.Name, owner: this)
            .Tap(name => Report(manager.RenameGroup(group.Id, name))));
        Add("⊟", "Ungroup", () => Report(manager.Ungroup(group.Id)));

        menu.Items.Add(new Separator());

        // Fold the whole group to one line, or open it again (Group.Folded). One item that flips, like the
        // row's Fold row.
        Add(group.Folded ? "▾" : "▸", group.Folded ? "Unfold group" : "Fold group",
            () => Report(manager.SetGroupFolded(group.Id, !group.Folded)));

        // The group's colour belongs here too (#90): the header is a group's own row, so it is the natural
        // place to set it from.
        AddGroupColourPicker(menu, group.Id);

        menu.Items.Add(new Separator());

        // MOVING THE WHOLE GROUP among the bar's rows. Petre: "move them around easily". A member's moves
        // stay inside the box (#85), so without this menu a group had no way to move at all. The
        // same four the row menu has, and "end" passes the workspace count, which is always past the last
        // row, for the manager to clamp.
        Add("▲", "Move group up", () => Report(manager.MoveGroup(group.Id, -1)));
        Add("▼", "Move group down", () => Report(manager.MoveGroup(group.Id, +1)));
        Add("⤒", "Move group to top", () => Report(manager.MoveGroupTo(group.Id, 0)));
        Add("⤓", "Move group to end", () => Report(manager.MoveGroupTo(group.Id, manager.State.Workspaces.Count)));

        // A group's header has no AddBarItems, so the mode's item is added here too: it is the header that gets a grip,
        // and a user looking at one expects to start arranging from it.
        menu.Items.Add(new Separator());
        AddArrangeItem(menu);

        return menu;
    }

    // A FOLDED GROUP's one line (Group.Folded). Petre: "i should be able to minimize the entire group", and
    // from the mockup, the line keeps every member one click away: "DESKBAR ▸ app · release · store · 10 ●".
    //
    //   * The group's name first, in the header's capitals and colour, so a folded group still reads as a
    //     group and not as one more workspace.
    //   * Then each member's NAME as its own switch target. Folding the group to a bare name would have
    //     turned "go to release" into two clicks, unfold and pick; this keeps it at one.
    //   * Then how many windows the members hold between them, and the attention dot when any of them is
    //     asking for you: the same FoldMark a folded row carries, for the same reason.
    //
    // One line, clipped rather than wrapped: a group with more members than fit loses the last names off the
    // right end, and its menu's Unfold group is how to reach them. Like a long caption, the line still asks
    // for its whole width on a bar that has never been resized (SizeToContent); once the bar has a stored
    // width, the clip is what applies.
    //
    // The workspace you are on is NOT hidden by this: RebuildCore draws its full row under the line, the same
    // rule a folded row follows. Its name stays on the line too, so the line never changes as you move
    // between members.
    //
    // No twin across the seam, unlike the header: the names are click targets, and the right half repeating
    // them would put two copies of every switch on one line.
    // `fadeStep`: the group's freshest member's step (FloatingBar.Recency.cs), which dims the group's name on the line.
    UIElement FoldedGroupLine(Core.Domain.Group group, IReadOnlyList<WorkspaceGroup> members, int fadeStep = 0)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(4, 2, 4, 1) };

        TextBlock Label(string text, Brush foreground) => new()
        {
            Text = text,
            FontSize = GroupHeaderFontSize,
            FontWeight = FontWeights.Bold,
            Foreground = foreground,
            LineHeight = GroupHeaderFontSize + 2,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
        };

        // The grip of arrange mode (FloatingBar.Arrange.cs), before the group's name.
        if (ArrangeGrip() is { } grip) line.Children.Add(grip);
        line.Children.Add(Label($"{group.Name.ToUpperInvariant()} ▸ ", GroupHeaderAt(fadeStep)));

        members.Select((m, at) => (m, at)).ToList().ForEach(x =>
        {
            if (x.at > 0) line.Children.Add(Label(" · ", TimeMarkForeground));

            // The current member's name in the group's bright colour, as a current row's caption is, so the
            // line says which of them you are in even before the eye reaches the full row below it.
            var resting = x.m.IsCurrent ? CurrentRowForeground : RestingCaption(DrawnStepOf(x.m.Workspace.Id)); // each name dims with its own workspace (FloatingBar.Recency.cs)
            var name = Label(x.m.Workspace.Name, resting);
            var button = new Button
            {
                Content = name,
                // Chrome-less, like the row captions (see BareButton), and Transparent rather than null so the
                // whole name is hit-testable.
                Template = BareButton,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"Switch to {x.m.Workspace.Name}",
            };
            // Hover lights the name the way a row's caption lights, which is the only sign it is clickable.
            button.MouseEnter += (_, _) => name.Foreground = CurrentRowForeground;
            button.MouseLeave += (_, _) => name.Foreground = resting;
            var id = x.m.Workspace.Id;
            button.Click += (_, _) =>
            {
                // The same claim a caption makes: this Click is the switch, so nothing further along the
                // release may perform another.
                MarkPressConsumed();
                if (ClickTrace.On) ClickTrace.Write($"folded-group-click {x.m.Workspace.Name}");
                Report(manager.Switch(id));
            };
            line.Children.Add(button);
        });

        var windows = members.Sum(m => m.Running.Count);
        var attention = members.Any(m => m.Running.Any(r => r.WantsAttention));
        line.Children.Add(FoldMark(windows, attention, GroupHeaderFontSize, GroupHeaderFontSize + 2));

        // Transparent, so a right-click anywhere on the line (not only on a name) reaches the group's menu;
        // a null Background would let it fall through to the bar's own.
        var holder = new Border
        {
            Child = line,
            Background = Brushes.Transparent,
            ClipToBounds = true,
        };
        LazyMenu(holder, menu => GroupMenu(group, menu)); // filled on the first right-click (FloatingBar.LazyMenus.cs)
        System.Windows.Automation.AutomationProperties.SetName(holder, $"{group.Name} (folded)");
        RegisterArrangeHeader(group.Id, holder); // a folded group's header, for an arrange drag (FloatingBar.ArrangeDrag.cs)
        return holder;
    }

    // Dimmer than a workspace label, because it names something you cannot go to. The rows below it
    // are the targets, and the header should not compete with them for the eye.
    static readonly Brush GroupHeaderForeground = Frozen(0xB0, 0xE0, 0xE0, 0xE0);

    // Smaller than a workspace label for the same reason it is dimmer, and small enough to answer
    // #91's "should cost the bar almost nothing" while still being a right-click target.
    // Every text size on the bar went up by half a point together (Petre: "let's increase font sizes by the
    // smallest amount"), so they keep their proportions to one another. The size itself is now
    // GroupHeaderFontSize in FloatingBar.TextSize.cs: 9.5 plus the configurable offset.

    // A group's members, drawn as one thing (#42, from the days of child workspaces). Petre: "make the children more
    // apparent, maybe group them together with an outline or a ring."
    //
    // The other three signals -- indent, spine, shared lane colour -- all answer "is this row a
    // member", one row at a time. This answers "which rows belong together", which is the question a
    // glance actually asks and the only one that cannot be answered by looking at a single row.
    //
    // In the group's colour, at a third of the spine's strength: it has to be findable without
    // becoming the loudest thing on a surface whose whole job is showing icons. The current-row
    // ring is deliberately brighter and rectangular against this one's rounder, dimmer box, so the
    // two never read as the same claim.
    //
    // #91 added the two things that make membership readable at a glance rather than merely stated.
    // The LANE now belongs to the box: it is painted once behind every member, so a group is one
    // continuous band of colour instead of a stack of separately tinted rows that happen to share a
    // hue. And the left edge is drawn thicker than the other three, which turns the outline into a
    // bracket down the side of the group: the eye reads a bracket as containment without having to
    // trace a whole rectangle.
    //
    // Petre: the members "don't read as its children... they look like ordinary neighbouring rows
    // that happen to sit under a label."
    //
    // With the ACCENT RAIL style ("try b") the box is gone: each member's own rail already carries the
    // group's colour, so a box around them would be a third coat of the same claim. What says "these belong
    // together" is a thin line in the group's colour down the left, tying the rails into a tree, and the
    // members indented a little beside it. `lane` is no longer painted behind them; only the current row is
    // tinted now.
    // `acrossSeam`: the line is drawn again where the right half begins (see AcrossSeam).
    static UIElement FamilyBox(IReadOnlyList<UIElement> rows, Brush? outline, Brush? lane, bool acrossSeam = false)
    {
        _ = lane;
        var stack = new StackPanel();
        rows.ToList().ForEach(row => stack.Children.Add(row));
        UIElement content = stack;
        if (acrossSeam && outline is not null)
        {
            var both = new Grid();
            both.Children.Add(stack);
            both.Children.Add(AtRightHalf(new Border
            {
                Width = 1,
                Background = outline,
                HorizontalAlignment = HorizontalAlignment.Left,
                // Back by the box's own padding and edge, so this line sits where the right half's rails do.
                Margin = new Thickness(-(FamilyGap + 1), 0, 0, 0),
                IsHitTestVisible = false,
            }));
            content = both;
        }
        return new Border
        {
            Child = content,
            Background = Brushes.Transparent,
            BorderBrush = outline ?? Brushes.Transparent,
            BorderThickness = new Thickness(1, 0, 0, 0),
            Padding = new Thickness(FamilyGap, 0, 0, 0),
            Margin = new Thickness(3, 1, 0, 1),
        };
    }

    // Between the group's line and its members' rails. Petre: "bring the bars closer together", and from the
    // mockup, "closer sideways": 3 DIP down to 1, so the line and the rails read as one bracket rather than as
    // two marks that happen to be near each other. Not 0: touching, a 1 DIP line in the group's colour and a
    // 3 DIP rail in the same colour would merge into one thicker rail and the group line would vanish.
    const double FamilyGap = 1;

    // The bracket down the left of a group. Wide enough to read as a deliberate edge rather than as
    // the same hairline the other three sides are, narrow enough that it costs the icons almost
    // nothing: it eats into the row's width exactly like the nested spine does.
    const double GroupBracketWidth = 3;

    // Task 11 fix round 5: a 1px, ~20%-opacity hairline between rows so adjacent
    // workspace groups read as visually distinct at a glance, without adding real
    // borders/backgrounds that would compete with the icons themselves.
    //
    // Accent rail style ("try b"): no hairline any more, just a little space. Each row's rail ends a pixel
    // or two short of the row's edges, so the rails stacked down the bar already show where one row stops
    // and the next begins; a line across the bar on top of that would be the bar's loudest element.
    static UIElement Separator() => new Border
    {
        Height = 2,
        Background = Brushes.Transparent,
    };

    // groupLabel is the group's full human name ("Pinned", "GEPHA", "Main") -- used in the
    // hover info line and as the drop-target readout, where the visualLabel "📌" would be
    // too terse. groupKey/onDrop mirror WindowGroupsView.AddGroup: a null onDrop means
    // "rows here drag FROM this group, but nothing can be dropped ONTO it" (the Unplaced
    // catch-all).
    // tint (Petre: "i also want different colors for different workspaces in the lanes") is the
    // lane's own colour, or null for the rows that are not workspaces -- pinned, unbound
    // desktops, Unplaced -- which stay neutral so a coloured lane always means "a workspace".
    // rowKey identifies this row to the switch gesture (see rowRings). Null for rows the chord
    // can never land on: 📌 Pinned, "Unplaced", and unbound desktops -- the chord walks
    // WORKSPACES, so only those need to be repaintable.
    // `folded` is the workspace's own fold (Workspace.Folded): the row is drawn as its name line, with how
    // many windows it holds and the attention dot, and no icons. The setting as stored, not whether it is
    // drawn folded right now: GroupRow decides that (a folded row you are on still shows its icons), and the
    // menu has to offer Unfold on such a row because the setting is still on.
    //
    // It replaced the minimized row (#52, #111), which scaled the icons to 0.43 and kept them all: smaller,
    // but not out of the way, which is what Petre was after ("so i don't see any icons in it").

    // #109: "make the pinned row at the top of the bar smaller in height." It holds a window or two
    // and does not earn a full row.
    //
    // The scale reaches the icons through LineOf, so clicks, drags, drops and the aim highlight keep
    // working on the shrunk row with no second implementation.
    //
    // There is a decision pulling the other way and it is why this is 0.8 rather than a third: the
    // pinned row's icon stack carries a full line's height DELIBERATELY, because dropping onto it is
    // the only way to pin a window from the bar, and shrinking a row shrinks the target you have to
    // hit. A fifth off is visible without turning the bar's one pin gesture into a game of darts.
    const double PinnedRowScale = 0.8;

    // The spine down the left of a row. It began as a nested row's mark, two pixels in its parent's colour;
    // with the ACCENT RAIL style (Petre picked "B" from the design mockups: "try b") every workspace row
    // wears one, in its own colour, as the row's colour now that the row itself is no longer tinted. Three
    // pixels, as in the mockup: it has to carry the colour on its own.
    const double SpineWidth = 3;

    // NOT a click target of its own, and this was tried. An expanded row is one window per line, each
    // filling its column, so there is nowhere on it to click for the workspace without picking a window.
    // Petre asked for one ("i want the expanded bar to be clickable so that i don't have to click the
    // window, but the bar"), chose the rail from six mockups, rejected a 10 DIP stripe on sight ("i don't
    // like the thick left panel"), was shown an 8 DIP click band holding the thin stripe, and ended it:
    // "i don't think i need that bar at all". A click on any window line lands in that workspace anyway,
    // so the band bought a different focused window and nothing else. If it comes back, the band version
    // is in the history of the pull request that added the docked grip rule (2.1.39).

    // Petre: "maybe a little indented", then, on seeing it against the row above: "gap before the
    // beginning of the left edge and the browser icon."
    //
    // It was ten, which is small for a tree view and large for this bar -- a nested row's first
    // icon stood a whole third of an icon clear of its parent's, and on a surface where every row
    // is read against the row above it that gap is the loudest thing about the row. It cost icon
    // room on every nested row too.
    //
    // Just the spine's width and its margin now, so the icons begin exactly where the spine ends:
    // no gap at all, and no overlap either. The indent has stopped being a signal of its own,
    // which it can afford to be -- the family outline (#42) draws the relationship around the
    // whole family, which is a stronger statement than a per-row indent ever made, and the spine
    // and the shared lane colour are both still there saying it row by row.
    //
    // Taken out of the icons' own space rather than the row's, so a nested row still starts and
    // ends where every other row does and the monitor alignment (#39) still lines up across rows.
    const double NestedIndent = SpineWidth + 1;

    // `desktopId` is the UNBOUND desktop this row draws, and it is the mirror image of rowKey: one
    // is set for a named workspace, the other for a desktop that has no workspace yet, and never
    // both (#149). It exists so the row can offer to name that desktop, which is the only action an
    // unbound row has. Null on every other kind of row, including the Unplaced catch-all, which is
    // not a desktop at all.
    // `titledList` draws the current workspace's titled list at the bottom of the bar (see RebuildCore)
    // instead of an icon row.
    // `fadeStep`: how faded a workspace row's name is drawn, 0 (fresh) to 16 (idle), from FloatingBar.Recency.cs. 0, today's
    // resting colour, for every row that is not a workspace.
    // `bookmarks`: the workspace's bookmark chips to draw after its windows (FloatingBar.Bookmarks.cs), already less
    // the running ones. Only a workspace row passes any, and only with its `rowKey`, which a chip's click needs.
    UIElement GroupRow(string visualLabel, string groupLabel, bool isCurrent, Func<Result>? switchTo, string groupKey, Action<WindowHandle, int?>? onDrop, IEnumerable<WindowRow> rows, Brush? tint = null, Guid? rowKey = null, bool folded = false, bool nested = false, Brush? spine = null, bool pinned = false, Guid? desktopId = null, UIElement? captionContent = null, bool titledList = false, bool asking = false, bool pinnedWorkspace = false, bool tiled = false, int fadeStep = 0, IReadOnlyList<Bookmark>? bookmarks = null)
    {
        // No chips without a workspace to open them in.
        IReadOnlyList<Bookmark> chips = rowKey is null ? [] : bookmarks ?? [];

        // Background MUST be non-null for a panel to take part in hit testing at all --
        // a null Background leaves gaps between icons that swallow nothing and report no
        // DragOver, making drops land unpredictably. Transparent is the standard fix.
        //
        // `idle` rather than a literal Transparent everywhere below: the drag highlight
        // replaces this Background and has to put the LANE COLOUR back on leave, not
        // transparent, or dragging over a workspace would permanently strip its tint.
        var idle = tint ?? Brushes.Transparent;

        // The order the manager gives, as it is. This used to be held still while the pointer was inside
        // the row (the hover freeze, RowOrderFreeze), because the order followed z-order and a click
        // would otherwise move the icon you had just clicked. The order is stable now (first seen, moved
        // only by dragging, see WorkspaceManager.MoveWindowInOrder), so there is nothing to hold, and
        // holding would hide a rearrangement until the pointer left the row it was made in.
        //
        // The current workspace's titled list also shows the PINNED windows. Petre: "i want to show the
        // pinned windows in the active taskspace as well, so the beeper." A pinned window is on every
        // workspace, so on the one you are standing on it is as much a window you might want to read the
        // title of as any other. Added after the workspace's own windows, and a stable sort by screen
        // puts each one at the end of its screen's column. They stay in the pinned row as well ("as
        // well"), and each is marked with a pin in its title (see Titled) so a window that follows you
        // everywhere is not mistaken for one that lives here.
        var titled = titledList;

        // A COLLAPSED row is clicked as a whole, icons included. Petre: "clicking a collapsed bar,
        // i want it to not let me select what to open, but the entire bar is selected, with its previously
        // active programs", "then click whatever you want after the bar is expanded". So on a row that expands
        // when clicked, an icon no longer jumps to its own window: the click falls through to the row's switch,
        // which lands on the window that was in front there last time (WindowRow.WillActivate, the halo), and
        // the row opens into its titled list, where each window is picked by name. The same with the list on the
        // screens, where after the switch every strip shows that workspace's windows as tabs to pick from. Petre,
        // with the strips on: "i want to not be able to click and activate individual windows in collapsed
        // workspaces". Not with the list at the bottom, where an icon keeps its click as before
        // (AppState.CollapsedBarClickApplies). Never the current row, where the icon's click is
        // the minimize toggle, nor a row with no switch (the pinned row). A SETTING, on by default
        // (AppState.CollapsedBarSwitchesWhole): "make this default, config option to disable". Off, an icon on a
        // collapsed row brings its own window up, as it did before.
        var wholeRow = manager.State.CollapsedBarClickApplies && manager.State.CollapsedBarSwitchesWhole
            && !titled && !isCurrent && switchTo is not null;
        var own = rows.ToList();
        var ordered = titled
            ? own.Concat(pinnedNow.Where(p => own.All(r => r.Window.Handle != p.Window.Handle)))
                .OrderBy(r => r.MonitorRank.GetValueOrDefault(int.MaxValue))
                .ToList()
            : own;

        // A workspace with NO windows shrinks to its name line (accent rail style, "try b"): an empty row of
        // icon lines is a full row of nothing, and Petre's bar has several, which is a good part of why it is
        // nearly as tall as the screen. The name is still the whole row's click and drop target. Not the pinned
        // row (it holds the bar's buttons and is the pin drop target), and not a row with a caption of its own.
        //
        // The name used to carry a dim "· empty" too. Petre: "remove empty word from empty bars". A row that is
        // only its name already says it holds nothing, so the word said it twice, and it pushed long names into
        // an ellipsis.
        //
        // Never the titled list, which keeps its floor of empty lines even with nothing in it (see
        // WindowListLines): a list that collapsed to its name when its last window left would be the very resize
        // the floor exists to stop.
        //
        // Nor a row with bookmark chips: "an empty workspace with bookmarks shows only the chips" (the bookmarks spec),
        // which is exactly when they are most use, since there is nothing running there yet.
        var emptyRow = ordered.Count == 0 && chips.Count == 0 && !pinned && captionContent is null && !titled;

        // A FOLDED row is drawn the way an empty one is, as its name line alone, and for the opposite reason:
        // it has windows, and you have said you do not want to see them. Not while it is the workspace you are
        // ON: you fold a workspace because you are not working in it, and once you have switched there you are,
        // so a row hiding its own windows then would be a trap. Not the titled list either, which is the same
        // "you are here" fact, or a row the pointer has opened (see `expanded` in RebuildCore). Leaving it
        // folds it again on the next rebuild, with nothing to remember, because the setting never changed.
        var foldedNow = folded && !isCurrent && !titled;

        // What the folded name line says about what it hides: how many windows, and whether any of them is
        // asking for you. The count is left off an empty row, where "· 0" would say what the bare name
        // already does. The dot is the one thing folding must never hide: a message you would miss because you
        // folded the workspace it arrived in would make folding a trap of its own.
        (int Windows, bool Attention)? foldMark = foldedNow ? (own.Count, own.Any(r => r.WantsAttention)) : null;

        // Petre: "do you think it would make more sense if the captions for the spaces were on
        // the right and icons started from the left edge?"
        //
        // Yes, and for a reason worth writing down. Labels differ in width -- "Messaging" against
        // "Work" -- so with the label first, the ICONS started at a different x on every row: a
        // ragged column of the one thing on this surface you aim at and click. Icons are the
        // content; they get the clean edge. Labels become a right-hand gutter, which suits them,
        // since they are secondary once every lane carries its own colour and the current one is
        // bold.
        //
        // A Grid rather than the StackPanel this used to be: two columns, icons in a star-width
        // one pinned left, label in an auto-width one on the right. Because rows stretch to the
        // bar's full width, that right column lines every label up against the same right edge,
        // so the raggedness moves to where nothing is aimed at.
        // Petre: "shall we try adding workspace captions at the top of every workspace, as it is with
        // sparrow group, but without groups?" -- the caption treatment #91 gave a group's
        // header, applied to every row.
        //
        // The name moves ABOVE the icons, so the icons get the row's FULL width. That is the thing three
        // earlier attempts were reaching for: with no gutter and no name in the line, every row's icon area
        // is the same width, so equal star halves put the monitor hairline on the SAME x in every row --
        // #99's shared middle, with nothing shared and nothing to keep in step. Petre, arriving at the same
        // place: "then, middle separation would make more sense, with a hairline separator."
        //
        // It also ends the collision that killed the centred name (#103): a caption on its own line cannot
        // be reached by icons, however many a workspace has.
        //
        // The cost is vertical, which is why it is a CAPTION: about a third of a row each, the height #91
        // measured for the group header, rather than a full row per name.
        // A FIXED caption gutter on the right, the same width on every row. Petre: "let's try giving captions
        // fixed space on the left, all captions get the same width. keep small text to and multiline if it
        // doesn't fit in that small space", then "on the right, not left".
        //
        // Fixed rather than Auto, and fixed rather than shared. Auto is what made the hairlines disagree:
        // each row's icon area was the row minus ITS OWN name, so every row split a different width in half.
        // Shared (#70) fixed that and cost the longest name's width on every row, which he called "quite
        // bad". A constant fixes it too and costs the same on every row whatever the names are -- and a name
        // that does not fit wraps inside it rather than widening anything.
        //
        // And now the caption goes back ABOVE the icons, but at the TOP LEFT this time. Petre: "let's
        // redesign so that caption is not on the right, but at the top left". This is the b30a355 layout
        // with its one rejected detail fixed: that caption was centred, and "captions in the middle are
        // bad, move to the left" is what sent it into a gutter in the first place. Left-aligned on its own
        // line it keeps everything the gutter bought (every row's icon area is the same width, so the lanes
        // line up) and gives the gutter's 58 DIP back to the icons. The cost is height: one caption line
        // per row, which he accepted when asked.
        //
        // So: one column, two rows. Row 0 is the caption line (Auto, as tall as the clamped name); row 1
        // holds the icon lines. The spine and the row ring span both, so a row is still one shape.
        var container = new Grid { Background = idle };
        container.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Petre: "if any one workspace grows too wide, then it's inefficient... there's an icon
        // limit, and if that's exceeded, then it's the next row that needs to be added."
        //
        // So the icons column is now a VERTICAL stack of horizontal lines rather than one long
        // horizontal strip. A WrapPanel would be the obvious control and is wrong here: it
        // wraps against an available width, and this window is SizeToContent, so the width it
        // would wrap against is the width it is trying to compute. Chunking by count sidesteps
        // that circularity entirely and is deterministic.
        //
        // Centred vertically as a block, so a wrapped workspace keeps ONE label beside the
        // whole lane rather than one per line.
        // Stretch, not Left, since the monitor groups align to the row's ENDS (#39) -- and the
        // right-hand end has to be the bar's, not this row's own content width, or a row with few
        // icons would push its second group to a different x than the row above it.
        //
        // Costs nothing on a bar that has no width of its own: SizeToContent makes the star column
        // exactly as wide as the widest row, so stretching to it changes nothing anyone can see.
        // How much smaller this row's ICONS are drawn: #109 shrinks the pinned one. Declared here because
        // LineOf needs it while the lines are being built, and it no longer reaches the row container at
        // all -- see the note where the transform used to be applied.
        var scale = pinned ? PinnedRowScale : 1.0;

        // THE TITLED LIST (`titledList`, the section at the bottom of the bar): one window per line in its
        // screen's column, icon and TITLE. Petre: "can we try to recreate the actual taskbar in the
        // workspace?", "with window titles, vertically arranged", "active workspace only", "so i don't have
        // to look at the taskbar for window titles". From the mockups he picked the version that keeps the
        // two screens as two columns, like the icon rows. It then moved out of the workspace's own row to
        // the bottom of the bar (see RebuildCore), "so workspaces don't change sizes every time i click
        // them".
        //
        // The cost he chose it with, written down: a column at his width (about 80 DIP) leaves room for
        // roughly 8 characters of title after the icon, so most titles are cut short. Widening the bar
        // is what buys more.
        //
        // Everything else about an icon carries over unchanged, because each line IS the icon button with
        // a title added (see Titled): click, drag, the active fill and outline, the hover card, the
        // landing-spot outline. (`titled` is set at the top of this method, because it also decides
        // whether the pinned windows join the list.)

        var icons = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            // The "one icon line's worth even when empty" floor (#76) is NOT here any more: it moved
            // onto each line, in LineOf, where the comment carries the measurement that moved it.
            // A row of lines that each carry the floor has it too, so an empty workspace's row is
            // still the height of a row holding one window and the pinned row's drop target is still
            // full height -- and the mark inside the line now has the same space to centre in on
            // every row, which a floor at this level could not give it.
            // The indent for a nested row (#42) used to be a margin HERE, and the claim written
            // beside it -- that taking it out of the icons' space keeps the monitor alignment
            // lined up across every row -- was measured false: this panel holds the lane grids,
            // so indenting it indents them, and his dump showed those rows' hairline 2 DIP right
            // of everyone else's. It is passed to LineOf now and applied inside the first lane.
        };

        // Built BEFORE the icons, which it did not used to be. Once the bar has a width the user
        // dragged, how many icons fit on a line depends on what the label leaves them -- and the
        // label's own width depends on nothing, so measuring it first is safe and settles the
        // question with no layout circularity. setHover is null exactly when this row has no
        // destination (see RowLabel), which keeps the Pinned and Unplaced rows inert below.
        // captionContent replaces the label outright, and exactly one row uses it: the pinned row,
        // whose cell now holds the bar's own two buttons instead of a pin glyph (#173). No setHover
        // either, which changes nothing -- RowLabel already returns null for a row with no
        // destination, and the pinned row has never had one.
        var (label, setHover) = captionContent is null
            ? RowLabel(visualLabel, isCurrent, switchTo, caption: true, currentColour: spine, timeFor: rowKey, fold: foldMark, asking: asking, pin: pinnedWorkspace, tiled: tiled, fadeStep: fadeStep)
            : (captionContent, (Action<bool>?)null);

        // Collected as they are built, because the hover wiring below needs the BUTTONS and
        // icons.Children now holds line panels. Reading icons.Children there instead would
        // still compile, match nothing, and silently stop suppressing the label highlight over
        // an icon -- a failure with no error and no crash.
        var iconButtons = new List<UIElement>();

        // The row's free space, every line's, collected the same way and for a similar reason: the hover
        // below lights it, and it only exists once the lines have been built.
        var washes = new List<Border>();

        // Every icon in the row with its window, for placing a dropped icon between two of them.
        var slots = new List<IconSlot>();

        // Petre: "sort icons in workspaces by monitors", then -- after the numbered badges that
        // first carried it were rejected -- "let's go with the hairline separator", and "let that
        // separator be not in the middle, each workspace has its own place for it".
        //
        // The mark is drawn LEADING each monitor's group ("show a hairline at the beginning or
        // end"), which is what lets a row whose windows all sit on one screen still say WHICH
        // screen -- the case a divider-between-groups structurally could not answer. Rows are
        // already sorted by monitor, so a group begins wherever the number changes.
        //
        // Nothing at all for the first monitor: "there should be no padding in the beginning of
        // the icons if it's on the first monitor". Absence is the mark, and monitor 1 can only
        // ever be the first group, since the sort is ascending.
        //
        // `previous` deliberately spans ALL the lines of this row rather than resetting per line.
        // Petre: "gepha workspace, second line has a line in front." A marker was forced at the
        // start of every line, so a group split by the five-icon wrap re-announced itself
        // underneath even though nothing had changed -- a mark that looked like a boundary and
        // was really just a line break. A continuation line now inherits from the line above it,
        // which is how wrapped text reads anyway, and a marker appears only where the monitor
        // genuinely changes -- including at a line start, when the change happens to fall there.
        // Which icons OPEN a monitor group, decided in one pass over the whole row instead of
        // while rendering it. The width-driven wrap below has to know what every icon costs before
        // any line exists, and an icon that carries a marker costs 5 DIP more than one that does
        // not -- a line that ignored that would overflow by exactly as many markers as it holds.
        //
        // Keyed on RANK, not on the display number: rank 0 is the primary display and draws
        // nothing. Grouping and ordering still follow the display number, which is what Petre
        // asked for originally ("first icons from monitor1, then monitor2"); only how loudly each
        // group announces itself has changed.
        //
        // The comparison spans the whole row rather than resetting per line, which is the same
        // rule the `previous` variable this replaces carried, and for the same reason: a group
        // split by a wrap must not re-announce itself on the continuation line (Petre: "gepha
        // workspace, second line has a line in front").
        var opensGroup = ordered
            .Where((r, i) => showMonitorMarkers && r.MonitorRank.GetValueOrDefault(0) > 0 && r.Monitor.HasValue
                             && r.Monitor.Value != (i == 0 ? -1 : ordered[i - 1].Monitor.GetValueOrDefault(-1)))
            .Select(r => r.Window.Handle)
            .ToHashSet();

        // WRAPPED PER SCREEN, against that screen's own share of the row. Petre: "newline if icons can't
        // fit."
        //
        // This is the other half of putting the hairline dead centre. Removing the width floor made the
        // halves exactly equal, which also removed what used to protect an overfull half from being clipped
        // (#58: "icons in sparrow are not fully shown"). Wrapping against the whole row could not help,
        // because a half measuring itself against space the other half owns never reaches the limit -- the
        // same mistake #103's flanks made. Each screen's group gets its equal share of the row, minus the
        // marks, and runs onto another line when it fills.
        // The lanes are EVERY KNOWN SCREEN, not the screens this row happens to use, and getting that
        // wrong is what made the wrap look broken. Petre: "personal has 4 icons on the left screen, only
        // part of the fourth icon fits." All four sat on one screen, so this saw a single group and gave
        // it the whole row -- 175 DIP, room for seven -- while LineOf divided that row into two equal
        // halves of 83 anyway and clipped the fourth at 3.4 cells. The wrap was not failing to fire; it
        // was budgeting against a row width that no row is ever laid out at.
        //
        // So the divisor has to be the same one LineOf uses, which means asking the same question it
        // asks: markers on, and screens known? then a lane per screen. Otherwise the runs pack, and pack
        // without marks between them.
        //
        // Still unprotected on a bar that has never been resized (Width NaN, the fixed rule below): the
        // lanes are stars, WPF measures a star under infinite width as its content, and the bar then
        // arranges every row at the WIDEST row's width -- so a lopsided row can still be squeezed below
        // what it measured. It resolves itself the moment a width is stored, which happens on the first
        // resize and is restored from state afterwards.
        var groups = ordered.GroupBy(r => r.MonitorRank.GetValueOrDefault(0)).OrderBy(g => g.Key).ToList();
        var lanes = showMonitorMarkers && monitorByRank.Count > 0 ? monitorByRank.Count : Math.Max(1, groups.Count);
        var share = lanes <= 1
            ? IconRoom()
            : (IconRoom() - (showMonitorMarkers ? (lanes - 1) * LaneGapWidth : 0)) / lanes;

        // One lane's wrap, as a function rather than written inline, so a lane's bookmark chips are wrapped by exactly
        // the same arithmetic as its windows (ChipLayout): a chip is IconCellWidth wide, like an icon.
        IReadOnlyList<IReadOnlyList<T>> Wrap<T>(IReadOnlyList<T> cells) =>
            double.IsNaN(Width)
                // No width of its own yet: the fixed five-per-line rule, now applied per screen rather
                // than per row, which is the same rule doing the same job in a narrower space.
                ? IconRowLimit.Lines(cells)
                // The 3-icon floor is a rule about a LINE, and the line is split between lanes, so
                // each lane gets its share of it. Undivided it outvoted the width it was measuring:
                // a 61 DIP lane holds two cells, the floor said three, and the third was clipped.
                : IconRowLimit.LinesThatFit(cells, _ => IconCellWidth, share,
                    Math.Max(1, IconRowLimit.MinimumIconsPerLine / lanes));

        var perGroup = groups
            // A titled row puts every window on a line of its own: it is a list, not a strip.
            .Select(g => titled
                ? g.Select(r => new List<WindowRow> { r }).ToList()
                : Wrap(g.ToList()).Select(line => line.ToList()).ToList())
            .ToList();

        // THE BOOKMARK CHIPS go after the windows of the row's FIRST screen lane (the spec's option A), wrapped WITH
        // them while they all fit on the windows' last line, else on lines of their own under them (ChipLayout.Split
        // decides, with Wrap's arithmetic) and gives back, per line, which
        // windows and which chips it holds. So the lane's lines are replaced by those, and chipLines[i] is what line i
        // of the row adds after its windows (LineOf draws them at the end of the first lane).
        //
        // The first lane is the one LineOf fills first: the lowest screen rank when the bar lays rows out per screen
        // (where a window with no resolved screen joins rank 0 too), the lowest group otherwise. A row with nothing on
        // that screen still gets the lane, holding only chips.
        //
        // A titled row is a list, one window per line, so its chips do not join its lines: they get icon lines of their
        // own under the list (below, ruling P12), wrapped the same way.
        //
        // A CHIP THAT REMEMBERS A SCREEN (Bookmark.Screen, the second bookmarks PR) goes in THAT screen's lane instead,
        // after that lane's windows, by the same rule (ChipLayout.LaneOf; a screen with no lane falls back
        // to the first). So the split above runs once per lane that has chips, and chipLines holds, per row line, the
        // chips each lane adds on it, keyed by the lane's rank: LineOf draws them at the end of that lane. A lane
        // with no windows yet is added as a group of its own, in rank order, so LineOf finds a lane for it.
        IReadOnlyList<IReadOnlyDictionary<int, IReadOnlyList<Bookmark>>> chipLines = [];
        var dividedChips = new HashSet<Guid>();
        // Chips of this row drawn with the same picture wear the windows' ordinal band (ChipOrdinals), counted within
        // the row as a window's ordinal is counted within its group.
        var chipOrdinals = ChipOrdinals(chips);
        if (chips.Count > 0 && !titled)
        {
            var screenLanes = showMonitorMarkers && monitorByRank.Count > 0;
            var firstKey = screenLanes
                ? monitorByRank.Keys.Min()
                : groups.Select(g => g.Key).DefaultIfEmpty(0).Min();
            var byLane = chips
                .GroupBy(chip => screenLanes ? ChipLayout.LaneOf(chip, monitorByRank, firstKey) : firstKey)
                .OrderBy(lane => lane.Key)
                .ToList();
            // `keys` is perGroup's key per index, kept in step as lanes without windows are inserted; the windows of a
            // lane are found in `groups` by KEY, since its indexes stop matching perGroup's after an insert.
            var keys = groups.Select(g => g.Key).ToList();
            var perLane = byLane.Select(lane =>
            {
                var at = keys.IndexOf(lane.Key);
                var windows = groups.FirstOrDefault(g => g.Key == lane.Key)?.ToList() ?? new List<WindowRow>();
                var split = ChipLayout.Split<WindowRow>(windows, lane.ToList(), Wrap);
                var laneLines = split.Windows.Select(line => line.ToList()).ToList();
                if (at >= 0) perGroup[at] = laneLines;
                else
                {
                    // Kept in rank order with the groups, so the row's lines still read lane by lane.
                    var insertAt = keys.Count(k => k < lane.Key);
                    keys.Insert(insertAt, lane.Key);
                    perGroup.Insert(insertAt, laneLines);
                }
                // The divider sets the chips apart from windows, so only when windows sit before them on the same line.
                // A crowded lane puts its chips on lines of their own (ChipLayout.Split), and the line break divides.
                if (at >= 0 && ChipLayout.SharesLine(split.Windows, split.Chips)) dividedChips.Add(lane.First().Id);
                return (Rank: lane.Key, Lines: split.Chips);
            }).ToList();
            var deepest = perLane.Max(lane => lane.Lines.Count);
            chipLines = Enumerable.Range(0, deepest)
                .Select(i => (IReadOnlyDictionary<int, IReadOnlyList<Bookmark>>)perLane
                    .Where(lane => i < lane.Lines.Count && lane.Lines[i].Count > 0)
                    .ToDictionary(lane => lane.Rank, lane => lane.Lines[i]))
                .ToList();
        }

        // One row line per deepest group, with each group contributing its own line at that depth. A group
        // that has run out simply adds nothing, so its half of that line is empty -- which is exactly what
        // the empty half already means everywhere else on this bar.
        //
        // A titled list never draws FEWER lines than the floor (AppState.WindowListMinimumLines, WindowListLines).
        // Petre: "current workspace should be at least 5 slots tall, so that windows can move in and out without
        // causing the size change for the workspace". The extra lines are ordinary empty lines, so each is an
        // empty, droppable half per screen at exactly a line's height, and a window arriving takes one over
        // without the list or anything below it moving.
        var drawn = perGroup.Count == 0 ? 1 : perGroup.Max(g => g.Count);
        var lineCount = titled ? Math.Max(drawn, WindowListLines.Clamp(manager.State.WindowListMinimumLines)) : drawn;
        var drawnLines = Enumerable.Range(0, lineCount)
            .Select(i => perGroup.SelectMany(g => i < g.Count ? g[i] : []).ToList())
            .ToList();

        // Recomputed from the LINES, and it has to be: `opensGroup` above marks the first icon of each group
        // across the whole row, which was right when a continuation line deliberately inherited its
        // neighbour's grouping. Now every line needs the same column structure or the middle would only hold
        // on the first one -- so on each line, the first icon of every group after the leftmost opens a
        // group, and gets the mark that divides the halves.
        var opensLine = drawnLines
            .SelectMany(line => line
                .Select((r, at) => (r, at))
                .Where(x => x.at > 0 && x.r.MonitorRank.GetValueOrDefault(0) != line[x.at - 1].MonitorRank.GetValueOrDefault(0))
                .Select(x => x.r.Window.Handle))
            .ToHashSet();

        // isLastLine carries #102's empty tail halves, which belong to the row rather than to each of its
        // wrapped lines.
        // ...and each line's bookmark chips, by the same index (chipLines above; empty on a row without chips).
        drawnLines.Select((line, at) => (line, at, last: at == drawnLines.Count - 1)).ToList()
            .ForEach(x => icons.Children.Add(LineOf(x.line, showMonitorMarkers ? opensLine : [], groupLabel, groupKey, rowKey, iconButtons, washes, slots, x.last,
                scale, spine is not null ? NestedIndent : 0, titled, wholeRow, isCurrent,
                chips: x.at < chipLines.Count ? chipLines[x.at] : null, dividedChips: dividedChips, chipOrdinals: chipOrdinals)));

        // A TITLED row's chips: icon lines of their own under the window list (ruling P12), rather than squeezed into
        // lines that each hold one window and its title. Wrapped by the same Wrap, so they break where a row's would.
        if (titled && chips.Count > 0)
            ChipLayout.Split<WindowRow>([], chips, Wrap).Chips.ToList()
                .ForEach(line => icons.Children.Add(LineOf([], new HashSet<WindowHandle>(), groupLabel, groupKey, rowKey, iconButtons, washes, slots,
                    isLastLine: false, scale, spine is not null ? NestedIndent : 0, titled: false, wholeRow: false, isCurrent,
                    chips: new Dictionary<int, IReadOnlyList<Bookmark>> { [FirstChipLane] = line }, chipOrdinals: chipOrdinals)));

        // The titled list ends with the items the strips end with: the pinned workspaces' and the previous
        // workspace's (FloatingBar.WorkspaceJumps.cs). Petre: "i want to have pinned workspaces in the workspace, in
        // this layout", "and when at the bottom of the bar".
        //
        // Only in the CURRENT workspace's list: its own row (isCurrent) or the list at the bottom of the bar
        // (CurrentListGroupKey, built with isCurrent false). A row the hold keeps expanded after you left it (see
        // `expanded` in RebuildCore) is titled too, but the items say where the current workspace can take you, so
        // there they read as nonsense: Petre's held Deskbar row ended with "↩ Deskbar", "deskbar in deskbar". The
        // held row still gets the line, empty, so its height does not change while the pointer is on the bar.
        if (titled && jumpsNow is { } jumps)
            icons.Children.Add(TitledListJumps(jumps.Overview, isCurrent || groupKey == CurrentListGroupKey ? jumps.Jumps : []));

        // A child workspace's parent's windows USED to be drawn here, dimmed, on every nested row -- the
        // issue asked for "everything from the main workspace pinned to the nested ones". Petre, seeing
        // it: "ugly. i don't want to see parent's windows in the children. only children but with
        // a better representation that it's a child."
        //
        // Right, and worth keeping the reason rather than just the deletion: a row's icons are
        // what you aim at, so doubling them halves the value of every one. Belonging is a
        // relationship, and a relationship is better drawn once at the edge of the row than
        // restated by copying its contents.
        // Below the caption line. Not drawn at all for an empty row or a folded one, which are their name
        // line alone.
        Grid.SetRow(icons, 1);
        if (!emptyRow && !foldedNow) container.Children.Add(icons);

        // Petre: "only children but with a better representation that it's a child", then "maybe a
        // little indented".
        //
        // Three signals, and they are deliberately all about the row's EDGE rather than its
        // contents -- the icons are what you aim at, and the first version proved that adding to
        // them costs more than it says:
        //
        //   * a spine down the left, in the GROUP's colour;
        //   * the group's lane tint on the row itself (passed in as `tint`), so a group reads as
        //     one colour rather than as two neighbours that happen to touch;
        //   * a small indent on the icons.
        //
        // The spine spans both ROWS of the row (caption line and icons) and sits at its left edge,
        // inside the indent the icons and the caption both give up -- so it lands in space that would
        // otherwise be empty, and costs the row nothing at all.
        // A titled list wears a spine too (its bright one, see ListSpine), with the same indent beside it.
        // And with the accent rail style every workspace row does: the spine IS the rail, so it is drawn
        // whenever the row has one, nested or not.
        if (spine is not null)
        {
            var mark = new Border
            {
                Width = SpineWidth,
                Background = spine,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Stretch,
                // Inset a little top and bottom and rounded, as in the mockup, so stacked rows read as a
                // column of separate rails rather than one stripe.
                Margin = new Thickness(1, 2, 0, 2),
                CornerRadius = new CornerRadius(1.5),
            };
            Grid.SetRowSpan(mark, container.RowDefinitions.Count);
            container.Children.Add(mark);

            // A row whose session asked for the user: the rail flashes orange (FloatingBar.Asking.cs).
            if (asking)
            {
                var flash = AskingRail(mark);
                Grid.SetRowSpan(flash, container.RowDefinitions.Count);
                container.Children.Add(flash);
            }

            // Its twin where the right half begins, across the seam.
            if (AcrossSeam)
                container.Children.Add(AtRightHalf(new Border
                {
                    Width = SpineWidth,
                    Background = spine,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Stretch,
                    Margin = mark.Margin,
                    CornerRadius = mark.CornerRadius,
                    IsHitTestVisible = false,
                }, container.RowDefinitions.Count));
        }

        // The caption line. A workspace name sits at the left, indented on a nested row by the same
        // amount as its icons so the name starts above its first icon and clear of the spine. The pinned
        // row's cell is the bar's two buttons instead (#173), and those stay on the RIGHT, where Petre
        // put them ("have those buttons at the right"): the pinned row has no name, so its caption line
        // is free on the left anyway.
        if (label is FrameworkElement caption)
        {
            // Stretched, now that the header spans the line: Start and search at its left end, the bar's own
            // commands still at its right (each placed by its own alignment inside BarHeader).
            if (captionContent is not null) caption.HorizontalAlignment = HorizontalAlignment.Stretch;
            else if (spine is not null) caption.Margin = new Thickness(caption.Margin.Left + NestedIndent, caption.Margin.Top, caption.Margin.Right, caption.Margin.Bottom);
        }
        Grid.SetRow(label, 0);
        container.Children.Add(label);

        // Its twin where the right half begins, across the seam: the same label, clickable the same way, and lit
        // by the same hover. Only for a real caption, not the pinned row's header.
        if (AcrossSeam && captionContent is null)
        {
            var (twin, twinHover) = RowLabel(visualLabel, isCurrent, switchTo, caption: true, currentColour: spine, timeFor: rowKey, fold: foldMark, pin: pinnedWorkspace, tiled: tiled, fadeStep: fadeStep);
            if (twin is FrameworkElement twinCaption && label is FrameworkElement firstCaption) twinCaption.Margin = firstCaption.Margin;
            var holder = AtRightHalf(twin);
            Grid.SetRow(holder, 0);
            container.Children.Add(holder);
            var firstHover = setHover;
            if (firstHover is not null || twinHover is not null)
                setHover = on =>
                {
                    firstHover?.Invoke(on);
                    twinHover?.Invoke(on);
                };
        }

        // THE ROW'S RING, and it is a stroked Rectangle rather than the Border's own BorderBrush for
        // one blunt reason: Petre wants the trail told apart by pattern -- "current - solid - previous
        // - dashed; one before that - dotted" -- and a Border cannot draw a dashed edge at all. There
        // is no dash property on it and no brush that fakes one honestly, since a tiled brush would
        // dash the horizontal edges and smear the vertical ones.
        //
        // Drawn OVER the border band the box below still reserves, not instead of it. The box keeps
        // its 2px transparent thickness on every row, which is what stops a SizeToContent bar
        // resizing every time the current row moves; this rectangle just paints in that reserved
        // space. Hence the negative margin of half the thickness: the rectangle's edge sits in the
        // middle of the band, and a stroke centred on it covers the band exactly.
        //
        // Added last, so it paints over the icons and the label, and hit-test invisible, so it cannot
        // swallow a click at the row's edge -- the row's own press handling is what makes a row
        // clickable and it lives below this.
        var ring = new Rectangle
        {
            Margin = new Thickness(-RowRingThickness / 2),
            StrokeThickness = RowRingThickness,
            Stroke = Brushes.Transparent,
            // A pixel more than the box's own 3, because this sits a pixel further out.
            RadiusX = 4,
            RadiusY = 4,
            IsHitTestVisible = false,
        };
        Grid.SetRowSpan(ring, container.RowDefinitions.Count);
        container.Children.Add(ring);
        // The current row's solid white ring. It was dropped with the accent rail style (1.23.0, "try b") on
        // the argument that the tint, the bright rail and the coloured name already said "you are here" and a
        // ring would be the same claim a third time. Petre, after living with it: "bring the ring around the
        // current workspace". So it is back, and ApplyCandidate repaints it the same way on every gesture.
        PaintRing(ring, isCurrent ? CurrentRowRing : Brushes.Transparent, SolidRing);

        // Hover freeze: hold this row's icon order while the pointer is inside it. Wired for
        // EVERY row, including the ones that can never re-sort (📌 Pinned and Unplaced have no
        // z-order): entering an inert row still has to RELEASE the row you came from, and routing
        // that through the same pair of handlers is what makes "the row under the pointer" the
        // whole rule, with no row that quietly does not count.
        //
        // `ordered` rather than `rows`: the capture must be what is on screen, which is this list.
        // Right-click a workspace row -> rename it, put a new one before or after it, or move it
        // (#40). Only on real workspaces: rowKey is null for 📌 Pinned, for unbound desktops and
        // for the Unplaced catch-all, none of which HAS a workspace to rename or reorder.
        //
        // On the container, so the whole row answers -- label, lane and the empty space between.
        // The icons keep their own menu and win over this one, because ContextMenuService opens
        // the menu of the INNERMOST element that has one, which is exactly the right split:
        // right-clicking an icon is about that window, right-clicking anywhere else on the row is
        // about the workspace.
        // Both built on the first right-click, not now (FloatingBar.LazyMenus.cs).
        if (rowKey is { } workspaceId) LazyMenu(container, menu => WorkspaceMenu(workspaceId, visualLabel, folded, menu));
        // ...and an UNBOUND desktop's row gets a menu of its own (#149). Petre: "right-clicking on
        // the default desktop (desktop1) doesn't do anything, no context menu for it."
        //
        // The reasoning above still holds for 📌 Pinned and Unplaced: neither is a workspace and
        // neither ever will be, so there is nothing to put on a menu for them. An unbound desktop is
        // different in kind. It is not a non-workspace, it is a workspace nobody has named yet, and
        // the row under the cursor is where that intention actually occurs. Right-clicking it used to
        // land on nothing at all, which reads as broken rather than as a decision.
        else if (desktopId is { } desktop) LazyMenu(container, menu => DesktopMenu(desktop, visualLabel, menu));

        // NO transform on the row. It used to carry one (0.8 for pinned, 0.43 for minimized), and that
        // is what put those rows' hairlines at a different x from everyone else's: a scaled row scales
        // the lane grid the hairline divides. The scale reaches the ICONS instead, through LineOf, so
        // the row is still shorter and the lanes are still identical.
        //
        // The counter-scale that used to undo this for the caption is gone with it. Nothing needs
        // undoing now: the two buttons in the pinned row's cell are drawn at their natural size
        // because nothing shrank them in the first place.

        // The switch rides on the tag for the docked edge strip (see EdgeRowAt), and not for the CURRENT row:
        // switching to where you are goes nowhere, so its strip shows no hand and takes no click, the same rule
        // that keeps the row's own hover dark (see SyncHover).
        container.Tag = new RowTag(groupKey, switchTo is not null && setHover is not null && !isCurrent ? switchTo : null, isCurrent);

        // The row's name for anything that cannot read pixels. It was always worth setting and is
        // now load-bearing: the pinned row has NO text of its own any more, so without this it is a
        // nameless strip of buttons to a screen reader, and the tests that used to find it by its
        // pin glyph would have had to reach for the Tag, which is an implementation detail.
        System.Windows.Automation.AutomationProperties.SetName(container, groupLabel);
        container.MouseEnter += (_, _) => EnterRow(groupKey, rowKey, ordered);
        container.MouseLeave += (_, _) => LeaveRow(groupKey);


        // Petre: "i'd prefer to be able to click on the empty row as well and it takes me to
        // the right place... let the text be highlighted as it is now when i am over a row and
        // take me there when i click it."
        //
        // The label alone used to be the click target: a ~10px word at the right end of the
        // row, carrying the bar's second most common action. Now the whole row does it.
        //
        // The click target is the whole row, and it listens on the BUBBLING MouseUp rather than
        // the row's own MouseLeftButtonUp. That is the fix for "sometimes it doesn't switch":
        // MouseLeftButtonUp is Direct and is never raised here at all once an icon or the label
        // has marked the release handled -- which ButtonBase does even when it raises no Click.
        // OnPreviewMouseLeftButtonDown above carries the full measurement and reasoning.
        //
        // handledEventsToo, necessarily: a release over a child arrives here already handled,
        // and that is precisely the case being rescued.
        //
        // Still cannot fire when you were dragging the BAR: a press that passes the drag
        // threshold hands the mouse to DragMove(), whose native move loop consumes the mouse-up
        // outright, so no MouseUp is ever routed. Same for an icon drag, whose modal OLE loop
        // does the same (WindowDragSource documents it).
        if (switchTo is not null && setHover is not null)
        {
            // Tunnels, so this runs after the window-level handler that clears the two flags and
            // before any child of the row sees the press: whatever happens next, the press is
            // stamped as belonging to THIS row.
            container.PreviewMouseLeftButtonDown += (_, _) => pressedRowKey = groupKey;

            container.AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler((_, e) =>
            {
                if (e.ChangedButton != MouseButton.Left) return;
                // Arrange mode: a row is not a switch target while arranging, whatever the click flags say (the
                // window-level stop is not enough on its own: this handler runs on handled releases too).
                if (arranging) return;
                // Stage 3: the release reached THIS row's handler. Both flags are logged whatever
                // they say, because "the release arrived and was declined" and "the release never
                // arrived" are the two halves this bug has to be split into, and only the first
                // one leaves a line here.
                if (ClickTrace.On)
                    ClickTrace.Write($"row-up group={groupLabel} consumedByChild={pressConsumedByChild} " +
                                     $"ourPress={pressedRowKey == groupKey} afterDrag={dragJustFinished} orphan={orphanRelease}");

                // The release a drag leaves behind, refused on its own evidence rather than on a leftover
                // flag. Cleared here because this is the release it belongs to.
                if (dragJustFinished)
                {
                    dragJustFinished = false;
                    return;
                }

                // An orphan release skips the two press-derived guards, because for an orphan they
                // describe the PREVIOUS click and can only mislead: that is how a click on Personal came
                // to do nothing while pressedRowKey still named a row he had already left. What is trusted
                // instead is where the release landed, which is this row -- the handler is on it -- and
                // whether a child of this row claimed the same release, which pressConsumedByChild now
                // only reports for handlers that ran after the orphan was detected.
                if (orphanRelease ? pressConsumedByChild : pressConsumedByChild || pressedRowKey != groupKey) return;
                // Stage 4: the switch itself, and its RESULT -- a failure here is invisible today
                // because Report only shows a dialog, and a switch refused by a stale
                // virtual-desktop COM object would look exactly like a click that did nothing.
                var outcome = switchTo();
                if (ClickTrace.On)
                    ClickTrace.Write($"switch group={groupLabel} ok={outcome.IsSuccess}{(outcome.IsFailure ? $" error={outcome.Error}" : "")}");
                Report(outcome);
            }), handledEventsToo: true);

            // Hover feedback is the LABEL brightening, never a row background: the background
            // already means "a dragged window will land here" (DropHighlight above), and one
            // channel cannot carry two meanings on a surface this small.
            //
            // ...plus a light wash over the row's FREE space, which is not the row background and
            // does not compete with it. Petre picked it from the mockups once the middle of the row
            // became the place to click (see LineOf): it shows the target while you aim, and only
            // then. It is painted on the free space alone, never behind an icon. A drag does not light
            // it, because the OLE drag loop owns the mouse and raises no MouseEnter, so the drop
            // highlight still has the row to itself.
            //
            // The two now answer DIFFERENT questions, so they take separate switches:
            //
            //   * The LABEL lights anywhere in the row, icons included: "you would land in this
            //     workspace". Clicking an icon here activates a window that lives in this workspace, so
            //     it lands you here too, the same claim the amber row ring makes for an icon (see
            //     ApplyCandidate). It used to go dark over icons, on the reasoning that an icon click jumps
            //     to a WINDOW rather than to the workspace, and Petre ruled the other way: "highlighting an
            //     empty area lights up the caption, but not hovering over an icon", "both should light
            //     it up".
            //   * The WASH lights only the free space with the pointer on no icon: "click HERE to switch".
            //     Petre: "that wash should only light up if i'm in the section that's not an icon".
            void Hover(bool label, bool wash)
            {
                setHover(label);
                washes.ForEach(w => w.Background = wash ? MiddleWash : Brushes.Transparent);
            }

            // Both are RECOMPUTED from two facts on every enter and leave rather than set by whichever
            // event fired last. It used to be the latter (the row's MouseEnter lit the wash, an icon's
            // MouseEnter put it out), which assumed the row's event always comes first. It does not. When
            // the row and an icon appear under the pointer in the same instant, WPF raises the ICON's
            // MouseEnter first and the row's second, so the row lit the wash last and it stayed on with
            // the pointer on an app. Measured with a throwaway WPF probe: "ICON enter", then "ROW enter",
            // every time. That instant is common: entering a row straight onto an icon, and every rebuild
            // under a still pointer, which the current workspace's row gets whenever one of its titles
            // changes.
            //
            // Each element's enter and leave still pair up correctly whatever the order BETWEEN
            // elements, so each event only updates its own fact and the answer is read from both. The
            // facts are kept from the events rather than read from IsMouseOver, which would also be
            // right (the probe saw it settled in every handler) but cannot be driven by a test: only a
            // real pointer sets it.
            //
            // A set rather than a flag for the icons, because sliding from one icon onto the next may
            // raise the next one's enter before the first one's leave.
            //
            // iconButtons, NOT icons.Children: since rows wrap, icons.Children holds one panel per
            // LINE, and hooking those would match no icon at all.
            //
            // And NOTHING on the CURRENT row, neither the wash nor the label. Clicking it switches to the
            // desktop you are already on, which does nothing, so any hover there marks a click target with
            // no effect. Petre: "the wash shouldn't show in the currently active workspace", "it's
            // distracting", "there's no point, it is already active". The label was worse than pointless
            // there: the current row's caption rests in the workspace's own colour and hovers in white (see
            // RowLabel), so it flipped every time the pointer crossed from an icon to a gap ("title keeps
            // blinking when hovering over icons", "that's also not needed"). Same reasoning as the amber
            // hover ring, which already skips this row (see ApplyCandidate). isCurrent covers unnamed
            // desktops too, since their rows pass IsCurrent the same way.
            //
            // EXCEPT the wash of an EXPANDED row, which lights on the current row too. Petre, once the current
            // workspace expanded by default: "when hovering over a collapsed bar i can see the bar highlight,
            // but i can't see that when over an expanded bar", "i want the bar highlighted", "including for
            // the currently active bar". The current row is the one that is expanded most of the time, so the
            // earlier ruling would have kept the list dark exactly where he asked for the light. Off the
            // window only, now that an expanded line has free space of its own (the right side of each line,
            // see LineOf), the same rule as an icon line. The LABEL keeps the old rule: the current caption
            // still rests in its colour, so a hover there would still make it blink.
            //
            // And the LANDING icon lights the wash as if it were free space. Petre: "when hovering over an
            // active icon, it should highlight the entire workspace", "just like an empty space does", "because
            // it's the same thing, isn't it?" It is: that icon is the window this workspace brings forward when
            // you switch to it (WindowRow.WillActivate, the one with the halo, see FloatingBar.Marker.cs), so
            // clicking it lands you exactly where clicking the free space does. Only that icon: any other one
            // brings a different window forward, and the focused window's icon in your own row puts it away
            // (see the icon's Click). It never wears WillActivate anyway, which the current desktop suppresses.
            var inRow = false;
            var onIcons = new HashSet<UIElement>();
            static bool Lands(UIElement icon) => icon is FrameworkElement { DataContext: WindowRow { WillActivate: true } };
            // On a row clicked as a whole (wholeRow, see the top of this method) EVERY icon lands where the free
            // space does, since its click now is the row's switch, so the wash stays lit across them all.
            void SyncHover() => Hover(label: !isCurrent && inRow, wash: inRow && (wholeRow || onIcons.All(Lands)) && (titled || !isCurrent));

            container.MouseEnter += (_, _) => { inRow = true; SyncHover(); };
            container.MouseLeave += (_, _) => { inRow = false; SyncHover(); ClearInfo(); };

            // Wired here rather than inside IconButton: IconButton has no business knowing about the
            // row it happens to sit in. The leave handler also restores the ROW's readout, not the
            // bar-wide default: IconButton's own MouseLeave calls ClearInfo, and this handler is added
            // after it, so sliding off an icon into the empty part of the same row lights the row
            // again instead of dropping you back to the generic hint while still standing on it.
            iconButtons.ForEach(icon =>
            {
                icon.MouseEnter += (_, _) => { onIcons.Add(icon); SyncHover(); };
                icon.MouseLeave += (_, _) => { onIcons.Remove(icon); SyncHover(); };
            });
        }

        // A window dragged by its OWN TITLE BAR can be dropped here too (see the header-drop section). It
        // moves the window WITHOUT following it, unlike an icon drop of the window you are in: Petre, "don't
        // follow the workspace, move it out of the current workspace, stay on the current workspace". The
        // pinned row pins it; an unnamed desktop's row moves it there. The titled list at the bottom is the
        // workspace you are already on, so it takes nothing.
        Action<WindowHandle, int?>? headerDrop =
            rowKey is { } workspace ? (h, screen) => Report(manager.AssignWindow(h, workspace, screen, allowFollow: false))
            : desktopId is { } desktopTarget ? (h, _) => Report(manager.MoveToDesktop(h, desktopTarget))
            : pinned ? (h, screen) => Report(manager.PinWindow(h).Bind(() => screen is { } s ? manager.MoveWindowToMonitor(h, s) : Result.Success()))
            : null;
        if (headerDrop is not null)
            headerDropTargets.Add(new HeaderDropTarget(container, groupKey, groupLabel, idle, headerDrop));

        if (onDrop is not null)
        {
            // REARRANGING ICONS. Petre: "let's make it possible to rearrange icons in the same workspace",
            // with "first-seen order, with the possibility of dragging those icons". A drop now also says
            // WHERE in the row the window goes: between the two icons the pointer is between, shown while
            // dragging by this bar. It applies to every drop, so a window dragged to another workspace or
            // to the other screen lands where it was dropped instead of at the end.
            var marker = new Border
            {
                Width = 2,
                Background = InsertMarkerBrush,
                CornerRadius = new CornerRadius(1),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
            };
            Grid.SetRowSpan(marker, container.RowDefinitions.Count);
            container.Children.Add(marker);

            void ShowMarker(Insertion? insertion)
            {
                if (insertion is null)
                {
                    marker.Visibility = Visibility.Collapsed;
                    return;
                }

                // On the seam between two icons: the left edge of the one it goes before, or the right
                // edge of the one it goes after, centred on that edge. In a titled row the seam is
                // between two LINES, so the marker lies flat along the top or bottom of the line.
                if (insertion.Vertical)
                {
                    var y = insertion.After ? insertion.Beside.Bottom : insertion.Beside.Top;
                    marker.Width = insertion.Beside.Width;
                    marker.Height = 2;
                    marker.Margin = new Thickness(insertion.Beside.Left, y - 1, 0, 0);
                }
                else
                {
                    var x = insertion.After ? insertion.Beside.Right : insertion.Beside.Left;
                    marker.Width = 2;
                    marker.Height = insertion.Beside.Height;
                    marker.Margin = new Thickness(x - 1, insertion.Beside.Top, 0, 0);
                }
                marker.Visibility = Visibility.Visible;
            }

            // What a drop at `at` would do to the window's place, and whether that is any change at all.
            // A drop on its own half of its own row that lands back where it already is changes nothing,
            // and that case stays the CLICK it has always been (#48, see the Drop handler below), so the
            // marker is not shown for it either.
            (Insertion? Insertion, bool SameHalf, bool StaysPut) Placement(DraggedWindow dragged, Point at, int? screen)
            {
                var insertion = InsertionAt(slots, container, at, screen, vertical: titled);
                var home = ordered.FindIndex(r => r.Window.Handle == dragged.Handle);
                var ownRow = dragged.SourceGroupKey == groupKey && home >= 0;
                var sameHalf = ownRow && (screen is null || ordered[home].Monitor.HasValue && ordered[home].Monitor.Value == screen);
                var anchorAt = insertion is null ? -1 : ordered.FindIndex(r => r.Window.Handle == insertion.Anchor);
                var staysPut = sameHalf && (insertion is null
                    || insertion.Anchor == dragged.Handle
                    || !insertion.After && anchorAt == home + 1
                    || insertion.After && anchorAt == home - 1);
                return (insertion, sameHalf, staysPut);
            }

            container.AllowDrop = true;
            container.DragOver += (_, e) =>
            {
                // A BOOKMARK CHIP dragged from a row or a strip (the second bookmarks PR): to a screen half of its own
                // row it remembers that screen, onto another workspace's row it moves there. What it would do, and the
                // readout, come from ChipDropAt (BookmarkDrag.Plan), which the Drop below asks again with the same
                // input. The aimed half is lit as for a window; a whole-row move lights the row. A row with no workspace
                // (pinned, an unnamed desktop) takes no chip.
                if (e.Data.GetData(DraggedBookmark.DragFormat) is DraggedBookmark chipDrag)
                {
                    e.Handled = true;
                    if (rowKey is not { } chipRow)
                    {
                        e.Effects = DragDropEffects.None;
                        ShowReadout("a bookmark goes on a workspace's bar");
                        return;
                    }
                    var chipAt = e.GetPosition(container);
                    var chipScreen = AimedMonitor(groupKey, container, chipAt);
                    var chipDrop = ChipDropAt(chipDrag, chipRow, groupLabel, container, chipAt, chipScreen);
                    var moves = chipDrop.Plan.Allowed && !chipDrop.IsClick;
                    e.Effects = chipDrop.Plan.Allowed ? DragDropEffects.Move : DragDropEffects.None;
                    if (moves && chipScreen is not null) ArmAim(groupKey, container, chipAt);
                    else ClearAim(groupKey);
                    container.Background = moves && chipScreen is null ? DropHighlight : idle;
                    ShowReadout(chipDrop.Plan.Readout);
                    return;
                }

                // A link, program or shortcut dragged in from outside (Task 9 of the bookmarks plan). Keyed on the
                // WORKSPACE ID, not on whether the row shows chips: a workspace with no bookmarks yet must accept
                // its first. Rows without an id (pinned, unnamed desktops) fall through to the window-only path.
                // A window drag never gets here: BookmarkDropData.From is none for it.
                if (rowKey is not null && BookmarkDropData.From(e.Data).TryGetValue(out var offered))
                {
                    var verdict = BookmarkDropParser.Precheck(offered);
                    var effects = verdict.IsSuccess ? e.AllowedEffects & (DragDropEffects.Copy | DragDropEffects.Link) : DragDropEffects.None;
                    e.Effects = effects;
                    e.Handled = true;
                    var ok = verdict.IsSuccess && effects != DragDropEffects.None;
                    container.Background = ok ? DropHighlight : idle;
                    ShowReadout(ok ? $"→ bookmark in {groupLabel}" : $"can't bookmark: {(verdict.IsFailure ? verdict.Error : "nothing to copy here")}");
                    return;
                }

                var accepted = e.Data.GetDataPresent(DraggedWindow.DragFormat);
                e.Effects = accepted ? DragDropEffects.Move : DragDropEffects.None;
                e.Handled = true;
                if (!accepted) return;

                // #89: which SCREEN the pointer is over, when the row draws more than one.
                var screen = AimedMonitor(groupKey, container, e.GetPosition(container));
                var ownRow = e.Data.GetData(DraggedWindow.DragFormat) is DraggedWindow d && d.SourceGroupKey == groupKey;
                var placement = e.Data.GetData(DraggedWindow.DragFormat) is DraggedWindow being
                    ? Placement(being, e.GetPosition(container), screen)
                    : (Insertion: (Insertion?)null, SameHalf: false, StaysPut: true);
                ShowMarker(placement.StaysPut ? null : placement.Insertion);

                // The half is highlighted, not the row, whenever a screen is being aimed at. On the
                // window's OWN row that half-highlight is the only feedback there is -- the row is not
                // changing, only the screen -- and on another row it answers "which half of which
                // row", which is the question a split row raises and the plain row highlight cannot.
                // On the window's own half of its own row nothing changes screen, so the half is not lit;
                // the marker alone says where the icon will go.
                if (placement.SameHalf) ClearAim(groupKey);
                else ArmAim(groupKey, container, e.GetPosition(container));
                container.Background = screen is null && !ownRow ? DropHighlight : idle;

                // The reserved info line doubles as the drop-target readout: on a bar this
                // small, "where will this land?" is otherwise pure guesswork -- rows are
                // ~28px tall and adjacent.
                //
                // "bar", not "row", in the text: Petre calls a workspace's row a BAR ("let's call it a bar,
                // rename everywhere"), so that is the word on screen. The code keeps "row", because there
                // "bar" already names the whole floating window (FloatingBar).
                ShowReadout(placement.SameHalf
                    ? placement.StaysPut ? "→ drag along the bar to move it" : "→ put here"
                    : (screen, ownRow) switch
                    {
                        (null, true) => "→ drag along the bar to move it",
                        (null, false) => $"→ move to {groupLabel}",
                        ({ } s, true) => $"→ move to screen {s}",
                        ({ } s, false) => $"→ move to {groupLabel}, screen {s}",
                    });
            };
            container.DragLeave += (_, _) => { container.Background = idle; ClearAim(groupKey); ShowMarker(null); ClearInfo(); };
            container.Drop += (_, e) =>
            {
                container.Background = idle;
                ClearAim(groupKey);
                ShowMarker(null);
                ClearInfo();

                // A bookmark chip (see DragOver): the same plan, carried out (FloatingBar.Bookmarks.cs, DropChip).
                if (e.Data.GetData(DraggedBookmark.DragFormat) is DraggedBookmark droppedChip)
                {
                    e.Handled = true;
                    if (rowKey is { } chipRow)
                    {
                        var chipAt = e.GetPosition(container);
                        DropChip(droppedChip, ChipDropAt(droppedChip, chipRow, groupLabel, container, chipAt, AimedMonitor(groupKey, container, chipAt)));
                    }
                    return;
                }

                // The bookmark drop: parse what was dropped (reading a .lnk or .url from disk happens here, not in
                // DragOver), add it through the manager (which runs BookmarkRules.Check) and say any refusal.
                if (rowKey is { } bookmarkWorkspace && BookmarkDropData.From(e.Data).TryGetValue(out var dropped))
                {
                    e.Handled = true;
                    var outcome = BookmarkSources is { } sources
                        ? BookmarkDropParser.Parse(dropped, sources).Bind(b => manager.AddBookmark(bookmarkWorkspace, b))
                        : Result.Failure<Bookmark>("This copy of Deskbar cannot read dropped items.");

                    // Said AFTER Drop returns: Report is a modal MessageBox, and one raised inside the OLE Drop
                    // handler keeps the program that started the drag (a browser, Explorer) frozen until it is closed.
                    // The add itself has already happened above, so only the message waits.
                    Dispatcher.BeginInvoke(() => Report(outcome));
                    return;
                }

                if (e.Data.GetData(DraggedWindow.DragFormat) is not DraggedWindow dragged) return;

                var at = e.GetPosition(container);
                var screen = AimedMonitor(groupKey, container, at);
                var placement = Placement(dragged, at, screen);

                // The window's place in the row, decided before anything else happens to it: a move to
                // another workspace or screen rebuilds the bar, and the icon should appear where it was
                // dropped in that rebuild rather than at the end and then jump.
                if (!placement.StaysPut && placement.Insertion is { } insertion)
                    Report(manager.MoveWindowInOrder(dragged.Handle, insertion.Anchor, insertion.After));

                // #101: the highlight said one screen and the window went to another. Both sides compute
                // from AimedMonitor, so what they disagree about is not the code but the INPUT -- and the
                // only way to tell which is to record the geometry at the moment of release.
                if (ClickTrace.On)
                    ClickTrace.Write($"drop row={groupLabel} x={at.X:F0} y={at.Y:F0} aimed={screen?.ToString() ?? "none"} " +
                                     $"ownRow={dragged.SourceGroupKey == groupKey} zones={DescribeZones(groupKey, container)}");

                // Asked BEFORE the drop is carried out, because carrying it out is what changes the
                // answer. A window on a desktop you are not standing on cannot be moved on screen at
                // all (it is cloaked), so the move is held until you get there -- and without saying
                // so, the drop looks like it did nothing. Petre: "it doesn't work, not even beeper
                // now", on a run where every one of his drops was held and applied correctly later.
                var waits = screen is not null && manager.ScreenMoveWouldWait(dragged.Handle);

                // Dropped onto its own row. Past the hairline that is #89's monitor move with no desktop
                // change; short of it, it is the CLICK the user meant.
                //
                // That second half is #48's fourth mechanism, and the one Petre could finally reproduce:
                // "i clicked two edge icons in the taskspace left monitor, I had 2 misses". The drag
                // threshold is the system's four DIPs, which is six physical pixels at 150% scale, so a
                // quick click on a 20px icon exceeds it easily. The press then becomes a drag, the icon
                // never raises Click, the drop lands back where it started, and this branch used to
                // return without doing anything at all -- a click that vanished, roughly one in ten.
                //
                // Raising the threshold was the other candidate and is worse: it would make deliberate
                // short drags fail instead, and any threshold is a guess about the hand. Honouring the
                // intent costs nothing, because a drag that ends where it began asked for nothing else.
                //
                // With rearranging, "short of it" splits in two. A drop that lands the icon somewhere new
                // on its own half was a REARRANGEMENT, already done above. Only one that lands it back
                // where it was is the click, which is exactly the slipped click #48 describes: a few
                // pixels of drift never carries the pointer past a neighbour's midpoint.
                if (dragged.SourceGroupKey == groupKey)
                {
                    if (!placement.SameHalf && screen is { } target)
                    {
                        Report(manager.MoveWindowToMonitor(dragged.Handle, target));
                    }
                    else if (placement.StaysPut)
                    {
                        if (ClickTrace.On) ClickTrace.Write($"drop-as-click row={groupLabel} hwnd={dragged.Handle.Value:X}");
                        Report(manager.ToggleWindow(dragged.Handle, activator));
                    }
                }
                else
                {
                    onDrop(dragged.Handle, screen);
                }

                // Left on the info line rather than cleared, so the one gesture with no immediate
                // effect says what it is waiting for. The next hover or rebuild replaces it.
                if (waits && screen is { } held)
                    ShowReadout($"screen {held} applies when you go to {groupLabel}");
            };
        }

        // Petre: "let the entire row be outlined / squared, when the workspace is active", because
        // "when looking at the left edge, i can't really see what's active".
        //
        // That second sentence is the whole design. The current workspace was marked by a pill
        // around its LABEL, and labels live in the right-hand gutter -- deliberately, so the
        // icons get the clean left edge. But the icons are what you look at, so the one marker
        // saying "you are here" was as far from your eye as it could be while still being on the
        // bar. A box round the row reaches the left edge; a pill in the gutter never can.
        //
        // Drawn on EVERY row, transparent when not current, for the reason this bar keeps
        // relearning: it is SizeToContent, so a border that only existed on the current row
        // would add its thickness to that row alone and resize the whole window on every switch.
        // Same rule as the icons' outlines and the labels' weight.
        //
        // Wrapping rather than bordering the Grid itself, because a Grid has no border of its
        // own -- and wrapping keeps the drop highlight where it belongs, on the Grid's
        // background, so an armed drop target still fills the row inside its outline.
        var box = new Border
        {
            Child = container,
            // Never painted any more: the ring itself is the Rectangle built above, which is the only
            // way to draw the dashed and dotted steps of the trail. The THICKNESS stays, though, and
            // it is the whole reason this border is still here -- it reserves the band the rectangle
            // paints in, on every row, so the bar cannot resize when a ring appears.
            BorderBrush = Brushes.Transparent,
            // Two pixels, not one, and paid by EVERY row (transparent when not current) for the
            // rule this file keeps relearning: the bar is SizeToContent, so a thickness only the
            // current row carried would resize the whole window on every switch. Uniform, it
            // costs 2px of row height once and nothing thereafter.
            //
            // The second pixel is also what keeps this mark distinct from the active-WINDOW
            // outline, which is near-white too but 1px and drawn around a 22px icon rather than
            // a whole row. Scale separates them; weight makes sure of it.
            BorderThickness = new Thickness(RowRingThickness),
            // Slightly rounded rather than square, matching the bar's own 8px corners. At one
            // pixel the difference is barely there; it just stops the corners looking sharper
            // than the window they sit in.
            CornerRadius = new CornerRadius(3),
            // Petre: "make spacing a little less between different workspaces." The caption adds a line to
            // every row, so the gaps between rows have to give some of it back or the bar grows by a third.
            // The negative vertical margin overlaps the neighbouring rows' 2px rings, which are transparent
            // on every row but the current one and so have nothing to lose.
            Margin = new Thickness(0, -1, 0, -1),
        };

        // Registered so the switch gesture can repaint this row's ring WITHOUT a rebuild. A tap
        // of the chord must not relayout anything -- the same rule WorkspaceSwitcher.Select
        // followed when the picker was a window -- and a rebuild here would be far worse than
        // sluggish: it makes a DesktopOf COM call per known window, on every tap.
        //
        // Keyed on the switch DESTINATION rather than the row's label, because names are not
        // unique (an unbound desktop can share a name with a workspace) and the gesture only
        // ever knows ids.
        if (rowKey is { } key) rowRings[key] = ring;

        // The pinned row's box is where the see-through band starts (FloatingBar.Surface.cs).
        // Kept aside until the new rows are swapped in (SwapInRows): the old pinned row is the one on show until then.
        if (pinned) builtPinnedRowBox = box;
        return box;
    }

    // Rebuilt from scratch on every RebuildCore, because the rows are. Anything holding an element
    // from a previous build is holding one that is no longer in the tree.
    readonly Dictionary<Guid, Rectangle> rowRings = [];

    // ...and every icon on the bar, for the same reason and with the same lifetime.
    //
    // Each entry carries the icon's RESTING appearance rather than just the button, so
    // ApplyCandidate can repaint the whole set from facts instead of undoing whatever it wrote
    // last time. RowKey says which workspace the icon sits in (null for the pinned row and for
    // unbound desktops), which is how "landing here also changes workspace" is answered.
    readonly List<IconRing> iconRings = [];

    // Glows: the icon carries the pulsing orange (FloatingBar.Glows), for a session's ask or a flashed taskbar button.
    sealed record IconRing(Button Button, Guid? RowKey, WindowHandle Handle, bool IsActive, bool WillActivate, bool Glows = false, bool Fronted = false);

    // The icon the pointer is resting on, held by WINDOW HANDLE and not by button (#67).
    //
    // Same rule as the candidate below and as pressedRowKey above: a rebuild throws every icon
    // away, and rebuilds fire on any window event, so a Button reference kept across one points at
    // an element that has left the tree. The handle survives, so the ring lands back on the same
    // app in the newly built row.
    WindowHandle? hoveredIcon;

    // (The candidate itself is the gesture state -- see `candidate` below. It is held HERE
    // rather than on a row, because a rebuild throws every row away and builds new ones, and
    // rebuilds fire on any window event: one landing mid-gesture would silently drop the ring.
    // RebuildCore re-applies it after building, which is the only thing that makes it survive.)

    // Begin / step / end of the Win+Ctrl+Tab gesture, driven by WorkspaceSwitchGesture.
    //
    // The bar shows the rings; the picker beside it shows the ordered LIST and names the chord.
    // Petre tried the bar carrying the whole gesture -- rings plus a number on every row -- and
    // rejected it ("this is bad"), then: "show the previous list but ONLY next to the floating
    // window", "also maintain the yellow rings, remove the numbers". So the two surfaces split
    // the job rather than duplicating it: the list answers "what order", the rings answer "which
    // row, right now", on the rows themselves where the answer is finally acted on.
    public void BeginSwitch()
    {
        candidate = null;
        ApplyCandidate();
    }

    // Just the one row: where releasing the chord right now would take you.
    //
    // It briefly showed the next three stops at three strengths, and Petre cut it back -- "i
    // think only the next should have the yellow ring". Right call: the picker standing beside
    // the bar already lists the walk in order, so the extra rings were the same fact told twice,
    // and the weaker two were the least legible copy of it.
    public void ShowCandidate(Guid workspaceId)
    {
        candidate = workspaceId;
        ApplyCandidate();
    }

    public void EndSwitch()
    {
        candidate = null;
        ApplyCandidate();
        ClearInfo();
    }

    Guid? candidate;


    // Repaint only: every registered row is set back to its resting ring, then the candidate is
    // painted over the top.
    //
    // The candidate WINS over the current-workspace ring on the row you are standing on, and
    // that is correct rather than an oversight -- while the chord is held the question on screen
    // is "where would releasing take me", and answering "you are already here" in that moment is
    // the more useful of the two.
    // Precedence is load-bearing: the candidate outranks "you are here", because while the chord
    // is held the question on screen is where releasing would take you. The two collide
    // constantly -- the walk starts on the row you are standing on.
    void ApplyCandidate()
    {
        // Every begin/step/end of the switch gesture comes through here, so this is the one place
        // the fade has to learn that the bar is being used from the KEYBOARD -- where the pointer
        // is elsewhere by definition, and a dimmed bar would hide the rings this method is
        // painting.
        UpdateFade();

        // Petre: "hover over a workspace row shows the yellow ring the switcher uses" (#41).
        //
        // The SAME brush as the chord's candidate, deliberately, because it is the same claim in
        // the same tense: "this is where you would land". The chord answers it for the keyboard,
        // hover answers it for the mouse, and inventing a second colour would split one meaning in
        // two.
        //
        // Precedence, and both halves of it matter:
        //
        //   * The CHORD outranks hover. While Win+Ctrl+Tab is held, exactly one row wears the ring
        //     by design, and the pointer may be resting anywhere at all -- possibly on a different
        //     row, which would then make two rows claim the same thing while only one of them is
        //     true.
        //   * Hover does NOT ring the row you are already on. Everywhere else the amber means
        //     "you would land here", and on the current row that is a lie: clicking it goes
        //     nowhere. The white "you are here" ring stays, which is the honest answer.
        //   * The HISTORY trail (#155) sits at the bottom of the order, under everything above it.
        //     Every other ring is about now or about what happens next; the trail is about the past,
        //     and the past is the first thing that should give way. During a drag or a chord, "where
        //     this lands" outranks "where I came from" on the same row, which is also what the issue
        //     asked for.
        //
        // Each row is painted with a STROKE and a PATTERN now, not just a brush: everything about
        // where you are or are going is a solid ring, and only the trail behind you is broken up.
        //
        // The CURRENT row wears the solid white ring again. The accent rail style ("try b") had dropped it,
        // reasoning that the tint, bright rail and coloured name already said it; Petre asked for it back
        // ("bring the ring around the current workspace"). The trail behind it keeps its dashed and dotted
        // rings, so "current - solid - previous - dashed - before that - dotted" holds once more.
        var hovered = candidate is null ? hoveredRow?.RowKey : null;
        rowRings.ToList().ForEach(row => PaintRing(row.Value,
            row.Key == candidate || row.Key == hovered ? CandidateRowRing
            : row.Key == currentRow ? CurrentRowRing
            : HistoryRing(row.Key) is not null ? CurrentRowRing
            : Brushes.Transparent,
            row.Key == currentRow || row.Key == candidate || row.Key == hovered
                ? SolidRing
                : HistoryRing(row.Key) ?? SolidRing));

        DumpRings();

        // Petre: "when adding a ring to the next workspace, make the active window in it visible
        // clearly, possibly with the same strength as it is in the currently active workspace."
        // Then (#67): "ring the app that will be activated, like the workspace candidate ring."
        //
        // So the ring answers ONE question, on both surfaces at once: what exactly happens when
        // you commit. The row says which workspace you land in; the icon says which app comes to
        // the front. Row plus icon when both change, icon alone when only focus does -- which
        // falls out of the rules rather than needing a case of its own, because the row rule above
        // already refuses to ring the workspace you are standing in.
        //
        // The app that would be activated, in the order the gestures outrank each other -- the
        // same precedence the row ring uses, for the same reason:
        //
        //   * the chord's candidate row lands on the icon it would restore focus to;
        //   * failing that, the icon under the POINTER is itself the target, because clicking one
        //     activates that window and nothing else decides it;
        //   * failing that, a hovered row lands on its own restore-focus icon, exactly as the
        //     chord would.
        var target = candidate is { } landing
            ? iconRings.FirstOrDefault(i => i.RowKey == landing && i.WillActivate)?.Handle
            : hoveredIcon ?? iconRings.FirstOrDefault(i => i.RowKey == hoveredRow?.RowKey && i.WillActivate)?.Handle;

        // Amber, and the same amber as the row, because it is the same claim in the same tense.
        // It replaces the white the landing icon used to be promoted to, which was borrowed from
        // the ACTIVE-window marker and therefore said "this window has focus" about a window that
        // does not have it yet. The background stays, though: strength was the point of the
        // original request, and only the colour was wrong.
        //
        // Everything else is repainted to its resting state from the row's own facts, so a ring
        // cannot be left behind on an icon the pointer has moved off.
        //
        // Costs no layout: every icon already carries a 1px border, transparent when it has
        // nothing to say, precisely so gaining a marker cannot nudge a SizeToContent bar.
        iconRings.ForEach(icon =>
            PaintMarker(icon.Button, ringed: target is { } t && icon.Handle == t, icon.IsActive, icon.WillActivate, icon.Glows ? AskingPulse : null, icon.Fronted));
    }

    // Which row RebuildCore drew as current, so ApplyCandidate can put the white ring back when
    // the amber one moves off it.
    Guid? currentRow;

    // Which PATTERN this row wears for the trail, or null for a row that is not in it (#155).
    //
    // Petre: "current - solid - previous - dashed; one before that - dotted." One step of the trail
    // per pattern, in that order, and the depth of the trail (HistoryDepth) is the number of patterns
    // there are -- which is the honest cap on the idea. A fourth step would need a fourth pattern
    // nobody could name at 2px.
    DoubleCollection? HistoryRing(Guid rowKey) =>
        historyTrail.ToList().IndexOf(rowKey) switch
        {
            0 => DashedRing,
            1 => DottedRing,
            _ => null,
        };

    // Which rows are wearing what, behind the trace marker and only when it CHANGES, like the band and
    // geometry dumps. Petre: "i can't see dotted lines", then "can't see dashed anything".
    //
    // Written because the alternative was another round of guessing at a screenshot. A ring can fail to
    // appear for two completely different reasons and they look identical: the trail may be empty or
    // shorter than it should be, or it may name a workspace whose ROW was never registered, in which
    // case there is nothing to paint on. This line separates them by name, so the answer is a row to go
    // and look at rather than a theory.
    void DumpRings()
    {
        if (!ClickTrace.On) return;

        var line = $"rings: current={NameOf(currentRow)} trail=[" +
                   string.Join(", ", historyTrail.Select(id =>
                       $"{NameOf(id)}{(rowRings.ContainsKey(id) ? "" : " NO ROW")}")) +
                   $"] rows={rowRings.Count}";

        if (line == lastRingDump) return;
        lastRingDump = line;
        ClickTrace.Write(line);
    }

    string lastRingDump = "";

    string NameOf(Guid? id) =>
        id is { } key
            ? manager.State.Workspaces.FirstOrDefault(w => w.Id == key)?.Name ?? key.ToString()[..8]
            : "none";

    // Stroke and pattern together, always both, because the two are one decision: a ring that kept
    // yesterday's dashes under today's brush would say the wrong thing about where you have been.
    static void PaintRing(Rectangle ring, Brush stroke, DoubleCollection pattern)
    {
        ring.Stroke = stroke;
        ring.StrokeDashArray = pattern;
    }

    // ~20% white: enough to read as "this row is armed" against the bar's #99202020
    // background without washing the icons out mid-drag.
    static readonly Brush DropHighlight = Frozen(0x33, 0xFF, 0xFF, 0xFF);

    // The ring round the chosen colour swatch. It was the active-window ring's brush too, until
    // the window markers got their own (FloatingBar.Marker.cs), and keeps that ring's old 60%.
    static readonly Brush ActiveBorder = Frozen(0x99, 0xFF, 0xFF, 0xFF);

    // Petre: "make the last active window in that workspace look a bit different... so i know
    // what i'm going to have activated when i land on that workspace." That marker and the
    // focused window's are drawn in FloatingBar.Marker.cs, one shape at two weights, because
    // they mean the same thing at different tenses -- "you are here" and "you will be here".

    // Every shared brush here is FROZEN. A Freezable that is still mutable takes on the
    // thread affinity of whoever created it, and these are `static` -- created once, on
    // whichever thread happens to touch this class first -- so an unfrozen brush assigned to
    // a control on any other thread throws "Cannot use a DependencyObject that belongs to a
    // different thread than its parent Freezable" during Arrange. That surfaced as
    // order-dependent test failures (each bar test passing alone, failing in a suite, since
    // StaThread gives every test its own STA thread), but the same hazard applies in the app
    // to any future surface built off the UI thread. Freezing also lets WPF skip
    // change-tracking on a value that never changes. Same reasoning as IconCache's frozen
    // bitmaps.
    // A workspace's lane colour, diluted. WorkspacePalette gives an opaque "#RRGGBB"; painted at
    // full strength behind app icons on a translucent bar it would drown them, so the alpha is
    // dropped. The result still separates lanes at a glance, which is the request, without
    // competing with the icons or with the active-window highlight.
    //
    // Frozen for the same thread-affinity reason every other brush here is (see Frozen below),
    // and cached per colour because Rebuild runs on every window event: an unbounded number of
    // new brushes per rebuild would be wasteful, and the set of workspace colours is tiny.
    static readonly Dictionary<string, Brush> LaneTints = [];

    // 0x38, and #68 spent four rounds establishing that this is right rather than merely inherited.
    //
    // Raising it to 0xC0 does make the lanes unmistakably coloured -- a lane becomes mostly its own
    // colour instead of mostly background -- and Petre's verdict on seeing it was "still bad", then
    // "old colors were better, they were darker and better". Which settles the trade: the lane is
    // background for icons, and a background that wins the eye is a worse background even when it
    // is a better colour. Anything lighter than this and the row stops being a lane and starts
    // being a block of paint with icons on it.
    static Brush? LaneTint(string? color, int index) => Lane(color, index, 0x38);

    // The same lane colour at full strength, for the spine down the left of a nested row and the
    // outline around a family (#42). Deriving it from the same hex rather than picking a second
    // colour is the whole point: it has to read as "this belongs to the lane above", and two
    // colours cannot say that.
    //
    // Opaque since the vivid palette (2.1.1). It was 0xC8, which took the edge off colours that were muted
    // to begin with; on a rail the colour is the whole message, and the vivid set is chosen to be seen at
    // full strength (see WorkspacePalette).
    static Brush? LaneAccent(string? color, int index) => Lane(color, index, 0xFF);

    // NULL for a row that has opted out of a lane colour (#68), which every caller already handles:
    // the tint, the spine and the family outline are all Brush? and all already have a "this row has
    // no colour" path, because an unreadable hex in a hand-edited state.json has always been able to
    // produce one.
    //
    // Takes the colour override rather than the workspace because for a grouped row it comes from the
    // GROUP (#90, Group.Color), and the resolution is the same either way: the override if there is
    // one, otherwise the palette entry for the position.
    // The window list's spine: the workspace's colour fully opaque and lifted 45% toward white. Petre: "make
    // the left accent bar much brighter". Brighter than LaneAccent (the nested rows' spine, which stays as it
    // was), because this one has to pull the eye to the list from anywhere on the bar, while a nested row's
    // only has to say which row it belongs to. Lightened rather than just made opaque, since a dark palette
    // colour at full strength is still dark against the bar.
    //
    // NO LONGER LIFTED, since the vivid palette (2.1.1). The lift existed because "a dark palette colour at
    // full strength is still dark against the bar"; the vivid colours are bright already, and lifting them
    // 45% toward white washed them into pastels, which is the opposite of what was asked. The current row
    // still stands out by its tint, its ring and its coloured name.
    static Brush? ListSpine(string? color, int index) => Lane(color, index, 0xFF);

    static Brush? Lane(string? color, int index, byte alpha) =>
        WorkspacePalette.IsNone(color)
            ? null
            : Tint(WorkspacePalette.For(color, index < 0 ? 0 : index), alpha);

    // Split out of Lane so the colour picker can draw a swatch from a bare hex, with no workspace
    // to ask and no position to look up -- and so it shares the same cache, since the picker's
    // nine swatches are the same nine colours the lanes are already using.
    static Brush? Tint(string hex, byte alpha)
    {
        var key = $"{hex}:{alpha:X2}";
        if (LaneTints.TryGetValue(key, out var cached)) return cached;
        try
        {
            var solid = (Color)ColorConverter.ConvertFromString(hex);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, solid.R, solid.G, solid.B));
            brush.Freeze();
            LaneTints[key] = brush;
            return brush;
        }
        catch (FormatException)
        {
            // A hand-edited state.json can hold anything. An unreadable colour means "no tint",
            // never a crash on every rebuild.
            return null;
        }
    }

    static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Theme.Paint(Color.FromArgb(a, r, g, b)));
        brush.Freeze();
        return brush;
    }

    // --- hover info line ------------------------------------------------------------

    // Petre: "add a small panel, when i hover over any icon, i want to see what it is."
    // Shows the window's full title plus, dimmed, its process and which group it is in --
    // enough to answer "what IS that icon", which is exactly how the mystery "Unplaced"
    // browser window got noticed in the first place. Renamed windows also show the
    // original title, since our own short name is precisely what makes a window hard to
    // identify from the icon alone.
    // #135. Petre: "when hovering over an icon, show its title as a tooltip, rather than show it in the
    // footer. that footer is quite bad. also, floating window keeps refreshing, so if i float over an
    // icon, it shows me the title in the lower titlebar for a second and disappears after it."
    //
    // Both halves of that are answered by the tooltip rather than by patching this line, and the second
    // half is why patching it was never going to work. A rebuild destroys the hovered button and builds a
    // new one under a pointer that has not moved: the old button raises MouseLeave, which cleared this
    // line, and the new button raises no MouseEnter until the mouse moves. Rebuilds arrive constantly
    // (every window event, plus the 5s sweep), so the title was gone within a second, every time.
    //
    // A WPF tooltip does not have that problem in the same way. It is opened by the pointer being over an
    // element rather than by an event we have to keep, and WPF re-evaluates that on the new element after
    // the rebuild without needing the mouse to move. Deferring rebuilds while hovering was the other
    // candidate and it was rejected: the pointer rests on this bar for minutes at a time, and starving
    // rebuilds for that long would freeze the very rows being read.
    //
    // The title itself is GONE from here. Two places showing the same string is how the "quite bad"
    // footer earned its reputation: 150 DIPs with an ellipsis, far from the pointer, on a surface where
    // the pointer is already on the thing it describes. What survives is the process name and the
    // workspace, which the tooltip cannot repeat without becoming a paragraph.
    // ShowInfo, ClearInfo's hint and ShowRowActions are gone with the line they wrote to. Petre:
    // "eliminate that bottom row with titles completely."
    //
    // Nothing survives them except the DROP READOUT, and that survives because of what the comment
    // beside it says: rows are about 28px tall and adjacent, so "where will this land?" during a
    // drag is otherwise guesswork. It moved into a popup, below, which costs the bar no layout at
    // all -- the reason the line could not simply be hidden and re-shown mid-drag is that the bar is
    // SizeToContent and anchored by its bottom edge, so growing a line while a drag is in flight
    // would slide every row out from under the pointer that is aiming at one.
    //
    // The other three were already redundant or were hints:
    //   * the hovered window's detail is what the hover card shows, in full, beside the icon the
    //     pointer is already on -- the "two places showing the same string" this file warned about;
    //   * "hover an icon · drag icons between rows · ctrl+drag to move" was a permanent hint for
    //     gestures that are learned once;
    //   * the row's "ctrl+drag to move" was the same, per row.

    // The drop-target readout, in the hover card's clothes so the bar has one visual language for
    // "text about something you are pointing at". A Popup, like the hover card, for the layout
    // reason above; placed on the LEFT for the same reason the card is, the bar living at the
    // right-hand edge of the screen.
    void ShowReadout(string text)
    {
        readoutText ??= new TextBlock { Foreground = Theme.Bright, FontSize = Text(11.5) };
        readoutBody ??= new Border
        {
            Background = CardBackground,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 4, 8, 4),
            Child = readoutText,
        };
        readout ??= new System.Windows.Controls.Primitives.Popup
        {
            Child = readoutBody,
            PlacementTarget = this,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Left,
            AllowsTransparency = true,
            PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.None,
            StaysOpen = true,
        };

        readoutText.Text = text;
        readout.IsOpen = true;
    }

    // For tests: what the drop readout last said.
    internal string? ReadoutText => readoutText?.Text;

    System.Windows.Controls.Primitives.Popup? readout;
    Border? readoutBody;
    TextBlock? readoutText;

    // Named ClearInfo still, because every caller means the same thing it always did: whatever the
    // bar was saying about the thing under the pointer, stop saying it.
    void ClearInfo()
    {
        if (readout is not null) readout.IsOpen = false;
    }

    static readonly Brush DimForeground = Frozen(0x8C, 0xFF, 0xFF, 0xFF);

    // The hover card's own colours: near-opaque, because a preview seen through the bar's own translucency
    // is a picture of two things at once.
    static readonly Brush CardBackground = Frozen(0xF2, 0x1E, 0x1E, 0x1E);
    static readonly Brush CardBorder = Frozen(0x59, 0xFF, 0xFF, 0xFF);

    // How big a preview is. Petre: "make it much larger and of the same proportions as the window itself",
    // then "make it 1/4 the actual size, make it large."
    //
    // So the rule is the window's own size divided by four, linear -- a quarter of the width and a quarter
    // of the height. On his 3747x2182 editor that is 937x546, which is large, and the ratio needs no
    // arithmetic to preserve because one factor is applied to both axes. Nothing stretches to fill, and the
    // Image draws with Stretch.None so WPF cannot undo it either.
    //
    // The work area is a CEILING rather than the rule: a window bigger than the screen (spanning two
    // monitors, say) would otherwise produce a card that could not be shown on one.
    const double PreviewScale = 0.25;

    static (int Width, int Height) PreviewCeiling()
    {
        var work = SystemParameters.WorkArea;
        return ((int)(work.Width * 0.9), (int)(work.Height * 0.9));
    }

    // --- the hover card (#134, #135) -------------------------------------------------------------
    //
    // ONE popup, owned by the bar and reused, rather than a tooltip on each icon. That is a rewrite of the
    // first attempt and Petre named the reason: "there's the blinking i mentioned earlier, the popup is
    // blinking."
    //
    // A tooltip belongs to the element that declares it, and a rebuild destroys every icon: the tooltip
    // goes with the button, then WPF opens a new one for the new button under the pointer. Rebuilds arrive
    // on every window event plus the 5s sweep, so what should be a still picture flickers several times a
    // second. I claimed WPF would ride that out and it does not.
    //
    // So the card's lifetime is decoupled from the buttons entirely. It is opened by MouseEnter, positioned
    // against the BAR (which never dies), and closed by a watch timer that asks what is under the pointer
    // -- never by MouseLeave, because a rebuild raises MouseLeave for a pointer that has not moved, which
    // is the same mechanism that used to wipe the footer mid-hover.
    System.Windows.Controls.Primitives.Popup? hoverPopup;
    Border? hoverBody;
    System.Windows.Threading.DispatcherTimer? hoverWatch;
    WindowHandle hoverShowing;
    int hoverMisses;

    // The icon whose card a click put away, and which may not bring it back until the pointer has really
    // left it. Petre: "when hovering over an icon and you click on it, it should immediately hide the
    // preview".
    //
    // Closing the popup on the press is the easy half. The hard half is keeping it closed: the click
    // activates a window or switches workspace, both rebuild the bar, and a rebuild re-runs MouseEnter for
    // the icon under the unmoved pointer, which arms the dwell, which shows the card again a dwell later.
    // So the dismissal is remembered against the WINDOW (the button itself is replaced by that rebuild) and
    // ArmHoverCard refuses that window while it stands. It is lifted by the same pointer watch that closes
    // the card, with the same two-miss tolerance, so a rebuild's gap between old and new icon cannot lift
    // it early and a real move off the icon lifts it within a quarter of a second.
    WindowHandle? hoverDismissed;
    int dismissedMisses;

    // --- the dwell -------------------------------------------------------------------------------
    //
    // Petre: "i want to go over the taskspaces window with my mouse, if i'm not meaning to do anything with
    // it, and it should not show me those cards", then "is 300ms enough?"
    //
    // This looks like a reversal of "those window tooltips should come up immediately, no delay" and is not.
    // That was about WPF's tooltip manners on a strip of icons you sweep across to READ: ~400ms to appear,
    // then a between-show delay that suppressed the next one, then a five second timeout. The card is a
    // different object now -- it carries a picture a quarter the size of the window -- and a surface that
    // large has to be asked for rather than triggered by the pointer passing through on its way somewhere
    // else.
    //
    // WINDOWS' OWN NUMBER when nothing is configured, rather than one I pick. SystemParameters.MouseHoverTime
    // is the OS's definition of "resting rather than passing", it is what the taskbar's own thumbnails wait
    // for, and it is already a setting a user can tune. It reads 400ms on his machine, which answered "is
    // 300ms enough?" better than an opinion would: 300 is defensible, and 400 is the number every other hover
    // on his desktop already uses.
    //
    // The Settings tab can now overrule it (#151), which is the honest end of that argument: the question had
    // no answer derivable from anything, so it became his. Null still means inherit, so the bar goes on
    // matching the rest of the desktop for anyone who never opens the tab. Both the clamp and the rails on
    // what the registry is allowed to say live in HoverDwelling.
    TimeSpan HoverDwell =>
        TimeSpan.FromMilliseconds(HoverDwelling.ClampMs(
            manager.State.HoverDwellMs, SystemParameters.MouseHoverTime.TotalMilliseconds));

    System.Windows.Threading.DispatcherTimer? hoverDwell;
    WindowHandle dwellFor;
    (string Label, WindowRow Row, FrameworkElement Anchor, bool Here)? dwelling;

    // What MouseEnter calls. Nothing is captured and nothing is shown until the pointer has held still.
    // `here` says the icon sits in the CURRENT workspace's row, decided by the caller at the moment the
    // pointer arrives: the card then carries no picture, since the window is already on screen (see HoverCard).
    void ArmHoverCard(string groupLabel, WindowRow row, FrameworkElement anchor, bool here)
    {
        // Already showing this window, or already waiting on it: leave both alone. Both guards exist for
        // the same reason -- a rebuild re-runs MouseEnter for the icon under an unmoved pointer -- and the
        // second one matters more than it looks: restarting the timer on every rebuild would mean a busy
        // moment could postpone the card for ever while he sat there waiting for it.
        if (hoverPopup is { IsOpen: true } && hoverShowing.Equals(row.Window.Handle)) return;
        if (hoverDwell is { IsEnabled: true } && dwellFor.Equals(row.Window.Handle)) return;
        // Clicked while the pointer has not left it since: the card stays put away (see hoverDismissed).
        if (hoverDismissed.Equals(row.Window.Handle)) return;

        dwellFor = row.Window.Handle;
        dwelling = (groupLabel, row, anchor, here);

        hoverDwell ??= new System.Windows.Threading.DispatcherTimer();
        hoverDwell.Stop(); // moving to another icon restarts the wait, so a sweep never completes one
        hoverDwell.Interval = HoverDwell;
        if (hoverDwell.Tag is null)
        {
            hoverDwell.Tag = "wired"; // Tick attached once, however many times this is armed
            hoverDwell.Tick += (_, _) => Guarded(DwellElapsed, "dwell");
        }
        hoverDwell.Start();
    }

    // The pointer held still long enough. Confirmed against the POINTER rather than trusted, because
    // MouseLeave cannot be relied on here: a rebuild raises it for a pointer that has not moved, so this
    // path never subscribes to it and asks what is actually under the cursor instead.
    void DwellElapsed()
    {
        hoverDwell?.Stop();
        if (dwelling is not { } waiting) return;

        var stillThere = Mouse.DirectlyOver is DependencyObject over && IconAncestorOf(over) is { } icon
                         && icon.DataContext is WindowRow row && row.Window.Handle.Equals(dwellFor);
        if (stillThere) ShowHoverCard(waiting.Label, waiting.Row, waiting.Anchor, waiting.Here);
    }

    internal void ShowHoverCard(string groupLabel, WindowRow row, FrameworkElement anchor, bool here)
    {
        // Already showing this window: do NOTHING. This is the line that stops the blinking, because a
        // rebuild re-runs MouseEnter for the icon under the pointer and re-capturing would rebuild the
        // popup's content forty milliseconds at a time.
        if (hoverPopup is { IsOpen: true } && hoverShowing.Equals(row.Window.Handle)) return;

        hoverBody ??= new Border
        {
            Background = CardBackground,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8),
        };
        hoverPopup ??= new System.Windows.Controls.Primitives.Popup
        {
            Child = hoverBody,
            // Against the bar rather than the icon: a PlacementTarget that a rebuild deletes leaves the
            // popup pointing at nothing. Left to start with; ShowHoverCard picks the side each time (see HoverSide).
            PlacementTarget = this,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Left,
            AllowsTransparency = true,
            PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.None,
            // StaysOpen: nothing about a click elsewhere should close it, and everything about closing it
            // is the watch timer's job.
            StaysOpen = true,
        };

        // TIMED, when tracing is on. Petre: "is there a 300ms delay?" There is no delay in this path -- no
        // dwell timer, no ToolTipService -- but "no delay" and "feels instant" are different claims, and the
        // capture is real work: PrintWindow renders the whole window, measured at 26-49ms for a full-screen
        // one. This is the line that says which of the two a slow hover was.
        var clock = ClickTrace.On ? System.Diagnostics.Stopwatch.StartNew() : null;

        hoverBody.Child = HoverCard(groupLabel, row, LastUsedText(row.Window.Handle), withPicture: !here);
        hoverShowing = row.Window.Handle;
        hoverMisses = 0;

        if (clock is not null)
            ClickTrace.Write($"hover card {row.Window.ProcessName} built in {clock.Elapsed.TotalMilliseconds:F0}ms");

        // A tab on a screen strip lives in another window, where placing the card beside the bar would put it at
        // the bar, perhaps on another screen: its card opens below the tab instead (FloatingBar.Strips.cs).
        if (!PlaceHoverCardBelowStripTab(hoverPopup, anchor))
        {
            // Against the bar again, since the same popup may have been placed against a tab last time.
            hoverPopup.PlacementTarget = this;
            hoverPopup.HorizontalOffset = 0; // a tab's card moves it right by the tab's place in its strip
            // Level with the icon being hovered, in the bar's own coordinates, so the card appears beside what
            // it describes rather than at the bar's top corner.
            hoverPopup.VerticalOffset = anchor.TranslatePoint(new Point(0, 0), this).Y;
            // ...and on the SIDE of the bar nearer the icon. Petre, docked across two screens: "it should show me
            // the preview window as close to the icon as possible; now it's showing on the left monitor, always".
            // Left of the bar was the only side there was, which on a seam-docked bar is the left screen even
            // for an icon on the right half. Set on every show, because the same popup serves both halves.
            var middle = anchor.TranslatePoint(new Point(anchor.ActualWidth / 2, 0), this).X;
            hoverPopup.Placement = HoverSide(AcrossSeam, middle, ActualWidth);
        }
        hoverPopup.IsOpen = true;
        StartHoverWatch();
    }

    // One watch for both jobs, the open card and a dismissal waiting to be lifted. Tick is attached once,
    // when the timer is made: the old code attached it on every start, so each card shown added one more
    // copy of the handler to the same timer.
    void StartHoverWatch()
    {
        if (hoverWatch is null)
        {
            hoverWatch = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            hoverWatch.Tick += (_, _) => Guarded(WatchHover, "hover watch");
        }
        if (!hoverWatch.IsEnabled) hoverWatch.Start();
    }

    // A press of any button on an icon puts its card away at once. Left is the click Petre asked about;
    // right opens the icon's menu, which the card would otherwise sit beside; middle and the X buttons have
    // no business leaving a picture up either. Called from OnPreviewMouseDown, which sees every press on
    // the bar before the icon does, so the card is gone before the click's own work (a capture, a switch)
    // gets to run.
    void DismissHoverCard(object pressed)
    {
        if (IconAncestorOf(pressed as DependencyObject) is not { DataContext: WindowRow row }) return;

        // A pending dwell too, or a press during the wait would be followed by the card appearing anyway.
        hoverDwell?.Stop();
        dwelling = null;
        if (hoverPopup is not null) hoverPopup.IsOpen = false;

        hoverDismissed = row.Window.Handle;
        dismissedMisses = 0;
        StartHoverWatch();
    }

    // Which side of the bar the hover card opens on. Across the seam the bar is two halves on two screens,
    // and an icon in the right half gets its card on the right screen, beside it. Everywhere else it stays
    // Left, as it always was: the bar lives at a screen's right-hand edge, and docked at the left edge WPF
    // flips a Left popup that has no room to the right on its own.
    internal static System.Windows.Controls.Primitives.PlacementMode HoverSide(bool acrossSeam, double iconMiddle, double barWidth) =>
        acrossSeam && iconMiddle >= barWidth / 2
            ? System.Windows.Controls.Primitives.PlacementMode.Right
            : System.Windows.Controls.Primitives.PlacementMode.Left;

    // A timer tick that cannot take the app down with it. Petre, minutes after the dwell shipped:
    // "TaskSpaces hit an unexpected error and must close: 'System.Windows.Documents.Run' is not a Visual
    // or Visual3D." That specific bug is fixed in IconAncestorOf, but the SHAPE of the failure is worth
    // guarding against for good: an exception in a DispatcherTimer tick reaches the dispatcher's unhandled
    // handler, which this app turns into a fatal dialog, so a hover -- the most incidental thing a pointer
    // can do -- was able to close a program holding renamed titles.
    //
    // The 5s sweep already runs each of its jobs this way and for the same reason. Written down when it
    // happens rather than swallowed, because a hover that silently stops working is its own kind of bug.
    static void Guarded(Action tick, string what)
    {
        try { tick(); }
        catch (Exception e) { ClickTrace.Write($"{what} threw {e.GetType().Name}: {e.Message}"); }
    }

    // What closes the card. Asked of the POINTER rather than of an event, because the events that would
    // otherwise say "the hover ended" are indistinguishable from a rebuild.
    //
    // Two consecutive misses rather than one, and that tolerance is the point: during a rebuild there is an
    // instant where the old icon is gone and the new one is not yet hit-testable, and a single miss there
    // would close the card exactly as often as the old tooltip blinked.
    void WatchHover()
    {
        var under = Mouse.DirectlyOver is DependencyObject over && IconAncestorOf(over) is { DataContext: WindowRow row }
            ? row.Window.Handle
            : (WindowHandle?)null;

        // A dismissed icon, lifted on the same two misses that close a card. Landing on a DIFFERENT icon
        // lifts it at once: that is a real move, not a rebuild's gap, so coming back to the clicked icon
        // straight after should show its card again.
        if (hoverDismissed is { } dismissed)
        {
            if (under.Equals(dismissed)) dismissedMisses = 0;
            else if (++dismissedMisses >= 2 || under is not null) hoverDismissed = null;
        }

        if (hoverPopup is { IsOpen: true })
        {
            if (under.Equals(hoverShowing)) hoverMisses = 0;
            else if (++hoverMisses >= 2) hoverPopup.IsOpen = false;
        }

        if (hoverPopup is not { IsOpen: true } && hoverDismissed is null) hoverWatch?.Stop();
    }

    // The icon a hit-tested element belongs to, or null. Walks up because the pointer is usually over the
    // Image inside the button rather than over the button itself.
    //
    // THREE WAYS UP, and the first version knew only one. Petre hit the consequence within minutes:
    // "TaskSpaces hit an unexpected error and must close: 'System.Windows.Documents.Run' is not a Visual
    // or Visual3D." VisualTreeHelper.GetParent THROWS for anything that is not a Visual, and
    // Mouse.DirectlyOver reports whatever is under the pointer -- including a Run, because the footer line
    // and the row labels are built from Inlines. So resting the pointer on text took the whole app down.
    //
    // A Run is a FrameworkContentElement, whose Parent leads back to the TextBlock hosting it, and that IS
    // a Visual, so the walk continues from there. The final branch covers anything that is neither, where
    // the logical tree is the only route.
    internal static Button? IconAncestorOf(DependencyObject? element)
    {
        for (var node = element; node is not null;)
        {
            if (node is Button { Tag: string tag } button && tag == IconTag) return button;

            node = node switch
            {
                Visual or System.Windows.Media.Media3D.Visual3D => VisualTreeHelper.GetParent(node),
                FrameworkContentElement content => content.Parent,
                _ => LogicalTreeHelper.GetParent(node),
            };
        }
        return null;
    }

    // #134 and #135, answered by one surface. Petre asked for two things on the same gesture: "when
    // hovering over an icon, show its title as a tooltip, rather than show it in the footer", and "show a
    // large preview of the window in another workspace when i hover over its icon."
    //
    // One card rather than a tooltip plus a preview popup plus the footer line, because three surfaces
    // describing one icon is what made the footer "quite bad" in the first place.
    //
    // The preview is a SNAPSHOT, not a live thumbnail, and WindowPreview's header carries the measurement
    // that settled it. A minimised window has no picture at all, so the card is text alone -- which is
    // also the honest answer, since there is nothing to show.
    // `lastUsed` is the aging icons' number ("last used 2 h ago", FloatingBar.Aging.cs), added to the line under
    // the title when there is one.
    //
    // `withPicture` is false for an icon in the CURRENT workspace's row. Petre: "preview when hovering over
    // icons should only work for non-current workspace", and the original ask was already worded that way
    // ("a large preview of the window in ANOTHER workspace"). The picture exists to show a window you cannot
    // see; one on the desktop you are looking at is already in front of you, so the card is its text alone,
    // and the capture, which is the expensive half of the card, is not made at all.
    internal static StackPanel HoverCard(string groupLabel, WindowRow row, string? lastUsed = null, bool withPicture = true)
    {
        var (ceilingWidth, ceilingHeight) = PreviewCeiling();
        var picture = withPicture
            ? WindowPreview.Of(row.Window.Handle, PreviewScale, ceilingWidth, ceilingHeight)
            : Maybe<System.Windows.Media.Imaging.BitmapSource>.None;

        // The card is as wide as the picture it holds, so the text wraps to the preview rather than the
        // preview sitting in a column sized for the text. Text-only cards (a minimised window) keep a
        // sensible reading width instead of stretching to a quarter of the screen.
        var width = picture.Map(p => (double)p.PixelWidth).GetValueOrDefault(420);
        var card = new StackPanel { MaxWidth = width };

        card.Children.Add(new TextBlock
        {
            // DisplayName, not Title: a window with no title of its own (Buzz) would head its card
            // with an empty line otherwise. See WindowInfo.DisplayName.
            Text = row.Window.DisplayName,
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.SemiBold,
            MaxWidth = width,
        });

        // What the title cannot say: which app it is, which workspace it is in, and what it was called
        // before we renamed it.
        card.Children.Add(new TextBlock
        {
            Text = (row.OriginalTitle.HasValue
                ? $"{row.Window.ProcessName} · {groupLabel} · was: {row.OriginalTitle.Value}"
                : $"{row.Window.ProcessName} · {groupLabel}") + (lastUsed is null ? "" : $" · {lastUsed}"),
            TextWrapping = TextWrapping.Wrap,
            Foreground = DimForeground,
            Margin = new Thickness(0, 2, 0, 0),
            MaxWidth = width,
        });

        picture.Tap(bitmap => card.Children.Add(new Image
        {
            Source = bitmap,
            Stretch = Stretch.None, // already scaled in GDI, and scaling twice softens text
            Margin = new Thickness(0, 8, 0, 0),
        }));

        return card;
    }

    // Petre: "show the ctrl+ thing in the notification pane when over an empty area of workspace."
    //
    // The bar-wide hint at the bottom names ctrl+drag, but it is only on screen when nothing is
    // hovered -- which is never the moment you are reaching for the bar to move it. Hovering a
    // row's bare area is exactly that moment: you are on the surface, with your hand on it.
    // Petre: "i want a go back to previous button... basically the same as ctrl+win+tab tap
    // once, without the kb." So this deliberately holds NO history of its own: it asks the same
    // MRU the chord asks, through the same RecentWorkspaces.Back, and is therefore incapable of
    // disagreeing with the keyboard.
    //
    // It also self-toggles without any extra work: the switch below touches the MRU, so the
    // next refresh points this button back at the workspace we just left.
    void OnBackClick(object sender, RoutedEventArgs e) =>
        manager.ByRecentUse().Back.Tap(target => Report(manager.Switch(target.Id)));

    // Called from RebuildCore on every pulse, which includes a desktop change -- so the button
    // starts naming the right destination the moment you land somewhere.
    //
    // Dimmed-and-disabled rather than hidden when there is nowhere to go, following the ruling
    // the icon context menu already follows for a greyed "Restore title": a surface whose shape
    // shifts is harder to learn than one with a control that is visibly unavailable. The only
    // way to reach that state is a single workspace you are already on.
    // --- the history trail (#155) ----------------------------------------------------------------
    //
    // Petre: "highlight the PREVIOUS workspace I was in, so i know what i'm coming from and where i'd
    // go with the shortcut", then "maybe also ring the one before that, and the one before that, so i
    // know what is the history of workspaces".
    //
    // ONE mark answers both of those questions, which is why it is worth drawing at all: the previous
    // workspace is also exactly where one tap of Win+Ctrl+Tab lands, because the hotkey walks this same
    // MRU order. The fact was already computed and already on screen -- in the back button's TOOLTIP,
    // which you have to hover to read.
    //
    // Workspace ids, nearest first: index 0 is where you came from, index 1 is the one before that.
    IReadOnlyList<Guid> historyTrail = [];

    // Three marks in total, current included. Petre asked for "the one before that, and the one before
    // that", and the cap is where the idea stops paying: eventually every workspace is in the MRU, and
    // a bar where every row wears a ring says nothing at all. Two steps back is a trail; five is
    // wallpaper.
    //
    // It is also the limit of what white alone can express. The three brightnesses below have to be
    // tellable apart at a glance over lane tints of every colour, or the trail lies about its own
    // order -- and adding a second channel to buy a fourth step would crowd an outline vocabulary that
    // already carries "here", "would land here", "armed for a drop" and "has focus".
    const int HistoryDepth = 2;

    // The walk itself is RecentWorkspaces.Trail, in Core beside Back, so its edge cases (a trail that
    // would include the row you are standing on, one workspace, none at all) are settled where they can
    // be tested without a window -- and so the first step of the trail IS the back button's
    // destination by construction rather than by coincidence.
    void RefreshHistoryTrail() =>
        historyTrail = manager.ByRecentUse().Trail(HistoryDepth).Select(w => w.Id).ToList();

    void RefreshBackButton()
    {
        var back = manager.ByRecentUse().Back;
        BackButton.IsEnabled = back.HasValue;
        // The glyph cannot say WHICH workspace it means, and the info line's own text is
        // overwritten whenever an icon is hovered, so the tooltip is the one stable place the
        // destination can be named.
        BackButton.ToolTip = back.HasValue ? $"Back to {back.Value.Name}" : "Nowhere to go back to";
        BackButton.Opacity = back.HasValue ? 1.0 : 0.3;
    }

    // Task 11 fix round 5 (Petre: "separated nicely, so i can tell which workspace i'm
    // going to"): tiny label to the LEFT of each row's icons, vertically centered so the
    // row's height stays governed by the 20px icons, not the label.
    //
    // Petre: "i want to make the active workspace bold, its text". It was ALREADY SemiBold,
    // which is precisely why the ask exists: at 10px behind a flat 0.55 opacity, half a step
    // of weight is invisible. So both dials move together -- full Bold, and the current row
    // is the one thing on this surface drawn at near-full strength. Weight cannot read as
    // emphasis until there is enough ink for the eye to compare.
    //
    // Everything else stays dim on purpose; this is a glance-only surface, not a reading
    // surface, and the point of the contrast is that exactly one row wins it.
    // Returns the element plus, when the row has somewhere to go, a setter its row uses to
    // raise the text to its hovered look and drop it back (see GroupRow). The setter is null
    // for the rows that cannot be clicked, which is what makes them inert end to end: no
    // highlight, no click, one null check.
    // `caption` is the per-row name sitting ABOVE the icons rather than beside them: smaller, and with its
    // line box clamped to the glyphs, which is what #91 established for the group header and is where most
    // of the height of small text otherwise goes. Same colours, so "this is the row you are on" still reads
    // the same way, and the same click target.
    // `currentColour`: the colour a CURRENT row's name is drawn in (accent rail style: its own bright colour
    // rather than white). `empty`: the workspace has no windows, so its name carries a dim "· empty" and
    // stands for the whole row (see GroupRow).
    // `timeFor`: the workspace whose time today follows the name (FloatingBar.WorkspaceTime.cs); null for rows
    // that are not workspaces.
    // `fold`: set when the row is drawn FOLDED (see GroupRow), and then the name is followed by how many windows
    // the row is hiding and, when one of them wants you, the attention dot. Null on every row drawn in full.
    // `tiled`: the workspace is tiled and tiling acts on it, so the name is followed by the tile mark
    // (FloatingBar.Tiling.cs, TiledMark). Read on every row, the one you are on or not, folded or not.
    (UIElement Element, Action<bool>? SetHover) RowLabel(string text, bool isCurrent, Func<Result>? switchTo, bool caption = false,
        Brush? currentColour = null, Guid? timeFor = null, (int Windows, bool Attention)? fold = null, bool asking = false,
        bool pin = false, bool tiled = false, int fadeStep = 0)
    {
        // Petre: "when switching workspaces, because the caption of the workspace gets bolded,
        // it increases the width of the floating window a little if that workspace is full,
        // which is a little bad. let's make all text bold and only change its color if it's
        // active."
        //
        // Weight used to carry "this is the row you are on", and weight participates in MEASURE:
        // a bold label is wider than the same text regular, the row is wider by the difference,
        // and the bar is SizeToContent -- so every workspace switch resized the whole window and
        // shifted it. Colour carries no width at all, so the bar now measures identically
        // whichever row is current. Same reasoning as the icons' constant BorderThickness.
        //
        // Bold for EVERY row rather than regular for every row: the bar is small, translucent
        // and read at a glance, and the labels were already the hardest thing on it to read.
        // A row whose session asked for the user rests in the pulsing orange instead (FloatingBar.Asking.cs); hover
        // still lifts it to white, and leaving lets the pulse show again.
        // A row that is neither: its resting white dims with the time since you used it (`fadeStep`, see
        // FloatingBar.Recency.cs), down to a floor every name stays readable at. Step 0 is RestingRowForeground's own alpha.
        var resting = asking ? AskingCaption : isCurrent ? currentColour is { } own ? Theme.Ink(own) : CurrentRowForeground : RestingCaption(fadeStep);
        var textBlock = new TextBlock
        {
            Text = text,
            FontSize = caption ? GroupHeaderFontSize : Text(10.5),
            Foreground = resting,
            FontWeight = FontWeights.Bold,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (caption)
        {
            // ONE LINE at the top left, trimmed rather than wrapped. The wrap belonged to the 58 DIP gutter
            // ("multiline if it doesn't fit in that small space"); on its own line the caption has the whole
            // row's width, so a name that still does not fit is longer than the bar is wide, and a second
            // caption line would cost every such row height to say what an ellipsis says.
            //
            // Trimming does NOT keep a name out of the width calculation: measured under infinite width (a
            // bar that has never been resized, still SizeToContent) a TextBlock asks for its whole text.
            // Harmless at this face, where a long name is narrower than one icon line, and once the bar has
            // a stored width the ellipsis is what applies.
            textBlock.TextWrapping = TextWrapping.NoWrap;
            textBlock.TextTrimming = TextTrimming.CharacterEllipsis;
            textBlock.TextAlignment = TextAlignment.Left;
            // The font's line box is taller than its letters, and on text this small that difference is most
            // of the height -- the same clamp the group header uses (#91), and on two lines it matters twice.
            textBlock.LineHeight = GroupHeaderFontSize + 2;
            textBlock.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
        }

        // What used to be a pill around the current row's label ("maybe even circle that
        // workspace so i know it's active") is now a box around the whole ROW, drawn in
        // GroupRow. Petre: "when looking at the left edge, i can't really see what's active" --
        // the pill sat in the right-hand gutter, which is the far side of the bar from the icons
        // anyone actually looks at.
        //
        // This Border survives as pure spacing, with no brush of its own: it carries the label's
        // padding and margin, which the ring used to justify. Collapsing it into the TextBlock
        // would work and is not worth the churn.
        // Today's time sits BESIDE the name in a text of its own (" · 2 h 11 min", FloatingBar.WorkspaceTime.cs),
        // not inside it: the name's Text stays exactly the name, which is what screen readers and everything that
        // finds a row by its name read. (Built as inlines first, which left Text empty for every caption: WPF does
        // not fill Text from inlines.) The mark is DOCKED to the right of a left-aligned panel and the name fills
        // what is left, so the panel is exactly as wide as name plus mark, with the mark right after the name.
        // When the line is too narrow, the name is what shrinks and takes the ellipsis, and the time stays
        // readable.
        //
        // An empty workspace's dim " · empty" used to sit there the same way, swapping with the time. Petre:
        // "remove empty word from empty bars"; see where emptyRow is decided in GroupRow.
        var marks = new List<UIElement>();
        // LineHeight is NaN unless set, which it is on a caption (above); passed on so the time sits on the
        // same tight line box as the name and the caption does not grow taller.
        var lineHeight = double.IsNaN(textBlock.LineHeight) ? (double?)null : textBlock.LineHeight;
        if (caption && WorkspaceTimeMark(timeFor, textBlock.FontSize, lineHeight) is { } time)
            marks.Add(time);
        // Added AFTER the time, which puts it BEFORE the time on screen: every mark docks right, and the first
        // one docked takes the far end. So a folded row reads "Mail · 2 ● · 1 h 5 min", the count against the
        // name it counts.
        if (fold is { } folded)
            marks.Add(FoldMark(folded.Windows, folded.Attention, textBlock.FontSize, lineHeight));
        // ...and after the fold count, the tile mark, so it reads straight after the name, or after the pin on a
        // pinned workspace: "Mail ⊞ · 1 h 5 min". It says the workspace as a whole is tiled, so it belongs with the name
        // rather than with any one count or time.
        if (caption && tiled)
            marks.Add(TiledMark(textBlock));
        // ...and the very last, so it sits against the name: a pinned workspace's pin (FloatingBar.WorkspaceJumps.cs).
        if (caption && pin)
            marks.Add(PinnedWorkspaceMark(textBlock.FontSize, textBlock.Foreground));

        UIElement content = textBlock;
        if (marks.Count > 0)
        {
            var line = new DockPanel { LastChildFill = true, HorizontalAlignment = HorizontalAlignment.Left };
            marks.ForEach(mark =>
            {
                DockPanel.SetDock(mark, Dock.Right);
                line.Children.Add(mark);
            });
            line.Children.Add(textBlock);
            content = line;
        }

        // The grip of arrange mode (FloatingBar.Arrange.cs), before the name, on a workspace's own caption only: the
        // pinned row and an unnamed desktop's row have no rowKey and are not rows the mode can move.
        if (caption && timeFor is not null && ArrangeGrip() is { } grip)
        {
            var gripped = new DockPanel { LastChildFill = true, HorizontalAlignment = HorizontalAlignment.Left };
            DockPanel.SetDock(grip, Dock.Left);
            gripped.Children.Add(grip);
            gripped.Children.Add(content);
            content = gripped;
        }

        var pill = new Border
        {
            Child = content,
            // Petre: "white space between the right monitor tab and the caption of the workspace
            // is too big", "narrow that whitespace", then "better, make is yet smaller".
            //
            // 11px of gutter (5 padding + 6 margin) down to 2, in two passes with him looking at
            // each. It was invisible for as long as the icons were packed at the far left of the
            // row, because the space before a caption was then whatever the row did not use;
            // aligning the second monitor's group to the caption end (#39) put icons against it
            // for the first time and made it the widest deliberate gap on the bar.
            //
            // "not zero, but half of what it is" -- so 2.5, literally half the 5 it had reached,
            // and a fraction rather than a round 2 because on a 150% display it lands on a whole
            // device pixel anyway. Not zero: the artwork runs to the edge of its 20px cell, so a
            // name flush against it would touch the icon it sits beside.
            Padding = caption ? new Thickness(2.5, 0, 5, 0) : new Thickness(2.5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 2, 0),
            // LEFT. Centred was tried first, on his own instruction, and rejected on sight: "captions in the
            // middle are bad, move to the left." A GROUP's caption stays on the right ("group name, sparrow,
            // on the right is good"), which is not inconsistent -- a group's name labels a box below it and
            // reads as its heading, while a workspace's name labels the strip of icons beside it and belongs
            // where reading starts.
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        if (switchTo is null)
            // No destination -> no click target. Two callers pass null deliberately:
            // the 📌 Pinned row (pinned windows are, by definition, already on every
            // workspace, so there's no single place a click could go) and the
            // "Unplaced" catch-all (Guid.Empty is not a real desktop). A Button here
            // would be dead chrome pretending to do something.
            return (pill, null);

        // Hover raises the label to the same strength the CURRENT row is drawn at, and only the
        // colour moves: the ring already means "this is the workspace you are on", so a hover
        // that also drew one would impersonate it. On the current row itself the hovered and
        // resting values coincide, which is correct -- there is no state to preview when you are
        // already there.
        void SetHover(bool hovered) => textBlock.Foreground = hovered ? CurrentRowForeground : resting;

        // Brief: "if it's trivial to make it switch to the workspace via
        // manager.Switch, DO make it switch -- that's an obvious affordance." A label
        // that reads as "this is workspace/desktop X" invites a click to go there --
        // so unlike the icon buttons (transparent, no visible chrome) this one keeps
        // the same borderless/transparent styling for visual consistency but wires
        // Click straight to the caller's switch action (manager.Switch for workspace
        // rows, manager.SwitchToDesktop for unbound-desktop rows -- fix round 6).
        var button = new Button
        {
            Content = pill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            // Chrome-less: WPF's stock template would paint a square hover highlight around the
            // rounded pill (see BareButton). Background stays Transparent rather than null so
            // the whole label area is still hit-testable -- a null Background is invisible to
            // the mouse, and this is a click target first. The STRETCH variant, so the name is laid
            // out from the left of the caption line instead of centred in it (see BareStretchButton).
            Template = BareStretchButton,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = $"Switch to {text}",
        };
        // Same claim the icons make: this Click already IS the switch, so the row's own mouse-up
        // handler must not perform a second one.
        button.Click += (_, _) =>
        {
            MarkPressConsumed();
            // The label's own Click, which is the OTHER route to the same switch. A press that
            // lands on the label and is lost leaves this line missing while the row-up line above
            // says consumedByChild=False -- which distinguishes "the Button never raised Click"
            // from "the row declined it".
            if (ClickTrace.On) ClickTrace.Write($"label-click {text}");
            Report(switchTo());
        };
        return (button, SetHover);
    }

    // The colour the current row's label is drawn in, and therefore also the colour a hovered
    // label rises to. Two places have to agree on it exactly: if they drift, hover starts
    // reading as "this row is current".
    //
    // These replaced an element Opacity, and the swap is not cosmetic. Weight was carrying the
    // current-row state and weight changes the measure; Petre asked for colour to carry it
    // instead, so the state now lives entirely in brushes -- none of which can change how wide
    // anything is. Alpha rather than grey values so the labels sit on the bar's translucency the
    // same way the rest of its chrome does.
    static readonly Brush CurrentRowForeground = Frozen(0xF2, 0xFF, 0xFF, 0xFF);
    // 66% white, up from 50% with the accent rail style: an untinted row's name sits straight on the bar's
    // dark background, and at half strength it read as disabled.
    static readonly Brush RestingRowForeground = Frozen(0xA8, 0xFF, 0xFF, 0xFF);

    // Petre: "current white border is quite unnoticeable."
    //
    // It was drawn dim on purpose -- "a locator, not a thing to read" -- and that reasoning was
    // simply wrong about the surface it sits on. The bar is translucent dark and only a few
    // pixels of it are chrome, so 40% white at one pixel does not register at all next to lane
    // tints and app icons. The marker answering "which workspace am I on" is the one thing on
    // this bar that must never need looking for.
    //
    // Tuned by eye against the running bar, in both directions: 0x66 was invisible, a first pass
    // at the label's own 0xF2 was "a little less loud, please", and this sits between them.
    //
    // So it lands just UNDER the current row's label (CurrentRowForeground, 0xF2) rather than
    // level with it, and that ordering is worth keeping if these are ever retuned: the label
    // names the workspace and the ring only locates it, so the ring leading the pair would be
    // the loudest thing on the bar saying the least.
    //
    // A per-workspace COLOURED ring was designed and rejected. It would have added information
    // the lane tint and the label already carry, and worse, its loudness would have varied by
    // workspace -- an indigo-derived ring and an amber-derived one do not have the same contrast
    // against this background, so "can I see where I am" would have depended on where you were.
    // White is the same brightness on every row.
    static readonly Brush CurrentRowRing = Frozen(0xC0, 0xFF, 0xFF, 0xFF);

    // The trail behind it (#155), and this is its second design. The first told the three steps apart
    // by BRIGHTNESS -- the same white at 75%, 40% and 20% -- and Petre replaced it: "let the active
    // workspace be circled the way it is, previous workspaces be dashed, instead of dimmed white",
    // then "current - solid - previous - dashed; one before that - dotted".
    //
    // He is right, and the reason is worth keeping rather than just the patterns. Dimming spends the
    // one channel that has to survive being drawn over lane tints of every colour, so the faintest
    // step was always the one at risk of not being there at all -- the old comment here said as much
    // and offered dropping a step as the fix. A pattern costs nothing in contrast: a dashed ring is
    // full-strength white everywhere it is drawn and simply drawn in fewer places, which is quieter
    // than a solid ring without being fainter than anything.
    //
    // Measured in units of the stroke's own thickness (2 DIP), so: dashes of 6px with 4px gaps, dots
    // of 2px with the same gaps. Dots are told from dashes by the LENGTH OF THE INK rather than by the
    // gap, because at this scale the gap is the part the eye cannot measure -- a 2px square reads as a
    // dot next to a 6px bar, whatever the spacing.
    //
    // Frozen, like every static brush in this file, or the first row built on another thread throws.
    static readonly DoubleCollection SolidRing = Dashes();
    static readonly DoubleCollection DashedRing = Dashes(3, 2);
    static readonly DoubleCollection DottedRing = Dashes(1, 2);

    static DoubleCollection Dashes(params double[] pattern)
    {
        var dashes = new DoubleCollection(pattern);
        dashes.Freeze();
        return dashes;
    }

    // Petre: "when switching, instead of showing the workspaces, focus the floating window
    // instead and do a cycle over those workspaces, in different color" -- because "i need to
    // change my focus to it eventually to make sure i've landed on the correct workspace".
    //
    // That last sentence is the whole argument for deleting the popup picker: if the bar is
    // where he looks to confirm the landing anyway, a second surface listing the same
    // workspaces only makes his eyes cross the screen twice. The same move that deleted the
    // tray switcher panel and Settings' Windows tab once the bar covered their jobs.
    //
    // The SAME SHAPE as the current-workspace ring, in a different colour, and that pairing is
    // deliberate rather than convenient: the two mean the same kind of thing in different
    // tenses -- "you are here" and "you would land here" -- which is exactly the relationship
    // the icon markers already express (focused against landing, see PaintMarker). A different
    // shape would read as unrelated information.
    //
    // Amber rather than a brighter white, because white is already taken twice over: by the
    // current row's ring and by the active-window icon outline. Full strength because it exists
    // only for the few hundred milliseconds the chord is held, and in that time it has to win
    // the eye against a bar already showing lane tints, icon highlights and a white ring.
    //
    // Exactly ONE row wears it. Two further stops at weaker alphas, and a tap-count number on
    // every row, were both built and both cut -- "i think only the next should have the yellow
    // ring". The picker standing beside the bar lists the walk in order, so anything here beyond
    // "this one, now" was the same fact told twice, in the less legible of the two places.
    static readonly Brush CandidateRowRing = Frozen(0xFF, 0xFF, 0xB7, 0x4D);

    // Turns an icon button into a taskbar line for the current workspace's row: the same button, with the
    // window's title beside the icon, stretched across its screen's column and cut short with an ellipsis
    // where the column ends. Done to the finished button rather than as a second kind of button, so the
    // click, the drag, the hover card and the active and landing-spot outlines are the very same code.
    //
    // The title's strength says what the icon's state already says: full white for the window you are in,
    // dimmer for a window behind the front-most one on its screen, and in between otherwise.
    // The expanded rows' hold (Petre: "so things aren't jumping under me"). heldExpanded is every row that
    // has been expanded since the pointer came onto the bar; liveListTarget is the workspace or desktop you
    // are actually on, set in RebuildCore.
    bool hoveringBar;
    readonly HashSet<Guid> heldExpanded = [];
    Guid? liveListTarget;

    // Petre: "until i leave the floating window, nothing should collapse", after a drag from an expanded
    // row to another collapsed things: "dragging and dropping a window from expanded workspace to another
    // shouldn't collapse anything".
    //
    // So the hold is let go ONLY when the pointer has really left the bar, and three things are not that,
    // although WPF reports each of them as a MouseLeave:
    //   * a DRAG: DoDragDrop's modal loop takes the mouse away from WPF, which reads as leaving. The drag's
    //     own finish asks again (onDragFinished), once the pointer is somewhere real;
    //   * one of the bar's MENUS being open: a menu is its own popup window, so pointing at it is "off" the
    //     bar to WPF, but it is the bar's menu. Its Closed handler asks again;
    //   * a REBUILD removing elements from under a stationary pointer (the reason LeaveRow defers too).
    // "Really left" is read from the cursor and the window's own rectangle (PointerOnBar), not from
    // IsMouseOver, which is exactly the state the first two make stale.
    //
    // Deferred to the next dispatcher turn so a rebuild in progress has finished. Rebuilds only when
    // something other than the current workspace was being held open, which is the only case where letting
    // go changes anything on screen.
    //
    // And not at once: after a GRACE (see releaseGrace), re-checked then. Petre, dropping a window dragged by its
    // own title bar: "it collapses expanded workspaces when i drop it", "shouldn't". To grab a title bar the
    // pointer has to leave the bar first, so an immediate release let go of everything on the way to the
    // very drag that was coming back. The grace covers that trip, and a title-bar drag in progress holds
    // like an icon drag does (see OnWindowDragStarted).
    void ReleaseHeldRows()
    {
        releaseGrace.Stop();
        releaseGrace.Start();
    }

    // Two seconds. A timer alone cannot cover the trip from the bar to a window's title bar: Petre's took
    // two and a half seconds once and eight the next time, against a six-second grace, and the rows
    // collapsed both times ("workspace still collapses", "re collapses"). So the grace is short again, which
    // tidies up promptly when he really leaves, and a title-bar drag that follows puts the released rows
    // back (RestoreReleasedRows).
    readonly System.Windows.Threading.DispatcherTimer releaseGrace = new() { Interval = TimeSpan.FromSeconds(2) };

    void ReleaseHeldRowsNow()
    {
        releaseGrace.Stop();
        if (!hoveringBar || draggingWindow || headerDrag is not null || openMenu?.IsOpen == true || PointerOnBar()) return;
        hoveringBar = false;
        // (Faded lines left by windows that went elsewhere used to make the bar stale here too. There are none
        // now: a window that leaves loses its line at once, see "THE LINES of an expanded row".)
        var stale = heldExpanded.Any(id => id != liveListTarget);
        // Kept, so a title-bar drag that starts soon after can put these rows back (see RestoreReleasedRows).
        lastReleased = (heldExpanded.ToList(), DateTime.UtcNow);
        if (ClickTrace.On) ClickTrace.Write($"hold released rows={heldExpanded.Count} stale={stale}");
        heldExpanded.Clear();
        if (stale) Rebuild();
    }

    // THE LINES of an expanded row are drawn as they really are, always. There used to be a HeldLines here
    // that held them while the pointer was on the bar, and it is gone in two steps, both Petre's.
    //
    // It began with "re collapses": a title-bar drop moved a window out of the expanded row he was on, the
    // row lost a line, and everything below it moved up under the pointer. So a window that had left kept
    // its line, faded and inert, until the pointer left the bar. That put a moved window in BOTH rows, live
    // in one and faded in the other, and kept a closed program on its row ("and i don't want closed programs
    // to still linger in the workspace", "why was chat dim there?", "chat shouldn't be in two bars", "it
    // should move immediately"). Offered dropping the line or keeping its space empty, he chose dropping it,
    // and accepted that a row may close up under the pointer.
    //
    // What was left of it held the ORDER of the remaining lines, and that turned out to hide his own drags:
    // dragging a line up or down reordered the window (MoveWindowInOrder) while the row kept drawing the old
    // order until the pointer left the bar ("dragging up or down should work here"). The live order only ever
    // changes by such a drag, since windows keep their first-seen order and a new one goes at the end
    // (WorkspaceManager.Know), so there was nothing else for the hold to protect, and it went too.

    // The rows that were expanded when the hold was last let go, and when. Petre: "re collapses". The
    // grace on leaving cannot be long enough for every trip from the bar to a window's title bar (the log
    // had one of eight seconds), so a title-bar drag that starts within RestoreWindow of a release puts the
    // released rows back, at the moment the drag starts. The pointer is on the window's title bar then, not
    // on the bar, so the rows change while nothing is being aimed at them, and the bar is back as it was
    // by the time the pointer arrives.
    (IReadOnlyList<Guid> Rows, DateTime At)? lastReleased;
    static readonly TimeSpan RestoreWindow = TimeSpan.FromSeconds(30);

    void RestoreReleasedRows()
    {
        if (hoveringBar || lastReleased is not { } released || DateTime.UtcNow - released.At > RestoreWindow) return;
        hoveringBar = true;
        released.Rows.ToList().ForEach(id => heldExpanded.Add(id));
        lastReleased = null;
        if (ClickTrace.On) ClickTrace.Write($"hold restored for title-bar drag rows={heldExpanded.Count}");
        Rebuild();
    }

    // --- dropping a window by its own title bar ----------------------------------------------------
    //
    // Petre: "can i drag and drop the current window, with its header, to the workspace?", "move to another
    // workspace by dragging a window", "go back to where it was but in a new workspace", and "don't follow
    // the workspace, move it out of the current workspace, stay on the current workspace".
    //
    // Windows runs a title-bar drag in its own move loop, so the bar sees none of it as WPF input. What it
    // does see, through the window monitor, is the drag's start and end (EVENT_SYSTEM_MOVESIZESTART/END,
    // handed over by App). Between the two, a short timer reads the cursor and lights the workspace row it
    // is over, exactly as an icon drag does: the row's highlight, the screen half when the row is split, and
    // the info line. If the drag ends over a row, the window is put back where it was when the drag began
    // (re-maximized if it was maximized), and only then moved to that workspace, on the aimed screen, with
    // you staying where you are. Ending anywhere else is an ordinary window move and nothing is done.
    //
    // RESIZING fires the same two events. A drag whose window changed size, and did not start maximized
    // (Windows un-maximizes a maximized window as soon as it is dragged), is a resize and never drops.
    //
    // The timer runs only during a drag, at about 30 checks a second, and does nothing else.

    // A row that takes a title-bar drop: its container, keys and resting background, and what a drop does.
    // Internal for HeaderDropPendingTests, which hands FinishHeaderDrop a target of its own.
    internal sealed record HeaderDropTarget(Grid Container, string GroupKey, string Label, Brush Idle, Action<WindowHandle, int?> Drop);

    // The windows whose drop on a row is being carried out right now, from the release on the bar until the
    // move has returned (FinishHeaderDrop). Tiling reads it (App wires IsHeaderDropPending into the Tiler): the
    // spec says "A drop on one of the bar's workspace rows is the bar's gesture (move to that workspace) and
    // wins over a tile swap", and the window settles (Snap leaves it at half the screen) during the third of a
    // second the drop waits, so without this the Tiler would swap it with the tile under it first. Counted
    // rather than a set, so a second drop of the same window that overlaps the first is not cut short when the
    // first one finishes.
    readonly Dictionary<WindowHandle, int> headerDropsPending = [];

    public bool IsHeaderDropPending(WindowHandle window) => headerDropsPending.ContainsKey(window);

    readonly List<HeaderDropTarget> headerDropTargets = [];

    // The drag in progress: which window, where it was, whether it was maximized, and the row under the
    // cursor right now.
    (WindowHandle Window, WindowRect Start, bool WasMaximized)? headerDrag;
    HeaderDropTarget? headerAim;

    // Whether this drag is a RESIZE (a border drag) rather than a title-bar one, decided ONCE, at the start,
    // from where the cursor was on the window: a title-bar drag starts near the top of the window but not on
    // its very edge; anything else is the border.
    //
    // Two size-based tests came first and both were wrong, measured on Petre's drags of an Outlook PWA:
    // judging by the size at the END read every drop as a resize, because Snap resizes the window on
    // release, before the end event arrives ("it activates half window mode"); judging by a size change
    // DURING the drag read dragging a snapped window as a resize, because un-snapping restores its size.
    bool headerDragIsResize;

    // The row (and screen half) the cursor was over at the last tick, which is what a release uses. NOT a
    // fresh look at release time: the end of the drag rebuilds the bar, and the new rows have no layout yet
    // when the end event is handled, so a fresh look found nothing even with the cursor on a row. The trace
    // said exactly that: "over row=freight", then "end onBar=True row=none". The last tick is at most 33 ms
    // old.
    int? headerAimScreen;

    readonly System.Windows.Threading.DispatcherTimer headerDragWatch = new() { Interval = TimeSpan.FromMilliseconds(33) };
    bool headerDragWatchWired;

    // Whether the window in front was maximized, sampled every 200 ms, for a drag's "was it maximized"
    // (see OnWindowDragStarted). The window you drag by its title bar is almost always the one in front,
    // because pressing on its title bar brings it there. Two cheap calls per sample and no hook; started
    // with the bar and never stopped, since a drag can begin at any moment.
    (nint Window, bool Zoomed, DateTime At)? foregroundZoom;

    readonly System.Windows.Threading.DispatcherTimer foregroundZoomSampler = new() { Interval = TimeSpan.FromMilliseconds(200) };

    void SampleForegroundZoom()
    {
        // Not while a drag is in progress: by then the window has been un-maximized, and overwriting the
        // last sample taken before the drag is exactly the information this exists to keep.
        if (headerDrag is not null) return;
        var front = NativeMethods.GetForegroundWindow();
        foregroundZoom = front == nint.Zero ? null : (front, NativeMethods.IsZoomed(front), DateTime.UtcNow);
    }

    public void OnWindowDragStarted(WindowHandle window)
    {
        // Any window drag takes the tile options pill away (FloatingBar.TileOptions.cs), before the checks below: the
        // pill is up whether the bar is or not.
        EndTileOptionsForDrag();
        if (!IsVisible || Minimized) return;

        // A title-bar drag holds the expanded rows like being on the bar does: the pointer left the bar to
        // grab the title bar, and the release that started then is called off (see ReleaseHeldRows), or,
        // if it has already happened, undone (see RestoreReleasedRows).
        releaseGrace.Stop();
        RestoreReleasedRows();

        if (manager.RectOfWindow(window) is not { HasValue: true } start) return;

        // Maximized NOW, or when last sampled as the window in front (see foregroundZoom). Windows
        // un-maximizes a window the moment it is dragged, and this event is delivered a little after
        // that, so IsZoomed alone loses the race: Petre, "it loses fullscreen", "if i move it from
        // fullscreen". The log showed it: maximized=False with the restored size, on a window that was
        // maximized when he grabbed it.
        var wasMaximized = NativeMethods.IsZoomed(window.Value)
            || foregroundZoom is { } sampled && sampled.Window == window.Value && sampled.Zoomed
               && DateTime.UtcNow - sampled.At < TimeSpan.FromSeconds(1);
        headerDrag = (window, start.Value, wasMaximized);
        headerDragIsResize = !StartedOnTitleBar(start.Value);
        if (ClickTrace.On)
            ClickTrace.Write($"header drag start hwnd={window.Value:X} rect={start.Value.Left},{start.Value.Top},{start.Value.Right},{start.Value.Bottom} maximized={headerDrag.Value.WasMaximized} resize={headerDragIsResize}");
        if (!headerDragWatchWired)
        {
            headerDragWatch.Tick += (_, _) => AimHeaderDrag();
            headerDragWatchWired = true;
        }
        headerDragWatch.Start();
    }

    public void OnWindowDragEnded(WindowHandle window)
    {
        if (headerDrag is not { } drag || drag.Window != window) return;
        headerDragWatch.Stop();
        // The row from the last tick, not a fresh look (see headerAimScreen), unless the cursor has left the
        // bar since: a release off the bar is an ordinary move.
        var target = PointerOnBar() ? headerAim : null;
        var screen = target is null ? null : headerAimScreen;
        DisarmHeaderAim();
        headerDrag = null;
        if (ClickTrace.On)
            ClickTrace.Write($"header drag end hwnd={window.Value:X} resize={headerDragIsResize} onBar={PointerOnBar()} row={target?.Label ?? "none"} screen={screen?.ToString() ?? "none"}");
        // Ended off the bar: the hold it kept starts its countdown again. Ended on the bar: still held,
        // like a pointer resting on it, until it leaves.
        if (!PointerOnBar()) ReleaseHeldRows();
        if (target is null) return;

        _ = FinishHeaderDrop(window, drag.Start, drag.WasMaximized, target, screen);
    }

    // Back to where it was first, while the window is still on this desktop and its show state may
    // change; then to the other workspace.
    //
    // TWICE, a third of a second apart, because Snap gets there too. The bar sits at a screen edge, so a
    // drop on it is a drop at the edge, and Windows snaps the window to half the screen on release. It does
    // not wait for us, and it can land after the first put-back, so the window is put back again once Snap
    // has had its turn. Only then is it moved to the other workspace, re-maximized first if it was
    // maximized, so it maximizes on the screen it was on.
    //
    // The whole of it, from the first line (still inside the drag's end, before anything awaits) until the
    // drop has returned, is marked pending for tiling (see headerDropsPending). The mark is taken off in a
    // finally, so a drop that throws part way leaves no window stuck as "being dropped".
    internal async Task FinishHeaderDrop(WindowHandle window, WindowRect start, bool wasMaximized, HeaderDropTarget target, int? screen)
    {
        headerDropsPending[window] = headerDropsPending.GetValueOrDefault(window) + 1;
        try
        {
            manager.PutWindowBack(window, start)
                .TapError(error => ClickTrace.Write($"header drop: could not put the window back: {error}"));
            await Task.Delay(350);
            manager.PutWindowBack(window, start)
                .TapError(error => ClickTrace.Write($"header drop: could not put the window back after snap: {error}"));
            if (wasMaximized) NativeMethods.ShowWindowAsync(window.Value, NativeMethods.SW_MAXIMIZE);
            if (ClickTrace.On) ClickTrace.Write($"header drop hwnd={window.Value:X} row={target.Label} screen={screen?.ToString() ?? "none"}");
            target.Drop(window, screen);
        }
        finally
        {
            if (headerDropsPending[window] > 1) headerDropsPending[window]--;
            else headerDropsPending.Remove(window);
        }
    }

    // Lights the row under the cursor, if this is a move rather than a resize and the cursor is on the bar.
    // The resize check runs only DURING the drag (see headerDragIsResize).
    void AimHeaderDrag()
    {
        // A rebuild mid-drag (any window event causes one) replaces the rows, and new rows have no layout
        // until a pass runs; looking at them before that finds nothing under the cursor.
        if (headerDropTargets.Any(t => !t.Container.IsArrangeValid)) UpdateLayout();

        var target = headerDrag is not null && !headerDragIsResize && PointerOnBar()
            ? headerDropTargets.FirstOrDefault(t => t.Container.IsVisible && Contains(t.Container, CursorIn(t.Container)))
            : null;

        if (!ReferenceEquals(target, headerAim))
        {
            DisarmHeaderAim();
            if (ClickTrace.On && target is not null) ClickTrace.Write($"header drag over row={target.Label}");
        }
        if (target is null) return;

        headerAim = target;
        var at = CursorIn(target.Container);
        var screen = AimedMonitor(target.GroupKey, target.Container, at);
        headerAimScreen = screen;
        ArmAim(target.GroupKey, target.Container, at);
        target.Container.Background = screen is null ? DropHighlight : target.Idle;
        ShowReadout(screen is { } s ? $"→ move to {target.Label}, screen {s}" : $"→ move to {target.Label}");
    }

    void DisarmHeaderAim()
    {
        if (headerAim is not { } aimed) return;
        aimed.Container.Background = aimed.Idle;
        ClearAim(aimed.GroupKey);
        ClearInfo();
        headerAim = null;
    }

    // Whether the drag began with the cursor on the window's TITLE BAR rather than its border: in the top
    // band of the window, below the resize edge and clear of the side edges. Physical pixels, like the
    // rectangle. The band is generous (100 px) because title bars vary a lot: a browser's tab strip or a
    // PWA's custom title bar is taller than a classic caption, and at 150% everything is half again as tall.
    // The edges are 8 px, the size of a resize border at that scale. A maximized window's rectangle starts a
    // few pixels above the screen (its border is off screen), so the cursor at the very top still counts.
    static bool StartedOnTitleBar(WindowRect start)
    {
        if (!NativeMethods.GetCursorPos(out var cursor)) return true; // cannot tell: do not refuse the drop
        var fromTop = cursor.Y - start.Top;
        return fromTop > 8 && fromTop < 100 && cursor.X > start.Left + 8 && cursor.X < start.Right - 8;
    }

    // The cursor in an element's own coordinates. PointFromScreen takes physical screen pixels, which is
    // what GetCursorPos gives.
    static Point CursorIn(FrameworkElement element) =>
        NativeMethods.GetCursorPos(out var cursor) && PresentationSource.FromVisual(element) is not null
            ? element.PointFromScreen(new Point(cursor.X, cursor.Y))
            : new Point(double.NaN, double.NaN);

    static bool Contains(FrameworkElement element, Point at) =>
        at.X >= 0 && at.Y >= 0 && at.X < element.ActualWidth && at.Y < element.ActualHeight;

    // Whether the cursor is inside the bar's window, asked of Windows rather than of WPF's input state. Both
    // in physical pixels, so no DPI conversion is involved.
    bool PointerOnBar()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        return hwnd != nint.Zero
               && NativeMethods.GetCursorPos(out var cursor)
               && NativeMethods.GetWindowRect(hwnd, out var rect)
               && cursor.X >= rect.Left && cursor.X < rect.Right && cursor.Y >= rect.Top && cursor.Y < rect.Bottom;
    }

    // The group key of the titled list at the bottom of the bar: distinct from its workspace's own row,
    // so the two have separate drop halves and a drag inside the list is a drag within its own "row".
    const string CurrentListGroupKey = "current-list";

    // The pinned windows as of the last rebuild, for the titled list (see GroupRow).
    IReadOnlyList<WindowRow> pinnedNow = [];

    void Titled(Button button, WindowRow row)
    {
        // A pinned window is on every workspace, so it says so; otherwise Beeper in this list would read as
        // living here. With a badge on the icon (see WithPinBadge), no longer a pin in front of the title.
        var pinned = pinnedNow.Any(p => p.Window.Handle == row.Window.Handle);
        var bare = (UIElement)button.Content;
        button.Content = null;
        var art = pinned ? WithPinBadge(bare) : bare;
        DockPanel.SetDock(art, Dock.Left);

        var title = new TextBlock
        {
            Text = row.Window.DisplayName,
            FontSize = Text(9.5),
            // The one rule for a title's strength, shared with the screen strips' tabs (TitleBrush).
            Foreground = TitleBrush(row),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            // LEFT, never the default Stretch, and the reason is the cap below. WPF centres an element its
            // MaxWidth holds narrower than its slot, so on a wide bar a capped title floated into the middle
            // of the line: Petre's Beeper title started 34 DIP into a 188 DIP line instead of 25, about 9 DIP
            // of gap after the icon and as much wasted at the end ("no need for space between icons and
            // text"). Left keeps the 3 DIP after the icon whatever the cap does.
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(3, 0, 2, 0),
            // A ceiling for a bar with no width of its own (never resized, so SizeToContent in the width axis):
            // there a title is measured at its full length and would make the whole bar as wide as the
            // longest one. A bar with a stored width needs no ceiling, because the line's own width trims the
            // title, so there it runs to the end of the line and shows as much of itself as fits. The mode is
            // read at build time; a resize that ends SizeToContent is followed by a rebuild soon enough that
            // a title briefly held to 140 there costs nothing.
            MaxWidth = SizeToContent.HasFlag(SizeToContent.Width) ? 140 : double.PositiveInfinity,
        };

        var line = new DockPanel { LastChildFill = true };
        line.Children.Add(art);
        line.Children.Add(title);

        button.Content = line;
        // The stretch variant of the bare template, so the line fills the column and the title has its
        // width to trim against; the centring one would size the button to the whole title and clip it.
        // Stretched across the WHOLE line, the workspace's third included: that third is a click zone laid
        // over the button's right end (see the titled split in LineOf), so the title reads to the line's end.
        // The marked one, like the icon's own template, so a titled line keeps its glow and bar.
        button.Template = MarkedStretchButton;
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
    }

    // The pin on a pinned window's icon in the titled list. Petre, of the pin that used to lead the title: "add
    // that pin, small, on the icon. show me first", and from the mockup, "a, pin badge": a small dark disc with a
    // white pin, on the icon's TOP-LEFT corner. That is the one corner nothing else uses: the tab count and the
    // attention dot sit top-right and the family band runs along the bottom. The disc is dark for the reason
    // the attention dot has a dark rim, so the pin holds on light artwork. The title gets back the three
    // characters the glyph took, in a column that holds about eight.
    //
    // Overlaid, never laid out: the badge hangs 3 DIP past the corner on a negative margin, so the cell
    // measures what the icon alone measures and the line does not grow (the sound ring's lesson, see
    // FloatingBar.Activity.Dressed).
    internal const string PinBadgeTag = "pin-badge";

    internal static UIElement WithPinBadge(UIElement icon)
    {
        var cell = new Grid();
        cell.Children.Add(icon);

        var badge = new Grid
        {
            Tag = PinBadgeTag,
            Width = 10,
            Height = 10,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(-3, -3, 0, 0),
            IsHitTestVisible = false,
        };
        badge.Children.Add(new Ellipse { Fill = PinBadgeFill });
        // The pin itself, on the disc's 10 unit square: a head tilted to the upper right and a short needle
        // to the lower left.
        badge.Children.Add(new Path
        {
            Data = PinBadgeShape,
            Fill = PinBadgeInk,
            Stroke = PinBadgeInk,
            StrokeThickness = 0.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
        });
        cell.Children.Add(badge);
        return cell;
    }

    static readonly Geometry PinBadgeShape = FrozenGeometry("M5.9,2.2 L7.8,4.1 L6.7,4.5 L5.6,6.1 L5.7,7 L3,4.3 L3.9,4.4 L5.5,3.3 Z M4.1,5.9 L2.6,7.4");
    static readonly Brush PinBadgeFill = Frozen(0xF0, 0x15, 0x17, 0x1F);
    static readonly Brush PinBadgeInk = Frozen(0xFF, 0xFF, 0xFF, 0xFF);

    // Static geometry is shared across rebuilds, so frozen like the static brushes, for the same reason.
    static Geometry FrozenGeometry(string data)
    {
        var geometry = Geometry.Parse(data);
        geometry.Freeze();
        return geometry;
    }

    static readonly Brush TitleActive = Frozen(0xFF, 0xFF, 0xFF, 0xFF);
    static readonly Brush TitleResting = Frozen(0xDB, 0xFF, 0xFF, 0xFF);
    static readonly Brush TitleBehind = Frozen(0x8C, 0xFF, 0xFF, 0xFF);

    // `rowKey` is the workspace the row stands for (null for the pinned, unplaced and other-desktop rows),
    // so the hover card can tell, at the moment the pointer arrives, whether this icon is in the workspace
    // you are standing in and therefore needs no picture.
    // wholeRow: the icon sits on a collapsed row that is clicked as a whole (see GroupRow), so its click is
    // the row's switch rather than a jump to this one window, and hovering it rings the row's landing icon.
    // onScreen: the caller knows the window is on the desktop you are looking at, whatever `rowKey` says, so its
    // hover card carries no picture. A screen strip's tab (FloatingBar.Strips.cs, StripTab): every tab is the current
    // workspace's window, the current unnamed desktop's (which has no workspace id to pass as `rowKey`), or a pinned
    // one, on every desktop. Without it a tab's card captured a picture of a window right in front of you, which
    // Petre's rule for the card forbids (see HoverCard).
    // onStrip: the button is a screen strip's tab, in a window of its own. Arrange mode leaves it whole (full strength,
    // its window drag and its orphan rescue intact): the mode is about the bar's rows (WindowDragAllowed).
    UIElement IconButton(string groupLabel, string groupKey, WindowRow row, Guid? rowKey = null, bool wholeRow = false, bool onScreen = false, bool onStrip = false)
    {
        var button = new Button
        {
            // Both 2 -> 1. Margins do NOT collapse in a StackPanel, so the margin is paid
            // twice between neighbours: this takes the gap between adjacent icons from 4px to
            // 2px and each icon's cell from 28px to 22px, which is where most of the width
            // saving comes from. Not zero: the padding is the icon's own breathing room and
            // the active-window outline is drawn in it, so at 0 the highlight would touch the
            // artwork.
            Padding = new Thickness(1),
            // Petre: "the separation between icons should be much smaller." Horizontal margin
            // dropped to nothing; vertical kept, because that one is separating wrapped LINES
            // rather than neighbours and losing it would jam the lines together.
            //
            // Margins do not collapse in a StackPanel, so this was paid twice between every pair
            // of icons: it takes the gap from 2px to 0, and what remains between two icons is
            // each one's own 1px padding -- which has to stay, since the active-window outline is
            // drawn in it and at zero the highlight would sit directly on the artwork.
            Margin = new Thickness(0, 1, 0, 1),
            // Petre: "active window should be highlighted in the floating window". On an
            // icon-only surface with three identical VS Code glyphs, "which one am I in" is
            // otherwise unanswerable. BorderThickness stays 1 for EVERY icon with a
            // transparent brush when inactive, so gaining the highlight cannot nudge the
            // row's layout (and thus the whole SizeToContent bar's position) by 2px. The
            // marker's look, focused and landing alike, is PaintMarker's (FloatingBar.Marker.cs).
            BorderThickness = new Thickness(1),
            // Chrome-less for the same reason as the row labels, and here it matters more: the
            // stock template's hover layer would sit on top of the active-window fill and the
            // landing-spot outline, muddying the two states this icon exists to show. The marked
            // variant of the bare chrome, which adds the focused window's glow and the marker's
            // bar on the left.
            Template = MarkedButton,
            Tag = IconTag, // marks this as an icon: press-drag moves the WINDOW, not the bar
            // Dimmed while arranging, so the rows read as the thing being arranged and not as windows to click
            // (FloatingBar.Arrange.cs). On the button, not the artwork: the artwork's opacity carries the z-order ladder.
            // A strip's tab is not a row and stays at full strength.
            Opacity = arranging && !onStrip ? ArrangingIconOpacity : 1.0,
        };
        // Clocked across the rebuild (Cost, FloatingBar.RebuildPhases.cs), like the icon lookup and the menu below.
        Cost("markers", () => PaintMarker(button, ringed: false, focused: row.IsActive, landing: row.WillActivate, asking: Glows(row) ? AskingPulse : null, fronted: Fronted(row)));

        // The window's title as the automation name. Two jobs, both real: a screen reader announces the
        // icon as the window it stands for rather than as "button", and it is how a test tells which icon
        // is which now that the hover card is not a string on the button.
        // DisplayName for the same reason the hover card uses it: an icon whose accessible name is the
        // empty string cannot be reached by a screen reader or named in a test.
        System.Windows.Automation.AutomationProperties.SetName(button, row.Window.DisplayName);
        // The row this icon stands for, so the hover watch can ask what is under the pointer without a
        // lookup table keyed on buttons that rebuilds keep replacing.
        button.DataContext = row;

        // Hover -> the card, and the footer no longer carries the title (#135).
        // Whether this is the current workspace's row is read when the pointer ARRIVES, not when the button
        // is built: currentRow is settled by the same rebuild, and reading it late costs nothing.
        button.MouseEnter += (_, _) => ArmHoverCard(groupLabel, row, button, here: onScreen || (rowKey is not null && rowKey == currentRow));
        button.MouseLeave += (_, _) => ClearInfo();

        // ...and hover -> ring (#67). The pointer resting on an icon makes THAT window the thing a
        // click would activate, so it is the thing that wears the ring -- and if it lives in the
        // workspace we are already in, the row above it stays unringed, because nothing about the
        // workspace would change. That case needs no code: the row rule already declines to ring
        // the current row.
        //
        // Not on a row clicked as a whole: there the click lands on the row's own landing window whichever icon
        // it hits, so the ring stays on that one (ApplyCandidate falls back to it with no hovered icon).
        if (!wholeRow)
        {
            button.MouseEnter += (_, _) => { hoveredIcon = row.Window.Handle; ApplyCandidate(); };
            button.MouseLeave += (_, _) => LeaveIcon(row.Window.Handle);
        }
        // The HANDLE, not just the path: IconCache asks the window itself (WM_GETICON)
        // before falling back to extracting from the exe. Petre: "i also don't see an icon
        // for whatsapp app" -- WhatsApp.Root.exe is an MSIX launcher stub carrying no icon,
        // so the exe-only lookup returned Windows' generic default and there was nothing to
        // detect as a failure. Asking the window gets the icon the taskbar itself draws.
        // A browser window showing a web page is drawn by that page's favicon instead (FloatingBar.Activity.cs).
        // When it is, the browser's own icon is kept too, for the small mark that says "this is a browser" on the favicon's
        // corner (WithBrowserMark); null means no favicon, so no mark.
        var (icon, browser) = Cost("icons", () =>
        {
            var own = IconCache.For(row.Window.Handle, row.Window.ProcessPath, row.Window.Title);
            return FaviconOf(row) is { } favicon ? (favicon, own) : (own, (ImageSource?)null);
        });
        // Petre: "something popped up in unplaced, then disappeared, but now i see the
        // unplaced section" -- with the row looking empty. It was NOT empty. OverviewBuilder
        // only emits a group that has at least one window, so there was a window there; the
        // bar just drew it as a Button with no Content at all, which on an icon-only surface
        // is about 4px of padding and nothing else. Invisible, and therefore unreachable.
        //
        // So: never render a window as nothing. A window whose icon cannot be resolved gets
        // a lettered placeholder, which is hoverable (the info line then says what it is),
        // clickable and draggable exactly like a real icon.
        //
        // This used to be commonplace and silent: the old icon lookup needed a readable exe
        // path, which is null for every elevated process, so those windows were ALWAYS
        // invisible here. Asking the window itself (see IconCache) fixes most of them
        // outright -- WM_GETICON works whether or not we can read the file -- and this
        // placeholder covers whatever is left.
        // ...then the tab cards and the sound ring round it all (FloatingBar.Activity.cs).
        // The artwork itself ages to grey as the window goes unused (FloatingBar.Aging.cs).
        // ...and a corner badge says whether the window is maximized or in a tile (FloatingBar.WindowState.cs). The
        // row's workspace goes with it, so a tiled workspace you are not on badges its windows too.
        // The browser's mark wraps WithState's result, as the fit badge does, so it paints over the ordinal band rather
        // than under it, and stays at full strength on a dimmed icon like the other badges.
        button.Content = WithActivity(WithWindowFit(WithBrowserMark(WithState(
            icon is not null
                ? Aged(icon, row, rowKey)
                : Placeholder(row.Window),
            row), browser), row, rowKey), row);
        // The icon size setting (IconScaling): the ARTWORK is scaled, overlays and all, and not the button. On an
        // icon row that is the whole button anyway, and on a titled line (Titled wraps this same content) it
        // keeps the window's title at its own size, which belongs to the text size setting instead. A
        // LayoutTransform rather than a bigger Image, for the reason the row's own shrink gives (see LineOf):
        // the icon's pixels come from a cache keyed by size.
        if (Math.Abs(IconScale - 1) > 0.001 && button.Content is FrameworkElement art)
            art.LayoutTransform = new ScaleTransform(IconScale, IconScale);
        // Click -> jump, with no Hide() afterwards: unlike the switcher panel, this bar
        // is a persistent surface (spec) -- it stays open across every jump so Petre can
        // click several icons in a row.
        //
        // Reviewer (Task 11 fix round 1, Minor): why WindowActivator.Activate's
        // SetForegroundWindow succeeds from here -- clicking the icon Button first
        // activates THIS window (FloatingBar, a normal top-level window with no
        // WS_EX_NOACTIVATE style), which grants our process the foreground-change
        // rights Windows normally restricts; the activator then hands that foreground
        // privilege on to the target window. Same rationale as SwitcherPanel's
        // running-row click.
        //
        // ...unless you are already IN that window, in which case the click puts it away
        // instead. Petre: "i want to be able to minimize windows from the floating bar", and
        // "only if we're on that workspace" -- which IsActive already guarantees, since a window
        // cannot hold focus on a desktop you are not looking at.
        //
        // This is the taskbar's own toggle, and the bar now has both halves of it: Activate has
        // always restored a minimized window on the way in.
        //
        // Known rough edge, left alone deliberately rather than pre-solved: a DOUBLE-click on a
        // 20px icon is jump-then-minimize, so the window appears to vanish. The fix is a short
        // guard ignoring a toggle that lands within a few hundred ms of the jump that focused
        // the window -- worth adding if it turns out to bite in practice, not worth the extra
        // state if it does not.
        // MarkPressConsumed first: this Click is raised from inside ButtonBase's handling of the
        // release, while the bubbling MouseUp is still at this icon, so the row's own handler
        // (which sits further up that same route) reads the flag afterwards and stands down.
        // Without it, one click on an icon would jump to the window AND switch to the row.
        button.Click += (_, _) =>
        {
            // On a row clicked as a whole the icon claims nothing: the press is left unconsumed, so the row's
            // own mouse-up handler, further up the same route, performs the switch exactly as a click on its
            // free space would. One path for the switch, with its trace and its guards, rather than a copy.
            if (wholeRow)
            {
                if (ClickTrace.On) ClickTrace.Write($"icon-click-row app={row.Window.ProcessName} group={groupLabel}");
                return;
            }
            MarkPressConsumed();
            // Which half of the toggle this is belongs to the manager, NOT to the row: a row is a
            // snapshot, and both facts the decision needs (is this the window you are in, is it
            // already down) can be older than the click by the time it happens. See
            // WorkspaceManager.ToggleWindow for what that cost -- a minimized window that could
            // not be brought back.
            // Watched from before the toggle, so the icon redraws once the window has really changed state rather
            // than waiting for a late event (FloatingBar.Minimize.cs).
            RedrawWhenToggleSettles(row, activator.IsMinimized(row.Window.Handle));
            var outcome = manager.ToggleWindow(row.Window.Handle, activator);

            // Traced for the same reason the row's switch is (#48, and Petre again: "i've clicked on
            // specific icons with no success, sometimes"). Without this an icon click that does nothing
            // is an absence with nothing to be absent FROM: the press line says icon=True and then the
            // log goes quiet, whether the Click never fired or the activation was refused. The refusal
            // is invisible otherwise, since Report raises a dialog behind a topmost bar.
            if (ClickTrace.On)
                ClickTrace.Write($"icon-click app={row.Window.ProcessName} " +
                                 $"hwnd={row.Window.Handle.Value:X} active={row.IsActive} " +
                                 $"ok={outcome.IsSuccess}{(outcome.IsFailure ? $" error={outcome.Error}" : "")}");

            Report(outcome);
        };

        // Petre: "i also want to be able to drag them around across tabs" -- the same drag
        // source the switcher panel's rows use, so an icon dragged onto another row lands
        // through the identical AssignWindow/PinWindow/MoveToDesktop path. Sharing the
        // payload FORMAT with WindowGroupsView also means a drag started on the bar can be
        // dropped on the switcher panel (and vice versa) if both happen to be open.
        // onDragStarting clears the info line: the icon under the cursor never raises
        // MouseLeave once the modal drag loop owns the mouse, so nothing else would.
        // The two callbacks are the same fact told to two different features: the pointer is about
        // to stop being ours (the info line has to be dismissed by hand, since the icon under the
        // cursor raises no MouseLeave during a drag) and the bar must not fade while it is being
        // dragged ONTO (the OLE loop owns the mouse and the pointer is over another row).
        WindowDragSource.Attach(button, row.Window.Handle, groupKey,
            // No window drag from a row's icon while arranging: the mode's press is for rows (FloatingBar.Arrange.cs).
            // The bar-level press handler already swallows that press, so this is the belt to that pair of braces. A
            // strip's tab keeps its drag (WindowDragAllowed).
            // Nor from a press on a strip tab's break-out button (FloatingBar.Strips.cs, StripTab): that press tunnels
            // through this button's Preview handlers first, so without this a small slip of the pointer while clicking
            // the button started a window drag and the break-out never happened.
            canStart: () => WindowDragAllowed(onStrip) && !pressOnBreakOut,
            onDragStarting: () =>
            {
                ClearInfo();
                draggingWindow = true;
                UpdateFade();
                if (ClickTrace.On) ClickTrace.Write($"drag-start app={row.Window.ProcessName} from={groupLabel}");
            },
            onDragFinished: () =>
            {
                draggingWindow = false;
                UpdateFade();
                // The expanded rows were held through the drag (see ReleaseHeldRows). If it ended off the
                // bar, this is when they are let go; dropped on the bar, they stay as they were.
                ReleaseHeldRows();
                // #48, fourth visit. A drag swallows the press that started it -- DoDragDrop's modal
                // loop takes the mouse-up as a native message, so the icon never raises Click -- but the
                // ROW still receives a bubbling release afterwards, with no press of its own. The trace
                // caught one: a `row-up` with no `press` and no `up` before it.
                //
                // Left alone, that stray release is decided by whatever pressConsumedByChild happens to
                // hold from the click BEFORE the drag, so the same gesture either does nothing or
                // switches workspace depending on history. Both are wrong. It is refused explicitly
                // instead.
                dragJustFinished = true;
                if (ClickTrace.On) ClickTrace.Write($"drag-end app={row.Window.ProcessName}");

                // Serve whatever the drag deferral held back (#147), including the drop's own move.
                // This is the flush a drag has no mouse-up for, and it is why deferring during a
                // drag is safe rather than lossy: the news is remembered, not dropped, and it lands
                // the instant the pointer is ours again.
                FlushDeferredRebuild();
            });
        // The icon's half of the orphan-release repair. ButtonBase raises Click from a matched
        // press-and-release pair, so a release whose press never arrived produces no Click at all and the
        // icon is dead -- Petre: "even icon clicking is still not working sometimes". This handler stands
        // in for the Click that could not happen, and only then.
        //
        // handledEventsToo, because the release is routinely marked handled before it gets here, and it
        // runs BEFORE the row's own handler on the same bubbling route, so MarkPressConsumed keeps one
        // gesture from both activating the window and switching workspace.
        button.AddHandler(MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, e) =>
        {
            // A row clicked as a whole rescues its own orphan release (see the row's handler), so nothing here.
            if (e.ChangedButton != MouseButton.Left || !orphanRelease || dragJustFinished || wholeRow || (arranging && !onStrip)) return;
            MarkPressConsumed();

            RedrawWhenToggleSettles(row, activator.IsMinimized(row.Window.Handle));
            var outcome = manager.ToggleWindow(row.Window.Handle, activator);
            if (ClickTrace.On)
                ClickTrace.Write($"icon-orphan-click app={row.Window.ProcessName} hwnd={row.Window.Handle.Value:X} " +
                                 $"ok={outcome.IsSuccess}{(outcome.IsFailure ? $" error={outcome.Error}" : "")}");
            Report(outcome);
        }), handledEventsToo: true);

        // Built on the first right-click, not now (FloatingBar.LazyMenus.cs).
        LazyMenu(button, menu => IconMenu(row, menu));
        return button;
    }

    // Stand-in for a window we could not get an icon for. Same 20x20 footprint as a real
    // icon so a row's height and the bar's overall size do not depend on whether a lookup
    // succeeded. The letter is the first character of the process name (falling back to the
    // title, then to "?"), which is usually enough to recognise it at a glance -- and if it
    // is not, hovering names it in full.
    static UIElement Placeholder(WindowInfo window) => new Border
    {
        Width = 20,
        Height = 20,
        CornerRadius = new CornerRadius(3),
        Background = PlaceholderBackground,
        Child = new TextBlock
        {
            Text = FirstLetter(window),
            // DARK on the light chip. It was white, which is illegible against a 33%-white
            // background -- the placeholder read as an empty box in Petre's screenshot, which
            // is how a rendered-but-unidentifiable icon looks exactly like a missing one.
            Foreground = PlaceholderForeground,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    static string FirstLetter(WindowInfo window) =>
        new[] { window.ProcessName, window.Title }
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text.Trim()[..1].ToUpperInvariant())
            .FirstOrDefault() ?? "?";

    // The window's state, drawn onto its icon. Petre: "can you also identify which window is
    // minimized, vs not? or which one is on top?"
    //
    // A numbered badge carried both the monitor number and (in bold) the front-most flag for one
    // round. It went -- "those numbers are bad" -- and monitor grouping moved to the separator
    // between groups in GroupRow, which says the same thing without writing on the artwork.
    //
    // What could not move to the separator is "front-most", since that is per WINDOW.
    static UIElement WithState(UIElement artwork, WindowRow row)
    {
        // Petre: "make non-topmost apps on each monitor dim", on top of the earlier ask to dim
        // minimised ones. Two asks, one channel -- so rather than two competing meanings for
        // "faded", opacity became a LADDER, and it reads as a single question: how present is
        // this window on screen right now?
        //
        //   front-most on its monitor  -> full strength
        //   open but behind something  -> dimmed
        //   minimised                  -> dimmest, because it is not on screen at all
        //
        // The ordering is what makes it legible without a legend: a minimised window is further
        // away than a merely covered one, and it looks it.
        //
        // GetValueOrDefault(TRUE) is the important bit, and it is not a "sensible default": None
        // means the desktop has no z-order to consult (see WindowRow.IsFrontmostOnMonitor), and
        // treating unknown as "behind" would dim every icon on every other workspace at once.
        // Unknown therefore renders exactly as it did before any of this existed.
        artwork.Opacity =
            row.IsMinimized ? MinimizedIconOpacity
            : row.IsFrontmostOnMonitor.GetValueOrDefault(true) ? 1.0
            : CoveredIconOpacity;

        // An underline used to mark the front-most window here, and before that a bold digit on
        // a numbered badge. Both are gone -- Petre: "you can also take away the badges, i think,
        // zindex does it well." Sorting each monitor's icons front-most-first means POSITION
        // already says which window is on top, so a mark saying the same thing was one more
        // thing to read on a 20px square for no new information.
        //
        // The opacity ladder above stays: position tells you which is in front, opacity tells
        // you how far back the others are, and minimised windows still have to be distinguished
        // from merely covered ones.
        // Petre: "can you also identify if an app has something to say, a notification, and say
        // it on the icon?"
        //
        // A dot in the TOP-right, which is the one corner of the icon still unspoken for -- the
        // bottom edge carries the same-app colour band, and the outline states ring the whole
        // thing. It is also where every messaging app in existence puts its own badge, so it
        // needs no explaining.
        //
        // Warm and fully opaque, against a bar where everything else is a shade of white: this
        // is the only mark here that is asking you to DO something, so it is the only one
        // allowed to be a colour that draws the eye.
        //
        // Both halves of the rule live elsewhere and are worth knowing here: it is set when the
        // taskbar button flashes, and cleared when you look at the window -- never by Windows,
        // which has no "stopped flashing" notification to give.
        var attention = row.WantsAttention
            ? new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(4),
                Background = AttentionDot,
                // A dark rim, so the dot survives landing on light app artwork.
                BorderBrush = AttentionDotRim,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
            }
            : null;

        if (row.Ordinal is not { HasValue: true } ordinal)
        {
            if (attention is null) return artwork;
            var dotted = new Grid();
            dotted.Children.Add(artwork);
            dotted.Children.Add(attention);
            return dotted;
        }

        // Petre: "when there are multiple similar icons, multiple edges, i want them numbered,
        // arbitrarily, if i'm selecting the second browser, i can see that the other, first got
        // demoted in the bar."
        //
        // This is a NUMBER on an icon again, which the monitor badges were rejected for -- and
        // the difference is the whole reason it earns its place. Those appeared on every icon
        // and told you something the separator could say instead. This one appears ONLY where
        // the artwork itself is ambiguous, two or more windows of one app in a row, and it is
        // the only thing on the bar that can tell them apart. "No numbers for one-instance
        // apps": OverviewBuilder leaves Ordinal unset for those, so they never reach here.
        //
        // Because the icons re-sort by z-order, this is what makes the movement legible: the
        // number belongs to the WINDOW, so watching 2 change places with 1 is watching the
        // window you left get demoted.
        // A COLOUR BAND, not a digit. Petre: "instead of numbers, you could do different
        // underline colors... numbers are hard to read." He is right, and the arithmetic says
        // why: the digit rendered at 7px and his bar runs at 90% scale, so it was about six
        // pixels of text to read on a translucent surface. A colour is not read at all, it is
        // just seen -- and seeing is the entire job here, since the only question being asked is
        // "is the one that was in front now second".
        //
        // The colour carries no meaning of its own and does not need to be memorised. It is a
        // name for the window that happens not to be a word, and it is stable for as long as the
        // window lives because Ordinal is.
        //
        // Reusing the underline slot the front-most marker used to occupy, which fell vacant
        // when z-order sorting made it redundant -- so this costs no new visual channel.
        //
        // RIMMED, in the dark the attention dot uses, and this is #105's third act. Petre: "now two edges
        // don't carry the ordinal band", and the band trace said they both did -- `4A18F6/msedge/ord=2`
        // beside `42103A/msedge/ord=1`. What changed was not the grouping but WHICH COLOURS those two
        // windows drew: with YouTube Music correctly out of the family, the two Edges moved from amber and
        // green to sky and amber, and sky blue on the bottom edge of a blue Edge icon is invisible.
        //
        // The palette is not the fix, because there is no palette that reads on every icon: amber
        // disappears on Chrome, green on GitExtensions. A band needs to be legible against artwork nobody
        // chose, which is exactly the problem the attention dot solved with a dark rim -- so it gets the
        // same treatment rather than a cleverer colour.
        var band = ColourBand(OrdinalBands[(ordinal.Value - 1) % OrdinalBands.Count]);

        // Fixed size in a Grid cell shared with the artwork, so it overlays rather than occupies
        // -- a row of icons measures exactly as it did before, which on a SizeToContent bar is
        // the difference between a marker and the window resizing.
        var cell = new Grid();
        cell.Children.Add(artwork);
        cell.Children.Add(band);
        if (attention is not null) cell.Children.Add(attention);
        return cell;
    }

    // What a folded name line says about the windows it is hiding (see GroupRow and FoldedGroupLine): " · 4"
    // in the dim colour the time today is written in, and the attention dot after it when any of them is
    // asking for you. The same dot, at the same size and with the same rim, as the one on an icon, because it
    // is the same claim with the icon taken away.
    //
    // A panel even with no dot, so both callers place one element and an empty folded row (no count, no dot)
    // costs nothing: it collapses to zero width rather than leaving a gap after the name.
    StackPanel FoldMark(int windows, bool attention, double fontSize, double? lineHeight)
    {
        var mark = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (windows > 0)
        {
            var count = new TextBlock
            {
                Text = $" · {windows}",
                FontSize = fontSize,
                Foreground = TimeMarkForeground,
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.NoWrap,
            };
            if (lineHeight is { } line)
            {
                count.LineHeight = line;
                count.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            }
            mark.Children.Add(count);
        }
        if (attention)
            mark.Children.Add(new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(4),
                Background = AttentionDot,
                BorderBrush = AttentionDotRim,
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0),
                ToolTip = "A window here wants your attention",
            });
        return mark;
    }

    // Amber rather than the red a notification badge usually is: red on this bar would read as
    // an error, and "someone messaged you" is not one.
    static readonly Brush AttentionDot = Theme.Raw(Color.FromRgb(0xFF, 0xA7, 0x26));
    static readonly Brush AttentionDotRim = Theme.Raw(Color.FromArgb(0xB0, 0x20, 0x20, 0x24));

    // Bright and saturated, and painted at FULL strength -- which is the difference from the lane
    // tints, now that those are bright too (#68). A lane colour is diluted to ~22% before it goes
    // behind an icon, because it must not compete with it; these are three-pixel slivers drawn ON
    // TOP of arbitrary artwork and have to survive it, so they keep all of their alpha. Ordered so
    // the first two -- by far the commonest case, two windows of one app -- are as far apart in hue
    // as the list allows.
    // The band itself, shared by the ordinal family (above) and a coloured bookmark chip (FloatingBar.Bookmarks.cs), so
    // the two read as the same mark: a 16 x 4 bar on the icon's bottom edge, centred, with the attention dot's dark rim
    // that keeps any colour legible on artwork nobody chose. A new element per call; an element has one parent.
    internal static Border ColourBand(Brush fill) => new()
    {
        Width = 16,
        Height = 4,
        CornerRadius = new CornerRadius(2),
        Background = fill,
        BorderBrush = AttentionDotRim,
        BorderThickness = new Thickness(1),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Bottom,
    };

    static readonly IReadOnlyList<Brush> OrdinalBands =
    [
        Theme.Raw(Color.FromArgb(0xFF, 0x4F, 0xC3, 0xF7)), // sky
        Theme.Raw(Color.FromArgb(0xFF, 0xFF, 0xB7, 0x4D)), // amber
        Theme.Raw(Color.FromArgb(0xFF, 0x81, 0xC7, 0x84)), // green
        Theme.Raw(Color.FromArgb(0xFF, 0xF0, 0x62, 0x92)), // pink
        Theme.Raw(Color.FromArgb(0xFF, 0xBA, 0x68, 0xC8)), // violet
        Theme.Raw(Color.FromArgb(0xFF, 0xFF, 0xF1, 0x76)), // yellow
    ];

    // The space between two screens' lanes, which is where the hairline used to be.
    //
    // History, kept because it explains the width: this was a TALLY (one stroke for the second
    // screen, two for the third), drawn because "when all windows are on one screen, i can't tell
    // which monitor has those windows and i need to". Two things made it redundant. Every row is now
    // laid out over every known screen (#99, #103), so a lane's POSITION already says which screen it
    // is; and the screens are now told apart by tone (every other lane is shaded, see LineOf), which
    // Petre chose over rings and over four fainter lines as the softest separation.
    //
    // Still a real element, because two readers depend on one being here: the drop targeting (#89)
    // takes a lane's start from it, and the geometry dump prints that start. Still the same 5 DIP, so
    // the icon budget in GroupRow, which charges LaneGapWidth per seam, is unchanged and no line wraps
    // differently because of this. One box of 5 now rather than 3 plus a pixel of margin each side,
    // because the shade's soft edge is painted across the gap and a margin would leave a 1 DIP seam of
    // the row's tint on either side of it.
    static FrameworkElement LaneGap() => new Border
    {
        Width = LaneGapWidth,
        VerticalAlignment = VerticalAlignment.Stretch,
    };

    // The lane shade: black at 16%, laid over the row's own tint, so it darkens whatever colour the
    // workspace has rather than replacing it. The value is the one in the mockup he picked.
    static readonly Brush LaneShade = Frozen(0x29, 0x00, 0x00, 0x00);

    // The hover wash over a row's free space (white at 10%, the mockup's value): light enough to read as
    // "this is where to click" over any tint, shaded half included, and nowhere near the 75% of the
    // current-workspace ring.
    static readonly Brush MiddleWash = Frozen(0x1A, 0xFF, 0xFF, 0xFF);

    // The wash's corners: rounded on the sides asked for, 3 DIP like the row box's own corners, so the
    // highlight sits inside the row in the same shape language rather than as a hard-edged slab.
    static CornerRadius WashCorners(bool left, bool right) =>
        new(left ? 3 : 0, right ? 3 : 0, right ? 3 : 0, left ? 3 : 0);

    // The shade's soft edge across the 5 DIP gap: into a shaded lane, and back out of one (a third
    // screen returns to the row's own tint). Transparent BLACK at the clear end, so the gradient
    // only ever varies in alpha and never passes through a lighter colour on the way.
    static readonly Brush ShadeFadeIn = Fade(0x00, 0x29);
    static readonly Brush ShadeFadeOut = Fade(0x29, 0x00);

    static Brush Fade(byte fromAlpha, byte toAlpha)
    {
        var brush = new LinearGradientBrush(Color.FromArgb(fromAlpha, 0, 0, 0), Color.FromArgb(toAlpha, 0, 0, 0), 0);
        brush.Freeze();
        return brush;
    }

    // Petre: "when hovering, it highlights outside the circle for the selected workspace."
    //
    // That grey rectangle is WPF's OWN button chrome, and setting Background="Transparent" does
    // not remove it -- the stock template paints its own hover and pressed layers on top of
    // whatever Background is bound. On the current workspace, whose label sits inside a rounded
    // pill, that chrome is a square drawn around a circle, which is exactly what he saw.
    //
    // So both button kinds on this bar are re-templated down to what they actually need: a
    // border that honours the Background/BorderBrush/BorderThickness the code sets -- those are
    // load-bearing, they are how the active window and the landing spot are drawn -- wrapped
    // round the content, and NO triggers of any kind. Every visual state on this surface is
    // decided by us from the overview; there is nothing left for a theme to contribute.
    //
    // Built from markup rather than FrameworkElementFactory because TemplateBinding is
    // unreadable that way, and Sealed so one instance can be shared by every button.
    static readonly ControlTemplate BareButton = Sealed((ControlTemplate)XamlReader.Parse(
        """
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Border Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}"
                  Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Border>
        </ControlTemplate>
        """));

    // The same bare chrome with its content STRETCHED instead of centred, for the row caption alone.
    //
    // The caption's button spans the row, so BareButton's hard-coded centring put every workspace name in
    // the middle of its caption line, and the TextBlock's own left alignment had nothing to align within:
    // the content was only ever as wide as its text. Petre, with a screenshot of a centred "Desktop 1",
    // on a bar whose captions were meant to be at the top LEFT. In the 58 DIP gutter this was nearly
    // invisible, which is how it survived. A separate template rather than binding BareButton's alignment
    // to HorizontalContentAlignment, because the icons and colour swatches are meant to be centred and
    // would then depend on a theme default to stay that way.
    static readonly ControlTemplate BareStretchButton = Sealed((ControlTemplate)XamlReader.Parse(
        """
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Border Background="{TemplateBinding Background}"
                  BorderBrush="{TemplateBinding BorderBrush}"
                  BorderThickness="{TemplateBinding BorderThickness}"
                  Padding="{TemplateBinding Padding}">
            <ContentPresenter HorizontalAlignment="Stretch" VerticalAlignment="Center" />
          </Border>
        </ControlTemplate>
        """));

    static ControlTemplate Sealed(ControlTemplate template)
    {
        template.Seal();
        return template;
    }

    // Set once per rebuild (see RebuildCore): true only when the windows on screen are actually
    // spread across more than one display, since with one display there is nothing to say.
    bool showMonitorMarkers;

    // Faded enough to read as "put away" at a glance, not so faded the icon stops being
    // identifiable -- it still has to be a click target.
    const double MinimizedIconOpacity = 0.4;

    // Open, just not in front. Deliberately much closer to full than to minimised: this is the
    // NORMAL state for most icons on the bar at any moment, so it has to read as ordinary rather
    // than as something being wrong.
    const double CoveredIconOpacity = 0.72;


    // Opaque enough for dark text to sit on, since the bar behind it is dark.
    static readonly Brush PlaceholderBackground = Frozen(0xCC, 0xE8, 0xE8, 0xEC);
    static readonly Brush PlaceholderForeground = Frozen(0xFF, 0x20, 0x20, 0x24);

    // Task 12 (Petre: "right clicking on the icon should give me option to customize that
    // one - tab rename"). Exactly two entries, and the omissions are the point: Petre was
    // offered "Send to ▸ workspace" and "Pin / Unpin" here and rejected both -- "i can drag
    // and drop, no need for this" and "another drag to the pinned section". The rule that
    // settles it, and that future surfaces should follow:
    //
    //     drag expresses movement and pinning; right-click expresses naming.
    //
    // Naming is the ONE operation a drag cannot express, which is exactly why it earns a
    // menu. Same "a second, narrower mechanism would be pure redundancy" reasoning that
    // deleted the duplicate bar-drag handler in fix round 3. (Unpinning stays reachable by
    // dragging an icon OUT of the 📌 row onto any workspace or desktop row -- AssignWindow
    // and MoveToDesktop both unpin first.)
    //
    // Wording and semantics deliberately mirror WindowGroupsView.RunningMenu, including
    // greying "Restore title" out rather than hiding it: the bar is an icon-only surface
    // with nothing else to advertise the feature, and a menu whose shape changes per icon
    // is harder to learn than one whose unavailable entry is visibly unavailable.
    //
    // Precedence, now that three kinds of menu overlap on this surface: ContextMenuService opens the
    // menu of the INNERMOST element that has one, so an icon gets the icon menu, the rest of a
    // workspace row gets WorkspaceMenu, and the rest of an unbound desktop's row gets DesktopMenu
    // (#149). Bare bar outside every row gets the bar's background menu (BuildBarMenu): it went once
    // with "Hide floating bar" and came back when docking made most of the bar empty background.
    // Petre: "ability to rename existing and add new workspaces from within the floating window,
    // on top or under the current workspace, something like a insert before/after, also move
    // workspaces up or down, in the right click."
    //
    // All four already existed on Settings and in WorkspaceManager; what was missing was reaching
    // them from the surface actually being looked at. Until now right-clicking a workspace name
    // did nothing at all -- only ICONS carried a menu, and the bar's own background menu went with
    // "Hide floating bar".
    //
    // Delete WAS deliberately kept off this menu -- "it is the one item that cannot be undone, this
    // menu now opens on a click that used to do nothing, and a mis-aimed right-click landing on
    // 'Remove workspace' is a bad way to find that out" -- and it arrived with #73 once it could
    // refuse a workspace that still held windows. It closes those windows now instead of refusing;
    // the reasoning, and what replaced the guard, is at the item itself at the bottom of this method.
    internal ContextMenu WorkspaceMenu(Guid workspaceId, string name, bool folded, ContextMenu? into = null)
    {
        var menu = into ?? new ContextMenu(); // `into`: the empty menu a lazy element already holds (FloatingBar.LazyMenus.cs)
        HoldFadeWhileOpen(menu);

        // Read at CLICK time rather than captured when the menu was built: a rebuild between the
        // two is routine on this bar, and a stale index would insert relative to a row that has
        // since moved. -1 when the workspace has gone entirely, which Insert clamps to the end and
        // Move reports as "no longer exists" -- both better than acting on the wrong row.
        int IndexOf() => manager.State.Workspaces.ToList().FindIndex(w => w.Id == workspaceId);

        void Add(string glyph, string header, Action click)
        {
            var item = new MenuItem { Header = header, Icon = MenuGlyph(glyph) };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }

        // Petre: "remove the word 'workspace', just insert before and after."
        //
        // Right: the menu only opens on a workspace row, so every item saying so again is the
        // context repeating itself in six places. The glyphs carry what is left.
        Add("✏", "Rename…", () =>
            PromptDialog.Ask("Rename workspace", "New name:", name, owner: this)
                .Tap(renamed => Report(manager.RenameWorkspace(workspaceId, renamed))));

        menu.Items.Add(new Separator());

        // The GROUP the row belongs to, read at CLICK time for the same reason IndexOf is (#74).
        // Petre: "before/after is relative to the row it was invoked on, at that row's depth" -- so
        // beside a grouped row the new workspace joins the same group, instead of landing ungrouped
        // in the middle of somebody's box, which is what it used to do.
        //
        // "Same depth" became "same group" with the group model, which is one answer for every row.
        //
        // Null for a row that stands on its own, which is the previous behaviour unchanged.
        Guid? GroupOfRow() => manager.State.GroupOf(workspaceId)?.Id;

        // "on top or under the current workspace" -- before is this row's own index, after is the
        // one past it, and InsertWorkspace clamps both.
        Add("✚", "Insert before…", () => InsertAt(IndexOf(), GroupOfRow()));
        Add("✚", "Insert after…", () => InsertAt(IndexOf() + 1, GroupOfRow()));

        // "Open all bookmarks" (with any) and "Bookmark link from clipboard" (FloatingBar.Bookmarks.cs).
        AddBookmarkItems(menu, workspaceId, Add);

        // "Folder…": where this workspace's tasks start Claude (FloatingBar.ClaudeFolder.cs, Deskbar task 50b61120).
        AddClaudeFolderItems(menu, workspaceId);

        AddGroupItems(menu, workspaceId, Add);

        menu.Items.Add(new Separator());

        // Fold the row to its name line, or unfold it (see Workspace.Folded).
        //
        // One item that flips rather than two that argue: a row is one or the other, and a menu
        // offering "Fold" on an already-folded row would be asking a question the row has already
        // answered. `folded` is the STORED setting, so the workspace you are on, drawn in full while you
        // are there, still offers Unfold when it is folded. Rows are rebuilt whenever state changes, so
        // it cannot go stale in a way the user could reach.
        Add(folded ? "▾" : "▸", folded ? "Unfold row" : "Fold row",
            () => Report(manager.SetWorkspaceFolded(workspaceId, !folded)));

        // Pin the workspace to the strips, the bar's header and the taskbar, or unpin it (Workspace.Pinned,
        // FloatingBar.WorkspaceJumps.cs). One item that flips, as Fold row does, and the STORED setting, read when the
        // menu is built, which a rebuild after any change keeps current.
        //
        // Not offered on a grouped workspace (Petre: "no grouped workspace should be available for pinning"), except to
        // unpin one, which only a hand-edited state.json could leave pinned.
        var pinned = manager.State.Workspaces.TryFirst(w => w.Id == workspaceId).Map(w => w.Pinned).GetValueOrDefault(false);
        if (pinned || manager.State.GroupOf(workspaceId) is null)
            Add("⇱", pinned ? "Unpin from strip" : "Pin to strip",
                () => Report(manager.SetWorkspacePinned(workspaceId, !pinned)));

        // Tiling (FloatingBar.Tiling.cs): "Tile windows" for Pro, the Deskbar Pro wording otherwise.
        AddTilingItems(menu, workspaceId, Add);

        // Where the current workspace's titled list is ("let's try both"): its own row expands into it, or
        // it sits at the bottom of the bar. It began as one item that flipped, naming what it would switch TO;
        // the screens became a third place (a strip along the top of every screen), and a flip cannot name
        // three things, so it is now a "Window list" submenu with one checkable child per place, the current
        // one ticked (docs/superpowers/specs/2026-11-19-screen-strips-design.md, "Choosing it"). On every
        // workspace's menu, since the list follows whichever workspace you are on.
        AddWindowListItems(menu);
        AddSplitItem(Add);

        // Petre: "add color picker in the right click context menu" (#68).
        //
        // Workspace.Color has been honoured since colours existed and there has never been a way to
        // SET it -- the only route was hand-editing state.json, which is what left "i don't like
        // the green for sparrow" with nothing to do about it but re-pick the whole palette for
        // everyone. A per-workspace choice is the answer to a per-workspace complaint.
        AddColourPicker(menu, workspaceId);

        // NO Move up / Move down / Move to top / Move to end here any more. Petre: "retire old move up/down in favor
        // of arranging by drag and drop". The bar's arrange mode (FloatingBar.Arrange.cs, FloatingBar.ArrangeDrag.cs)
        // drags a row straight to where it goes, groups included, so four items stepping it one place at a time were
        // the slow way to do the same thing. The reorder itself is not gone: Settings' ↑ Up and ↓ Down and the pipe's
        // `reorder` (RemoteControl.Workspaces.cs) still call MoveWorkspace and MoveWorkspaceTo, since neither Settings'
        // list nor a script can drag a bar row.
        menu.Items.Add(new Separator());

        // Delete (#73), which REVERSED a ruling rather than adding to the menu, so the reason is
        // still worth stating. Remove was deliberately kept off this menu: "it is the one item that
        // cannot be undone, this menu now opens on a click that used to do nothing, and a mis-aimed
        // right-click landing on 'Remove workspace' is a bad way to find that out."
        //
        // What changed the answer was the GUARD: a workspace holding windows refused to be deleted,
        // so the expensive mistake -- windows silently scattered onto a neighbouring desktop by
        // Windows' own desktop-merge behaviour -- was not reachable from here at all.
        //
        // It now CLOSES them instead of refusing (Petre: "delete workspace in context menu, close
        // all windows in it"), and the guard's reasoning survives that intact, because closing is
        // not scattering. Nothing ends up on a desktop nobody chose; the windows are asked to go,
        // the way the X in their title bar asks, and one that would rather ask about unsaved work
        // cancels the whole delete (see WorkspaceManager.DeleteWorkspaceClosingWindows).
        //
        // Which leaves the mis-click, and three things answer it. The dialog says how many windows
        // and which apps, so the click that was aimed at the wrong row is recognisable from the
        // names in it. It defaults to No, so a stray Enter or Space on a focused dialog cannot
        // agree to it. And it is still last, behind its own separator, furthest from everything
        // reversible.
        //
        // Petre confirmed the scope of what goes: "deleting a named workspace also discards its
        // roster entry (placement memory), yes."
        Add("🗑", "Delete workspace…", () =>
        {
            // What is shown and what happens after Yes is decided in Core, so Settings'
            // Remove button cannot differ from this item. Only the dialog lives here.
            //
            // MessageBoxResult.No as the default button, which this dialog did not set while the
            // only thing it could lose was a name.
            //
            // A refusal arrives through the same Report() as everything else, as a plain message
            // rather than a silent no-op. A No, or a workspace already gone, is not a failure and
            // shows nothing.
            Report(manager.DeleteWorkspaceAfterConfirming(workspaceId, text =>
                MessageBox.Show(this, text, "Deskbar", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) == MessageBoxResult.Yes));
        });

        AddBarItems(menu);
        return menu;
    }

    // The unbound desktop's menu (#149), and it is deliberately short: naming this desktop, and making a
    // new workspace, the two things that need no workspace to act on.
    //
    // Everything else on WorkspaceMenu needs a workspace to act on: reorder positions a row in a
    // list this desktop is not in, colour paints a lane whose colour comes from that list position,
    // group membership is a property of a workspace record, delete would mean closing somebody's
    // desktop from a right-click. Offering them greyed out would advertise five things that cannot
    // work; naming is the one action that CAN, and doing it turns the row into a real workspace row
    // with the full menu on it.
    //
    // The current desktop name is offered as the initial value rather than an empty box. "Desktop 1"
    // is what the shell calls it, it is what the row says, and starting from it makes the dialog a
    // correction rather than a blank to fill in.
    // "Minimize bar", offered by every menu the bar's own surface opens (#173). One helper rather
    // than the item written out twice, so the two menus cannot drift apart -- and separated,
    // because it is the one item on these menus that acts on the BAR rather than on the row the
    // right-click landed on.
    //
    // Not added to IconMenu: that menu is already the longest of the three, and every item on it
    // acts on one window. A command that made the whole bar vanish sitting under the same right
    // click as "Close window" is a mis-aim waiting to happen.
    //
    // ...and docking, which acts on the bar for the same reason. Petre: "add dock as the rightclick
    // option", after it became a setting. So it is both: this item flips the SAME setting Settings'
    // checkbox shows (AppState.DockBar), and the bar follows the setting, so the two can never disagree.
    // One item that flips, like Fold row / Unfold row.
    // The bar's BACKGROUND menu. Petre: "make right-clicking possible in the empty area when docked; now it
    // only works on existing workspaces". Docked, the bar is the screen's full height and most of it is bare
    // background under the last row, which answered a right-click with nothing (see the precedence note above
    // WorkspaceMenu). So the background has a menu again: a new workspace at the end of the list, then the
    // bar's own items. Rows, icons and group headers keep their own menus, which still win, because
    // ContextMenuService opens the innermost one.
    //
    // One menu on Root, refilled every time it opens, because the dock item's wording depends on the
    // setting at that moment.
    void BuildBarMenu()
    {
        var menu = new ContextMenu();
        HoldFadeWhileOpen(menu);
        Root.ContextMenu = menu;
        Root.ContextMenuOpening += (_, _) => FillBarMenu(menu);
    }

    // Petre, with this menu open: "include all non-workspace specific options here as well". So besides New
    // workspace and the bar's own items, it carries the one app-wide item from the workspace menu (where the
    // titled list goes) and the tray's: Settings, Check for updates, a pending update, Exit. The tray's actions
    // come from the composition root (AppActions), the same ones the tray calls, so the two menus cannot drift.
    internal void FillBarMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        void Add(string glyph, string header, Action click)
        {
            var item = new MenuItem { Header = header, Icon = MenuGlyph(glyph) };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }

        Add("✚", "New workspace…", () => InsertAt(manager.State.Workspaces.Count, null));

        menu.Items.Add(new Separator());
        AddWindowListItems(menu);
        AddSplitItem(Add);

        AddBarItems(menu);

        // Task Manager, the same launch the stats line's click does (FloatingBar.Stats.cs). Petre: "i want a task
        // manager to be on the right click menu of the bar". Outside AppActions because it is not one of the
        // tray's commands, and so the tests see it too. No control pipe twin, like Settings and Exit: anything that
        // can talk to the pipe can start taskmgr.exe itself.
        menu.Items.Add(new Separator());
        Add("▤", "Task Manager", () => OpenTaskManager());
        // Restarting Explorer, taskbar and folder windows alike, with the folders put back where they were
        // (FloatingBar.Explorer.cs). Beside Task Manager, where the same restart is done by hand, and without a
        // control pipe twin for Task Manager's reason.
        Add("⟲", "Restart Explorer", () => RestartExplorer());

        if (AppActions is not { } app) return;
        menu.Items.Add(new Separator());
        // A test build's marking and its restart into the installed release (Deskbar task 7dd83c89), first in the app
        // section, where a pending update would be, and worded by the same code as the tray's.
        if (app.TestBuild?.Invoke() is { } test)
        {
            TrayMenu.AddTestBuildItems(menu, test, (glyph, header) => new MenuItem { Header = header, Icon = MenuGlyph(glyph) });
            menu.Items.Add(new Separator());
        }
        if (app.PendingUpdate() is { } update) Add("⬇", update.Label, update.Open);
        Add("⚙", "Settings…", app.OpenManage);
        Add("↻", "Check for updates…", app.CheckForUpdates);
        if (app.ReportProblem is { } report) Add("⚑", "Report a problem…", report);
        // The stored Claude sign-ins (Deskbar task 6ff7038b), the same submenu the tray has (TrayMenu.AddClaudeAccountItems).
        if (app.ClaudeAccounts is { } accounts)
            TrayMenu.AddClaudeAccountItems(menu, accounts, (glyph, header) => new MenuItem { Header = header, Icon = MenuGlyph(glyph) });
        menu.Items.Add(new Separator());
        // Restarting Deskbar itself (App.RestartApp), beside Exit as its kin and in the same place the tray puts
        // it. Not beside Restart Explorer above, although the names rhyme: that one fixes the taskbar, this one
        // fixes a Deskbar that has gone stale, and neither needs the other.
        if (app.Restart is { } restart) Add("⟳", "Restart Deskbar", restart);
        Add("⏻", "Exit", app.Exit);
    }

    // The tray's app-wide commands, for the bar's background menu. Null in the tests, which then get the bar's
    // own items only. ReportProblem is the tray's "Report a problem…" (App.ReportProblem, ReportWindow), which replaced
    // "Save debug dump", optional so a caller that has no report window to offer leaves the item out; Restart is the
    // tray's "Restart Deskbar" (App.RestartApp), optional for the same reason. TestBuild is what a test build shows at
    // the top of the app section (App.TestBuildMenu, Deskbar task 7dd83c89): null, or answering null, in a release.
    // ClaudeAccounts is the tray's "Claude account" submenu's store (ClaudeAccountSwitch, Deskbar task 6ff7038b); null leaves
    // the submenu out, as the tests do.
    public sealed record AppCommands(Action OpenManage, Action CheckForUpdates, Action Exit, Func<(string Label, Action Open)?> PendingUpdate,
        Action? ReportProblem = null, Action? Restart = null, Func<TestBuildItems?>? TestBuild = null,
        Deskbar.Core.Tasks.IClaudeAccounts? ClaudeAccounts = null);

    public AppCommands? AppActions { get; init; }

    // The "Window list" submenu, shared by the workspace row menu and the bar's background menu so the two
    // cannot drift: where the current workspace's titled window list sits (AppState.WindowListPlace). One
    // checkable child per place, the current one ticked. Choosing a place stores the setting through
    // WorkspaceManager.SetWindowListPlace; the menu is refilled on every open, so the ticks follow the state
    // and no child needs to untick its siblings. The control pipe twin is `window-list` (ControlUsage).
    void AddWindowListItems(ContextMenu menu)
    {
        var current = manager.State.WindowListPlace;
        var parent = new MenuItem { Header = "Window list", Icon = MenuGlyph("☰") };
        (WindowListPlace Place, string Header)[] places =
        [
            (WindowListPlace.Row, "In the workspace's row"),
            (WindowListPlace.Bottom, "At the bottom of the bar"),
            (WindowListPlace.Screens, "At the top of each screen"),
        ];
        places.ToList().ForEach(p =>
        {
            var child = new MenuItem { Header = p.Header, IsCheckable = true, IsChecked = p.Place == current };
            child.Click += (_, _) => Report(manager.SetWindowListPlace(p.Place));
            parent.Items.Add(child);
        });
        menu.Items.Add(parent);
    }

    // The split window lines setting (AppState.SplitWindowLines), on every workspace's menu and the bar's own,
    // right under the "Window list" submenu it belongs with. Petre: "make this a setting, enabled by default". One
    // item that flips, naming what it would switch TO; the window list used to be such a flip too, and is now a
    // submenu of three places (AddWindowListItems above), so this one no longer mirrors it. Its control pipe twin is
    // `window-lines split|whole` (ControlUsage).
    void AddSplitItem(Action<string, string, Action> add)
    {
        var split = manager.State.SplitWindowLines;
        add("◧", split ? "Whole window lines bring the window up" : "Right third of window lines switches workspace",
            () => Report(manager.SetSplitWindowLines(!split)));

        // The collapsed bar click setting (AppState.CollapsedBarSwitchesWhole), beside the split it is a sibling of:
        // both decide what a click on a bar does. Same one-item flip naming what it would switch TO. Its control
        // pipe twin is `collapsed-click bar|icon` (ControlUsage). Offered with the list on the row or on the screens,
        // the two places it acts on; with the window list at the bottom the setting does nothing, so it is not offered
        // (AppState.CollapsedBarClickApplies).
        if (!manager.State.CollapsedBarClickApplies) return;
        var whole = manager.State.CollapsedBarSwitchesWhole;
        add("▭", whole ? "Icons on collapsed bars bring their window up" : "Clicking a collapsed bar switches to its workspace",
            () => Report(manager.SetCollapsedBarSwitchesWhole(!whole)));
    }

    void AddBarItems(ContextMenu menu)
    {
        menu.Items.Add(new Separator());

        // Arrange mode (FloatingBar.Arrange.cs), first among the bar's own items. Its pipe twin is `arrange on|off`.
        AddArrangeItem(menu);

        var docked = manager.State.DockBar;

        // The full-screen setting (AppState.FloatingBarOverFullScreen; see StepAsideIfCovered). One item that
        // flips, naming what it would switch TO, like the dock items below. Only on a floating bar: docked, the
        // shell moves the bar out of a full-screen app's way and the setting does nothing. Its control pipe twin
        // is `full-screen step|top` (ControlUsage).
        if (!docked)
        {
            var over = manager.State.FloatingBarOverFullScreen;
            var fullScreen = new MenuItem
            {
                Header = over ? "Step aside for full-screen windows" : "Stay on top of full-screen windows",
                Icon = MenuGlyph("⤢"),
            };
            fullScreen.Click += (_, _) => Report(manager.SetFloatingBarOverFullScreen(!over));
            menu.Items.Add(fullScreen);
        }

        var dock = new MenuItem
        {
            Header = docked ? "Undock from screen edge" : "Dock to screen edge",
            Icon = MenuGlyph(docked ? "⇱" : "⇥"),
        };
        dock.Click += (_, _) => Report(manager.SetDockBar(!docked));
        menu.Items.Add(dock);

        // Across the line between two screens, when there is a second screen beside this one (see
        // DockAcrossSeam). One item that flips, naming what it would switch TO.
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != 0 && SeamOf(hwnd) is not null)
        {
            // Flips the SETTING (AppState.DockAcrossScreens), which the bar follows, as the dock item does.
            var acrossNow = manager.State.DockBar && manager.State.DockAcrossScreens;
            var across = new MenuItem
            {
                Header = acrossNow ? "Dock to one screen's edge" : "Dock across both screens",
                Icon = MenuGlyph("⇹"),
            };
            across.Click += (_, _) => Report(manager.SetDockAcrossScreens(!acrossNow));
            menu.Items.Add(across);
        }

        var minimize = new MenuItem { Header = "Minimize bar", Icon = MenuGlyph("▁") };
        minimize.Click += (_, _) => MinimizeRequested?.Invoke();
        menu.Items.Add(minimize);
    }

    ContextMenu DesktopMenu(Guid desktopId, string currentName, ContextMenu? into = null)
    {
        var menu = into ?? new ContextMenu(); // `into`: the empty menu a lazy element already holds (FloatingBar.LazyMenus.cs)
        HoldFadeWhileOpen(menu);

        var name = new MenuItem { Header = "Name this desktop…", Icon = MenuGlyph("✏") };
        name.Click += (_, _) =>
            PromptDialog.Ask("Name desktop", "Workspace name:", currentName, owner: this)
                .Tap(chosen => Report(manager.NameDesktop(desktopId, chosen)));
        menu.Items.Add(name);

        // Petre, right-clicking the only row on a bar with one unnamed desktop: "can't add in one
        // workspace?" He could not: the insert items live on the WORKSPACE menu, so a bar with no named
        // workspace had no way to make one except naming this desktop first, which is not what he was
        // trying to do.
        //
        // This passes the rule above, which was never "one item" but "nothing that needs a workspace":
        // creating a workspace needs no existing one to act on. It creates a NEW desktop and leaves this
        // one alone, appended after the named workspaces (unbound desktops are not in that list, so there
        // is no "after this row" to honour), and top level, since there is no group to join.
        var add = new MenuItem { Header = "New workspace…", Icon = MenuGlyph("✚") };
        add.Click += (_, _) => InsertAt(manager.State.Workspaces.Count, null);
        menu.Items.Add(add);

        AddBarItems(menu);
        return menu;
    }

    // Petre: "add nice icons."
    //
    // A TextBlock rather than an image, because MenuItem.Icon takes any content and these want to
    // follow the menu's own foreground and size -- an image would have to be recoloured by hand
    // for a theme change that this app never asks about.
    //
    // Glyphs chosen from blocks Segoe UI and its symbol fallback have covered for as long as
    // Windows 10 has existed (Dingbats, Geometric Shapes, Supplemental Arrows-B), rather than from
    // Segoe MDL2 Assets: MDL2 has prettier icons and needs its own FontFamily plus private-use
    // codepoints, and a private-use codepoint that turns out wrong renders as a hollow box rather
    // than as anything recognisable.
    // The nine palette colours as a submenu, plus the way back out of one (#68).
    //
    // "By position" is not decoration: it writes NULL and hands the workspace back to
    // WorkspacePalette's by-position default. A picker with no way to un-pick would make the first
    // click permanent, and this menu is one mis-aimed right-click away at all times.
    //
    // The current choice is marked by RINGING its swatch rather than by MenuItem.IsChecked. WPF
    // draws the check in the same column as the Icon, so a checked item with an icon shows the
    // icon and swallows the tick -- and the icon here is the whole point, since the colour is what
    // is being chosen. The ring is the same white "you are here" marker the bar uses on its
    // current row, which is the same claim.
    // INLINE, not a submenu any more (#77). Petre: it "doesn't open aligned with the Colour menu
    // item" and "sometimes disappears before the mouse can reach it".
    //
    // Those two were one bug, as the issue guessed. Eleven stacked items is a tall flyout, the bar
    // lives against a screen edge, and WPF flips a submenu that does not fit -- so it opened away
    // from the item it belonged to, the pointer then had to cross dead space to reach it, and
    // leaving the parent item is exactly what closes a submenu.
    //
    // Rather than fight the placement, there is no flyout: nine swatches in one horizontal strip,
    // in the menu itself. It cannot be misplaced because it is not positioned, it cannot be missed
    // on the way because there is no way, and a palette is better read as colours side by side than
    // as a list of colour names anyway.
    //
    // On a row inside a group this is the GROUP's picker (#90). Petre: "the parent can change the
    // group's colour, and so can any child... a group has one colour". So the mark comes from the
    // group's own override and the choice goes to the group, which is also what stops a member's
    // colour leaking into the group it joins (#92).
    void AddColourPicker(ContextMenu menu, Guid workspaceId) =>
        AddColourPicker(
            menu,
            // Read now rather than captured from the row, because the row was built with a lane colour
            // that may have come from the palette by position -- what this menu needs is whether there
            // is an override, which only the state can answer.
            manager.State.GroupOf(workspaceId) is { } group
                ? group.Color
                : manager.State.Workspaces.FirstOrDefault(w => w.Id == workspaceId)?.Color,
            // SetWorkspaceColor does the redirect itself, so a member's choice lands on its group
            // whichever surface asked.
            colour => manager.SetWorkspaceColor(workspaceId, colour));

    // The same picker on a group's header (#84, #90), which is the only row of its own a group has.
    void AddGroupColourPicker(ContextMenu menu, Guid groupId) =>
        AddColourPicker(
            menu,
            manager.State.Groups.FirstOrDefault(g => g.Id == groupId)?.Color,
            colour => manager.SetGroupColor(groupId, colour));

    // A colour in force that the palette does not offer, which is what makes the Custom… swatch worth
    // drawing: null means by-position and the sentinel means transparent, and neither is a colour.
    // Through WorkspacePalette.Current, so a colour picked from the retired muted palette reads as the vivid
    // swatch it became (ticked as that swatch), not as a Custom… colour.
    static bool IsCustom(string? colour) =>
        !string.IsNullOrWhiteSpace(colour)
        && !WorkspacePalette.IsNone(colour)
        && !WorkspacePalette.Swatches.Any(s => string.Equals(s.Hex, WorkspacePalette.Current(colour), StringComparison.OrdinalIgnoreCase));

    void AddColourPicker(ContextMenu menu, string? stored, Func<string?, Result> choose) =>
        AddColourPicker(menu, stored, choose, close: () => menu.IsOpen = false, forWorkspace: true);

    // The picker into any menu or submenu (`into`), closing through `close` (the root menu: a swatch's click keeps the
    // menu open, see StaysOpenOnClick below). `forWorkspace` ends it with the workspace's own two entries, Transparent
    // and By position; without it (a bookmark chip's Colour submenu, FloatingBar.Bookmarks.cs) it ends with Default,
    // which clears the colour, since a chip has no lane to be transparent over and no position colour to fall back to.
    void AddColourPicker(ItemsControl into, string? stored, Func<string?, Result> choose, Action close, bool forWorkspace)
    {
        var menu = into;
        var chosen = WorkspacePalette.Current(stored);
        var strip = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(2, 2, 2, 2),
        };

        WorkspacePalette.Swatches.ToList().ForEach(swatch =>
        {
            var button = new Button
            {
                Content = ColourSwatch(swatch.Hex, string.Equals(chosen, swatch.Hex, StringComparison.OrdinalIgnoreCase)),
                // Chrome-less for the same reason the row icons are: the stock template's hover
                // layer would sit on top of the colour being chosen.
                Template = BareButton,
                Background = Brushes.Transparent,
                Padding = new Thickness(2),
                // The name has to be reachable somehow now that it is not written next to the
                // swatch. A tooltip is the right place for it: needed once, while learning.
                ToolTip = swatch.Name,
            };
            button.Click += (_, _) =>
            {
                Report(choose(swatch.Hex));
                // Closed by hand. The wrapper below stays open on click so this handler runs at
                // all, which means nothing else is going to close it.
                close();
            };
            strip.Children.Add(button);
        });

        // Wrapped in a MenuItem so it sits in the menu's own layout and takes its background,
        // rather than as a bare panel that MenuBase would wrap anyway with less control.
        //
        // StaysOpenOnClick is load-bearing: without it the menu closes on the way DOWN, before the
        // swatch button's Click is raised, and no colour is ever chosen -- the same
        // ButtonBase-consumes-the-release trap the rows hit in #48, arriving from the other side.
        menu.Items.Add(new MenuItem
        {
            Header = strip,
            StaysOpenOnClick = true,
        });

        // #97: the whole colour space, because the palette has no room left in it.
        //
        // Petre asked for more colours; measuring said there were none to add. At the lane's 22% alpha
        // over the bar's dark background, twenty dark candidates all landed closer to one of the shipped
        // nine than that palette's own closest pair (Denim 0.0045 from Steel, Crimson 0.0097 from Plum),
        // and the only additions that separate properly are bright ones -- the register he rejected four
        // times in #68. So rather than nine more colours picked by guesswork, he picks.
        //
        // The swatch shows the CURRENT colour when it is not one of the nine, so a custom colour is
        // visible as the choice in force rather than looking like nothing is selected.
        var custom = new MenuItem
        {
            Header = "Custom…",
            Icon = IsCustom(chosen) ? ColourSwatch(chosen!, chosen: true) : MenuGlyph("🎨"),
        };
        custom.Click += (_, _) =>
        {
            // Null is cancel, which must not be confused with the null that means "by position": one
            // leaves the colour alone, the other clears it.
            if (ColourDialog.Pick(new WindowInteropHelper(this).Handle, chosen) is { } picked)
                Report(choose(picked));
        };
        menu.Items.Add(custom);

        if (!forWorkspace)
        {
            var byDefault = new MenuItem
            {
                Header = "Default",
                Icon = MenuGlyph(string.IsNullOrWhiteSpace(chosen) ? "●" : "○"),
            };
            byDefault.Click += (_, _) => Report(choose(null));
            menu.Items.Add(byDefault);
            return;
        }

        // Petre: "add transparent as an option for color". A row that opts out keeps its icons and
        // its label and simply has no lane behind them -- worth having on a bar where the tint's
        // whole job is grouping, since a workspace can be one you never need to pick out.
        //
        // Not the same as "By position" below: this is a CHOICE and survives a reorder, while by
        // position means "whatever my place in the list hands me".
        var transparent = new MenuItem
        {
            Header = "Transparent",
            Icon = EmptySwatch(WorkspacePalette.IsNone(chosen)),
        };
        transparent.Click += (_, _) => Report(choose(WorkspacePalette.None));
        menu.Items.Add(transparent);

        var byPosition = new MenuItem
        {
            Header = "By position",
            // No swatch, because there is no one colour to draw: it is whatever this row's position
            // in the list happens to hand it, today and after the next reorder.
            Icon = MenuGlyph(string.IsNullOrWhiteSpace(chosen) ? "●" : "○"),
        };
        byPosition.Click += (_, _) => Report(choose(null));
        menu.Items.Add(byPosition);
    }

    // Drawn at FULL strength, unlike the lane it will paint: a 12px square diluted to a lane's
    // alpha would be nine near-identical greys, and the menu has no icons behind it to protect.
    static UIElement ColourSwatch(string hex, bool chosen) => new Border
    {
        Width = 12,
        Height = 12,
        CornerRadius = new CornerRadius(3),
        Background = Tint(hex, 0xFF) ?? Brushes.Transparent,
        BorderBrush = chosen ? ActiveBorder : Brushes.Transparent,
        BorderThickness = new Thickness(2),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // "Transparent" has to show ABSENCE, so it is an outline with nothing inside it. A square
    // filled with the bar's own background would read as a very dark colour, which is a different
    // claim from having none at all.
    static UIElement EmptySwatch(bool chosen) => new Border
    {
        Width = 12,
        Height = 12,
        CornerRadius = new CornerRadius(3),
        Background = Brushes.Transparent,
        BorderBrush = chosen ? ActiveBorder : EmptySwatchEdge,
        BorderThickness = new Thickness(2),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // Grey rather than the white the chosen ring uses, so the outline reads as the shape of the
    // swatch and not as a selection.
    static readonly Brush EmptySwatchEdge = Frozen(0x80, 0x88, 0x88, 0x88);

    static UIElement MenuGlyph(string glyph) => new TextBlock
    {
        Text = glyph,
        FontSize = 13,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    // `groupId` is the DEPTH the new workspace is created at (#74): the group of the row the menu was
    // invoked on, so a sibling of a grouped row joins the same group, and null on a top-level row
    // exactly as before.
    //
    // The dialog also asks for the workspace's folder (NewWorkspaceDialog, task 6edcc65a), offered inside the one repos
    // folder: the one stored when a workspace was last made with a folder, else the parent most task sessions ran under,
    // else Visual Studio's own %USERPROFILE%\source\repos.
    void InsertAt(int index, Guid? groupId) =>
        NewWorkspaceDialog.Ask(ReposFolder(), NameTaken, owner: this)
            // Result<Workspace> converts implicitly to Result, which is all Report needs: it only
            // ever shows the ERROR, and the new Workspace has no reader here -- the bar redraws
            // off the pulse that creating it sent.
            .Tap(fresh => Report(manager.InsertWorkspace(fresh.Name, index, groupId, fresh.Folder)
                // A folder given here is the same choice as the row menu's "Folder…" (task 50b61120): once the
                // workspace exists, the folder is trusted for Claude Code, and only a trust that could not be written opens
                // a terminal running claude in it (task e143f762).
                .Tap(created => Maybe.From(created.Folder).Tap(folder => FolderChosen?.Invoke(created.Id, folder)))));

    string ReposFolder() =>
        manager.State.ReposFolder ?? WorkspaceFolders.GuessReposFolder(SessionFolders(),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "repos"));

    // The same test InsertWorkspace makes, asked by the dialog before it makes a folder.
    bool NameTaken(string name) =>
        manager.State.Workspaces.Any(w => w.Name.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Every task session's folder (App wires it to the task board), for the repos folder's guess before one is stored
    /// (task 6edcc65a). Empty by default, which falls back to %USERPROFILE%\source\repos.
    /// </summary>
    public Func<IReadOnlyList<string>> SessionFolders { get; init; } = () => [];

    ContextMenu IconMenu(WindowRow row, ContextMenu? into = null)
    {
        var menu = into ?? new ContextMenu(); // `into`: the empty menu a lazy element already holds (FloatingBar.LazyMenus.cs)
        HoldFadeWhileOpen(menu);


        var rename = new MenuItem { Header = "Rename this window…", Icon = MenuGlyph("✏") };
        rename.Click += (_, _) => PromptDialog.Ask("Rename window", "Short name to show on the taskbar:",
                row.Window.Title, owner: this)
            .Tap(shortName => Report(manager.RenameWindow(row.Window.Handle, shortName)));
        menu.Items.Add(rename);

        // #136. Petre: "i want two separate boxes - one for the title wildcard, another for the new
        // name", for the case where nothing can work the name out automatically. Two boxes rather than
        // one input with a separator in it, so nothing is parsed out of what he types.
        //
        // The pattern box starts as the window's CURRENT TITLE rather than empty, because that is the
        // thing being generalised: put stars around the part that identifies it and delete the rest. The
        // name box starts at the process name, which is right more often than blank is.
        var renamePattern = new MenuItem { Header = "Rename by title pattern…", Icon = MenuGlyph("✳") };
        renamePattern.Click += (_, _) => PromptDialog.AskTwo("Rename by title pattern",
                "Titles matching this pattern ( * matches anything ):", row.Window.Title,
                "get this name on the taskbar:", row.Window.ProcessName, owner: this)
            .Tap(both => Report(manager.RenameByPattern(both.First, both.Second)));
        menu.Items.Add(renamePattern);

        // Petre: "i've renamed remote desktop manager to RDP yesterday, today it's still the
        // original name, why?" Because renaming THIS WINDOW records the exact title it had at
        // the time, and RDM rewrites its title with the current session -- so the record could
        // never match again. Renaming the APP is keyed on the process name instead, which is
        // the one thing about a window that cannot change while it runs.
        //
        // Named after the actual process so the difference between the two entries is visible
        // rather than something to be inferred from wording: "Rename this window…" versus
        // "Rename all RemoteDesktopManager windows…".
        //
        // Left out for a Store app (Calculator, Settings): its window belongs to the shared ApplicationFrameHost,
        // so a rule keyed on that process name would rename every Store app at once. WorkspaceManager.RenameApp
        // refuses it too, for the control command.
        var frameHost = ProcessFacts.IsFrameHost(row.Window.ProcessName);
        if (!frameHost)
        {
            var renameApp = new MenuItem { Header = $"Rename all {row.Window.ProcessName} windows…", Icon = MenuGlyph("✎") };
            renameApp.Click += (_, _) => PromptDialog.Ask(
                    $"Rename every {row.Window.ProcessName} window",
                    "Short name to show on the taskbar (survives the app changing its own title):",
                    row.Window.ProcessName, owner: this)
                .Tap(shortName => Report(manager.RenameApp(row.Window.Handle, shortName)));
            menu.Items.Add(renameApp);
        }

        // #136. Petre: "that rename to SPS is bad. let's do smart-rename for windows that are in
        // folders." One name for every window of an app is the wrong shape for an editor -- seven VS
        // Code windows all reading "VSC" say nothing about which is which -- so this names each window
        // after the folder it has open instead.
        //
        // OFFERED ONLY where the title shape is known (TitleToken.Knows): VS Code and its forks, Visual
        // Studio, the JetBrains IDEs, Remote Desktop Manager. On anything else the item would be a
        // control that silently does nothing, which is worse than an absent one. Browsers are excluded
        // on purpose and it is not an omission: a tab title is the page, not a container.
        if (TitleToken.Knows(row.Window.ProcessName))
        {
            var byFolder = new MenuItem
            {
                Header = $"Name {row.Window.ProcessName} windows by folder",
                IsCheckable = true,
                IsChecked = manager.NamesByFolder(row.Window.ProcessName),
                Icon = MenuGlyph("🗀"),
            };
            // Click rather than Checked/Unchecked: those fire while the menu is being BUILT, when
            // IsChecked is assigned above, which would toggle the setting every time the menu opened.
            byFolder.Click += (_, _) => Report(manager.NameWindowsByFolder(row.Window.Handle, byFolder.IsChecked));
            menu.Items.Add(byFolder);
        }

        // Workspace memory is opt-in per app since 2026-11-22. Petre: "placement memory has to always
        // consider the context that the window is in", then "let's keep memory, but only for specific apps".
        // Ticked, the app's windows open in the workspace this window is in and follow it when he moves one;
        // unticked (the default), they open wherever they are opened. Reasoning: PlacementMemory.For.
        //
        // Offered only where memory can apply (WorkspaceManager.CanRememberWorkspace): not for browsers,
        // terminals, the shell, a Store app's shared frame or an elevated window, where a check mark would
        // be a control that does nothing.
        if (manager.CanRememberWorkspace(row.Window).IsSuccess)
        {
            var remember = new MenuItem
            {
                Header = $"Remember {row.Window.ProcessName}'s workspace",
                IsCheckable = true,
                IsChecked = manager.RemembersWorkspace(row.Window.ProcessName),
                Icon = MenuGlyph("⌖"),
            };
            // Click, not Checked/Unchecked, for the reason given on the folder item above.
            remember.Click += (_, _) => Report(manager.RememberWorkspace(row.Window.Handle, remember.IsChecked));
            menu.Items.Add(remember);
        }

        // "Bookmark in this workspace": the window's program or app, as a chip in the workspace it sits in. Left out
        // where WorkspaceManager.BookmarkFor has no answer (Deskbar's own windows, the shell, a plain browser window).
        if (BookmarkSources is { } bookmarkSources
            && manager.WorkspaceOf(row.Window.Handle).TryGetValue(out var home)
            && manager.BookmarkFor(row.Window.Handle, AppIdOf(row.Window), bookmarkSources).TryGetValue(out var candidate))
        {
            // Already bookmarked there: the item turns into its undo. A running program's chip is hidden, so without this
            // the menu offered to add a bookmark the row was not showing, and the add was refused as a duplicate
            // (Petre, on the first live try with Remote Desktop Manager: "GPH already has this bookmark").
            var existing = home.Bookmarks.FirstOrDefault(b => BookmarkRules.SameTarget(b, candidate));
            var bookmarkItem = existing is null
                ? new MenuItem { Header = "Bookmark in this workspace", Icon = MenuGlyph("☆") }
                : new MenuItem { Header = $"Remove bookmark from {home.Name}", Icon = MenuGlyph("★") };
            bookmarkItem.Click += (_, _) => Report(existing is null
                ? manager.AddBookmark(home.Id, candidate)
                : manager.RemoveBookmark(home.Id, existing.Id));
            menu.Items.Add(bookmarkItem);
        }

        // "Break out to a new workspace" (Deskbar task 5cdf68d4; Petre: "right clicking on the icon anywhere should give me
        // a break out to new workspace"). The window goes to a workspace of its own right below the one in front, named
        // after it, and you go with it (WorkspaceManager.BreakOut.cs). This menu is every window icon's, on the bar's rows
        // and on the strips' tabs alike, so one item covers "anywhere". The pipe twin is `deskbar.cmd break-out <hwnd>`.
        var breakOut = new MenuItem { Header = "Break out to a new workspace", Icon = MenuGlyph("⇱") };
        breakOut.Click += (_, _) => Report(manager.BreakOutWindow(row.Window.Handle));
        menu.Items.Add(breakOut);

        var restore = new MenuItem { Header = "Restore title", IsEnabled = row.OriginalTitle.HasValue, Icon = MenuGlyph("↺") };
        restore.Click += (_, _) => Report(manager.RestoreTitle(row.Window.Handle));
        menu.Items.Add(restore);

        // "Split <app> windows last" and "Pin here" / "Unpin" (FloatingBar.Tiling.cs): the last items before the
        // closing group. The first is about the app and is offered on any of its windows, except Deskbar's own (never
        // tiles) and a Store app's shared frame, where the process is every Store app at once, as for "Rename all";
        // the second is about this tile and shows only while the window is one.
        if (!IsOwnWindow(row.Window.Handle.Value) && !frameHost) menu.Items.Add(SplitLastItem(row.Window, menu));
        menu.Items.Add(TileLockItem(row.Window.Handle, menu));
        // "Float this window" (FloatingBar.ArrivalFlash.cs, Tiler.Float.cs): shown while the window is a tile or floats.
        menu.Items.Add(FloatItem(row.Window.Handle, menu));

        // CLOSING, at the bottom and behind a separator, away from the renames above. Petre: "right clicking an
        // app should have close and force close", then "also, close all", "so i can kill all vscode or edge
        // processes". Gentlest first:
        //   Close        the X's request; unsaved work still gets its prompt
        //   Force close  ends the process owning this window. For a browser or VS Code that is the main
        //                process, so every window of it goes, which the label says by naming the process
        //   Close all    ends every process running that exe, the dozen helpers with no window included
        // No confirmation, like Task Manager's End task; the labels carry the warning instead. The process
        // count is read when the menu OPENS, not when it is built: the menu is built for every icon on every
        // rebuild, and enumerating processes that often for a number nobody looks at would be waste.
        var process = row.Window.ProcessName;
        menu.Items.Add(new Separator());
        var close = new MenuItem { Header = "Close", Icon = MenuGlyph("✕") };
        close.Click += (_, _) => Report(manager.CloseWindow(row.Window.Handle));
        menu.Items.Add(close);
        // A Store app (Calculator, Settings) shows its window through the shared ApplicationFrameHost, so the
        // process name would mislead and Close all / Restart all would act on the helper, not the app. Force
        // close ends the hosted app instead (WindowActivator.EndProcess); the other two are left out.
        var force = new MenuItem { Header = frameHost ? "Force close" : $"Force close ({process})", Icon = MenuGlyph("⊗") };
        force.Click += (_, _) => Report(manager.ForceCloseWindow(row.Window.Handle));
        menu.Items.Add(force);
        if (frameHost) return menu;
        var all = new MenuItem { Header = $"Close all {process} processes", Icon = MenuGlyph("⊘") };
        all.Click += (_, _) => Report(manager.CloseAllOfApp(row.Window.Handle));
        menu.Items.Add(all);

        // Restart all. Petre, once a taskkill of VS Code stopped bringing its windows back (the pin started it
        // with --new-window, which skips VS Code's own session restore): "can you bring back all vscode windows
        // as they are in workspaces, with a restart all button?" Close all, a wait for the processes to be gone,
        // then the exe started again bare. VS Code restores the windows it had, since it saves its window list
        // every time a window loses focus and a kill loses nothing, and the folder tier puts each one back in
        // its workspace, which RestartApp learns from where they sit before ending them. Offered for every app,
        // because a browser restores its session the same way and anything else starts fresh, which is still
        // what the label says. The launch is ProgramStarter's, the one `start` uses.
        var restart = new MenuItem { Header = $"Restart all {process} windows", Icon = MenuGlyph("⟳") };
        restart.Click += (_, _) => Report(manager.RestartApp(row.Window.Handle, Deskbar.Windows.Control.ProgramStarter.Start));
        menu.Items.Add(restart);
        menu.Opened += (_, _) =>
        {
            var count = ProcessCount(process);
            all.Header = count > 0 ? $"Close all {process} processes ({count})" : $"Close all {process} processes";
        };

        return menu;
    }

    // How many processes run an exe, for the Close all label.
    static int ProcessCount(string processName)
    {
        var found = System.Diagnostics.Process.GetProcessesByName(processName);
        found.ToList().ForEach(p => p.Dispose());
        return found.Length;
    }

    // Restores Left/Top from persisted state (or computes the bottom-right work-area
    // default when never configured) and clamps into the nearest monitor's work area.
    // Called after Show() (like SwitcherPanel.Peek does for PositionNear) so
    // ActualWidth/ActualHeight already reflect the SizeToContent layout pass -- but see
    // the GetDpiForMonitor comment below for why that ordering alone is NOT enough.
    //
    // Task 11 fix round 2 (reviewer): root-caused Petre's invisible bar. State.json had
    // FloatingBar = { Left: 2408, Top: 1396, Visible: true } -- his monitor is 2560x1440
    // at 125% scaling, whose real DIP-space work area is only ~2048x1152, so that
    // position sat ~360 DIPs past the right/bottom edge. This was the FIRST-EVER show
    // (brand new feature, no prior drag), so it came from the DEFAULT branch below:
    // workRight/workBottom computed with a DPI scale of 1.0 instead of 1.25 --
    // VisualTreeHelper.GetDpi(this), queried immediately after Show() returns, can
    // still report the window's stale/provisional per-monitor-DPI-context (scale 1.0)
    // before its WM_DPICHANGED round-trip has actually landed on the dispatcher, even
    // though Show() already ran. 2560/1.0 - ActualWidth and 1440/1.0 - ActualHeight
    // land almost exactly on the reported (2408, 1396) -- the raw physical rcWork was
    // written straight into DIP-valued Left/Top, unconverted. Reordering Show() before
    // positioning (already true here) does NOT fix this, because the race is in
    // GetDpi's window-scoped negotiation state, not in call order.
    //
    // Fix: query the MONITOR's own DPI directly (GetDpiForMonitor, Shcore.dll) using
    // the SAME HMONITOR already returned by MonitorFromPoint below, instead of asking
    // the window. A monitor-scoped query has no per-window negotiation state to race.
    void PositionFromState() => PositionFrom(StoredPlacement());

    // The same placement from a given state, so undocking can return to the floating position it kept
    // (see UndockFromEdge) through exactly the code a restore uses.
    void PositionFrom(FloatingBarState? stored)
    {
        // The position remembered for THIS arrangement of monitors wins over the last position on any
        // arrangement (#150). At the desk that is the same thing; after an RDP connect from the laptop
        // it is the difference between the spot chosen on the laptop layout and a clamp of the desk
        // position into whatever screen the laptop has.
        //
        // Falls back to the single stored position for a layout never parked on, which is every layout
        // until this ships and the only honest answer for a new one.
        if (MonitorBounds(stored?.Left ?? 0, stored?.Top ?? 0) is not { } work)
        {
            // Best-effort fallback if the API ever fails -- better than crashing the show.
            Left = stored?.Left ?? 0;
            Top = stored?.Top ?? 0;
            return;
        }

        // Onto the scale of the screen the bar is going to, before its size is read or a DIP written for it
        // (ScaleHop has why: on a desk of mixed scales a bar saved on the 100% screen came back at the 150% one's
        // scale, one screen-width past where it was saved and on no monitor). The same point MonitorBounds was
        // just given, so the same screen.
        TakeScaleOfScreenAt(stored?.Left ?? 0, stored?.Top ?? 0);

        // Petre: "when adding more windows, the floating window should grow to the left, not
        // to the right... it'll be stacked next to the right edge of the screen".
        //
        // So the RIGHT edge is the anchor, and that is what gets restored when it is known.
        // Restoring Left instead would put the left edge back where it was and let the right
        // edge land wherever this session's width happens to reach -- which, for a bar parked
        // against the screen edge, is off it.
        //
        // Left is still read for state.json files written before Right existed, and still
        // written, so nothing is lost by going back to an older build.
        //
        // Task 11 fix round 2 (reviewer, restore-path safety): whichever branch supplies the
        // position, it goes through MonitorFromPoint and the clamp on EVERY show, so a stale
        // or impossible save self-heals here without anyone editing state.json.
        // MONITOR_DEFAULTTONEAREST always returns a real monitor however far outside every
        // monitor's bounds the probe point falls.
        //
        // No persisted state at all (first run, or a pre-bar state.json): the bottom-right
        // corner of the work area, minus the bar's own size.
        var rawLeft = stored switch
        {
            { Right: { } right } => right - ActualWidth,
            { } s => s.Left,
            null => work.Right - ActualWidth,
        };
        // Top is restored as TOP, since the top edge is the one that stays put (see AnchorFromPosition).
        // A stored Bottom, written while #50 pinned the bottom edge, is deliberately not read: restoring
        // from it would put the top wherever this session's height happens to reach, and the bar's height
        // now changes with the current workspace's list. The very first placement, with nothing stored,
        // still starts at the bottom of the screen.
        var rawTop = stored?.Top ?? work.Bottom - ActualHeight;

        (Left, Top) = WorkAreaClamp.Clamp(rawLeft, rawTop, ActualWidth, ActualHeight, work.Left, work.Top, work.Right, work.Bottom);
        AnchorFromPosition(work);
    }

    // Petre: "can you snap to edges?" Called when a drag ends. EdgeSnap holds the maths (pure,
    // in Core, tested); this supplies the work area and applies the result.
    void SnapToEdges()
    {
        if (MonitorBounds(Left, Top) is not { } work) return;
        (Left, Top) = EdgeSnap.Snap(Left, Top, ActualWidth, ActualHeight, work.Left, work.Top, work.Right, work.Bottom);
        AnchorFromPosition(work);
    }

    // Which edge the bar grows from, derived from where it is rather than remembered.
    //
    // A bar snapped to the LEFT edge has to grow rightwards, or it walks straight off the
    // screen -- precisely the bug that made the right edge the anchor for every other case.
    // Deriving the choice means the two cannot disagree and nothing extra is persisted: a null
    // anchor is "pin the left edge", which is WPF's own behaviour, so OnSizeChanged does
    // nothing at all.
    void AnchorFromPosition((double Left, double Top, double Right, double Bottom) work)
    {
        anchorRight = EdgeSnap.GrowsLeftwards(Left, work.Left) ? Left + ActualWidth : null;
        // The vertical axis is NOT derived any more: the TOP edge always stays put and the bar grows and
        // shrinks at the bottom. Petre: "you should keep the top position and increase or decrease at the
        // bottom."
        //
        // This reverses #50, which pinned the BOTTOM edge of a bar parked low on the screen so that it
        // grew upwards. That was right while height changed rarely (a workspace inserted, a row wrapping).
        // The current workspace's titled list at the bottom of the bar changes height on every switch,
        // and with the bottom pinned every switch pushed the top edge, and every row with it, up or down:
        // exactly the movement the list was moved to the bottom to stop. With the top pinned the rows hold
        // still and only the list's own end moves. A bar that would grow past the bottom of the screen is
        // still clamped onto it (OnSizeChanged), because staying on screen wins over holding the top.
        anchorBottom = null;
    }

    // The screen x the bar's right edge is pinned to. Null until the bar has been positioned,
    // which is what stops the initial layout passes -- several of them, as rows are built and
    // the info line is measured -- from being mistaken for growth and dragging the bar
    // leftwards before it has been placed at all.
    double? anchorRight;

    // ...and the screen y its bottom edge is pinned to, on exactly the same terms (#50).
    double? anchorBottom;

    // Keeps the far edges still while the bar changes size, which is the whole ask: the bar is
    // parked in the bottom-right corner, so growing rightwards or downwards walks it off.
    //
    // SizeChanged rather than a recalculation inside Rebuild: SizeToContent means the new size is
    // only known once WPF has measured the new content, and Rebuild returns long before that.
    //
    // Both axes, and each independently, because either can move on its own. Height used to be
    // left alone -- defensible while it rarely changed, since windows arriving widen a row and
    // only occasionally add one. Two things since then made height move as freely as width: a
    // workspace can be inserted from the bar's own right-click menu (#40), and a row can be made
    // to wrap by dragging an edge (#36). Both grow the bar downwards from a fixed top edge, and
    // the bar's home is the bottom of the work area.
    void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // FIRST, before every early return below, because the one below that matters most is
        // `moving` -- which a resize sets, since a left-edge drag has to be allowed to break the
        // growth anchor. So the branch that repositions the window and the branch that re-flows its
        // icons cannot share an exit.
        //
        // Only when the width is EXPLICIT, and that is what makes this safe rather than recursive: a
        // re-layout changes the bar's HEIGHT (rows wrapping onto second lines is the whole point), and
        // a height change raises SizeChanged again -- but it cannot change a width that is pinned, so
        // the loop closes after one pass. With SizeToContent still owning the width there is nothing
        // to re-flow against anyway; the wrap falls back to its fixed five-per-line rule.
        if (e.WidthChanged && !double.IsNaN(Width)) Relayout();

        // Docked, the size is the shell's to give, not the content's to grow into, so there is no edge to
        // hold still and nothing to clamp.
        if (Docked) return;

        if (moving) return;
        if (MonitorBounds(Left, Top) is not { } work) return;

        // A null anchor means "pin the near edge", which is WPF's own behaviour, so that axis is
        // simply left where it is.
        var left = e.WidthChanged && anchorRight is { } right ? right - ActualWidth : Left;
        var top = e.HeightChanged && anchorBottom is { } bottom ? bottom - ActualHeight : Top;
        if (left.Equals(Left) && top.Equals(Top)) return;

        // Clamped like every other placement here: a bar grown larger than the work area cannot
        // keep its far edge AND stay on screen, and staying on screen wins.
        (Left, Top) = WorkAreaClamp.Clamp(left, top, ActualWidth, ActualHeight, work.Left, work.Top, work.Right, work.Bottom);
    }

    // The work area of whichever monitor holds the given point, in DIPs. Null when Windows
    // refuses to answer, which callers treat as "do not move anything".
    //
    // Task 11 fix round 2 (reviewer, root cause of Petre's invisible bar): the DPI comes from
    // GetDpiForMonitor on the SAME HMONITOR, not from VisualTreeHelper.GetDpi(window). A
    // window-scoped DPI query can still report a stale scale immediately after Show(), before
    // its WM_DPICHANGED round trip has landed, which is how a monitor's raw physical rcWork
    // once ended up written into DIP-valued Left/Top unconverted.
    (double Left, double Top, double Right, double Bottom)? MonitorBounds(double probeX, double probeY)
    {
        var probe = new NativeMethods.POINT { X = (int)probeX, Y = (int)probeY };
        var monitor = NativeMethods.MonitorFromPoint(probe, NativeMethods.MONITOR_DEFAULTTONEAREST);
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return null;

        NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpiX, out var dpiY);
        var scaleX = dpiX / 96.0;
        var scaleY = dpiY / 96.0;

        // rcMonitor, NOT rcWork, and that one word is the whole of this fix.
        //
        // Petre: "When I place it over a taskbar, because taskbar is mostly empty space, I have
        // vertical taskbars in the middle of the screen, it keeps being moved... it keeps being
        // moved right next to the taskbar because taskbar kind of wants to reclaim the space,
        // it seems. So I just want it to be positioned in such a way where I place it."
        //
        // The taskbar was reclaiming nothing; we were evicting ourselves. rcWork is the desktop
        // MINUS the taskbar, and both callers of this force the bar inside it -- SnapToEdges on
        // every drop and PositionFromState on every show. Drop the bar onto a taskbar and the
        // nearest legal point is, precisely, flush beside that taskbar. The behaviour looked
        // like an outside force because it was applied on a later event than the drop.
        //
        // rcMonitor is the physical screen, so the taskbar strip is placeable and the bar stays
        // where it was put. The clamp still does its real job -- keeping the window on a
        // monitor, which is what it was written for (a stale DPI scale once parked it at
        // Left=2408 on a ~2048-DIP-wide screen).
        //
        // Safe here specifically because this window re-asserts HWND_TOPMOST on foreground
        // change and on a 1s timer: sharing the taskbar's band is a solved problem for it, and
        // sitting over one is no different from sitting over the Start menu, which it already
        // does. Edge snapping now snaps to the screen's own edges, which is arguably what "snap
        // to edges" should always have meant.
        return (info.rcMonitor.Left / scaleX, info.rcMonitor.Top / scaleY, info.rcMonitor.Right / scaleX, info.rcMonitor.Bottom / scaleY);
    }

    // MonitorBounds' DIPs are the SCREEN's, divided by its own DPI, and that is right for the GetDpiForMonitor reason
    // above. But WPF turns Left and Top into pixels at the WINDOW's DPI, so they only land where they were meant to
    // while the window is at that screen's scale. These two put it there first, for the screen holding the given
    // point (the point MonitorBounds is given, so the same screen) or for a given screen. ScaleHop has the maths and
    // the measurement; nothing moves when the scales already agree.
    void TakeScaleOfScreenAt(double probeX, double probeY) =>
        TakeScaleOf(NativeMethods.MonitorFromPoint(new NativeMethods.POINT { X = (int)probeX, Y = (int)probeY },
            NativeMethods.MONITOR_DEFAULTTONEAREST), probeX, probeY);

    // Moves the window, in pixels, to (left, top) in the screen's DIPs. Windows sends the rescale inside SetWindowPos
    // and WPF answers it there (see SettleOnOneScreen); the layout pass after it gives ActualWidth and ActualHeight at
    // the new scale before the caller reads them. With `moving` held meanwhile, so the resize does not wake
    // OnSizeChanged's growth anchor, which would place the bar from the old scale's DIPs just before the caller
    // places it from the new.
    void TakeScaleOf(nint monitor, double left, double top)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero || !NativeMethods.GetWindowRect(hwnd, out var rect)) return;
        var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
        if (!NativeMethods.GetMonitorInfo(monitor, ref info)) return;
        NativeMethods.GetDpiForMonitor(monitor, NativeMethods.MDT_EFFECTIVE_DPI, out var dpi, out _);
        var screen = new MiddleDrag.Screen(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom, (int)dpi);
        var windowDpi = (int)NativeMethods.GetDpiForWindow(hwnd);
        if (ScaleHop.Target(left, top, rect.Right - rect.Left, rect.Bottom - rect.Top, windowDpi, screen) is not { } at) return;

        if (ClickTrace.On) ClickTrace.Write($"scale hop: window at dpi {windowDpi}, its screen at {dpi}, moved to {at.Left},{at.Top} first");
        var wasMoving = moving;
        moving = true;
        try
        {
            NativeMethods.SetWindowPos(hwnd, nint.Zero, at.Left, at.Top, 0, 0,
                NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE);
            UpdateLayout();
        }
        finally
        {
            moving = wasMoving;
        }
    }

    // --- the display layout (#150) ---------------------------------------------------------------
    //
    // Petre: "when changing screen resolution, when connecting from a laptop, floating window may not
    // show", and on what it should do instead: "it needs to redraw, readjust, maybe have its own place
    // for each layout, as windows already does i think."
    //
    // Why it disappeared: the position was forced inside a screen at exactly two moments, startup and
    // the end of a drag, and nothing in the app listened for the display topology changing while it
    // ran. An RDP connect reshapes the desktop, the bar keeps coordinates that were valid on the old
    // layout, and there is no longer any glass at that position. It was running and drawn the whole
    // time; there was simply nothing there to draw on.
    //
    // The lanes were wrong too, even when the bar happened to stay visible: every row is laid out over
    // every known screen, so a stale monitor set describes screens that are no longer attached.

    // Today's arrangement, as a MonitorLayoutKey. Physical rectangles, unconverted: this is an
    // identity rather than a geometry, and mixing DPI scaling into it would make the same desk answer
    // differently after a scale change that moved nothing.
    static string LayoutKey()
    {
        var bounds = new List<Core.Domain.MonitorBounds>();
        var ok = NativeMethods.EnumDisplayMonitors(0, 0, (nint monitor, nint _, ref NativeMethods.RECT _, nint _) =>
        {
            var info = new NativeMethods.MONITORINFO { cbSize = Marshal.SizeOf<NativeMethods.MONITORINFO>() };
            if (NativeMethods.GetMonitorInfo(monitor, ref info))
                bounds.Add(new Core.Domain.MonitorBounds(
                    info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom));
            return true; // keep enumerating: one unreadable monitor must not truncate the layout
        }, 0);

        // A partial enumeration is NOT a layout. If the callback failed, or a monitor refused to
        // describe itself, the key would name a smaller desk than the one attached and the bar would
        // restore the wrong position with complete confidence. Unknown is the honest answer, and it
        // costs only the per-layout memory for this session.
        return ok && bounds.Count > 0 ? MonitorLayoutKey.Of(bounds) : MonitorLayoutKey.Unknown;
    }

    // The position to restore: this layout's if it has one, otherwise the last position on any layout.
    FloatingBarState? StoredPlacement() =>
        manager.BarPlacementFor(LayoutKey()).GetValueOrDefault() ?? manager.State.FloatingBar;

    // DEBOUNCED, and the interval is the substance of it. A topology change arrives as a burst --
    // several DisplaySettingsChanged events over a couple of seconds -- and the monitors enumerate in
    // intermediate states along the way: during an RDP connect there is a moment with the session's
    // screen at a provisional size, and a moment with no usable screen at all. Acting on the last
    // event of the burst rather than the first is the difference between landing on the real layout
    // and landing on a transient one.
    //
    // One-shot, restarted by every event, so the burst collapses into a single readjustment.
    readonly System.Windows.Threading.DispatcherTimer layoutSettling =
        new() { Interval = TimeSpan.FromMilliseconds(1200) };

    // The arrangement the last readjustment settled on, starting with the one the bar started on, so a
    // readjustment can tell a new desk from another settle on the same one (see ReadjustToDisplayLayout).
    string settledLayout = LayoutKey();

    // Subscribed in the constructor and released when the window closes. SystemEvents holds a STATIC
    // event, so an unsubscribed handler outlives the window that owns it, and its handlers are raised
    // on SystemEvents' own thread rather than ours -- hence the marshal, without which the first thing
    // touched here would throw about thread affinity.
    void WatchDisplayLayout()
    {
        void OnChanged(object? sender, EventArgs e) =>
            Dispatcher.BeginInvoke(new Action(() => { layoutSettling.Stop(); layoutSettling.Start(); }));

        layoutSettling.Tick += (_, _) => SettleLayout();

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnChanged;
        Closed += (_, _) => Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnChanged;

        // The bar's OWN DPI changing is a layout change too, and not always one DisplaySettingsChanged
        // reports: a new scale in Settings, or the bar dragged onto a screen at another scale. WPF has
        // already re-rendered and resized the window by the time this fires, but a docked bar's strip is
        // still the old width in physical pixels until the shell is asked again, so it goes through the
        // same settled readjustment. This only ever fires because app.manifest declares Per-Monitor V2;
        // a system-aware process never learns its DPI changed (see the manifest for what that cost).
        DpiChanged += (_, e) =>
        {
            if (!IsOwnDpiChange(this, e.OriginalSource, e.OldDpi, e.NewDpi)) return;
            if (ClickTrace.On) ClickTrace.Write($"dpi changed {e.OldDpi.PixelsPerInchX} -> {e.NewDpi.PixelsPerInchX}");
            OnChanged(this, e);
        };
    }

    // The end of the debounce above. Not while a middle drag is carrying the bar: the bar's own DpiChanged
    // arms this when the drag crosses onto a screen of another scale, and the readjustment puts the bar at
    // its STORED position, which is still the one from before the drag, so a drag that went on past the
    // debounce would be pulled back to the old screen. Re-armed instead, so it runs once the drag has ended
    // and the drop has been saved. Internal so a test can call it.
    internal void SettleLayout()
    {
        layoutSettling.Stop();
        // A width drag on the docked bar's edge waits too: the readjustment re-docks, and a re-dock in the middle of
        // that drag puts the window back under the pointer (the reason OnShellMovedStrips skips it while resizing).
        // The start check (CheckDockAfterStart) made this reachable a second after every start, not only on a
        // display change.
        if (middleDragging || resizing is not null)
        {
            layoutSettling.Start();
            return;
        }
        // The start check is this settle when one is pending: its saves are let go now, so the readjustment's own
        // dock writes the spot it settles on.
        holdingStartSaves = false;
        Guarded(ReadjustToDisplayLayout, "layout");
        // ...and the screen strips follow the same settle (FloatingBar.Strips.cs, LayoutSettled). After the bar's own
        // readjustment, and not on the re-armed early return above, which is not a settle yet.
        layoutSettled.OnNext(System.Reactive.Unit.Default);
    }

    // Whether a DpiChanged that reached the window is the window's own scale changing. Petre: "showing hiding".
    // An Image raises the SAME routed event (Image.DpiChangedEvent is Window.DpiChangedEvent) and it bubbles,
    // so every icon a rebuild created reported "240 -> 240" up to the window; the handler took each one for
    // the window's own change and scheduled a readjustment, whose rebuild created the icons again. Measured:
    // a readjustment every 1.4 seconds, without end, and the bar re-docking each time. So only the window's
    // own event counts, and only when the scale actually changed.
    internal static bool IsOwnDpiChange(Window window, object? originalSource, DpiScale oldDpi, DpiScale newDpi) =>
        ReferenceEquals(originalSource, window)
        && (oldDpi.PixelsPerInchX != newDpi.PixelsPerInchX || oldDpi.PixelsPerInchY != newDpi.PixelsPerInchY);

    // The same two steps startup does, in the same order and for the same reasons: rebuild so the rows
    // describe the monitors that are actually attached, then put the bar somewhere that exists.
    void ReadjustToDisplayLayout()
    {
        if (ClickTrace.On) ClickTrace.Write($"display layout settled key={LayoutKey()}");

        Rebuild();

        // Forces the measure pass, because positioning reads ActualWidth and ActualHeight and the bar
        // is SizeToContent: without this the position would be computed from the size the bar had on
        // the OLD monitor set, which is precisely the mistake being fixed. Startup gets this for free
        // from Show(); here there is no Show() to do it.
        UpdateLayout();

        // An explicit width chosen on a wider desk can exceed the whole screen now, which leaves the
        // bar's right edge unreachable however well the position is clamped. Reduced to fit, and never
        // grown: a width is a choice, and the narrower screen is the only reason to overrule it.
        // The chosen width rather than the live one, which on a docked bar is the strip's (see chosenWidth).
        var chosen = chosenWidth ?? Width;
        if (!double.IsNaN(chosen) && MonitorBounds(Left, Top) is { } screen)
        {
            var fits = Math.Max(MinimumWidth, Math.Min(chosen, screen.Right - screen.Left));
            if (Math.Abs(fits - chosen) > 0.5)
            {
                ApplyWidth(fits);
                UpdateLayout();
            }
        }

        // Docked, on a desk the bar has been docked on before: go back to THAT spot, the way startup does
        // (PositionFromState, then DockToEdge, which reads the remembered edge). Petre, back at his desk
        // after an RDP session: "deskbar ended up being stuck to the wrong monitor edge". Measured: docked
        // right on the RDP session's second screen at x 5504..5760, a position the desk does not have, so
        // Windows moved the window to the nearest screen, the primary, and the branch below docked it on
        // the primary's outer edge. The desk's own placement, the left screen's inner edge, was never read.
        //
        // Let go of the strip first, so the bar is floating when DockToEdge looks, and so DockTo keeps the
        // desk's floating spot as the one undocking returns to.
        //
        // Only when the DESK changed since the last readjustment. A settle on the same desk (the bar's own
        // DPI changing, a resolution set back to what it was) would otherwise undock and dock again on the
        // spot, a visible flicker for nothing. Compared against the layout of the last readjustment rather
        // than of the last dock: the shell's position notices re-dock the bar DURING the burst, on the new
        // desk, long before this runs (measured: 25 docks in two seconds before the settle).
        //
        // ...or when the desk did NOT change but the bar is docked on another screen than the one it was docked
        // on. Petre (2026-11-23): "deskbar reappeared on another monitor after i attempted to connect rdp".
        // Measured in the trace: both screens dropped out and came back inside ONE debounce, so the only settle
        // saw the very desk it had settled on before and skipped the branch below. Meanwhile, with the left
        // screen gone for a moment, Windows had moved the bar onto the primary and the shell's position notices
        // had re-docked it on the primary's right edge, where the same-desk branch further down then left it.
        // A docked bar cannot be moved by hand (see the notes above dockedEdge), so a bar on another screen
        // than its remembered spot was always moved there by Windows, never by Petre.
        var layout = LayoutKey();
        var deskChanged = !MonitorLayoutKey.SameDesk(settledLayout, layout);
        settledLayout = layout;
        var remembered = manager.BarPlacementFor(layout).GetValueOrDefault();
        var strayed = remembered is not null && !OnScreenOf(remembered);
        if (GoBackToRememberedDock(deskChanged, dockedEdge, Minimized, remembered?.DockedEdge, strayed))
        {
            if (ClickTrace.On && !deskChanged) ClickTrace.Write("display layout: same desk, but the bar is docked off its remembered screen");
            if (ClickTrace.On) ClickTrace.Write("display layout: this desk has a remembered dock, going back to it");
            LetGoOfStrip();
            floatingBeforeDock = null;
            PositionFromState();
            DockToEdge().TapError(error => ClickTrace.Write($"re-dock at the remembered spot failed: {error}"));
            return;
        }

        // Docked on a desk with no remembered dock: ask the shell again on whatever screen the bar is on
        // now. Windows has already moved a window whose screen went away onto one that exists, so "the
        // screen it is on" is always real.
        if (dockedEdge is { } edge && !Minimized)
        {
            DockTo(edge).TapError(error => ClickTrace.Write($"re-dock after layout change failed: {error}"));
            return;
        }

        PositionFromState();
        // Records that the bar has been on this layout, so the next change away and back restores what
        // is on screen now rather than falling back to another layout's position.
        Save();
    }

    // Whether a settle sends a docked bar back to the dock remembered for the desk (ReadjustToDisplayLayout has
    // the two incidents behind it). Pure, so a test can walk the cases without plugging screens in and out.
    //
    // Always when the desk changed. On the same desk only when the bar has strayed off the remembered screen,
    // and only for an edge dock: a seam dock spans two screens, so "the screen it is on" is a coin toss for it and
    // asking would undock and re-dock it on every settle, the flicker the same-desk rule exists to avoid.
    internal static bool GoBackToRememberedDock(
        bool deskChanged, string? dockedEdge, bool minimized, string? rememberedEdge, bool strayed) =>
        dockedEdge is not null && !minimized && rememberedEdge is not null
        && (deskChanged || (strayed && dockedEdge is "left" or "right" && rememberedEdge is "left" or "right"));

    // Whether the bar's window is on the screen a stored placement puts it on. The same probe PositionFrom
    // uses to pick that screen (the stored Left and Top, as a point), so "its screen" here and "where going back
    // would put it" cannot disagree. A window with no handle yet counts as on it: there is nothing to move.
    bool OnScreenOf(FloatingBarState stored)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == nint.Zero) return true;
        var probe = new NativeMethods.POINT { X = (int)stored.Left, Y = (int)stored.Top };
        return NativeMethods.MonitorFromWindow(hwnd, NativeMethods.MONITOR_DEFAULTTONEAREST)
            == NativeMethods.MonitorFromPoint(probe, NativeMethods.MONITOR_DEFAULTTONEAREST);
    }

    // One place that writes the position, so Right can never be persisted out of step with
    // Left. Visible now says whether the bar is on screen or standing behind a taskbar button
    // (#173): it was written true and read by nothing for as long as the bar could not be hidden,
    // and minimizing is exactly the state it was declared for, so it needed no new field and no
    // change to the shape of anyone's state.json.
    // double.NaN is what Width reads as while the bar is still SizeToContent, and it is the honest
    // "no width chosen" here too -- persisting it as a number would freeze the bar at whatever its
    // content happened to measure on the day, which is the opposite of following the content.
    // The layout key rides along so the same position is remembered twice: once as "the last position"
    // and once as "the position on this arrangement of monitors" (#150).
    //
    // Docked, it saves the FLOATING position it kept (see DockTo) plus the edge, so a restart docks again
    // and an undock after the restart still knows where the bar floated. The width is the live one either
    // way: a width dragged while docked is the bar's width when it floats again too.
    //
    // Nothing is written while the desk is changing (see DeskChanging below).
    void Save()
    {
        // A start's own saves wait for its re-check (CheckDockAfterStart), or a wrong first dock would be remembered
        // as right before anything looked again. Only while the bar is still docked: undocked in that second (the
        // setting, or `deskbar.cmd bar undock`) it is no longer the start's dock, and a drop that follows must be
        // saved, or the settle's floating branch would put the bar back at the spot stored before the start.
        if (holdingStartSaves && Docked)
        {
            if (ClickTrace.On) ClickTrace.Write("save held until the start check");
            return;
        }
        var layout = LayoutKey();
        if (DeskChanging(settledLayout, layout))
        {
            if (ClickTrace.On) ClickTrace.Write($"save skipped, the desk is changing: settled {settledLayout}, attached {layout}");
            return;
        }
        manager.SaveFloatingBar(Docked
            ? (floatingBeforeDock ?? FloatingState()) with
            {
                Visible = !Minimized,
                // The chosen width, so a drifted strip is never what gets remembered (see chosenWidth).
                Width = chosenWidth ?? (double.IsNaN(Width) ? null : Width),
                DockedEdge = dockedEdge,
            }
            : FloatingState(), layout);
    }

    // Whether the monitors attached now are another desk than the one the last readjustment settled on, which
    // means a topology change is still in its burst and ReadjustToDisplayLayout has not run for it yet.
    //
    // Petre, back at his desk after an RDP session: "deskbar was still attached to another monitor's edge
    // today". Measured on 2026-11-02 at 10:26: the shell's position notices re-docked the bar 29 times on the
    // returning desk BEFORE the debounced readjustment ran, and every re-dock saved. Each save wrote
    // floatingBeforeDock, the floating spot from the RDP session (Left 0 on the primary), under the key of the
    // desk now attached. The readjustment then found "a remembered dock" for the desk, read that overwritten
    // spot and docked on the primary's right edge instead of the left screen's inner edge. The other direction
    // shows in the same state.json: the RDP layouts 0,0,7680,2406 and 0,0,7680,2389 stored Left -372 and -366,
    // positions on the desk's left screen that a desk starting at 0 does not have.
    //
    // So the bar saves only on the desk it last settled on. The readjustment updates settledLayout before it
    // docks again, so its own saves land under the right key. A desk that only shifted (a screen coming back a
    // few pixels lower) is still the same desk (MonitorLayoutKey.SameDesk), and so is a drag onto a screen of
    // another scale, so neither stops a save. An unknown settled layout never blocks one: compatibility mode and
    // a failed monitor query save as they always did.
    internal static bool DeskChanging(string settled, string attached) =>
        MonitorLayoutKey.IsKnown(settled) && !MonitorLayoutKey.SameDesk(settled, attached);

    // Owned by the bar for the same reason PromptDialog.Ask now takes an owner: this window
    // is Topmost, so an unowned message box can open behind it and strand the user with an
    // invisible modal.
    Result Report(Result result) => result.TapError(err => (ShowRefusal ?? (text => MessageBox.Show(this, text, "Deskbar")))(err));

    // How a refusal is said. Null means the modal message box above. A seam so a test can see what would be said, and
    // when, without a modal box (which hangs the hidden-desktop test run).
    internal Action<string>? ShowRefusal { get; init; }
}
