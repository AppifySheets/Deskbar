using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Imaging;
using Deskbar.Core.Rehydration;
using Deskbar.Core.Tasks;
using Deskbar.Windows.Monitoring;
using Deskbar.Windows.Shell;

namespace Deskbar.App;

// Small frozen ImageSources for the icon surfaces (floating bar, Manage rows), cached
// forever -- icons don't change while an app runs, and the cache is tiny. Frozen so rows
// on any thread can share them.
//
// Petre: "i also don't see an icon for whatsapp app". Root cause, and the reason this
// class grew a second lookup path: WhatsApp is a Store app whose WhatsApp.Root.exe is a
// launcher stub with NO embedded icon. Icon.ExtractAssociatedIcon does not FAIL on it --
// it quietly returns the generic Windows default -- so "extract from the exe, and fall
// back if that fails" could never have fixed it. There was nothing to fall back from.
//
// So the order is inverted: ASK THE WINDOW FIRST, and only ask the file if the window has
// nothing to say. A window's icon is what the taskbar itself draws, which is exactly the
// icon Petre expects to recognise.
public static class IconCache
{
    // WM_GETICON is answered by the owning process's UI thread, so this is capped rather
    // than left to block. 100ms is generous for a responsive app (these normally answer in
    // microseconds) and is only ever paid ONCE per window, because the result is cached
    // below whether it succeeded or not.
    const uint IconTimeoutMs = 100;

    // Keyed by (hwnd, exe path), not by hwnd alone: Windows recycles hwnds, and a recycled
    // handle belonging to a DIFFERENT app would otherwise inherit the previous window's
    // icon. Same app on a recycled handle shares an icon anyway, so the pair is exact
    // enough. This is the cache that matters for cost -- one entry means zero P/Invoke on
    // every subsequent rebuild, and the bar rebuilds on every window event.
    static readonly Dictionary<(nint Hwnd, string Path), ImageSource?> byWindow = [];
    // HICON -> bitmap. Every window of an app usually reports the SAME icon handle, so this
    // keeps one bitmap per icon rather than one per window.
    static readonly Dictionary<nint, ImageSource?> byIconHandle = [];
    // The exe fallback, unchanged from the original implementation.
    static readonly Dictionary<string, ImageSource?> byExePath = new(StringComparer.OrdinalIgnoreCase);
    // The byWindow entries that are the window's OWN icon (WM_GETICON or the window class's own), not a store app's
    // shell answer and not the provisional class or exe icon a window keeps after the probe deadline. Only these are
    // something an App bookmark chip should copy (OwnIconOf). Same keys as byWindow, so it grows exactly as that does.
    static readonly HashSet<(nint Hwnd, string Path)> ownKeys = [];
    // Which source drew each window's icon ("own", "hosted-app", "class", "exe" or "stock"), for the debug dump
    // (SourceOf). Report 33 came with a dump that named the window but could not say where its picture came from, so
    // the cause had to be argued from the screenshot's description. Same keys as byWindow, plus the windows still being
    // asked, whose provisional source can change from one probe to the next.
    static readonly Dictionary<(nint Hwnd, string Path), string> sources = [];

    // The shell, for a store app's icon (AskHostedApp). A seam for the tests, like the bar's pins.
    internal static ITaskbarPins Shell { get; set; } = new ShellTaskbarPins();

    // Answers from the pool thread, waiting for the bar's next lookup to take them: only these two concurrent
    // dictionaries are touched off the UI thread. The answer is kept as raw pixels, not as an ImageSource, and the
    // lookup on the UI thread makes the bitmap (see AskShell for why no WPF object is made on the pool thread).
    static readonly ConcurrentDictionary<(nint Hwnd, string Path), PinImage> hostedAnswers = [];
    static readonly ConcurrentDictionary<(nint Hwnd, string Path), byte> hostedAsking = [];

    // How many times a store app's window is asked for its app id before the ask gives up, 50 ms apart. A new frame
    // can appear a moment before its id does, so one read is not always enough.
    internal const int AppIdTries = 10;

    // Raised on a pool thread, when a store app's icon arrives. Handlers must get back to their own thread.
    internal static event Action? HostedIconArrived;

    // For roster ("not running") rows, which have an app but no window to ask.
    public static ImageSource? For(string? processPath) => FromExe(processPath);

