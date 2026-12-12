using System.Collections.Concurrent;
using System.Reactive;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Security.Cryptography;
using System.Windows.Automation;
using Deskbar.Core.Browsers;
using Deskbar.Core.Domain;
using Deskbar.Windows.Shell;

namespace Deskbar.App;

// HOW MANY TABS A BROWSER WINDOW HOLDS, and whether one of them is playing sound, for the bar's stacked-card
// mark (Petre: "let's include tab counts in browsers in their icons", then "c") and for telling which of a
// browser's windows the sound comes from.
//
// Read from the browser's own tab strip through UI Automation, measured on his machine first:
//
//   * 10 to 50 ms a window, on every desktop, by window handle (AutomationElement.FromHandle; the root's
//     children only list the current desktop's windows).
//   * Counting every TabItem is WRONG: YouTube Music's window has no tab strip and came back with 5, which
//     were tab controls inside the page ("UP NEXT", "LYRICS"...). So a TabItem counts only when no
//     Document lies between it and the window. With that, his Edge windows read 5, 1 and 2, and the one
//     whose title said "and 1 more page" read 2. An installed web app reads 0.
//
// VS CODE TOO (Petre: "can you also include vscode tab counts?"). Electron, so the same UI Automation, but its
// editor tabs live INSIDE its page, which the browser rule above skips by design, and the page has other
// TabItems as well. Measured on his windows:
//
//   Explorer (Ctrl+Shift+E)        class='action-item icon checked'   <- the activity bar's view switchers
//   Caption position redesign      class='tab tab-actions-right ... active selected'   <- an editor tab
//
// So for VS Code a TabItem counts when its class has the word "tab". And its tree is built lazily: the FIRST
// query of a window found no TabItems at all, the second (seconds later) found them, because Chromium only
// builds the web content's accessibility tree once something asks. A VS Code reading of 0 is therefore taken
// as "not ready" rather than as zero, and the window is simply read again on the next pass.
//
// Never on the UI thread: a browser busy enough to answer slowly must not stall the bar. One background
// worker reads windows as the bar asks for them (Watch) when a window's title changed, and otherwise only every
// Stale (30 s) as a backstop; quick find opening (Refresh) asks for anything older than Fresh (4 s). Changed fires
// only when a reading differs from the last one.
//
// WHY NOT EVERY FEW SECONDS (Petre, 2026-12-12: "why cpu is used?", then "re-read tabs on title change"). Watch
// runs on every bar rebuild, and with a 4 s rule it re-read all 22 of his VS Code windows and his browsers about
// five times a second between them: the largest native cost in a 30 s dotnet-trace of an idle Deskbar, and each
// walk also costs CPU inside VS Code and the browser, which build their accessibility trees to answer. A title
// change is what most tab changes look like from outside: switching tabs, opening a page, a VS Code editor
// opening. What it misses is a tab opened or closed in the background, and sound starting or stopping in any tab,
// which leaves the title alone. Counts are caught by the Stale backstop, half a minute late. Sound cannot wait that
// long: the ring picks which of a browser's windows is sounding by its reading's PlayingAudio, so a stale reading
// would ring the wrong window. So the windows of a process that is making sound now keep the Fresh cadence; this
// costs reads only while something plays.
//
// THE ACTIVE TAB'S FAVICON (Petre, 2026-12-01: "instead of edge and chrome icons, show the favicon of the tab that's
// currently active"). The same pass reads the window's address bar, Chromium's "OmniboxViewViews" Edit, whose value is
// the shown page's URL: measured at 18 to 73 ms a window for the whole pass, on every desktop. The URL is looked up in
// the browser's own favicon store (BrowserFavicons, no network), and Favicon names the icon found, by a hash of its
// PNG, so that two windows on one site share it and a reading changes only when the icon does. Null means "draw the
// browser's own icon": a web app (no address bar), an internal page (edge://newtab), or a site the store has no icon
// for yet.
public sealed record TabInfo(int Count, bool PlayingAudio, string? Favicon = null);

public interface IBrowserTabs
{
    // The last reading for a window, or null before the first one.
    TabInfo? Of(WindowHandle window);

    // The windows the bar is showing: browsers among them are read if stale, and windows no longer listed
    // are forgotten. `audible` holds the processes making sound now (AudioActivity.Playing): their windows go
    // stale after Fresh rather than Stale, because the sound ring picks a browser's window by its reading.
    void Watch(IReadOnlyList<WindowInfo> windows, IReadOnlySet<int>? audible = null);

