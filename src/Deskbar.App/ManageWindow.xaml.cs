using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core;
using Deskbar.Core.Domain;
using Deskbar.Core.Persistence;
using Deskbar.Core.Remote;
using Deskbar.Core.Time;
using Deskbar.App.Startup;
using Deskbar.Windows.Packaging;

namespace Deskbar.App;

// Code-behind, not MVVM: a settings window, no view-state worth abstracting. Every handler
// is a thin adapter onto WorkspaceManager, which owns all behavior (and all the tests).
public partial class ManageWindow : Window
{
    readonly WorkspaceManager manager;

    // #53: read-only here. Manage shows what has been tracked; the tracker itself is owned by App,
    // which is where the timer that feeds it lives. Optional so the two tests that construct this
    // window without a tracker keep working, and so a compatibility-mode start has one less thing
    // that must exist.
    readonly TimeTracker? timeTracker;

    // Whether Windows' taskbar auto-hides, which decides what the flashing box shows while nobody has made a
    // choice with it (TaskbarFlashing.Wanted). The real reading by default; the tests pass a fixed answer, so
    // what they assert does not depend on the taskbar of the machine running them.
    readonly Func<bool> taskbarAutoHides;

    // `pro` is what the Deskbar Pro tab's buttons do (ManageWindow.Pro.cs). App always passes it; it is optional only
    // so the tests that build this window without App keep their shape.
    //
    // `claudeListProblem` is ClaudeSessions.ListProblem (Ruling 20): why Claude Code's list of sessions cannot be read,
    // shown in one line under the resume box while it lasts. Optional for the same reason as `pro`.
    public ManageWindow(WorkspaceManager manager, bool compatibilityMode, TimeTracker? timeTracker = null, Func<bool>? taskbarAutoHides = null,
        ProActions? pro = null, IObservable<Maybe<string>>? claudeListProblem = null, ToolActions? tools = null,
        IRemoteLink? remote = null, Deskbar.Core.Tasks.TaskIssueWriter? taskIssues = null,
        Deskbar.Windows.Performance.ISystemStats? stats = null, Func<Deskbar.Core.Remote.ThisPcLoad>? placementLoad = null,
        Func<Task<CSharpFunctionalExtensions.Result<string>>>? makeMainPc = null, Action? restart = null)
    {
        // "Restart Deskbar to apply", beside the theme (OnThemeChosen); left null, the button stays away.
        this.restart = restart;
        // The GitHub tab's "Make this PC the main one" (ManageWindow.MainPc.cs); left null, the button says it cannot.
        this.makeMainPc = makeMainPc;
        this.taskIssues = taskIssues;
        // The Servers tab's "This PC now" (ManageWindow.Overflow.cs): the bar's readings and the load against the overflow line.
        this.stats = stats;
        this.placementLoad = placementLoad ?? (() => Deskbar.Core.Remote.ThisPcLoad.Unknown);
        this.manager = manager;
        this.timeTracker = timeTracker;
        this.pro = pro;
        this.tools = tools;
        this.remote = remote;
        this.taskbarAutoHides = taskbarAutoHides ?? (() => TaskbarFlashingSwitch.TaskbarAutoHides);
        InitializeComponent();
        if (compatibilityMode) CompatBanner.Visibility = Visibility.Visible;
        ShowStartup();
        // Raises Checked, which lands in OnCheckForUpdatesToggled -- harmless, because
        // SetCheckForUpdates ignores a value that has not changed rather than writing state.json
        // every time this window opens.
        CheckForUpdates.IsChecked = manager.State.CheckForUpdates;
        // The Store copy checks the Microsoft Store, not GitHub (Store packaging design:
        // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md), so the box says so. The
        // XAML keeps the direct build's wording, whose "never installs anything" would be untrue here:
        // saying yes to the Store's offer does install. The one setting governs both checks.
        if (PackageIdentity.IsPackaged)
            CheckForUpdates.Content = "Check the Microsoft Store for new versions";
        // The cadence box (task 5e1e1a12): same harmless Checked as above, SetUpdateEveryRelease ignores an unchanged
        // value. Collapsed in the Store copy, where the Store decides when an update arrives and this rule never runs.
        UpdateEveryRelease.IsChecked = manager.State.UpdateEveryRelease;
        if (PackageIdentity.IsPackaged)
        {
            UpdateEveryRelease.Visibility = Visibility.Collapsed;
            UpdateEveryReleaseNote.Visibility = Visibility.Collapsed;
        }
        // The install-by-itself box (AppState.AutoUpdate, AutoInstall): the same harmless Checked again, SetAutoUpdate
        // ignores an unchanged value. Collapsed in the Store copy, which the Store updates, so the box would do nothing.
        AutoUpdate.IsChecked = manager.State.AutoUpdate;
        if (PackageIdentity.IsPackaged)
        {
            AutoUpdate.Visibility = Visibility.Collapsed;
            AutoUpdateNote.Visibility = Visibility.Collapsed;
        }
        // Same pattern, and the same reason it is harmless: SetDockBar ignores an unchanged value.
        DockBar.IsChecked = manager.State.DockBar;
        // Same again: SetClaudeSkill ignores an unchanged value.
        ClaudeSkill.IsChecked = manager.State.ClaudeSkill;
        // ...and the task box under it, which follows it (ShowClaudeTasks). Called here as well as from the skill box's
        // handler, because an unticked skill box raises no Unchecked when the window opens.
        ShowClaudeTasks();
        // ...and SetFocusRing.
        FocusRing.IsChecked = manager.State.FocusRing;
        ParkTaskWindowsBox.IsChecked = manager.State.ParkTaskWindows;
        // ...and SetTheme.
        (manager.State.ThemeInEffect == Core.Theming.DeskbarTheme.Paper ? ThemePaper : ThemeMidnight).IsChecked = true;
        // ...and SetSeeThrough.
        SeeThrough.IsChecked = manager.State.SeeThrough;
        // ...and SetPreviousWorkspaceItem, which, like SetQuietTaskbar, compares with what the box SHOWS, so a box
        // ticked by the default (list on the screens, taskbar on auto-hide) records no choice when Manage opens.
        PreviousWorkspaceItem.IsChecked = manager.PreviousWorkspaceItemShown(this.taskbarAutoHides);
        // And again: SetQuietTaskbar ignores a value that matches what the box shows, so opening the window with no
        // choice made and the box ticked by default (an auto-hidden taskbar) records nothing. The note is set here
        // as well as in the handler, because an unticked box raises no Checked when the window opens.
        QuietTaskbar.IsChecked = Deskbar.Core.Shell.TaskbarFlashing.Wanted(manager.State.QuietTaskbarChoice, this.taskbarAutoHides());
        ShowQuietTaskbarNote();
        // Tiling's one setting, the gap: the box shows the stored number, and nothing is written until Apply.
        TileGapBox.Text = manager.State.TileGap.ToString();
        // The spill-over limit (task ee23c798), the same way.
        SpillLimitBox.Text = manager.State.SpillLimitInEffect.ToString();
        // The cap on running task sessions, the same way: the box shows the cap in force, nothing is written until Apply.
        ClaudeMaxSessionsBox.Text = manager.State.ClaudeMaxSessionsInEffect.ToString();
        // The pace and its reserves (usage pacing step 3). Setting the box raises its handler, and SetUsagePace writes
        // nothing for a value already stored.
        UsagePaceBox.IsChecked = !manager.State.UsagePaceOff;
        UsageReserveBox.Text = manager.State.UsageReserveInEffect.ToString();
        UsageReserveWeekBox.Text = manager.State.UsageReserveWeekInEffect.ToString();
        // The machine-busy hold (task c454d19a), the same way.
        MachineBusyBox.IsChecked = !manager.State.MachineBusyOff;
        ShowMachineBusyNumbers();
        // The question chime (Deskbar-reports #12), the same way: SetQuestionSound writes nothing for a value already stored.
        QuestionSoundBox.IsChecked = manager.State.QuestionSound;
        // Voice notes' two settings, the same way: SetVoiceLanguage and SetVoiceKeepRecordings write nothing for a value
        // already stored, so the events these raise while the window fills are harmless.
        VoiceLanguageBox.SelectedIndex = (int)manager.State.VoiceLanguage;
        VoiceKeepBox.IsChecked = manager.State.VoiceKeepRecordings;
        FillVoiceMicrophones();
        // ...and the Gemini setting with its CLI line (ManageWindow.Gemini.cs).
        StartVoiceGemini();
        // #82. Read from the assembly at runtime, never written as a literal here: the whole reason
        // the question needs answering in the UI is that #71 leaves several versioned exes side by
        // side, and a number typed into the source would report the build it was written in rather
        // than the one running.
        AppVersion.Text = $"Version {UpdateService.DisplayVersion}";
        // #151. Before Reload(), so the tab is populated whether or not the window is ever switched to
        // it, and so the guard flag it sets is honoured from the first raise.
        LoadAppearance();
        Reload();
        // The Deskbar Pro tab, painted now and again when the Store's price arrives (ManageWindow.Pro.cs).
        LoadPro();
        // The tools Claude sessions need (task eb28fb28, ManageWindow.Tools.cs), looked for now and each time the window
        // comes back to the front, so a setup finished in its terminal shows without reopening Manage.
        ShowTools();
        Activated += (_, _) => ShowTools();
        // The Servers tab (ManageWindow.Remote.cs, .Overflow.cs, .RunOn.cs): boxes filled once, rows kept fresh until the window closes.
        StartRemote();
        // The team intake box (ManageWindow.Intake.cs): filled now, kept in step with the setting until the window closes.
        StartMainPc();
        StartTeamIntake();
        // The Claude Duet chat's address (ManageWindow.DuetChat.cs), kept in step the same way.
        StartDuetChat();
        // The task issue switches (ManageWindow.TaskIssues.cs): rows built now, rebuilt on a state change and on activation.
        StartTaskIssues();
        // Ruling 20. ClaudeSessions publishes on the UI thread, where this window lives, and gives its current value
        // first, so the line is right from the moment the window opens; the subscription ends with the window.
        if (claudeListProblem is not null)
        {
            var watch = claudeListProblem.Subscribe(ShowClaudeListProblem);
            Closed += (_, _) => watch.Dispose();
        }
        // The cap on running task sessions can now change while Manage is open, from the bar's minus and plus (task
        // c7e0f4d4) as well as from `claude-max-sessions`. The box follows the cap in force, so a later Apply never puts the
        // old number back; but not while the box has focus, where the user may be typing a number of their own.
        var capWatch = manager.StateChanged
            .Subscribe(_ => Dispatcher.InvokeAsync(() =>
            {
                if (!ClaudeMaxSessionsBox.IsKeyboardFocusWithin)
                    ClaudeMaxSessionsBox.Text = manager.State.ClaudeMaxSessionsInEffect.ToString();
                // THE TWO RESERVE BOXES FOLLOW THE SAME WAY (Deskbar-reports #56: the week's reserve lowered from 10% to
                // 3% did not hold). `usage-reserve` and `usage-reserve-week` change them while Manage is open, and the
                // boxes kept the numbers from when the window opened. Their Apply writes BOTH boxes, so the next Apply,
                // even one meant for the five-hour box, put the week's old 10% back. Not while either box has focus,
                // where the user may be typing; the Apply puts both back to what is in force anyway.
                if (!UsageReserveBox.IsKeyboardFocusWithin && !UsageReserveWeekBox.IsKeyboardFocusWithin)
                {
                    UsageReserveBox.Text = manager.State.UsageReserveInEffect.ToString();
                    UsageReserveWeekBox.Text = manager.State.UsageReserveWeekInEffect.ToString();
                }
            }));
        Closed += (_, _) => capWatch.Dispose();
    }

