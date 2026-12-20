using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Overview;
using Deskbar.Windows.Shell;

namespace Deskbar.App;

// THE TASKBAR'S PINS, as a dock line above the strip. Petre: "can you also show pinned icons somewhere?",
// "taskbar pinned", then "a" from three mockups.
//
//   order    the taskbar's own, read from Windows (ShellTaskbarPins), with the taskbar's icons
//   marker   a short bar under a pin with a window in this workspace, a dot under one with a window only
//            somewhere else, nothing under one that is not running
//   click    jump to its window here, as the taskbar does; with none here, start it here
//   middle   or Shift+click: always a new window
//   Ctrl     +click: a new window in a new throwaway workspace right below this one, gone once its windows
//            close (task 4a37f370, OpenPinInNewWorkspace)
//   right    its name, New window, Open file location, Unpin from taskbar
//
// Unpinning runs the item's own shell verb (see ShellTaskbarPins.Unpin); pinning has no such verb and stays
// on the taskbar. Either way the line follows the taskbar: the pin list's change counter is polled every
// few seconds.
public partial class FloatingBar
{
    // How big a pin is, after four rounds. The first cut was 16 DIP icons in 19 DIP cells, ten to a line.
    // "make them bigger, it's hard to focus on them" went to 22 in 28, two lines of five, and that was "too bad;
    // much smaller, and no gaps please", "as it was, just a bit larger": 18 in one tight line. Then, looking at
    // that line: "distribute evenly; two rows would be fine, don't cram into one", which spread his ten over two
    // even lines of five. Then, with the pins moved under Start: "i don't really like this distribution, also
    // sizes of those icons against start and search", and "b" from four mockups: the pins PACKED from the left
    // in 26 DIP cells, the same cells and 18 DIP size as Start and search beside them (PackedPinPanel), which
    // fits his ten on one line of a 273 DIP bar and wraps, still packed, when more do not fit.
    const double PinIconSize = 18, PinCellWidth = 26, PinHeight = 26;

    static readonly Brush PinHereMark = Frozen(0xC0, 0xFF, 0xFF, 0xFF);
    static readonly Brush PinElsewhereMark = Frozen(0x66, 0xFF, 0xFF, 0xFF);

    ITaskbarPins? pins;
    int pinsVersion = -1;
    IReadOnlyList<TaskbarPin> shownPins = [];
    readonly DispatcherTimer pinWatch = new() { Interval = TimeSpan.FromSeconds(3) };

    // Per pin (by ParsingName): its icon, never caching a miss, since a shell icon can arrive late (the
    // project's rule, learnt on window icons).
    readonly Dictionary<string, ImageSource> pinImages = [];

    // WHY A PIN'S ICON IS ASKED FOR OFF THE UI THREAD (task "Pin icon retry rebuilds every pin each 3 s").
    // ImageOf is the shell's IShellItemImageFactory.GetImage, a COM call that can wait on whatever the shell
    // has to load for that item. It used to run inside PinIcon, on the UI thread, and every 3 s tick that found
    // a pin still without an icon rebuilt EVERY pin button to retry it. A pin whose icon never resolves (a dead
    // target, a removed app) repeated that for the app's whole life.
    //
    // Now the line is drawn at once with an empty cell of the icon's size where the icon goes, the shell is
    // asked on a pool thread (AskPinImages), and the answer is set on that one pin's Image (TakePinImages). A
    // pin that answers nothing is asked again after a delay that doubles from PinImageFirstRetry up to
    // PinImageMaxRetry, never given up on: a pin's app can be installed or repaired later, and the project's rule
    // is that a miss which can turn into a hit is never cached for good. After its first miss such a pin shows
    // a letter tile, so it is not an invisible gap on the line.
    readonly HashSet<string> pinImagesAsked = [];
    readonly Dictionary<string, (DateTime Until, int Misses)> pinImageRetry = [];
    static readonly TimeSpan PinImageFirstRetry = TimeSpan.FromSeconds(3);
    static readonly TimeSpan PinImageMaxRetry = TimeSpan.FromMinutes(5);

    // Per pin (by ParsingName): the Image and the letter tile in its button, so an icon that arrives later is
    // set on its own button instead of rebuilding the line. Replaced with pinButtons on every rebuild.
    readonly Dictionary<string, (Image Image, UIElement Letter)> pinIcons = [];