    // Fires when a COUNT or the audio mark changes, which is what the bar draws. A tab's title changing does
    // not fire it: page titles change all the time and the bar would rebuild for nothing.
    IObservable<Unit> Changed { get; }

    // QUICK FIND (docs/superpowers/specs/2026-11-04-quick-find-design.md): each tab's title, in tab strip
    // order, cleaned by TabTitle. Empty before the first reading. Read from the last background reading and
    // never on the caller's thread: a full pass over Petre's 25 windows took 4.9 s
    // (docs/superpowers/notes/2026-11-04-quick-find-probes.md).
    IReadOnlyList<string> NamesOf(WindowHandle window);

    // Quick find opening: read these windows again if stale, like Watch, but forget nothing. Watch's list is
    // the bar's, and quick find must not make the bar lose readings for windows it is not showing.
    void Refresh(IReadOnlyList<WindowInfo> windows);

    // Quick find's Enter on a tab: make that tab the window's selected one. On a pool thread, never the
    // caller's, like every other UI Automation call here. `code` says the window is VS Code, whose editor tabs
    // are found by their class rather than by the browser rule.
    Task<CSharpFunctionalExtensions.Result> Select(WindowHandle window, bool code, int index, string title);

    // The PNG behind a reading's Favicon key, or null once no window shows it any more.
    byte[]? FaviconPng(string key);
}

public sealed class BrowserTabs : IBrowserTabs, IDisposable
{
    // Process names of the browsers whose tab strips are read. An installed web app runs as one of these
    // too, and reads 0 tabs, which is how the bar tells it from a browser window.
    static readonly HashSet<string> Browsers = new(StringComparer.OrdinalIgnoreCase)
        { "msedge", "chrome", "brave", "vivaldi", "opera", "firefox" };

    // How old a reading may be when quick find opens (Refresh), and how soon a read that came back with nothing
    // (a VS Code tree not built yet, a window not answering) is tried again.
    static readonly TimeSpan Fresh = TimeSpan.FromSeconds(4);

    // How old a reading may be on the bar's own passes (Watch) while the window's title stays the same: a backstop
    // for tab changes that leave the title alone. See the header for why this is not Fresh.
    static readonly TimeSpan Stale = TimeSpan.FromSeconds(30);

    readonly ConcurrentDictionary<WindowHandle, TabInfo> readings = new();
    readonly ConcurrentDictionary<WindowHandle, IReadOnlyList<string>> names = new();
    readonly ConcurrentDictionary<WindowHandle, (string Title, DateTime At)> lastRead = new();
    readonly ConcurrentDictionary<WindowHandle, byte> queued = new();
    readonly BlockingCollection<(WindowHandle Window, bool Code, string Process)> queue = new();

    // Favicons: the PNGs by key, and per window the address bar text last settled and its key, so an unchanged address
    // is not looked up again on every pass. A miss is not settled at once (a page's icon reaches the store a few
    // seconds after the page opens), so it asks again, on the next pass and by retry below; once the retries are spent
    // it is settled as null, the browser's icon, so a page that never has a favicon stops costing lookups.
    readonly ConcurrentDictionary<string, byte[]> favicons = new();
    readonly ConcurrentDictionary<WindowHandle, (string Address, string? Key)> found = new();
    readonly ConcurrentDictionary<WindowHandle, (string Address, int Tries)> retries = new();

    // A window showing a web page whose icon is not in the store yet is read again this often, this many times:
    // Chromium writes its favicon store about every ten seconds, so half a minute covers a new page and then stops.
    static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(5);
    const int MaxRetries = 6;
    readonly Subject<Unit> changed = new();
    readonly Thread worker;