    // How long an icon-less window keeps being re-asked before we accept that it has no icon
    // of its own, and how often it is asked within that period.
    //
    // Bounded by TIME, not by a count of attempts, and that distinction is the entire second
    // round of this bug. The count version gave up after 40 rebuilds on the reasoning that
    // "the bar rebuilds on every window event and at least every 5s, so a few dozen attempts
    // comfortably spans the second or two a freshly launched app needs". A rebuild count is
    // not a clock: the bar rebuilds on EVERY window event from ANY window, so on a busy
    // machine the budget can burn out in seconds, and on a quiet one 40 rebuilds is three
    // minutes. Either way it bore no relation to how long the PWA actually needed, and when
    // it ran out early the browser's placeholder was frozen in as the final answer -- which
    // is exactly what Petre saw: "Now it shows up as a edge icon, not YouTube music icon."
    //
    // The interval is what keeps this cheap. Probing costs up to five P/Invokes, three of
    // which are SendMessageTimeout, so it is rate-limited rather than run on every rebuild;
    // between probes the cached fallback is returned without touching Win32 at all.
    static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(1);
    static readonly TimeSpan ProbeDeadline = TimeSpan.FromMinutes(2);

    // First sighting and last probe, for windows that have not produced an icon of their own
    // yet. A success moves the entry into byWindow and removes it from here.
    static readonly Dictionary<(nint Hwnd, string Path), (DateTime FirstSeen, DateTime LastProbe)> probing = [];

    // True while some window is still being shown a placeholder. The floating bar watches this
    // to know whether to keep re-drawing: it has NO periodic rebuild of its own (it redraws on
    // window events only), so without something asking again, the one probe taken when a PWA
    // first appears -- while its icon is still blank -- would be the only one ever taken.
    public static bool HasPendingIcons => probing.Count > 0;

    // Asks every window still without an icon of its own again, exactly as a rebuild would (through For, so the
    // same once-a-second rate limit and two-minute deadline apply), and answers how many of them stopped being
    // pending: their own icon arrived, or the deadline made the provisional one final.
    //
    // For the bar's icon watch, which used to rebuild the whole bar on every tick while anything was pending and let
    // the rebuild do the asking. Petre: "language button needs to be clicked twice". For the two minutes after every
    // start, while some window that never draws an icon of its own sat out its deadline, the bar rebuilt once a
    // second, at 200 to 740 ms a time over RDP at 250%, and a click that landed in one waited behind it. Asked here,
    // the watch redraws only when there is something new to draw.
    public static int ProbePending() =>
        probing.Keys.ToList()
            .Select(key => { Lookup(new WindowHandle(key.Hwnd), key.Path.Length == 0 ? null : key.Path, mayProbe: true); return key; })
            .Count(key => !probing.ContainsKey(key));

    // The icon this window drew itself, once the bar has read it; null while it is still being asked, and for a window
    // whose picture came from anywhere else (a store app's shell answer, which is already what its bookmark chip shows,
    // or the exe icon a window is left with when it never answers). For App bookmark chips, which copy their app's
    // window (BookmarkIcons.Learn, task 99f335a6). Cache only: no Win32 call, so a rebuild can ask it for every window.
    internal static ImageSource? OwnIconOf(WindowHandle window, string? processPath)
    {
        var key = (window.Value, processPath ?? "");
        return ownKeys.Contains(key) ? byWindow.GetValueOrDefault(key) : null;
    }

    // Whether this window is still being asked for an icon of its own. For the tests.
    internal static bool IsPending(WindowHandle window, string? processPath) => probing.ContainsKey((window.Value, processPath ?? ""));

    // Where this window's icon on the bar came from, in words, for the debug dump: "own", "hosted-app", "class", "exe" or
    // "stock" (Windows' generic picture, when nothing else had one), "claude" for a Claude session's window, and whether
    // the window is still being asked for an icon of its own. Cache only: no Win32 call.
    internal static string SourceOf(WindowHandle window, string? processPath, string? title)
    {
        if (ClaudeIconFor(processPath, title) is not null) return "claude";
        var key = (window.Value, processPath ?? "");
        var source = sources.GetValueOrDefault(key) ?? "not drawn yet";
        return probing.ContainsKey(key) ? $"{source}, still asking the window for its own" : source;
    }