    void ShowClaudeListProblem(Maybe<string> problem)
    {
        ClaudeListProblem.Text = problem.GetValueOrDefault("");
        ClaudeListProblem.Visibility = problem.HasValue ? Visibility.Visible : Visibility.Collapsed;
    }

    // Fills the Time tab and the shortcut boxes from state. Run when the window opens and after Apply or
    // Reset on a shortcut.
    void Reload()
    {
        ReloadTime();

        // Reads through WorkspaceManager, not AppState, so the box shows what is actually
        // BOUND -- including the fallback to the default when state.json holds something
        // unusable. Assigning Text raises TextChanged, which validates it for free.
        SwitcherShortcutBox.Text = manager.SwitcherShortcut;
        QuickFindShortcutBox.Text = manager.QuickFindShortcut;
        var tiles = manager.TileShortcuts;
        TileLeftShortcutBox.Text = tiles.Left;
        TileRightShortcutBox.Text = tiles.Right;
        TileUpShortcutBox.Text = tiles.Up;
        TileDownShortcutBox.Text = tiles.Down;
    }

    // --- Shortcuts tab ------------------------------------------------------------------
    // Petre: "i want it configurable".

    // Validated as it is typed, which is precisely what Chord.Parse's Result was built for:
    // "so the editor UI can validate what someone typed BEFORE anything tries to register
    // it". Nothing is bound here -- this only says whether Apply would work.
    void OnSwitcherShortcutTyped(object s, RoutedEventArgs e) =>
        Chord.Parse(SwitcherShortcutBox.Text).Match(
            chord => Status(Describe(chord), ok: true),
            error => Status(error, ok: false));