    public BrowserTabs()
    {
        worker = new Thread(Work) { IsBackground = true, Name = "Deskbar tab counts" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }

    public static bool IsBrowser(WindowInfo window) => Browsers.Contains(window.ProcessName);

    static bool IsCode(WindowInfo window) => window.ProcessName.Equals("Code", StringComparison.OrdinalIgnoreCase);

    // Every app whose tabs are counted: the browsers, and VS Code.
    static bool HasTabs(WindowInfo window) => IsBrowser(window) || IsCode(window);

    public TabInfo? Of(WindowHandle window) => readings.TryGetValue(window, out var info) ? info : null;

    public IObservable<Unit> Changed => changed.AsObservable();

    public IReadOnlyList<string> NamesOf(WindowHandle window) => names.TryGetValue(window, out var found) ? found : [];

    public void Watch(IReadOnlyList<WindowInfo> windows, IReadOnlySet<int>? audible = null)
    {
        var listed = windows.Select(w => w.Handle).ToHashSet();
        readings.Keys.Where(h => !listed.Contains(h)).ToList().ForEach(h =>
        {
            readings.TryRemove(h, out _);
            names.TryRemove(h, out _);
            lastRead.TryRemove(h, out _);
            found.TryRemove(h, out _);
            retries.TryRemove(h, out _);
            traced.TryRemove(h, out _);
        });
        Queue(windows, w => audible?.Contains(w.ProcessId) == true ? Fresh : Stale);
    }

    public void Refresh(IReadOnlyList<WindowInfo> windows) => Queue(windows, _ => Fresh);

    // Queues each window with tabs that was never read, whose title changed since its last read, or whose last read
    // is older than `maxAge` says for that window.
    void Queue(IReadOnlyList<WindowInfo> windows, Func<WindowInfo, TimeSpan> maxAge)
    {
        var now = DateTime.UtcNow;
        windows.Where(HasTabs)
            .Where(w => !lastRead.TryGetValue(w.Handle, out var last) || last.Title != w.Title || now - last.At > maxAge(w))
            .Where(w => queued.TryAdd(w.Handle, 0))
            .ToList()
            .ForEach(w =>
            {
                lastRead[w.Handle] = (w.Title, now);
                queue.Add((w.Handle, IsCode(w), w.ProcessName));
            });
    }

    public byte[]? FaviconPng(string key) => favicons.TryGetValue(key, out var png) ? png : null;

    void Work()
    {
        foreach (var (window, code, process) in queue.GetConsumingEnumerable())
        {
            queued.TryRemove(window, out _);
            TabInfo reading;
            IReadOnlyList<string> titles;
            if (code)
            {
                if (ReadCode(window) is not var (info, codeTitles)) { Soon(window); continue; }
                (reading, titles) = (info, codeTitles);
            }
            else
            {
                if (Read(window) is not var (info, tabTitles, address)) { Soon(window); continue; }
                var before = readings.TryGetValue(window, out var last) ? last.Favicon : null;
                string? favicon;
                // Nothing in the favicon path may end this thread (and with it the process): the tab count and the
                // audio mark still stand, and the window keeps the icon it had.
                try { favicon = FaviconOf(window, process, address, before); }
                catch (Exception e)
                {
                    favicon = before;
                    if (ClickTrace.On) ClickTrace.Write($"favicon: {window.Value:X} failed: {e.GetType().Name} {e.Message}");
                }
                (reading, titles) = (info with { Favicon = favicon }, tabTitles);
            }
            // Titles are kept on every reading; only a change the bar draws fires Changed (see the interface).
            names[window] = titles;
            if (readings.TryGetValue(window, out var previous) && previous == reading) continue;
            readings[window] = reading;
            if (previous?.Favicon is { } dropped && dropped != reading.Favicon) LetGo(dropped);
            changed.OnNext(Unit.Default);
        }
    }

    // A read that came back with nothing is due again after Fresh rather than Stale: a VS Code window's first read
    // usually finds no tree yet (see the header), and waiting half a minute for its count would look broken. It is
    // done by back-dating the window's last read, so the next Watch after Fresh queues it again.
    void Soon(WindowHandle window)
    {
        if (lastRead.TryGetValue(window, out var last))
            lastRead.TryUpdate(window, (last.Title, DateTime.UtcNow - Stale + Fresh), last);
    }

    // The favicon key for what the window's address bar says, given the key it had. See the header for what null means.
    string? FaviconOf(WindowHandle window, string process, Omnibox? address, string? before)
    {
        // No address bar: a web app, or a browser whose bar is not Chromium's. Its own icon is the right one.
        if (address is null || !BrowserFavicons.Knows(process)) return Forget(window);
        // The bar is being typed in, so its text is not the page: keep whatever was shown.
        if (address.Focused) return before;
        if (found.TryGetValue(window, out var known) && known.Address == address.Text) return known.Key;
        if (TabAddress.Parse(address.Text) is not { HasValue: true } page) return Forget(window);

        var answer = BrowserFavicons.Find(BrowserFavicons.StoresOf(process), page.Value);
        if (answer.IsSuccess && answer.Value.HasValue)
        {
            var key = Convert.ToHexString(SHA1.HashData(answer.Value.Value))[..16];
            favicons[key] = answer.Value.Value;
            found[window] = (address.Text, key);
            retries.TryRemove(window, out _);
            Trace(window, address.Text, key);
            return key;
        }

        // Not there yet, or the store could not be read this time: the browser's own icon meanwhile, never the last
        // site's, and ask again shortly, a few times. Once those are spent, the miss is settled for this address.
        Trace(window, address.Text, answer.IsFailure ? $"unread ({answer.Error})" : "none yet");
        if (!RetryLater(window, process, address.Text)) found[window] = (address.Text, null);
        else found.TryRemove(window, out _);
        return null;
    }

    // The address bar's text, or null when it cannot be read this time. Kept apart from the tab count's reading, so a
    // bar that goes away mid-read costs only the favicon.
    static Omnibox? OmniboxOf(AutomationElement edit)
    {
        try
        {
            return edit.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                ? new Omnibox(((ValuePattern)pattern).Current.Value ?? "", edit.Current.HasKeyboardFocus)
                : null;
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            return null;
        }
    }

    // A favicon no window shows any more is let go; the bar keeps its own decoded copy for as long as it needs it. Only
    // ever on this worker, after the reading that replaced it, so a key is never dropped between its PNG being stored
    // and the reading that names it. A closed window's last key is not let go: a few KB each, bounded by how many
    // distinct icons closed windows were showing.
    void LetGo(string key)
    {
        if (!readings.Values.Any(r => r.Favicon == key)) favicons.TryRemove(key, out _);
    }

    string? Forget(WindowHandle window)
    {
        found.TryRemove(window, out _);
        return null;
    }

    // False once this address has had all its retries.
    bool RetryLater(WindowHandle window, string process, string address)
    {
        var tries = retries.TryGetValue(window, out var last) && last.Address == address ? last.Tries + 1 : 1;
        retries[window] = (address, tries);
        if (tries > MaxRetries) return false;
        Observable.Timer(RetryAfter).Subscribe(_ =>
        {
            if (queue.IsAddingCompleted || !readings.ContainsKey(window) || !queued.TryAdd(window, 0)) return;
            try { queue.Add((window, false, process)); }
            catch (InvalidOperationException) { } // the app is closing
        });
        return true;
    }

    // One line per change of a window's favicon, with the trace switch on (ClickTrace's file): the address and what
    // the store answered, which is the whole story of an icon that did not turn up.
    void Trace(WindowHandle window, string address, string answer)
    {
        if (!ClickTrace.On) return;
        var line = $"{address} -> {answer}";
        if (traced.TryGetValue(window, out var last) && last == line) return;
        traced[window] = line;
        ClickTrace.Write($"favicon: {window.Value:X} {line}");
    }

    readonly ConcurrentDictionary<WindowHandle, string> traced = new();

    // A browser window's address bar: its text, and whether it has the keyboard (being typed in).
    internal sealed record Omnibox(string Text, bool Focused);

    // Chromium's own address bar control, the same class in Edge and Chrome (measured).
    const string OmniboxClass = "OmniboxViewViews";

    // The browser's own tabs: TabItems with no Document between them and the window. A tab whose name says it
    // is playing audio marks the window as the sound's source. Chromium appends this to the tab's accessible
    // name ("... - Audio playing"); "muted" is the tab that would play but has been silenced.
    //
    // The address bar comes from the same walk of the tree (one FindAll for both), so reading it costs nothing extra.
    internal static (TabInfo Info, IReadOnlyList<string> Titles, Omnibox? Address)? Read(WindowHandle window)
    {
        try
        {
            var root = AutomationElement.FromHandle(window.Value);
            var walker = TreeWalker.ControlViewWalker;
            var wanted = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
                new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                    new PropertyCondition(AutomationElement.ClassNameProperty, OmniboxClass)));
            var elements = root.FindAll(TreeScope.Descendants, wanted).Cast<AutomationElement>().ToList();
            var tabNames = elements
                .Where(e => e.Current.ControlType == ControlType.TabItem)
                .Where(tab => !InsidePage(tab, root, walker))
                .Select(tab => tab.Current.Name)
                .ToList();
            var address = elements.Where(e => e.Current.ControlType == ControlType.Edit).Select(OmniboxOf).FirstOrDefault(a => a is not null);
            var playing = tabNames.Any(PlaysAudio);
            return (new TabInfo(tabNames.Count, playing), tabNames.Select(TabTitle).ToList(), address);
        }
        catch
        {
            // A window that went away mid-read, or one that will not answer: no reading, and the last one stands.
            return null;
        }
    }

    // VS Code's editor tabs: TabItems whose class has the word "tab", in every editor group. None at all means
    // its accessibility tree has not been built yet (see the header), so there is no reading rather than a 0.
    internal static (TabInfo Info, IReadOnlyList<string> Titles)? ReadCode(WindowHandle window)
    {
        try
        {
            var tabNames = AutomationElement.FromHandle(window.Value)
                .FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem))
                .Cast<AutomationElement>()
                .Where(tab => IsEditorTab(tab.Current.ClassName))
                .Select(tab => tab.Current.Name)
                .ToList();
            return tabNames.Count > 0 ? (new TabInfo(tabNames.Count, false), tabNames.Select(TabTitle).ToList()) : null;
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsEditorTab(string className) =>
        className.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("tab");

    // SELECTING A TAB from outside the browser. Measured on Petre's machine before this was written
    // (docs/superpowers/notes/2026-11-04-quick-find-probes.md): SelectionItemPattern.Select() switches Edge and
    // VS Code to the tab in 23 to 36 ms, with the window on another desktop and while minimised.
    //
    // The tab is re-found at the index it was listed under, and its title checked: tabs move and close between
    // the background reading and Enter. When the index no longer holds that title, the strip is searched for
    // it once, so a tab that moved is still found; when no tab has it, nothing is selected and the window
    // stays on whatever tab it shows.
    public Task<CSharpFunctionalExtensions.Result> Select(WindowHandle window, bool code, int index, string title) =>
        Task.Run(() => SelectNow(window, code, index, title));

    static CSharpFunctionalExtensions.Result SelectNow(WindowHandle window, bool code, int index, string title)
    {
        try
        {
            var root = AutomationElement.FromHandle(window.Value);
            var walker = TreeWalker.ControlViewWalker;
            var tabs = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem))
                .Cast<AutomationElement>()
                .Where(tab => code ? IsEditorTab(tab.Current.ClassName) : !InsidePage(tab, root, walker))
                .ToList();
            var target = index < tabs.Count && SameTab(title, tabs[index].Current.Name)
                ? tabs[index]
                : tabs.FirstOrDefault(tab => SameTab(title, tab.Current.Name));
            if (target is null) return CSharpFunctionalExtensions.Result.Failure($"No tab titled \"{title}\" any more.");
            if (!target.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern))
                return CSharpFunctionalExtensions.Result.Failure($"The tab \"{title}\" cannot be selected from outside.");
            ((SelectionItemPattern)pattern).Select();
            return CSharpFunctionalExtensions.Result.Success();
        }
        catch (Exception e)
        {
            // A window that closed mid-way, or one that will not answer: the window is still where Enter took
            // Petre, only on its old tab.
            return CSharpFunctionalExtensions.Result.Failure($"Selecting \"{title}\" failed: {e.Message}");
        }
    }

    internal static bool SameTab(string listedTitle, string accessibleName) => TabTitle(accessibleName) == listedTitle;

    // A tab's title as Petre would type it: its accessible name without what the app appends. Measured on his
    // machine (docs/superpowers/notes/2026-11-04-quick-find-probes.md):
    //
    //   Edge     "Microsoft Partner - Sleeping", "New tab - Discarded", "... - Part of tab group Store",
    //            and "... - Audio playing" / "... - Audio muted" (the PlaysAudio marks below)
    //   VS Code  "Running apps quick find, Editor Group 1"
    //
    // Stripped repeatedly, because Edge can stack two ("... - Audio playing - Sleeping" would read as one
    // state after another). Only ever a whole trailing " - <state>" or ", Editor Group N", so a page titled
    // "Sleeping bags" is left alone.
    internal static string TabTitle(string accessibleName)
    {
        var title = accessibleName.Trim();
        for (var stripped = Strip(title); stripped != title; stripped = Strip(title)) title = stripped;
        return title;
    }

    static readonly System.Text.RegularExpressions.Regex AppendedState = new(
        @"(\s-\s(Audio playing|Audio muted|Sleeping|Discarded|Part of tab group\b.*)|,\sEditor Group \d+)$",
        System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    static string Strip(string title) => AppendedState.Replace(title, "").TrimEnd();

    internal static bool PlaysAudio(string tabName) =>
        tabName.Contains("audio", StringComparison.OrdinalIgnoreCase)
        && tabName.Contains("playing", StringComparison.OrdinalIgnoreCase)
        && !tabName.Contains("muted", StringComparison.OrdinalIgnoreCase);

    static bool InsidePage(AutomationElement tab, AutomationElement window, TreeWalker walker)
    {
        for (var node = walker.GetParent(tab); node is not null && !Automation.Compare(node, window); node = walker.GetParent(node))
            if (node.Current.ControlType == ControlType.Document) return true;
        return false;
    }

    public void Dispose()
    {
        queue.CompleteAdding();
        changed.OnCompleted();
    }
}