    // For live windows. Prefer this everywhere a WindowHandle is in hand.
    //
    // ASKS THE WINDOW ONLY ON FIRST SIGHT. Petre: "when activating a bar in deskbar, it takes a little while to
    // activate." The rebuild's cost ledger (FloatingBar.RebuildPhases.cs) put 71ms, 217ms and 226ms of three
    // draws in this lookup: the once-a-second re-probe of every window still without an icon of its own ran
    // from inside the draw, three SendMessageTimeouts of up to 100ms each per window, and a busy window paid
    // all three. The first probe stays here, so a new window's icon is drawn as soon as it appears; every
    // later one is the icon watch's (ProbePending, from the bar's 1s timer), which redraws only when an icon
    // arrives. A rebuild between probes gets the provisional icon without touching Win32 at all.
    //
    // THE TITLE is for one case only: a Windows Terminal window Deskbar opened on a Claude session gets Claude's icon,
    // not the terminal's (ClaudeStart.IsSessionWindow, task 0bd79d0e). It is checked on every call and never stored
    // under the window, because the window's title can change: a second tab opened in it takes the title, and the
    // window should then look like the terminal it has become. The terminal's own icon keeps its usual entry below, so
    // switching back and forth costs nothing either way.
    public static ImageSource? For(WindowHandle window, string? processPath, string? title) =>
        ClaudeIconFor(processPath, title)
        ?? Lookup(window, processPath, mayProbe: !probing.ContainsKey((window.Value, processPath ?? "")));

    // Claude's icon, read from the Claude Code CLI's own exe, when the window is a session's; null for every other window
    // and when no claude.exe can be found (an npm install has only a claude.cmd), which leaves the terminal's icon.
    //
    // From the installed exe rather than a copy in this repo: the mark is Anthropic's, and the exe is what the person
    // running these sessions already has. Measured on Petre's machine: %USERPROFILE%\.local\bin\claude.exe carries the
    // orange mark, 32x32.
    //
    // The manager's window gets the same mark in violet (task f171bca6, ManagerIcon), so it is told apart from the task
    // sessions at a glance on the bar and in quick find.
    static ImageSource? ClaudeIconFor(string? processPath, string? title) =>
        ClaudeStart.IsSessionWindow(processPath, title) && ClaudeExecutable() is { } exe
            ? ManagerSession.IsWindow(processPath, title) ? ManagerIcon(exe) : ClaudeIcon(exe)
            : null;

    // THE MANAGER'S ICON: Claude's own icon with every pixel's hue set to the manager line's violet (ManagerLook.Stripe,
    // #B48CFF), its lightness and saturation kept. Petre picked "violet icon" for "manager terminal window should have
    // a special icon". Measured on Petre's machine: claude.exe's 32x32 icon is an orange mark (E7724B at its centre) on
    // a near-black brown disc (120B05), so the mark turns violet and the disc a near-black violet, and the shape and
    // shading stay Claude's. Derived from the installed exe at run time for the reason ClaudeIcon gives (the mark is
    // Anthropic's; no copy of it lives in this repo). One bitmap per exe, kept with its misses as claudeIcons keeps them.
    static readonly Dictionary<string, ImageSource?> managerIcons = new(StringComparer.OrdinalIgnoreCase);

    static ImageSource? ManagerIcon(string exe)
    {
        if (managerIcons.TryGetValue(exe, out var hit)) return hit;
        var source = ClaudeIcon(exe) is BitmapSource claude ? InManagerViolet(claude) : null;
        managerIcons[exe] = source;
        return source;
    }