    // Per window: its AppUserModelID, asked of the shell on a pool thread and never on the UI thread (see
    // AskAppIds). An ID, once found, is kept while the window is in the overview. "This window has none" is
    // believed for NoAppIdRecheck and then asked again, because an app can set its ID after its window
    // appears, and the project's rule is that a miss which can turn into a hit is never cached for good.
    readonly Dictionary<WindowHandle, string> windowAppIds = [];
    readonly Dictionary<WindowHandle, DateTime> noAppIdUntil = [];
    readonly HashSet<WindowHandle> appIdsAsked = [];
    static readonly TimeSpan NoAppIdRecheck = TimeSpan.FromSeconds(30);

    // A lookup this slow is written to the trace with its window, so the next stall names the app behind it.
    const long SlowAppIdMs = 100;

    // The pin buttons by ParsingName, with their markers, so a rebuild repaints markers without
    // recreating buttons.
    readonly Dictionary<string, (Button Button, Border Mark, UIElement Ring)> pinButtons = [];

    // The windows each pin has in the current workspace, from the last overview, for its click.
    Dictionary<string, IReadOnlyList<WindowHandle>> pinWindowsHere = [];

    // The pins with a window ANYWHERE, this workspace or another: what decides whether an editor's pin asks
    // its running copy for a new window or starts the app from nothing (OpenPin).
    HashSet<string> pinsWithAWindow = [];

    // Where the pins come from. Set by the composition root (ShellTaskbarPins); left unset, as every test but
    // the pin ones leaves it, there is no dock line.
    public ITaskbarPins? Pins
    {
        get => pins;
        init
        {
            pins = value;
            if (pins is null) return;
            WatchPinWidth();
            ReloadPins();
            pinWatch.Tick += (_, _) => ReloadPins();
            pinWatch.Start();
            Closed += (_, _) => pinWatch.Stop();
        }
    }

    // Re-reads the pins when the taskbar says they changed, and asks again for any icon that has not resolved
    // yet and whose retry delay has passed. Neither rebuilds the line for an icon: one that arrives is set on
    // its own button (TakePinImages).
    internal void ReloadPins()
    {
        if (pins is null) return;
        var version = pins.Version;
        if (version != pinsVersion)
        {
            pinsVersion = version;
            shownPins = pins.Read();
            // A changed pin list is a fresh start for every icon that was failing: a pin taken off and put back,
            // or an app reinstalled and re-pinned, is asked at once rather than after its old delay, and its
            // backoff starts again from the first step. The entries stay (due now, no misses), so the rebuild
            // below still draws such a pin's letter tile instead of an empty gap while it is asked again.
            var now = DateTime.UtcNow;
            pinImageRetry.Keys.ToList().ForEach(key => pinImageRetry[key] = (now, 0));
            if (ClickTrace.On)
                shownPins.ToList().ForEach(p => ClickTrace.Write($"pins: {p.Name} parsing={p.ParsingName} appId={p.AppId ?? "-"} target={p.TargetPath ?? "-"}"));
            BuildPinButtons();
        }
        AskPinImages();
    }

    void BuildPinButtons()
    {
        PinLine.Children.Clear();
        pinButtons.Clear();
        pinIcons.Clear();
        shownPins.ToList().ForEach(pin =>
        {
            var (button, mark, ring) = PinButton(pin);
            pinButtons[pin.ParsingName] = (button, mark, ring);
            PinLine.Children.Add(button);
        });
        PinLine.Visibility = shownPins.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        FitPinsToSeam();
        if (lastPinOverview is { } overview) PaintPins(overview);
    }

    // Docked across two screens, tells the pins' panel where the line between them crosses it, so no pin sits on
    // it (see PackedPinPanel); on one screen, that there is none. The line is the middle of the bar's content,
    // translated into the panel's own coordinates, because the panel sits inside the pinned row's caption cell
    // and does not start at the bar's edge. Called on every rebuild and whenever the panel's width changes;
    // the panel ignores a value it already has, so this cannot feed a layout loop.
    void FitPinsToSeam()
    {
        if (!AcrossSeam || BarContent.ActualWidth <= 0 || !PinLine.IsVisible)
        {
            PinLine.Seam = null;
            return;
        }
        PinLine.Seam = BarContent.TranslatePoint(new Point(BarContent.ActualWidth / 2, 0), PinLine).X;
    }

    void WatchPinWidth() => PinLine.SizeChanged += (_, e) => { if (e.WidthChanged) FitPinsToSeam(); };