    // Says what the chord will DO, not just that it parsed: a chord that already contains
    // Shift has no free modifier left to mean "backwards", so the walk becomes forward-only.
    // Better to say so here than to let it be discovered as a missing feature.
    static string Describe(Chord chord) =>
        (chord.Modifiers & Chord.Shift) == 0
            ? $"Hold {chord.ModifiersText}, tap {chord.KeyText} to walk forwards, add Shift to walk backwards."
            : $"Hold {chord.ModifiersText}, tap {chord.KeyText} to walk. Forwards only: Shift is already part of the chord, so it cannot also mean \"backwards\".";

    void Status(string message, bool ok)
    {
        SwitcherShortcutStatus.Text = message;
        SwitcherShortcutStatus.Foreground = ok ? SystemColors.GrayTextBrush : Brushes.Firebrick;
    }

    // Persisting is all this does. App re-registers off StateChanged, so the new chord is
    // live immediately and a chord another app already owns reports itself from there.
    void OnApplySwitcherShortcut(object s, RoutedEventArgs e) =>
        Report(manager.SetSwitcherShortcut(SwitcherShortcutBox.Text).Map(() => true)).Tap(Reload);

    void OnResetSwitcherShortcut(object s, RoutedEventArgs e) =>
        Report(manager.SetSwitcherShortcut(AppState.DefaultSwitcherShortcut).Map(() => true)).Tap(Reload);

    // Quick find's chord, edited the same way. The manager refuses the switcher's chord (and its Shift
    // variant), and says so in the same report as any other refusal.
    void OnQuickFindShortcutTyped(object s, RoutedEventArgs e) =>
        Chord.Parse(QuickFindShortcutBox.Text).Match(
            chord => QuickFindStatus($"Press {chord} to open quick find.", ok: true),
            error => QuickFindStatus(error, ok: false));

    void QuickFindStatus(string message, bool ok)
    {
        QuickFindShortcutStatus.Text = message;
        QuickFindShortcutStatus.Foreground = ok ? SystemColors.GrayTextBrush : Brushes.Firebrick;
    }

    void OnApplyQuickFindShortcut(object s, RoutedEventArgs e) =>
        Report(manager.SetQuickFindShortcut(QuickFindShortcutBox.Text).Map(() => true)).Tap(Reload);

    void OnResetQuickFindShortcut(object s, RoutedEventArgs e) =>
        Report(manager.SetQuickFindShortcut(AppState.DefaultQuickFindShortcut).Map(() => true)).Tap(Reload);

    // The tile jumps' four boxes, read together: each is validated as it is typed, and the line under them names the first
    // one that is no chord. The manager checks them against each other and the other shortcuts on Apply.
    TileShortcuts TypedTileShortcuts => new()
    {
        Left = TileLeftShortcutBox.Text,
        Right = TileRightShortcutBox.Text,
        Up = TileUpShortcutBox.Text,
        Down = TileDownShortcutBox.Text,
    };

    void OnTileShortcutTyped(object s, RoutedEventArgs e)
    {
        var typed = TypedTileShortcuts;
        var wrong = TileShortcuts.Directions
            .Select(d => Chord.Parse(typed.Of(d)).Match(_ => (string?)null, error => $"{d}: {error}"))
            .FirstOrDefault(error => error is not null);
        TileShortcutStatus.Text = wrong ?? "Press one on a tiled workspace to go to the window on that side.";
        TileShortcutStatus.Foreground = wrong is null ? SystemColors.GrayTextBrush : Brushes.Firebrick;
    }

    void OnApplyTileShortcuts(object s, RoutedEventArgs e) =>
        Report(manager.SetTileShortcuts(TypedTileShortcuts).Map(() => true)).Tap(Reload);

    void OnResetTileShortcuts(object s, RoutedEventArgs e) =>
        Report(manager.SetTileShortcuts(TileShortcuts.Default).Map(() => true)).Tap(Reload);

    // --- tracked time (#53) -----------------------------------------------------------------

    // Each duration twice over: once formatted for the eye, once as the TimeSpan the column SORTS by.
    //
    // Petre: "time should be sortable correctly, not by text." The columns bound to the formatted
    // strings, so the grid compared them as text -- which puts "1h 45m" above "47m" because '1' sorts
    // before '4', and reads as the sort being broken rather than as being asked the wrong question.
    // The XAML now points each column's SortMemberPath at these, and a TimeSpan compares as a
    // duration. Keeping the pair means the format stays free to change without dragging the ordering
    // with it, which is what caused this.
    public sealed class TimeRow
    {
        public required string Workspace { get; init; }
        // The group this workspace belongs to, or empty. Petre: "workspace should have group name."
        // Its own column rather than a prefix on the name: it sorts, so a group's rows can be brought
        // together, and it never has to be picked back out of a composed string.
        public required string Group { get; init; }
        public required string Today { get; init; }
        public required string ThisWeek { get; init; }
        public required string LastMonth { get; init; }
        public required TimeSpan TodayTime { get; init; }
        public required TimeSpan ThisWeekTime { get; init; }
        public required TimeSpan LastMonthTime { get; init; }
    }

    readonly ObservableCollection<TimeRow> times = [];

    void ReloadTime()
    {
        TimeGrid.ItemsSource ??= times;
        times.Clear();

        if (timeTracker is null)
        {
            TimeStatus.Text = "Time tracking is not running.";
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        // The week Petre is IN, not the last seven days: "this week" means since Monday to
        // everyone who says it, and a rolling window would make Monday morning read as a full week
        // of work carried over from the last one.
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));

        manager.State.Workspaces.ToList().ForEach(w =>
        {
            var todayTime = timeTracker.Time.On(w.Id, today);
            var weekTime = timeTracker.Time.Between(w.Id, monday, today);
            var monthTime = timeTracker.Time.Between(w.Id, today.AddDays(-29), today);

            times.Add(new TimeRow
            {
                Workspace = w.Name,
                Group = manager.State.GroupOf(w.Id)?.Name ?? "",
                Today = Format(todayTime),
                ThisWeek = Format(weekTime),
                LastMonth = Format(monthTime),
                TodayTime = todayTime,
                ThisWeekTime = weekTime,
                LastMonthTime = monthTime,
            });
        });