    // Sets every pixel's hue to the violet's, keeping its lightness and saturation (HSL). For a hue between blue and
    // magenta (240 to 300 degrees), HSL works out to this: the brightest channel stays as blue, the dimmest as green,
    // and red sits the violet's own fraction of the way from the dimmest to the brightest. #B48CFF has red 40 of the
    // 115 from green to blue. The sums are linear in the channels, so a premultiplied pixel comes out premultiplied.
    internal static BitmapSource InManagerViolet(BitmapSource source)
    {
        const double redShare = (0xB4 - 0x8C) / (double)(0xFF - 0x8C);
        var bgra = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);
        Enumerable.Range(0, pixels.Length / 4).Select(i => i * 4).ToList().ForEach(at =>
        {
            var high = Math.Max(pixels[at], Math.Max(pixels[at + 1], pixels[at + 2]));
            var low = Math.Min(pixels[at], Math.Min(pixels[at + 1], pixels[at + 2]));
            pixels[at] = high;                                                     // blue
            pixels[at + 1] = low;                                                  // green
            pixels[at + 2] = (byte)Math.Round(low + redShare * (high - low));      // red
        });
        var violet = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight, source.DpiX, source.DpiY, PixelFormats.Bgra32, null, pixels, stride);
        violet.Freeze();
        return violet;
    }

    // Where claude.exe is, or null. A seam for the tests, like Shell above: a CI runner has no Claude Code installed, so
    // a test points this at an exe it knows carries an icon.
    internal static Func<string?> ClaudeExecutable { get; set; } = ClaudeExe;

    // At the exe's own size (32x32), not FromExe's 16x16: this one stands in for a window's own icon, and those are kept
    // at their native size so WPF scales them DOWN to the bar's 20px (see Convert). One bitmap per exe path, so every
    // Claude window shares one instance and ArtworkKeyOf fingerprints it once.
    static readonly Dictionary<string, ImageSource?> claudeIcons = new(StringComparer.OrdinalIgnoreCase);

    static ImageSource? ClaudeIcon(string exe)
    {
        if (claudeIcons.TryGetValue(exe, out var hit)) return hit;
        ImageSource? source = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(exe);
            if (icon is not null)
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bitmap.Freeze();
                source = IsBlank(bitmap) ? null : bitmap;
            }
        }
        catch (Exception) { /* an exe that will not give up its icon: the terminal's icon stays */ }
        // A miss is kept as well, as FromExe keeps one: a file's icon does not arrive later.
        claudeIcons[exe] = source;
        return source;
    }

    // Where claude.exe is. A found path is kept for the session, since the CLI updates itself in place; a miss is asked
    // again a minute later rather than kept, because Claude Code can be installed while Deskbar runs ("never cache a
    // lookup failure that can succeed later"), and a minute keeps the PATH walk off every rebuild.
    static string? claudeExe;
    static DateTime claudeExeMissedAt = DateTime.MinValue;
    static readonly TimeSpan ClaudeExeRetry = TimeSpan.FromMinutes(1);

    static string? ClaudeExe()
    {
        if (claudeExe is not null) return claudeExe;
        if (DateTime.UtcNow - claudeExeMissedAt < ClaudeExeRetry) return null;
        // The same lookup the sessions use (Deskbar's PATH, then the registry's, then the native installer's folder), so
        // the icon and the program cannot disagree about which claude.exe is meant.
        claudeExe = Deskbar.Windows.Claude.ClaudeLocator.Find().GetValueOrDefault();
        if (claudeExe is null) claudeExeMissedAt = DateTime.UtcNow;
        return claudeExe;
    }

    static ImageSource? Lookup(WindowHandle window, string? processPath, bool mayProbe)
    {
        var key = (window.Value, processPath ?? "");
        if (byWindow.TryGetValue(key, out var hit)) return hit;

        // A store app's icon that the pool thread has already fetched. Free: no Win32 call, so it is not rate-limited.
        // The pool thread left raw pixels; the bitmap is made here, on the UI thread.
        if (hostedAnswers.TryRemove(key, out var pixels))
        {
            var hosted = ToImageSource(pixels);
            byWindow[key] = hosted;
            sources[key] = "hosted-app";
            probing.Remove(key);
            Trace(window, processPath, hosted, "hosted-app");
            return hosted;
        }

        var now = DateTime.UtcNow;
        var state = probing.TryGetValue(key, out var seen) ? seen : (FirstSeen: now, LastProbe: DateTime.MinValue);

        // Only the window's OWN icon is a final answer. The class icon and the exe icon are
        // both process-wide, so for any PWA they are the browser's -- correct-looking, and
        // wrong. Rate-limited: between probes we skip the three SendMessageTimeouts entirely.
        if (mayProbe && now - state.LastProbe >= ProbeInterval)
        {
            state = (state.FirstSeen, now);
            var own = FromOwn(window.Value);
            if (own is not null)
            {
                byWindow[key] = own;
                ownKeys.Add(key);
                sources[key] = "own";
                probing.Remove(key);
                Trace(window, processPath, own, "own");
                return own;
            }

            // A store app's frame has no icon of its own, and the icon of the app it hosts is just as final.
            AskHostedApp(key, window, processPath);
        }

        // Petre: "youtube music can't be seen in personal" -- it rendered as a blank
        // placeholder, on a window that answers WM_GETICON perfectly well. A probe taken while
        // it was showing that placeholder found IconBig = 0x17321537 and a class icon too, so
        // there was nothing wrong with the lookup. The bug was CACHING THE FAILURE.
        //
        // A window's icon arrives ASYNCHRONOUSLY: a freshly launched PWA answers WM_GETICON
        // with nothing until it has loaded. The first probe therefore lost, and storing that
        // null the same way a success is stored meant the window kept a placeholder for its
        // entire life. (A file's icon is static, which is why the exe cache below still caches
        // its misses -- the two cases are genuinely different.)
        //
        // ROUND 2, and the reason the round-1 fix above was not enough. Petre, on YouTube
        // Music: "I restarted YouTube music, and the icon is still missing... It doesn't have
        // a browser icon either. It has nothing." Measured against the live window: it answers
        // ICON_BIG with a perfectly valid handle whose bitmap is 32x32 and FULLY TRANSPARENT
        // while the PWA loads. So "answers with nothing" was wrong -- it answers with an EMPTY
        // ICON, not a zero handle. Convert succeeded, a blank bitmap was cached as a success,
        // and this retry path -- which only runs when the result is null -- never executed.
        // Hence: restarting the PWA reproduced it every time, and only restarting the app
        // (which empties these dictionaries) cleared it. Convert now rejects blank bitmaps,
        // which is what routes this class of window here at all.
        //
        // The exe icon is therefore PROVISIONAL, never final: it is shown so the row is not
        // empty while a PWA loads, but the window keeps being asked on every rebuild, and its
        // own icon replaces the placeholder the moment it exists. Caching the fallback the way
        // a real answer is cached is the same mistake one level up -- a browser-shaped icon
        // for a window that has its own, for the rest of the session.
        //
        // Bounded rather than unbounded, because re-probing forever would cost five P/Invokes
        // per icon-less window for the life of the session, and a HUNG app makes three of them
        // wait out the timeout. Two minutes of asking is far longer than any app takes to
        // publish an icon, and after it the answer really is "this window has no icon of its
        // own" -- so whatever the exe gave us (possibly null) becomes final.
        probing[key] = state;
        var (provisional, source) = Provisional(window.Value, processPath);
        sources[key] = source;
        if (now - state.FirstSeen >= ProbeDeadline)
        {
            byWindow[key] = provisional; // give up on the window, and stop paying for it
            probing.Remove(key);
            Trace(window, processPath, provisional, $"provisional-final ({source})");
        }
        return provisional;
    }

    // The picture a window without an icon of its own is drawn with, and which source gave it.
    //
    // Class icon before exe icon: both are process-wide, but the class one is what the taskbar itself would draw, and it
    // costs no message send. EXCEPT when the class icon is Windows' stock application icon (report 33). A class
    // registered with LoadIcon(NULL, IDI_APPLICATION) says nothing about its program: it is the generic window picture a
    // program gets when it names no icon of its own, and it beat the exe's real icon. Seen on a remote desktop shadow
    // window (mstsc's SrApiViewerAxContainerClass, "Controlling ... on localhost"): a grey frame around a blue rectangle
    // where mstsc's monitor was expected. Measured here too: Windows' own CoreWindow and MSCTFIME UI classes are
    // registered with exactly this icon. So such a class is passed over, and the stock picture is drawn only when the
    // exe has nothing either (an elevated process's window, whose path cannot be read), which is what the bar drew for
    // such a window before.
    static (ImageSource? Icon, string Source) Provisional(nint hwnd, string? processPath) =>
        FromClass(hwnd) is { } fromClass ? (fromClass, "class")
        : FromExe(processPath) is { } fromExe ? (fromExe, "exe")
        : (StockIcon(), "stock");

    // The window class's icon, or null when the class has none or has only the stock one. The class's small icon is
    // passed over with it: Windows makes a class's small icon from its big one when the class names no small icon
    // (measured: a class registered with only the stock big icon reports a small icon at a handle of its own), so its
    // handle cannot be told apart from a real small icon, while the big one can.
    static ImageSource? FromClass(nint hwnd) =>
        IsStockIcon(NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICON))
            ? null
            : FromSources(hwnd, ClassIconSources);

    // Windows' stock application icon (see NativeMethods.IDI_APPLICATION for why one handle names it in every process).
    // Loaded once: a shared system icon is never destroyed, so the handle stays good for the life of the session.
    static readonly nint stockIcon = NativeMethods.LoadIcon(nint.Zero, NativeMethods.IDI_APPLICATION);

    static bool IsStockIcon(nint hicon) => hicon != nint.Zero && hicon == stockIcon;

    static ImageSource? StockIcon() => stockIcon == nint.Zero ? null : Convert(stockIcon);

    // Which source answered, at what size, and with what fingerprint. Trace only, and written once per
    // window when its icon is settled.
    //
    // Here because #105 keeps being decided by facts about pictures that no amount of reading the code
    // produces: first that a PWA shares the browser's process, then -- from Petre, on the build that
    // grouped by pixels -- "now two edges don't carry the ordinal band", which means two windows of one
    // app resolved to two DIFFERENT pictures. This is the line that says which source each of them came
    // from and how big it was.
    static void Trace(WindowHandle window, string? processPath, ImageSource? icon, string source)
    {
        if (!ClickTrace.On) return;
        var size = icon is BitmapSource b ? $"{b.PixelWidth}x{b.PixelHeight} {b.Format}" : "none";
        var print = icon is BitmapSource bitmap ? Fingerprint(bitmap) ?? "?" : "-";
        ClickTrace.Write($"icon {window.Value:X} {System.IO.Path.GetFileName(processPath) ?? "?"} " +
                         $"source={source} {size} print={print}");
    }

    // A store app's window is hosted by ApplicationFrameHost, which answers no icon for the window and whose exe
    // icon is the host's, so every store app looked the same on the bar (measured on Settings and Calculator).
    // The shell knows the window's app, so it is asked for that app's icon instead. Its calls can block for
    // seconds (see the note above AskAppIds in FloatingBar.Pins.cs), so they run on a pool thread. The answer is
    // stored for the next lookup and raises HostedIconArrived, which wakes the bar at once instead of on its next probe.
    static void AskHostedApp((nint Hwnd, string Path) key, WindowHandle window, string? processPath)
    {
        if (!RosterIdentity.IsFrameHost(processPath)) return;
        if (hostedAsking.TryAdd(key, 0))
        {
            var shell = Shell;
            Task.Run(() =>
            {
                try
                {
                    if (AskShell(shell, window) is { } icon)
                    {
                        hostedAnswers[key] = icon;
                        HostedIconArrived?.Invoke();
                    }
                }
                catch (Exception) { /* no icon this time: the next probe asks again */ }
                finally { hostedAsking.TryRemove(key, out _); }
            });
        }
    }

    // On a pool thread. Touches nothing of this class's UI-thread caches, and makes NO WPF object: it answers the
    // shell's raw pixels, and Lookup turns them into a bitmap on the UI thread.
    //
    // It used to make the BitmapSource here (frozen, so it could cross threads). Freezing does not help with the
    // making: a BitmapSource is a Freezable, and a Freezable's constructor reads Dispatcher.CurrentDispatcher, which
    // on a thread that has none CREATES one, and a Dispatcher creates a hidden message window. So every pool thread
    // that ever built a store app's icon got a Dispatcher and a window of its own, kept for the thread's life and
    // paid for from the desktop heap. When that window could not be made, BitmapSource.Create threw, the catch in
    // AskHostedApp swallowed it, and the icon waited for the next probe a second later. Measured 2026-11-25 on the
    // hidden test desktop (Deskbar task 00054d43): "Win32Exception (8): Not enough memory resources are available"
    // from HwndWrapper..ctor <- Dispatcher.get_CurrentDispatcher <- Freezable..ctor <- BitmapSource.Create, in about
    // half the runs of IconCacheHostedAppTests, which then saw a second app id read or no HostedIconArrived at all.
    static PinImage? AskShell(ITaskbarPins shell, WindowHandle window)
    {
        string? appId = null;
        for (var attempt = 0; attempt < AppIdTries && appId is null; attempt++)
        {
            if (attempt > 0) Thread.Sleep(50);
            appId = shell.AppIdOf(window);
        }
        if (appId is null) return null;
        // A loading store app hands over a valid picture with every pixel transparent; that is not an answer yet.
        return shell.ImageOfApp(appId, 32).Where(image => !IsBlank(image)).GetValueOrDefault();
    }

    // IsBlank on the shell's raw pixels, so the pool thread can judge an answer without making a bitmap. The pixels
    // are premultiplied BGRA, so alpha is the 4th byte of each quad, as in the BitmapSource overload below.
    internal static bool IsBlank(PinImage image) =>
        Enumerable.Range(0, image.Pixels.Length / 4).All(i => image.Pixels[i * 4 + 3] == 0);

    // Moved here from FloatingBar.Pins.cs. Called on the UI thread only: a BitmapSource made on any other thread gives
    // that thread a Dispatcher and a hidden window (see AskShell).
    //
    // Every picture the shell hands over for an app (a pin, a bookmark chip, a media player, a store app's window)
    // comes through here, so this is where a light plate is lifted off it (LightPlate, task 61a62df7): Outlook's logo
    // came as artwork on an opaque white square and stood out as a white tile on the dark row. One place, so the same
    // app looks the same as a pin, a chip and a window. A logo without a light plate is drawn from its own pixels.
    internal static ImageSource ToImageSource(PinImage image)
    {
        var pixels = LightPlate.Lifted(image.Pixels, image.Width, image.Height);
        var source = BitmapSource.Create(image.Width, image.Height, 96, 96, PixelFormats.Pbgra32, null, pixels, image.Width * 4);
        source.Freeze();
        return source;
    }

    // THIS WINDOW's own icon, asked of the owning process. The only source specific to the
    // window rather than to its whole process, and therefore the only FINAL answer.
    // Lazily evaluated, so a window that answers ICON_BIG never pays for the other two.
    //
    // ICON_BIG is asked first on its own, because when it is Windows' stock application icon (report 33), ICON_SMALL2
    // is no answer either: Windows makes it from the big icon. Measured on a window whose big icon was set to the stock
    // one: ICON_BIG 0x1002B, ICON_SMALL 0, ICON_SMALL2 0x158318E9, a small copy of the stock picture at a handle of
    // its own, which the handle check cannot catch. ICON_SMALL is still asked: it is only ever what the app set itself.
    static ImageSource? FromOwn(nint hwnd)
    {
        var big = Ask(hwnd, NativeMethods.ICON_BIG); // usually 32px: scales DOWN to the bar's 20px, which is the sharp direction
        return IsStockIcon(big)
            ? FromSources(hwnd, [h => Ask(h, NativeMethods.ICON_SMALL)])
            : FromSources(hwnd,
            [
                _ => big,
                h => Ask(h, NativeMethods.ICON_SMALL2), // the one Windows synthesises for the window when the app set none
                h => Ask(h, NativeMethods.ICON_SMALL),
            ]);
    }

    // Registered on the window CLASS, so it is shared by every window of that class in the
    // process -- and that is exactly why it cannot be a final answer.
    //
    // Measured on Petre's machine, on one YouTube Music window, at the same instant:
    //   ICON_BIG   (the window's own)  avg R=251 G=33  B=77   the red YouTube Music mark
    //   GCLP_HICON (the class)         avg R=36  G=154 B=178  Microsoft Edge's blue
    //
    // Every Chromium PWA is a Chrome_WidgetWin_1 window in the browser's process, so the class
    // icon is ALWAYS the browser's. A window that has just been created answers WM_GETICON
    // with zero for a moment before it publishes its own icon, and in that moment this source
    // wins -- returning a perfectly valid, non-blank, WRONG icon. Cached as success, it stuck
    // for the life of the window: "same, edge icon, not changing for youtube music icon".
    static readonly IReadOnlyList<Func<nint, nint>> ClassIconSources =
    [
        hwnd => NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICON),
        hwnd => NativeMethods.GetClassLongPtr(hwnd, NativeMethods.GCLP_HICONSM),
    ];

    static ImageSource? FromSources(nint hwnd, IReadOnlyList<Func<nint, nint>> sources) =>
        sources
            .Select(ask => ask(hwnd))
            // The stock application icon is no answer from any source (report 33, see Provisional): a window that set it
            // as its own icon, or a class whose small icon is it, has named no icon of its own. Passed over, the window
            // is asked again until the probe deadline, like a window that answers nothing, and meanwhile is drawn with
            // its exe's icon.
            .Where(icon => icon != nint.Zero && !IsStockIcon(icon))
            .Select(Convert)
            .FirstOrDefault(source => source is not null);

    // Returns 0 both when the window has no such icon AND when the call timed out. The two
    // are deliberately not distinguished: either way we have no icon and should try the
    // next source.
    static nint Ask(nint hwnd, nint kind) =>
        NativeMethods.SendMessageTimeout(hwnd, NativeMethods.WM_GETICON, kind, nint.Zero,
            NativeMethods.SMTO_ABORTIFHUNG, IconTimeoutMs, out var icon) == nint.Zero
            ? nint.Zero
            : icon;

    // The HICON belongs to the WINDOW, not to us: no DestroyIcon here. CreateBitmapSource-
    // FromHIcon copies the pixels, so the bitmap outliving the window is fine.
    static ImageSource? Convert(nint hicon)
    {
        if (byIconHandle.TryGetValue(hicon, out var hit)) return hit;
        try
        {
            // FromEmptyOptions, unlike the exe path's fixed 16x16: window icons are usually
            // 32px and the bar draws at 20px, so keeping the native resolution and letting
            // WPF scale it down is sharper than forcing a 16px source back up to 20.
            var source = Imaging.CreateBitmapSourceFromHIcon(hicon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            source.Freeze();

            // A loading PWA hands out a valid handle to a FULLY TRANSPARENT icon (measured on
            // YouTube Music: 32x32, every pixel alpha 0). Rendering it produces an icon-shaped
            // hole, indistinguishable from a missing icon, and -- worse -- it used to be cached
            // as a success, so the real icon arriving a second later was never looked at.
            // Treated as "no icon yet" so the caller's re-probe loop keeps asking.
            if (IsBlank(source)) return null;

            byIconHandle[hicon] = source;
            return source;
        }
        // Neither an exception nor a blank result is cached, for the reason this file learned
        // the hard way: never cache a lookup failure that can succeed later. HICONs are
        // recycled by Windows, so a null stored here would also be inherited by whatever
        // unrelated icon lands on the same handle value next -- the same hazard byWindow
        // guards against by keying on (hwnd, path) rather than the hwnd alone.
        catch (Exception) { return null; } // an odd/stale HICON: fall through to the next source
    }

    // What the ordinal colour band groups by (#105, second visit): the ARTWORK, fingerprinted.
    //
    // The band's only job is telling apart windows that look identical, and every cheaper proxy for
    // "same app" has now been measured and found wrong on Petre's own machine:
    //
    //   * ProcessName. A Chromium PWA runs as the browser's exe, so YouTube Music counted as another
    //     Edge window. That was the original bug.
    //   * The command line's --app-id. Measured: YouTube Music's window belongs to pid 26364, THE SAME
    //     PROCESS as all ten ordinary Edge windows, because a PWA opened while the browser is running
    //     is hosted by the browser. A command line is per process, so there is no --app-id to find.
    //     This is why the first fix changed nothing that Petre could see.
    //   * The window's AppUserModelID, which is what the shell groups taskbar buttons by, and it does
    //     name the PWA exactly: `music.youtube.com-5929F88E_vezhnr0wkvrcy!App` against `MSEdge`. It
    //     also splits what must stay together -- his two automation Chromes report
    //     `Chrome.mcpchrome97bea9e.Default` and `Chrome.mcpchrome5adf218.Default`, two windows drawn
    //     with the same Chrome icon, sitting in one row, which is the exact pair the band exists for.
    //   * The HICON, or the cached ImageSource's identity. Same failure: those two Chromes are two
    //     processes with two icon handles holding identical pixels.
    //
    // So the pixels are the answer, because the pixels are the question. Two windows share a band
    // family when they are drawn the same, whatever the OS thinks they are.
    //
    // READ-ONLY against the caches: no probing, no bitmap creation, no side effects. A window whose
    // icon has not resolved yet answers null and the caller falls back to the exe path, which is what
    // it did before -- and by the next rebuild (there is one per window event) the icon is cached and
    // the band is right. Never negative-cached, for the reason this class exists: an icon arrives
    // asynchronously, and the first null is not the answer.
    //
    // The title, as For takes it: a Claude session's window is drawn with Claude's icon, so it groups with the other
    // Claude windows, by that picture, and not with the terminals it shares a process with.
    public static string? ArtworkKeyOf(WindowHandle window, string? processPath, string? title)
    {
        var drawn = ClaudeIconFor(processPath, title)
                    ?? (byWindow.TryGetValue((window.Value, processPath ?? ""), out var cached) ? cached : null);
        if (drawn is not BitmapSource bitmap)
            return null;

        if (fingerprints.TryGetValue(bitmap, out var known)) return known;

        var fingerprint = Fingerprint(bitmap);
        if (fingerprint is not null) fingerprints[bitmap] = fingerprint;
        return fingerprint;
    }

    // By REFERENCE, which is what the dictionary's default comparer gives for an ImageSource, and
    // that is exactly right here: byIconHandle already hands the same frozen instance to every window
    // sharing an icon handle, so this is one hash per distinct bitmap rather than one per window.
    static readonly Dictionary<BitmapSource, string> fingerprints = [];

    // Public for the tests, like IsBlank beside it and for the same reason: it is pure, and it is the
    // claim the whole band grouping rests on -- same picture, same key; different picture, different key.
    public static string? Fingerprint(BitmapSource source)
    {
        try
        {
            var bgra = source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
            var stride = bgra.PixelWidth * 4;
            var pixels = new byte[stride * bgra.PixelHeight];
            bgra.CopyPixels(pixels, stride, 0);
            // Truncated to eight bytes: this only ever separates the handful of icons on one bar, and
            // a collision would merely put two apps in one band family, which is what the old
            // ProcessName rule did to everything.
            return System.Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(pixels), 0, 8);
        }
        catch (Exception)
        {
            // A bitmap that will not give up its pixels is one fewer fact, not a crash: the caller
            // falls back to the exe path.
            return null;
        }
    }

    // True when every pixel is fully transparent. Public for the tests: it is the one piece of
    // this class that is pure, and it is the piece the YouTube Music bug turned on.
    public static bool IsBlank(BitmapSource source)
    {
        var bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var stride = bgra.PixelWidth * 4;
        var pixels = new byte[stride * bgra.PixelHeight];
        bgra.CopyPixels(pixels, stride, 0);
        // Alpha is the 4th byte of each BGRA quad; one visible pixel is enough to be a real icon.
        for (var i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 0) return false;
        return true;
    }

    static ImageSource? FromExe(string? processPath)
    {
        if (processPath is null) return null;
        if (byExePath.TryGetValue(processPath, out var hit)) return hit;
        ImageSource? source = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(processPath);
            if (icon is not null)
            {
                source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(16, 16));
                source.Freeze();
            }
        }
        catch (Exception) { /* missing/odd exe: a row without an icon beats no row */ }
        byExePath[processPath] = source;
        return source;
    }
}