    (Button, Border, UIElement) PinButton(TaskbarPin pin)
    {
        // The sound ring (FloatingBar.Activity.cs), shown while any of the pin's windows is making sound, so
        // a playing YouTube Music lights its pin wherever its window is.
        var ring = Ring(21);
        ring.Visibility = Visibility.Collapsed;
        var mark = new Border
        {
            Height = 2,
            CornerRadius = new CornerRadius(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 1.5),
            Visibility = Visibility.Collapsed,
        };
        var face = new Grid { Children = { PinIcon(pin), mark, ring } };
        var button = new Button
        {
            Content = face,
            Height = PinHeight,
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Template = ShellButtonTemplate,
            Focusable = false,
            ToolTip = pin.Name,
        };
        // Sized to the cell, so the marker sits at the bottom of the whole button rather than under the icon.
        face.Height = PinHeight;
        System.Windows.Automation.AutomationProperties.SetName(button, pin.Name);

        button.Click += (_, _) =>
        {
            MarkPressConsumed();
            // Ctrl+click: a new window in a throwaway workspace of its own, below this one (task 4a37f370,
            // OpenPinInNewWorkspace). A Ctrl press also arms the bar's Ctrl+drag, but a click that does not move
            // never starts it, so the Click still comes here.
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                OpenPinInNewWorkspace(pin);
            else
                OpenPin(pin, newWindow: Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        };
        // Middle-click: a new window, as on the taskbar. A middle-DRAG that starts on a pin moves the bar instead
        // and never gets here: the bar holds mouse capture for it, so the release goes to the bar, not the pin.
        button.MouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            OpenPin(pin, newWindow: true);
        };
        LazyMenu(button, menu => PinMenu(pin, menu)); // filled on the first right-click (FloatingBar.LazyMenus.cs)
        // At the icon size setting from the start, like Start and search beside it (see ScaleChromeIcons).
        ScaleAsIcon(button);
        return (button, mark, ring);
    }