        // Says what the numbers cannot: a fresh install shows zeroes everywhere, and without this
        // line that is indistinguishable from tracking being broken.
        TimeStatus.Text = times.All(t => t.LastMonthTime == TimeSpan.Zero)
            ? "Nothing tracked yet. Time accrues while you work in a workspace, in 15-second steps, and is written to time.json beside state.json."
            : $"Counted in 15-second steps while you are active; idle after {ActivityAccrual.IdleAfter.TotalMinutes:0} minutes without input.";
    }

    // Hours and minutes, never seconds: the numbers here are answers to "where did my day go", and
    // a seconds column would invite a precision the 15-second granularity cannot support.
    static string Format(TimeSpan time) =>
        time < TimeSpan.FromMinutes(1) ? "—"
        : time < TimeSpan.FromHours(1) ? $"{time.TotalMinutes:0}m"
        : $"{(int)time.TotalHours}h {time.Minutes:00}m";

    // True while ShowStartup is setting the box from the switch, so the Checked/Unchecked that raises is not
    // taken for the user flipping it. Before this guard, opening Manage with autostart on called Enable,
    // which re-pointed the Run value at whichever build opened the window, a development copy included.
    bool showingStartup;

    // Sets the start-with-Windows box and its note from StartupSwitch.Current (the Run value in the direct
    // build, the package's startup task in the Store copy). When Settings or a policy turned the startup
    // task off, the app is not allowed to turn it back on, so the box is unticked and greyed out and the
    // note says where it can be turned on. When a policy turned it ON (LockedOn), the app may not turn it
    // off, so the box is ticked and greyed out. Unavailable (the state could not be read) leaves the box usable.
    void ShowStartup()
    {
        var startup = StartupSwitch.Current;
        var availability = startup.Availability;
        var lockedOff = availability is StartupAvailability.DisabledByUser or StartupAvailability.DisabledByPolicy;
        var lockedOn = availability is StartupAvailability.LockedOn;
        var locked = lockedOff || lockedOn;

        showingStartup = true;
        StartWithWindows.IsChecked = lockedOn || (!lockedOff && startup.IsEnabled);
        showingStartup = false;
        StartWithWindows.IsEnabled = !locked;

        // Store packaging design (docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md): only
        // the direct build warns about the Store copy, found by the execution alias it installs.
        var note = StartupNoteText.For(availability, PackageIdentity.IsPackaged, File.Exists(PackageIdentity.AliasPath));
        StartupNote.Text = note;
        StartupNote.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // A switch that did not flip (the test host refusing the Run value, the startup task turned off in
    // Settings since the window opened, a timeout) puts the box back to what the switch now reports, so the
    // box never claims a state that is not true, and the note gets the chance to say why.
    void OnStartupToggled(object s, RoutedEventArgs e)
    {
        if (showingStartup) return;
        var startup = StartupSwitch.Current;
        var result = StartWithWindows.IsChecked == true ? startup.Enable() : startup.Disable();
        if (result.IsFailure) ShowStartup();
    }

    // #71. Persisted immediately rather than on a Save button, matching the checkbox above it:
    // both are single switches with no editing state to confirm, and a setting that needs saving
    // is one a user can lose by closing the window.
    //
    // Takes effect on the next start, and deliberately says nothing about that. Turning it OFF
    // mid-session leaves at most one already-scheduled check, which cannot surprise anyone -- it
    // can only ever result in a balloon the user has just said they do not want, once. Tearing
    // down a live timer from here to buy that would mean this window reaching into the app's
    // composition root for no outcome anybody would notice.
    void OnCheckForUpdatesToggled(object s, RoutedEventArgs e) =>
        manager.SetCheckForUpdates(CheckForUpdates.IsChecked == true).TapError(Complain);

    // Read by the next automatic check, so it takes effect within five minutes and needs no restart.
    void OnUpdateEveryReleaseToggled(object s, RoutedEventArgs e) =>
        manager.SetUpdateEveryRelease(UpdateEveryRelease.IsChecked == true).TapError(Complain);

    // AppState.AutoUpdate. Read by the update check each time it finds a release, and by the wait for the user to be
    // away, so ticking or unticking it takes effect without a restart.
    void OnAutoUpdateToggled(object s, RoutedEventArgs e) =>
        manager.SetAutoUpdate(AutoUpdate.IsChecked == true).TapError(Complain);

    // The bar follows the setting from the state pulse this sends (FloatingBar.FollowDockSetting).
    void OnDockBarToggled(object s, RoutedEventArgs e) =>
        manager.SetDockBar(DockBar.IsChecked == true).TapError(Complain);

    // The app flips Windows' setting from the state pulse this sends (see where App wires
    // TaskbarFlashingSwitch.Sync); this window never writes the registry itself, which is also what keeps the
    // tests that build it away from the real setting.
    // "Park task windows that don't need you" (AppState.ParkTaskWindows, task 878ffef8).
    void OnParkTaskWindowsToggled(object s, RoutedEventArgs e) =>
        manager.SetParkTaskWindows(ParkTaskWindowsBox.IsChecked == true).TapError(Complain);

    void OnQuietTaskbarToggled(object s, RoutedEventArgs e)
    {
        manager.SetQuietTaskbar(QuietTaskbar.IsChecked == true, taskbarAutoHides()).TapError(Complain);
        ShowQuietTaskbarNote();
    }

    // The suggestion under the box: shown while the box is unticked, the taskbar is on auto-hide and Windows
    // flashes, which is exactly when a flashing app holds the taskbar up (TaskbarFlashing.Note). Both readings
    // are read-only. AppBar.Taskbar is null when no shell answers, and then there is no taskbar to hold up.
    void ShowQuietTaskbarNote()
    {
        var note = Deskbar.Core.Shell.TaskbarFlashing.Note(
            ticked: QuietTaskbar.IsChecked == true,
            autoHide: taskbarAutoHides(),
            flashingOn: TaskbarFlashingSwitch.FlashingOn);
        QuietTaskbarNote.Text = note;
        QuietTaskbarNote.Visibility = note.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // The app writes or removes the skill from the state pulse this sends (see where App wires ClaudeSkill.Sync). The
    // task box under it follows, since it only works while this one is ticked.
    void OnClaudeSkillToggled(object s, RoutedEventArgs e)
    {
        manager.SetClaudeSkill(ClaudeSkill.IsChecked == true).TapError(Complain);
        ShowClaudeTasks();
    }

    // "Claude Code sessions keep their tasks in the task list" (AppState.ClaudeTasks) shows what is IN EFFECT: usable
    // and showing the stored choice while Deskbar teaches Claude Code, greyed and unticked while it does not, because
    // then the task hooks are out of settings.json whatever the choice (AppState.ClaudeTasksInEffect). Greyed first, so
    // the untick that follows is not taken as Petre's choice (OnClaudeTasksToggled ignores a greyed box) and turning the
    // teaching back on brings the box back as it was.
    void ShowClaudeTasks()
    {
        ClaudeTasks.IsEnabled = manager.State.ClaudeSkill;
        ClaudeTasks.IsChecked = manager.State.ClaudeTasksInEffect;
        ShowClaudeResume();
    }

    // The app adds or removes the three task hooks from the state pulse this sends (ClaudeSkill.Sync, wired in App).
    // SetClaudeTasks ignores an unchanged value, so ShowClaudeTasks ticking the box writes nothing.
    void OnClaudeTasksToggled(object s, RoutedEventArgs e)
    {
        if (ClaudeTasks.IsEnabled) manager.SetClaudeTasks(ClaudeTasks.IsChecked == true).TapError(Complain);
        ShowClaudeResume();
    }

    // "Resume the sessions of open tasks after a restart or a crash" (AppState.ClaudeResume) follows the tasks box the
    // way that box follows the teaching: usable and showing the stored choice while sessions keep tasks, greyed and
    // unticked while they do not (AppState.ClaudeResumeInEffect). Greyed first, so the untick is not taken as a choice.
    void ShowClaudeResume()
    {
        ClaudeResume.IsEnabled = manager.State.ClaudeTasksInEffect;
        ClaudeResume.IsChecked = manager.State.ClaudeResumeInEffect;
        ShowClaudeKeepWarm();
        ShowClaudePermissions();
        ShowRemote();
        ShowClaudePlanChoice();
        ShowClaudeOwnSessionsOnly();
        ShowClaudeShortensTitles();
    }

    // "Only sessions started from Deskbar get a task" (AppState.ClaudeOwnSessionsOnly, task 00cf2ab1) follows the tasks box as
    // the resume box does: usable and showing the stored choice while sessions keep tasks, greyed and unticked while they do
    // not (AppState.ClaudeOwnSessionsOnlyInEffect). Greyed first, so the untick is not taken as a choice.
    void ShowClaudeOwnSessionsOnly()
    {
        ClaudeOwnSessionsOnly.IsEnabled = manager.State.ClaudeTasksInEffect;
        ClaudeOwnSessionsOnly.IsChecked = manager.State.ClaudeOwnSessionsOnlyInEffect;
    }

    // The hooks and the keeper read the setting each time they decide (RemoteControl.IsLeftOut, ClaudeSessions' adopt step),
    // so nothing else needs telling. SetClaudeOwnSessionsOnly ignores an unchanged value, so ShowClaudeOwnSessionsOnly
    // ticking the box writes nothing.
    void OnClaudeOwnSessionsOnlyToggled(object s, RoutedEventArgs e)
    {
        if (!ClaudeOwnSessionsOnly.IsEnabled) return;
        manager.SetClaudeOwnSessionsOnly(ClaudeOwnSessionsOnly.IsChecked == true).TapError(Complain);
    }

    // "Let Claude shorten a long title you typed" (AppState.ClaudeShortensTitles, Deskbar task 07485e7f) follows the tasks box
    // like the box above: usable and showing the stored choice while sessions keep tasks, greyed and unticked while they do not
    // (AppState.ClaudeShortensTitlesInEffect). Greyed first, so the untick is not taken as a choice.
    void ShowClaudeShortensTitles()
    {
        ClaudeShortensTitles.IsEnabled = manager.State.ClaudeTasksInEffect;
        ClaudeShortensTitles.IsChecked = manager.State.ClaudeShortensTitlesInEffect;
    }

    // ClaudeSessions and HostedStarts read the setting each time they start a session, so nothing else needs telling.
    // SetClaudeShortensTitles ignores an unchanged value, so ShowClaudeShortensTitles ticking the box writes nothing.
    void OnClaudeShortensTitlesToggled(object s, RoutedEventArgs e)
    {
        if (!ClaudeShortensTitles.IsEnabled) return;
        manager.SetClaudeShortensTitles(ClaudeShortensTitles.IsChecked == true).TapError(Complain);
    }


    // "Let sessions choose how to carry out a plan" (AppState.ClaudePlanChoice, task 1d9b2ce5) follows the tasks box as
    // the resume box does: usable and showing the stored choice while sessions keep tasks, greyed and unticked while they
    // do not (AppState.ClaudePlanChoiceInEffect). Greyed first, so the untick is not taken as a choice.
    void ShowClaudePlanChoice()
    {
        ClaudePlanChoice.IsEnabled = manager.State.ClaudeTasksInEffect;
        ClaudePlanChoice.IsChecked = manager.State.ClaudePlanChoiceInEffect;
    }

    // The server reads the setting each time a skill loads (RemoteControl.ToolRan), so nothing else needs telling.
    // SetClaudePlanChoice ignores an unchanged value, so ShowClaudePlanChoice ticking the box writes nothing.
    void OnClaudePlanChoiceToggled(object s, RoutedEventArgs e)
    {
        if (!ClaudePlanChoice.IsEnabled) return;
        manager.SetClaudePlanChoice(ClaudePlanChoice.IsChecked == true).TapError(Complain);
    }

    // ClaudeSessions reads the setting before every resume, so turning it off drops whatever was waiting its turn.
    // SetClaudeResume ignores an unchanged value, so ShowClaudeResume ticking the box writes nothing.
    void OnClaudeResumeToggled(object s, RoutedEventArgs e)
    {
        if (!ClaudeResume.IsEnabled) return;
        manager.SetClaudeResume(ClaudeResume.IsChecked == true).TapError(Complain);
        ShowClaudeKeepWarm();
    }

    // "Keep waiting sessions' caches warm" (AppState.ClaudeKeepWarm, task c7626c04) follows the resume box as that one
    // follows the tasks box: greyed and unticked while the resume is not in effect (AppState.ClaudeKeepWarmInEffect).
    // The box is on the Usage page and the boxes it waits for are on the Claude Code page, so while it is greyed a line
    // under it names the first of them that is off (teaching, then tasks, then resume: unticking an earlier one greys
    // the later ones, so naming a later one would send you to a box you cannot tick) and links to that page.
    void ShowClaudeKeepWarm()
    {
        var state = manager.State;
        ClaudeKeepWarm.IsEnabled = state.ClaudeResumeInEffect;
        ClaudeKeepWarm.IsChecked = state.ClaudeKeepWarmInEffect;
        ClaudeKeepWarmNeeds.Visibility = state.ClaudeResumeInEffect ? Visibility.Collapsed : Visibility.Visible;
        ClaudeKeepWarmNeedsBox.Text =
            !state.ClaudeSkill ? "Teach Claude Code about Deskbar"
            : !state.ClaudeTasksInEffect ? "Claude Code sessions keep their tasks in the task list"
            : "Resume the sessions of open tasks after a restart or a crash";
    }

    // The keep-warm line's link: opens the Claude Code page, where the resume box is.
    void OnShowClaudePage(object s, RoutedEventArgs e) => ClaudeTabItem.IsSelected = true;

    // ClaudeSessions reads the setting on every poll; a round under way finishes. SetClaudeKeepWarm ignores an unchanged
    // value, so ShowClaudeKeepWarm ticking the box writes nothing.
    void OnClaudeKeepWarmToggled(object s, RoutedEventArgs e)
    {
        if (!ClaudeKeepWarm.IsEnabled) return;
        manager.SetClaudeKeepWarm(ClaudeKeepWarm.IsChecked == true).TapError(Complain);
    }

    // The bar draws or clears the outlines on the next rebuild (FloatingBar.ShowFocusRings).
    void OnFocusRingToggled(object s, RoutedEventArgs e) =>
        manager.SetFocusRing(FocusRing.IsChecked == true).TapError(Complain);

    // The bar repaints the band behind its rows on the next rebuild (FloatingBar.ApplySurfaceSetting).
    readonly Action? restart;

    void OnThemeChosen(object s, RoutedEventArgs e)
    {
        manager.SetTheme(ThemePaper.IsChecked == true ? Core.Theming.DeskbarTheme.Paper : Core.Theming.DeskbarTheme.Midnight).TapError(Complain);
        ThemeRestart.Visibility = restart is not null && manager.State.ThemeInEffect != Theme.Current ? Visibility.Visible : Visibility.Collapsed;
    }

    void OnThemeRestart(object s, RoutedEventArgs e) => restart?.Invoke();

    void OnSeeThroughToggled(object s, RoutedEventArgs e) =>
        manager.SetSeeThrough(SeeThrough.IsChecked == true).TapError(Complain);

    // The bar draws or clears the item, on every strip, in the titled list and on the taskbar, on the state pulse this
    // sends (FloatingBar.JumpsFor), so it takes effect at once.
    void OnPreviousWorkspaceItemToggled(object s, RoutedEventArgs e) =>
        manager.SetPreviousWorkspaceItem(PreviousWorkspaceItem.IsChecked == true, taskbarAutoHides()).TapError(Complain);

    // The gap between tiles, 0 to 64 pixels at 100% scaling (the Tiler scales it by each screen's DPI). A word
    // that is not a number is refused here; a number out of range is refused by SetTileGap with its own reason.
    // Either way the box goes back to the stored value, so it never shows a gap that is not in force.
    void OnApplyTileGap(object s, RoutedEventArgs e) =>
        (int.TryParse(TileGapBox.Text.Trim(), out var gap)
                ? manager.SetTileGap(gap)
                : Result.Failure("The tile gap must be a whole number of pixels between 0 and 64."))
            .TapError(err =>
            {
                Complain(err);
                TileGapBox.Text = manager.State.TileGap.ToString();
            });

    // The spill-over limit (AppState.SpillLimit, task ee23c798), applied with its button like the tile gap. A word that is
    // not a whole number is refused here, one out of range by SetSpillLimit; either way the box goes back to the limit in
    // force.
    void OnApplySpillLimit(object s, RoutedEventArgs e) =>
        (int.TryParse(SpillLimitBox.Text.Trim(), out var limit)
                ? manager.SetSpillLimit(limit)
                : Result.Failure("The spill-over limit must be a whole number of windows, 0 for off."))
            .TapError(err =>
            {
                Complain(err);
                SpillLimitBox.Text = manager.State.SpillLimitInEffect.ToString();
            });

    // The cap on running task sessions (AppState.ClaudeMaxSessions; C1 of the limit-resume fix), applied with its button
    // like the tile gap, so a half-typed number is never stored. A word that is not a whole number is refused here, one
    // below 1 by SetClaudeMaxSessions; either way the box goes back to the cap in force.
    void OnApplyClaudeMaxSessions(object s, RoutedEventArgs e) =>
        (int.TryParse(ClaudeMaxSessionsBox.Text.Trim(), out var max)
                ? manager.SetClaudeMaxSessions(max)
                : Result.Failure("The cap on running sessions must be a whole number, at least 1."))
            .TapError(err =>
            {
                Complain(err);
                ClaudeMaxSessionsBox.Text = manager.State.ClaudeMaxSessionsInEffect.ToString();
            });

    // The pace (usage pacing step 3, AppState.UsagePaceOff): ClaudeSessions reads it on its next poll.
    void OnUsagePaceToggled(object s, RoutedEventArgs e) => manager.SetUsagePace(UsagePaceBox.IsChecked == true);

    // The two reserves, applied together with their button like the cap above, so a half-typed number is never stored. A
    // word that is not a whole number, or a percent out of range (SetUsageReserve), is refused, and both boxes go back
    // to what is in force.
    void OnApplyUsageReserves(object s, RoutedEventArgs e)
    {
        (int.TryParse(UsageReserveBox.Text.Trim().TrimEnd('%'), out var five) && int.TryParse(UsageReserveWeekBox.Text.Trim().TrimEnd('%'), out var week)
                ? manager.SetUsageReserve(five).Bind(() => manager.SetUsageReserveWeek(week))
                : Result.Failure("The reserves must be whole percents."))
            .TapError(Complain);
        UsageReserveBox.Text = manager.State.UsageReserveInEffect.ToString();
        UsageReserveWeekBox.Text = manager.State.UsageReserveWeekInEffect.ToString();
    }

    // Enter in either reserve box applies both, as the Apply button does (Deskbar-reports #56): a number typed and left
    // there looked set, but nothing was stored until Apply, and the pace went on with the old reserve.
    void OnUsageReserveKeyDown(object s, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        OnApplyUsageReserves(s, e);
    }

    // The machine-busy hold (task c454d19a, AppState.MachineBusyOff): ClaudeSessions reads it with the next load sample.
    void OnMachineBusyToggled(object s, RoutedEventArgs e) => manager.SetMachineBusy(MachineBusyBox.IsChecked == true);

    // The question chime (Deskbar-reports #12, AppState.QuestionSound): QuestionChimes reads it at each ring.
    void OnQuestionSoundToggled(object s, RoutedEventArgs e) => manager.SetQuestionSound(QuestionSoundBox.IsChecked == true).TapError(Complain);

    // Voice notes' Language (AppState.VoiceLanguage): the item's Tag is the word `voice-language` takes, so the box and the
    // pipe read one table (VoiceRoute.FromWord). Nothing chosen (the window still filling) changes nothing.
    void OnVoiceLanguageChanged(object s, SelectionChangedEventArgs e)
    {
        if (VoiceLanguageBox.SelectedItem is ComboBoxItem { Tag: string word } && Core.Voice.VoiceRoute.FromWord(word) is { HasValue: true } language)
            manager.SetVoiceLanguage(language.Value).TapError(Complain);
    }

    // Voice notes' Microphone (AppState.VoiceMicrophone, Deskbar task 7387962b). Each item's Tag is the Microphone it
    // picks, null for "Windows default". Filled afresh when the window opens and on every drop-down; `fillingMicrophones`
    // keeps the selection a refill makes from being taken as the user's pick.
    bool fillingMicrophones;

    void FillVoiceMicrophones()
    {
        fillingMicrophones = true;
        var picked = manager.State.VoiceMicrophone;
        var present = Deskbar.Windows.Voice.Microphones.List();
        var defaultName = Deskbar.Windows.Voice.Microphones.DefaultName();
        var items = new List<ComboBoxItem>
        {
            new() { Content = defaultName.HasValue ? $"Windows default ({defaultName.Value})" : "Windows default", Tag = null },
        };
        items.AddRange(present.Select(m => new ComboBoxItem { Content = m.Name, Tag = m }));
        // A picked microphone that is unplugged stays listed and selected, so the box says why notes fail.
        if (picked is not null && present.All(m => m.Id != picked.Id))
            items.Add(new ComboBoxItem { Content = $"{picked.Name} (not connected)", Tag = picked });
        VoiceMicrophoneBox.ItemsSource = items;
        VoiceMicrophoneBox.SelectedItem = items.FirstOrDefault(i => (i.Tag as Core.Voice.Microphone)?.Id == picked?.Id);
        fillingMicrophones = false;
    }

    void OnVoiceMicrophoneDropDown(object? s, EventArgs e) => FillVoiceMicrophones();

    void OnVoiceMicrophoneChanged(object s, SelectionChangedEventArgs e)
    {
        if (fillingMicrophones || VoiceMicrophoneBox.SelectedItem is not ComboBoxItem item) return;
        manager.SetVoiceMicrophone(item.Tag as Core.Voice.Microphone).TapError(Complain);
    }

    // Voice notes' "Keep recordings with the task" (AppState.VoiceKeepRecordings).
    void OnVoiceKeepToggled(object s, RoutedEventArgs e) => manager.SetVoiceKeepRecordings(VoiceKeepBox.IsChecked == true).TapError(Complain);

    // Its thresholds and window, applied together with their button like the reserves. A word that is not a whole number,
    // or a value out of range (WorkspaceManager.SetMachineBusy*), is refused, and the boxes go back to what is in force.
    void OnApplyMachineBusy(object s, RoutedEventArgs e)
    {
        static bool Whole(string text, out int n) => int.TryParse(text.Trim().TrimEnd('%'), out n);
        (Whole(MachineBusyCpuBox.Text, out var cpu) && Whole(MachineBusyMemoryBox.Text, out var memory) && Whole(MachineBusyMinutesBox.Text, out var minutes)
                ? manager.SetMachineBusyCpu(cpu).Bind(() => manager.SetMachineBusyMemory(memory)).Bind(() => manager.SetMachineBusyMinutes(minutes))
                : Result.Failure("The CPU and memory thresholds and the minutes must be whole numbers."))
            .TapError(Complain);
        ShowMachineBusyNumbers();
    }

    void ShowMachineBusyNumbers()
    {
        var settings = manager.State.BusySettings;
        MachineBusyCpuBox.Text = settings.Cpu.ToString();
        MachineBusyMemoryBox.Text = settings.Memory.ToString();
        MachineBusyMinutesBox.Text = settings.Minutes.ToString();
    }

    // --- the Settings tab (#151) -----------------------------------------------------------------
    //
    // Petre: "make things configurable, like dimming opacity, timeout, etc."
    //
    // Set FROM state when the window opens, which raises ValueChanged on every slider -- exactly the
    // situation SetBarAppearance's unchanged-value guard exists for, so merely opening Manage writes
    // nothing and rebuilds nothing.
    //
    // `loading` closes the other half of that. The guard makes a no-change write harmless, and it
    // cannot make the four raises ARRIVE ONE AT A TIME harmless: the first slider to be set would
    // otherwise persist its own new value alongside the other three still holding their XAML defaults,
    // which is a real change and would be saved as one.
    //
    // TRUE TO BEGIN WITH, and that is not belt and braces -- it is the fix for a crash the tests caught
    // before Petre could. A Slider raises ValueChanged while its XAML is being PARSED: setting Minimum
    // coerces Value, which fires the handler from inside InitializeComponent, at which point the other
    // named controls are still null and the readout line threw NullReferenceException. Opening Manage
    // would have died. A field initializer runs before the constructor body, so the handler is inert
    // until LoadAppearance says otherwise.
    bool loading = true;

    void LoadAppearance()
    {
        loading = true;
        try
        {
            IdleOpacitySlider.Value = BarFading.Clamp(manager.State.BarIdleOpacity);
            FadeGraceSlider.Value = BarFading.ClampGraceSeconds(manager.State.BarFadeGraceSeconds);
            // Shown in seconds and stored in milliseconds. Seconds is how the value is thought about
            // ("about four seconds"), and milliseconds is what an animation takes.
            FadeDurationSlider.Value = BarFading.ClampDurationMs(manager.State.BarFadeDurationMs) / 1000;

            // Windows' own number, named in the checkbox rather than left as "the default": "use
            // Windows' hover time" tells you nothing useful without saying what that is, and it is a
            // value the user can change outside this app.
            var system = HoverDwelling.ClampMs(null, SystemParameters.MouseHoverTime.TotalMilliseconds);
            InheritHoverDwell.Content = $"Use Windows' own hover time ({system:0} ms)";
            InheritHoverDwell.IsChecked = manager.State.HoverDwellMs is null;
            // The slider shows the effective value even while inheriting, so unticking the box starts
            // from what the bar is actually doing rather than jumping to some other number.
            HoverDwellSlider.Value = manager.State.HoverDwellMs ?? system;
            TextSizeSlider.Value = BarText.Clamp(manager.State.BarTextOffset);
            // Shown in percent and stored as a factor, the way opacity is.
            IconSizeSlider.Value = IconScaling.Clamp(manager.State.IconScale) * 100;
            FrostBlurSlider.Value = FrostBlur.Clamp(manager.State.FrostBlur);
            ListLinesSlider.Value = WindowListLines.Clamp(manager.State.WindowListMinimumLines);
            // Ticked from state like the sliders, under the same guard, so opening Manage writes nothing.
            StripItemBoxes().ForEach(box => box.IsChecked = !manager.State.HiddenStripItems.Contains((StripItem)box.Tag));
        }
        finally
        {
            loading = false;
        }

        ShowAppearanceValues();
    }

    // The readouts beside each slider. A slider with no number is fine for opacity and useless for a
    // duration, and having all four labelled costs one method.
    void ShowAppearanceValues()
    {
        IdleOpacityValue.Text = IdleOpacitySlider.Value >= 0.999
            // Opacity 1.0 is not "100%", it is the absence of the feature, and saying so is the only
            // way anyone finds out that this is where "stop dimming" lives.
            ? "never dims"
            : $"{IdleOpacitySlider.Value * 100:0}%";
        FadeGraceValue.Text = FadeGraceSlider.Value <= 0.001 ? "at once" : $"{FadeGraceSlider.Value:0} s";
        FadeDurationValue.Text = $"{FadeDurationSlider.Value:0.0} s";
        HoverDwellSlider.IsEnabled = InheritHoverDwell.IsChecked != true;
        HoverDwellValue.Text = HoverDwellSlider.Value <= 0.001 ? "at once" : $"{HoverDwellSlider.Value:0} ms";
        // Signed, so 0 reads as "the code's own sizes" and the default's +0.5 reads as one step up.
        TextSizeValue.Text = TextSizeSlider.Value switch
        {
            0 => "as built",
            > 0 => $"+{TextSizeSlider.Value:0.#} pt",
            _ => $"{TextSizeSlider.Value:0.#} pt",
        };
        ListLinesValue.Text = ListLinesSlider.Value <= 1 ? "no floor" : $"{ListLinesSlider.Value:0} lines";
        IconSizeValue.Text = Math.Abs(IconSizeSlider.Value - 100) < 0.5 ? "as built" : $"{IconSizeSlider.Value:0}%";
        FrostBlurValue.Text = FrostBlurSlider.Value <= 0.001 ? "sharp" : $"{FrostBlurSlider.Value:0} px";
    }

    // The icon size, applied live like the text size: each step rebuilds the bar with its icons at the new size.
    void OnIconSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        ShowAppearanceValues();
        manager.SetIconScale(IconSizeSlider.Value / 100).TapError(Complain);
    }

    // The frost strength, applied live like the others: each step pulses the state, the bar's next check sees the new
    // strength and makes the frost again (FloatingBar.Frost.cs), within half a second.
    void OnFrostBlurChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        ShowAppearanceValues();
        manager.SetFrostBlur(FrostBlurSlider.Value).TapError(Complain);
    }

    // The text size slider, applied live like the others: each step rebuilds the bar at the new size. Behind
    // the same `loading` guard, so opening Manage writes nothing.
    void OnTextSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        ShowAppearanceValues();
        manager.SetBarTextOffset(TextSizeSlider.Value).TapError(Complain);
    }

    // THE BOTTOM STRIP'S BOXES, one per StripItem, built on first use rather than written out in XAML: the enum
    // is the one list of what the strip can show, so an item added there gets its box here without anyone
    // remembering to. Each box carries its item in Tag. Applied live like everything else on the tab: ticking
    // or unticking saves the whole hidden set, and the bar lays its strip out again.
    List<CheckBox> StripItemBoxes()
    {
        if (StripItemsPanel.Children.Count == 0)
            Enum.GetValues<StripItem>().ToList().ForEach(item =>
            {
                var box = new CheckBox { Content = StripItemName(item), Tag = item, Margin = new Thickness(0, 0, 16, 4) };
                box.Checked += (_, _) => ApplyStripItems();
                box.Unchecked += (_, _) => ApplyStripItems();
                StripItemsPanel.Children.Add(box);
            });
        return StripItemsPanel.Children.OfType<CheckBox>().ToList();
    }

    // What each item is called on the tab: the thing you see on the strip, not the enum's name.
    static string StripItemName(StripItem item) => item switch
    {
        StripItem.Tray => "Tray icons",
        StripItem.QuickSettings => "Wifi and battery",
        StripItem.Volume => "Volume",
        StripItem.Notifications => "Notifications",
        StripItem.Language => "Language",
        StripItem.Clock => "Clock",
        StripItem.ShowDesktop => "Show desktop",
        StripItem.Tasks => "Task list",
        _ => item.ToString(),
    };

    void ApplyStripItems()
    {
        if (loading) return;
        manager.SetHiddenStripItems(StripItemBoxes().Where(box => box.IsChecked != true).Select(box => (StripItem)box.Tag))
            .TapError(Complain);
    }

    // The window list's floor, the same way: applied live, each step rebuilds the bar with that many lines.
    void OnListLinesChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (loading) return;
        ShowAppearanceValues();
        manager.SetWindowListMinimumLines((int)ListLinesSlider.Value).TapError(Complain);
    }

    // Every control on the tab lands here, and it writes on every change rather than on a Save button
    // or a drag-completed event. That is the feature: the bar dims to the new opacity while the thumb
    // is still moving, which is the only way to choose a value you have to look at.
    //
    // The cost is one state.json write per slider step, which is a small file written by a hand
    // dragging a thumb -- tens of writes, not thousands. Debouncing was the obvious alternative and
    // was rejected: it would put a timer between the thumb and the bar, and the whole point is that
    // there is nothing between them.
    // Two entry points rather than one, and not by choice: Slider.ValueChanged is a
    // RoutedPropertyChangedEventHandler<double> while CheckBox.Checked is a plain RoutedEventHandler,
    // and XAML matches the delegate type exactly rather than accepting a base-class signature. Both
    // are one line onto the same method, so there is nothing to keep in step.
    void OnAppearanceChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => ApplyAppearance();
    void OnAppearanceChanged(object sender, RoutedEventArgs e) => ApplyAppearance();

    void ApplyAppearance()
    {
        if (loading) return;

        ShowAppearanceValues();

        manager.SetBarAppearance(
                idleOpacity: IdleOpacitySlider.Value,
                fadeGraceSeconds: FadeGraceSlider.Value,
                fadeDurationMs: FadeDurationSlider.Value * 1000,
                // Null is what "inherit Windows' hover time" means, and it is the reason the checkbox
                // exists rather than a magic value on the slider.
                hoverDwellMs: InheritHoverDwell.IsChecked == true ? null : HoverDwellSlider.Value)
            .TapError(Complain);
    }

    // Clears the stored values rather than writing today's defaults as numbers, which is what keeps a
    // later change of default reaching anyone who pressed this.
    void OnResetAppearance(object sender, RoutedEventArgs e)
    {
        manager.SetBarAppearance(null, null, null, null).TapError(Complain);
        manager.SetBarTextOffset(null).TapError(Complain);
        manager.SetWindowListMinimumLines(null).TapError(Complain);
        // Everything back on the strip, and every icon back to its built size.
        manager.SetHiddenStripItems([]).TapError(Complain);
        manager.SetIconScale(null).TapError(Complain);
        manager.SetFrostBlur(null).TapError(Complain);
        LoadAppearance();
    }


    Result<bool> Report(Result<bool> result) => result.TapError(Complain);

    // Every refusal on this window is shown through here: owned by Manage, so the box cannot open behind it (an
    // ownerless MessageBox belongs to no window and can land under the one the user is looking at), and titled
    // "Deskbar" like the app's other boxes rather than with an empty caption.
    void Complain(string error) => MessageBox.Show(this, error, "Deskbar");
}