    // The pin's icon from the cache, never from the shell: this runs inside a rebuild, on the UI thread. With no
    // icon yet, the Image stays empty at the icon's size, so the line lays out the same before and after the
    // icon arrives; the letter tile behind it shows only once the shell has answered nothing for this pin.
    UIElement PinIcon(TaskbarPin pin)
    {
        var image = new Image { Width = PinIconSize, Height = PinIconSize, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var known = pinImages.TryGetValue(pin.ParsingName, out var source);
        image.Source = source;
        var letter = PinLetter(pin);
        letter.Visibility = !known && pinImageRetry.ContainsKey(pin.ParsingName) ? Visibility.Visible : Visibility.Collapsed;
        pinIcons[pin.ParsingName] = (image, letter);
        return new Grid { Width = PinIconSize, Height = PinIconSize, IsHitTestVisible = false, Children = { letter, image } };
    }

    // A pin with no icon: the first letter of its name on a light tile, as a window with none gets on the rows
    // (Placeholder in FloatingBar.xaml.cs), at the pin's icon size.
    static Border PinLetter(TaskbarPin pin) => new()
    {
        Width = PinIconSize,
        Height = PinIconSize,
        CornerRadius = new CornerRadius(3),
        Background = PlaceholderBackground,
        Child = new TextBlock
        {
            Text = pin.Name.Trim() is { Length: > 0 } name ? name[..1].ToUpperInvariant() : "?",
            Foreground = PlaceholderForeground,
            FontSize = 10,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    // Asks the shell, on a pool thread, for every shown pin's icon that is not known, not already being asked,
    // and not waiting out its retry delay. Only raw pixels are made there: the ImageSource is built back on the
    // UI thread (TakePinImages), because a BitmapSource made on a pool thread gives that thread a Dispatcher and
    // a hidden window (see IconCache.AskShell).
    void AskPinImages()
    {
        if (pins is not { } shell) return;
        var ask = PinImagesToAsk(shownPins, pinImages.Keys.ToHashSet(), pinImagesAsked, pinImageRetry, DateTime.UtcNow);
        if (ask.Count == 0) return;
        ask.ToList().ForEach(p => pinImagesAsked.Add(p.ParsingName));
        Task.Run(() => ask.Select(pin =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                // 48 px: the bar draws a pin at 18 DIP and Petre's screens run at 150% and 200%, so 36 at most.
                // A throw is one pin's miss, not the batch's: the others still get their answers.
                // A fully transparent picture counts as a miss, as in IconCache.AskShell: a loading store app
                // answers one, and caching it would leave the pin blank for good.
                var image = Result.Try(() => shell.ImageOf(pin, 48)).Match(found => found, _ => Maybe<PinImage>.None)
                    .Where(found => !IconCache.IsBlank(found));
                return (Pin: pin, Image: image, Ms: clock.ElapsedMilliseconds);
            }).ToList())
            .ContinueWith(done => Dispatcher.BeginInvoke(() =>
                TakePinImages(ask, done.IsCompletedSuccessfully ? done.Result : [])), TaskScheduler.Default);
    }

    // Back on the UI thread. An icon goes into the cache and onto its own pin's Image, wherever that pin now is on
    // the line; a miss sets the pin's next ask further off and shows its letter tile. A pin left out of `answers`
    // (a faulted batch) is neither: it is asked again on the next tick.
    void TakePinImages(IReadOnlyList<TaskbarPin> asked, IReadOnlyList<(TaskbarPin Pin, Maybe<PinImage> Image, long Ms)> answers)
    {
        asked.ToList().ForEach(p => pinImagesAsked.Remove(p.ParsingName));
        var now = DateTime.UtcNow;
        answers.ToList().ForEach(answer =>
        {
            var key = answer.Pin.ParsingName;
            var shown = pinIcons.GetValueOrDefault(key);
            if (answer.Image.TryGetValue(out var pixels))
            {
                var source = ToImageSource(pixels);
                pinImages[key] = source;
                pinImageRetry.Remove(key);
                if (shown.Image is not null)
                {
                    shown.Image.Source = source;
                    shown.Letter.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                var misses = pinImageRetry.GetValueOrDefault(key).Misses + 1;
                pinImageRetry[key] = (now + PinImageRetryDelay(misses), misses);
                if (shown.Letter is not null) shown.Letter.Visibility = Visibility.Visible;
            }
            if (ClickTrace.On && (answer.Ms >= SlowAppIdMs || answer.Image.HasNoValue))
                ClickTrace.Write($"pins: icon of {answer.Pin.Name} took {answer.Ms}ms -> {(answer.Image.HasValue ? "found" : $"none, miss {pinImageRetry[key].Misses}")}");
        });
    }

    // How long a pin waits before its icon is asked again after `misses` misses in a row: 3 s, 6, 12, ... up
    // to 5 minutes, and then every 5 minutes for as long as it keeps missing. Pure, for the tests.
    internal static TimeSpan PinImageRetryDelay(int misses) =>
        TimeSpan.FromTicks(Math.Min(PinImageMaxRetry.Ticks, PinImageFirstRetry.Ticks << Math.Clamp(misses - 1, 0, 20)));

    // Which pins to ask the shell for an icon: not known, not already being asked, not waiting out a retry delay,
    // each once. Pure, so the tests can pin the policy down, as AppIdsToAsk does for the window ids.
    internal static IReadOnlyList<TaskbarPin> PinImagesToAsk(IEnumerable<TaskbarPin> pins, IReadOnlySet<string> known,
        IReadOnlySet<string> asked, IReadOnlyDictionary<string, (DateTime Until, int Misses)> retry, DateTime now) =>
        pins.DistinctBy(p => p.ParsingName)
            .Where(p => !known.Contains(p.ParsingName) && !asked.Contains(p.ParsingName)
                        && !(retry.TryGetValue(p.ParsingName, out var wait) && wait.Until > now))
            .ToList();

    static ImageSource ToImageSource(PinImage image) => IconCache.ToImageSource(image);

    ContextMenu PinMenu(TaskbarPin pin, ContextMenu? into = null)
    {
        var menu = into ?? new ContextMenu(); // `into`: the empty menu a lazy element already holds (FloatingBar.LazyMenus.cs)
        HoldFadeWhileOpen(menu);
        menu.Items.Add(new MenuItem { Header = pin.Name, IsEnabled = false, FontWeight = FontWeights.SemiBold });
        menu.Items.Add(new Separator());
        var open = new MenuItem { Header = "New window", Icon = MenuGlyph("✚") };
        open.Click += (_, _) => OpenPin(pin, newWindow: true);
        menu.Items.Add(open);
        var reveal = new MenuItem { Header = "Open file location", Icon = MenuGlyph("↗"), IsEnabled = !pin.IsInstalledApp || pin.TargetPath is not null };
        reveal.Click += (_, _) => Report(pins?.Reveal(pin) ?? Result.Success());
        menu.Items.Add(reveal);
        menu.Items.Add(new Separator());
        // Petre: "rightclick should have unpin option". No confirmation, as on the taskbar itself: a pin is put
        // back from the app's own taskbar button or from Start.
        var unpin = new MenuItem { Header = "Unpin from taskbar", Icon = MenuGlyph("✕") };
        unpin.Click += (_, _) =>
        {
            var outcome = pins?.Unpin(pin) ?? Result.Success();
            if (ClickTrace.On) ClickTrace.Write($"pins: unpin {pin.Name} ok={outcome.IsSuccess}{(outcome.IsFailure ? $" error={outcome.Error}" : "")}");
            // Re-read at once rather than at the next poll, so the pin leaves the line as the click lands.
            if (outcome.IsSuccess) ReloadPins();
            Report(outcome);
        };
        menu.Items.Add(unpin);
        return menu;
    }

    // The taskbar's click: its window here if it has one (the first, which is the one the row shows first),
    // otherwise a new one, which Windows opens on the desktop you are on, so it lands in this workspace.
    //
    // Except a browser, which always opens a new window. Petre: "when clicking on quicklaunch icons, don't
    // activate existing browser windows, open a new one immediately". A browser's windows are already on the
    // rows to jump to; what the pin is for is a fresh one. An installed web app (YouTube Music, Outlook) is
    // not a browser here even though it runs as one: its pin starts the app, never a browser window, so it
    // keeps the taskbar's jump-or-start.
    //
    // VS Code too. Petre: "clicking vscode doesn't open a new window, it minimizes the current vscode window":
    // the jump half of jump-or-start, on the window that already had focus, is the taskbar's minimize. Same
    // reasoning as the browser: its windows are on the rows, and the pin is for a fresh one. Then "i want it to
    // always open a new window", so VS Code is started with --new-window rather than as the shortcut stands: a
    // second start with no arguments opens a window only while VS Code's window.openWithoutArgumentsInNewWindow
    // says so (measured: with it at its default, a plain start and --new-window each opened one), and the flag
    // makes that independent of the setting.
    //
    // ...but only while VS Code has a window somewhere. Started with --new-window from NOTHING, VS Code opens
    // one empty window instead of the session it had: its -n means "force an empty window" on a first start
    // (electron-main/app.ts passes forceEmpty with it), so the windows it would have restored never come
    // back. That is what Petre lost when the flag arrived: "when closing all vscode windows with taskkill, it
    // used to offer me to restore them all, but not anymore, why not?" A bare start of a VS Code that is not
    // running restores every window it had, and the folder tier puts each one back in its workspace.
    void OpenPin(TaskbarPin pin, bool newWindow)
    {
        var here = pinWindowsHere.GetValueOrDefault(pin.ParsingName) ?? [];
        newWindow |= IsBrowser(pin) || IsEditor(pin);
        var arguments = IsEditor(pin) && pinsWithAWindow.Contains(pin.ParsingName) ? "--new-window" : null;
        var outcome = !newWindow && here.Count > 0
            ? manager.ToggleWindow(here[0], activator)
            : pins?.Launch(pin, arguments) ?? Result.Success();
        if (ClickTrace.On)
            ClickTrace.Write($"pins: open {pin.Name} newWindow={newWindow} here={here.Count} ok={outcome.IsSuccess}{(outcome.IsFailure ? $" error={outcome.Error}" : "")}");
        Report(outcome);
    }

    // CTRL+CLICK: THE PIN IN A WORKSPACE OF ITS OWN (Deskbar task 4a37f370). Petre: "clicking with a ctrl pressed
    // should open a new workspace under the current, temporary which goes after all windows are closed".
    //
    // WorkspaceManager.StartInNewWorkspace makes the workspace (right below this one, in its group, a throwaway that
    // goes once its last window closes or is renamed into a real one), switches into it, and then calls back here to
    // start the pin. Always a NEW window, whatever app it is: jumping to a window the app already has would leave the
    // new workspace empty. VS Code gets --new-window while it has a window somewhere, as OpenPin gives it.
    //
    // A new window usually opens on the desktop in front, which is the new workspace by then. But an app already
    // running may put it beside its other windows instead, and on a cold start placement memory or a rule may send it
    // to its usual workspace, so the app's first NEW window is also expected into the workspace (ExpectAppWindow: only
    // windows that appear after the start, only the first, for AppExpectationLifetime), which outranks both. It is
    // matched as the pin's marker matches windows (PinMatches), with the window's AppUserModelID asked of the shell on
    // the spot, since a window that just appeared is not in the cache yet.
    //
    // Except VS Code started cold: it is started bare then (see OpenPin), restores every window it had, and the folder
    // tier puts each back in its own workspace. Expecting one would pull a real project's window into the throwaway;
    // so none is, and the empty workspace goes when its grace is over.
    //
    // An app that keeps one window (it raises the one it has instead of opening another) opens nothing here; the empty
    // workspace then goes when its 30 s grace is over (WorkspaceManager.TaskWorkspace.cs, WHY A GRACE PERIOD).
    void OpenPinInNewWorkspace(TaskbarPin pin)
    {
        var running = pinsWithAWindow.Contains(pin.ParsingName);
        var arguments = IsEditor(pin) && running ? "--new-window" : null;
        var claimed = shownPins.Select(p => p.AppId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var outcome = manager.StartInNewWorkspace(pin.Name, workspaceId =>
        {
            var expectation = (running || !IsEditor(pin)) && pins is { } shell
                ? Maybe.From(manager.ExpectAppWindow($"{pin.Name} new window", w => PinMatches(pin, w, shell.AppIdOf(w.Handle), claimed), workspaceId))
                : Maybe<Guid>.None;
            return (pins?.Launch(pin, arguments) ?? Result.Success())
                .TapError(_ => expectation.Tap(manager.CancelExpectation));
        });
        if (ClickTrace.On)
            ClickTrace.Write($"pins: open {pin.Name} in a new workspace running={running} ok={outcome.IsSuccess}{(outcome.IsFailure ? $" error={outcome.Error}" : "")}");
        Report(outcome);
    }

    // A pin that starts a browser itself, by the exe it targets. Chromium and Firefox families; a shortcut to a
    // site or an installed web app has no browser exe of its own here (its TargetPath is null or not one of these).
    static readonly HashSet<string> BrowserExes = new(StringComparer.OrdinalIgnoreCase)
        { "msedge.exe", "chrome.exe", "firefox.exe", "brave.exe", "vivaldi.exe", "opera.exe", "launcher.exe" };

    // VS Code and its Insiders build, whose second start opens a new window rather than raising the old one.
    static readonly HashSet<string> EditorExes = new(StringComparer.OrdinalIgnoreCase) { "Code.exe", "Code - Insiders.exe" };

    internal static bool IsEditor(TaskbarPin pin) =>
        !pin.IsInstalledApp && pin.TargetPath is { } target && EditorExes.Contains(System.IO.Path.GetFileName(target));

    internal static bool IsBrowser(TaskbarPin pin) =>
        !pin.IsInstalledApp && pin.TargetPath is { } target && BrowserExes.Contains(System.IO.Path.GetFileName(target))
        // Opera's launcher.exe is generic, so it only counts inside an Opera folder.
        && (!System.IO.Path.GetFileName(target).Equals("launcher.exe", StringComparison.OrdinalIgnoreCase)
            || target.Contains("Opera", StringComparison.OrdinalIgnoreCase));

    Overview? lastPinOverview;

    // Every rebuild: which pins have a window in this workspace (the short bar), which only elsewhere (the
    // dot). "This workspace" is the current workspace or unnamed desktop, plus pinned windows, which are on
    // every desktop.
    void PaintPins(Overview overview)
    {
        lastPinOverview = overview;
        if (pins is null) return;

        var here = overview.Pinned
            .Concat(overview.Workspaces.Where(w => w.IsCurrent).SelectMany(w => w.Running))
            .Concat(overview.OtherDesktops.Where(d => d.IsCurrent).SelectMany(d => d.Windows))
            .Select(r => r.Window)
            .ToList();
        var hereHandles = here.Select(w => w.Handle).ToHashSet();
        var elsewhere = overview.Workspaces.Where(w => !w.IsCurrent).SelectMany(w => w.Running)
            .Concat(overview.OtherDesktops.Where(d => !d.IsCurrent).SelectMany(d => d.Windows))
            .Select(r => r.Window)
            .Where(w => !hereHandles.Contains(w.Handle))
            .ToList();

        // Every window in the overview, which is also every window the sound ring asks about (NoteActivity), so
        // the IDs are kept for exactly these: a closed window's entry goes, and a handle Windows reuses later
        // starts clean. Asked for even with no pins on the line, because the sound ring needs them too.
        var everyWindow = here.Concat(elsewhere).ToList();
        var present = everyWindow.Select(w => w.Handle).ToHashSet();
        windowAppIds.Keys.Where(h => !present.Contains(h)).ToList().ForEach(h => windowAppIds.Remove(h));
        noAppIdUntil.Keys.Where(h => !present.Contains(h)).ToList().ForEach(h => noAppIdUntil.Remove(h));
        AskAppIds(everyWindow);
        // App bookmark chips take the icon their app's window draws, from the ids and icons already known.
        TeachAppChips(everyWindow);
        if (shownPins.Count == 0) return;

        // The IDs some pin claims outright, so a window carrying one of them is never also claimed by a pin
        // through its exe path (a PWA runs as its browser's exe; see PinMatches).
        var claimed = shownPins.Select(p => p.AppId).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);

        pinWindowsHere = shownPins.ToDictionary(p => p.ParsingName,
            p => (IReadOnlyList<WindowHandle>)here.Where(w => PinMatches(p, w, AppIdOf(w), claimed)).Select(w => w.Handle).ToList());
        pinsWithAWindow = shownPins
            .Where(p => here.Concat(elsewhere).Any(w => PinMatches(p, w, AppIdOf(w), claimed)))
            .Select(p => p.ParsingName)
            .ToHashSet();

        shownPins.ToList().ForEach(pin =>
        {
            if (!pinButtons.TryGetValue(pin.ParsingName, out var shown)) return;
            var isHere = pinWindowsHere[pin.ParsingName].Count > 0;
            var isElsewhere = !isHere && elsewhere.Any(w => PinMatches(pin, w, AppIdOf(w), claimed));
            shown.Mark.Visibility = isHere || isElsewhere ? Visibility.Visible : Visibility.Collapsed;
            shown.Mark.Width = isHere ? 6 : 2;
            shown.Mark.Background = isHere ? PinHereMark : PinElsewhereMark;
            var loud = here.Concat(elsewhere).Any(w => sounding.Contains(w.Handle) && PinMatches(pin, w, AppIdOf(w), claimed));
            shown.Ring.Visibility = loud ? Visibility.Visible : Visibility.Collapsed;
        });
    }

    // From what AskAppIds has already learnt, never from the shell: this runs inside a rebuild, on the UI thread.
    string? AppIdOf(WindowInfo window) => windowAppIds.GetValueOrDefault(window.Handle);

    // Every AppUserModelID the bar has read for an open window, from the same cache. Quick find uses it to tell
    // that a PWA or a framed app is open, whose window belongs to the browser or to ApplicationFrameHost.
    // UI thread only, like the cache.
    public IReadOnlySet<string> OpenAppIds => windowAppIds.Values.ToHashSet(StringComparer.OrdinalIgnoreCase);

    // WHY THE LOOKUP LEFT THE UI THREAD. Petre: "see why the bar had a delay just now". The trace had a rebuild
    // of 4738ms with 4168ms of it in "pins", and fifteen like it in an hour, 4.3 to 5.6s each, the bar drawing
    // nothing while one ran. A stack-sampling trace of that rebuild put all of it in ShellTaskbarPins.AppIdOf,
    // WAITING rather than working: three calls of 464, 2064 and 1640ms, one from each place PaintPins asked,
    // because a window with no ID was not cached and so was asked again every time. The same lookup made from
    // another process took well under a millisecond a window, so which window answers slowly, and when, is
    // still unknown; the trace line in TakeAppIds exists to name it next time.
    //
    // So the shell is asked on a pool thread, at most once per window until it answers, and the answers come
    // back to the UI thread, which repaints the pins if any ID turned up. Until then PinMatches falls back to a
    // pin's exe, which can light a browser's pin for a web app's window for that moment.
    void AskAppIds(IReadOnlyList<WindowInfo> windows)
    {
        if (pins is not { } shell) return;
        var ask = AppIdsToAsk(windows.Select(w => w.Handle), windowAppIds, appIdsAsked, noAppIdUntil, DateTime.UtcNow);
        if (ask.Count == 0) return;
        ask.ToList().ForEach(h => appIdsAsked.Add(h));
        // The process names, for the trace line only, taken here so the pool thread touches nothing of the bar's.
        var names = windows.DistinctBy(w => w.Handle).ToDictionary(w => w.Handle, w => w.ProcessName);
        Task.Run(() => ask.Select(handle =>
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var id = shell.AppIdOf(handle);
                return (Handle: handle, Id: id, Ms: clock.ElapsedMilliseconds);
            }).ToList())
            .ContinueWith(done => Dispatcher.BeginInvoke(() =>
                TakeAppIds(ask, done.IsCompletedSuccessfully ? done.Result : [], names)), TaskScheduler.Default);
    }

    // Back on the UI thread. A faulted batch answers nothing, which leaves its windows to be asked again on the
    // next rebuild rather than marked as having no ID.
    void TakeAppIds(IReadOnlyList<WindowHandle> asked, IReadOnlyList<(WindowHandle Handle, string? Id, long Ms)> answers,
        IReadOnlyDictionary<WindowHandle, string> names)
    {
        asked.ToList().ForEach(h => appIdsAsked.Remove(h));
        // The ids some window already carried before this batch, for the bookmark redraw at the end.
        var knownBefore = OpenAppIds;
        var recheckAt = DateTime.UtcNow + NoAppIdRecheck;
        answers.Where(a => a.Id is null).ToList().ForEach(a => noAppIdUntil[a.Handle] = recheckAt);
        answers.Where(a => a.Id is not null).ToList().ForEach(a =>
        {
            windowAppIds[a.Handle] = a.Id!;
            noAppIdUntil.Remove(a.Handle);
        });
        if (ClickTrace.On)
            answers.Where(a => a.Ms >= SlowAppIdMs).ToList().ForEach(a =>
                ClickTrace.Write($"pins: app id of {a.Handle.Value:X}/{names.GetValueOrDefault(a.Handle) ?? "?"} took {a.Ms}ms -> {a.Id ?? "none"}"));
        if (answers.Any(a => a.Id is not null) && lastPinOverview is { } overview) PaintPins(overview);
        // An app's bookmark chip hides while a window carries its app id (BookmarkRunning), and the ids arrive here,
        // after the rebuild that asked for them. So the rows are redrawn, but only when an id is NEW (no window carried
        // it before this batch) and is some App bookmark's target: that is the only case in which a chip changes. Rebuild
        // has its own re-entrancy guard, and only windows with no id yet are asked again, so this cannot loop.
        if (HidesAnAppChip(answers.Select(a => a.Id), knownBefore, manager.State.Workspaces))
            Rebuild();
    }

    // Whether ids just read for windows newly hide an App bookmark's chip: an id no window carried before, equal (as
    // BookmarkRunning compares, ignoring case) to the target of an App bookmark in some workspace. Pure, for the tests.
    internal static bool HidesAnAppChip(IEnumerable<string?> answered, IReadOnlySet<string> knownBefore, IEnumerable<Workspace> workspaces)
    {
        var fresh = answered.OfType<string>().Where(id => !knownBefore.Contains(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return fresh.Count > 0
               && workspaces.Any(w => w.Bookmarks.Any(b => b.Kind == Core.Bookmarks.BookmarkKind.App && fresh.Contains(b.Target)));
    }

    // Which windows to ask the shell about: no ID known, not already being asked, and not told "none" within
    // the recheck window. Pure, so the tests can pin the policy down.
    internal static IReadOnlyList<WindowHandle> AppIdsToAsk(IEnumerable<WindowHandle> windows,
        IReadOnlyDictionary<WindowHandle, string> known, IReadOnlySet<WindowHandle> asked,
        IReadOnlyDictionary<WindowHandle, DateTime> noneUntil, DateTime now) =>
        windows.Distinct()
            .Where(h => !known.ContainsKey(h) && !asked.Contains(h)
                        && !(noneUntil.TryGetValue(h, out var until) && until > now))
            .ToList();

    // Whether a window is one of a pin's, the way the taskbar groups them: by AppUserModelID when both say
    // one, and otherwise by the exe the pin starts. The exe rule stands down for a window whose ID another pin
    // claims, because a Chromium PWA (YouTube Music, Outlook) runs as the browser's own exe and must light its
    // own pin, not the browser's.
    internal static bool PinMatches(TaskbarPin pin, WindowInfo window, string? windowAppId, IReadOnlySet<string> claimed)
    {
        if (pin.AppId is not null && windowAppId is not null)
            return string.Equals(pin.AppId, windowAppId, StringComparison.OrdinalIgnoreCase);
        if (pin.AppId is not null && pin.IsInstalledApp) return false;
        return pin.TargetPath is not null && window.ProcessPath is not null
            && string.Equals(pin.TargetPath, window.ProcessPath, StringComparison.OrdinalIgnoreCase)
            && (windowAppId is null || !claimed.Contains(windowAppId));
    }
}
