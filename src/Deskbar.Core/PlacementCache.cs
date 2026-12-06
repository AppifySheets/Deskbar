using System.Reactive.Linq;
using CSharpFunctionalExtensions;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// THE OS IS ASKED WHERE A WINDOW IS ONCE PER MOMENT, NOT ONCE PER REBUILD. Petre: "when activating a bar in
// deskbar, it takes a little while to activate", "can you make it instantaneous?"
//
// Measured, with the switch probe and the click trace side by side: the desktop itself changes within 10ms of
// the mouse release, so Windows is not the slow part. What lags is the bar's own picture, which it rebuilds
// twice per switch (once on arrival, once as focus lands) and each rebuild begins with the overview query:
// IsPinned and then DesktopOf for every known window, both cross-process COM calls into Explorer, about
// seventy per rebuild. The query took 28ms on a quiet machine and 400-500ms right after a switch, when
// Explorer is busiest, with the IsPinned half alone at 476ms and 488ms on two consecutive switches. The
// bar's highlight moved only when that was over.
//
// A switch moves no window, so the answers from a moment ago are still right, and this wrapper hands them
// back without asking. Each window's desktop and pinned state are kept for a short while (2s in the app:
// long enough to cover the two rebuilds of one switch and the burst of rebuilds a window event brings,
// short enough that nothing stays wrong for longer than a glance). The current desktop is kept the same
// way, and follows a switch this app makes or hears about without a lookup.
//
// FORGOTTEN THE MOMENT THIS APP CHANGES THE FACT. Pin, Unpin and MoveWindow go through here, so a window
// this app moves or pins is asked about afresh next time, whatever the clock says. What ANOTHER program
// does to a window (Task View dragging it to a desktop, "show this window on all desktops") shows up
// once the memory lapses, which is the trade this makes and the whole reason the memory is short. A
// failed lookup is never kept: a window minimised to the tray has no desktop to report and gets one back
// when shown, and a null remembered would keep it in Unplaced (the rule the icon cache learned first).
//
// THE DESKTOP LIST IS ASKED FOR OFF THE UI THREAD (Deskbar task d8fce360). GetDesktops is the one more COM call
// into Explorer that every rebuild makes (WorkspaceManager.WindowsByWorkspace starts with it), and starting a
// task makes it again (WithLiveDesktop). A trace on a starved machine had it at 454 ms once, on the UI thread,
// with the bar frozen for all of it. Measured 2026-12-06 with a probe against the same package: a thread that
// is not the one that called VirtualDesktop.Configure() gets the list in 2 ms, and gets it even while that
// thread never pumps, so the call is not marshalled back to the UI thread and a background thread really does
// take the wait off it. The package keeps its wrappers in ConcurrentDictionaries, so two threads asking at
// once is safe.
//
// So the list is handed out from memory: while it is younger than `memory` as it is, after that still as it
// is, and a refresh is started in the background (one at a time) whose answer replaces it. Only the very first
// call, before anything is known, asks on the caller's thread. When a refresh finds the list different from
// the one handed out, DesktopsChanged pulses so the bar draws again with the new one.
//
// What this app does to the list itself (Create, Rename, Remove) is written into the memory at once, and
// bumps a generation, so a refresh that set off before the change cannot put the old list back when it
// lands: its answer is dropped and the list is marked for another refresh. A desktop Windows says it
// destroyed leaves the list the same way.
//
// An old list is fine for drawing and wrong for a decision that acts on a desktop being ABSENT (WithLiveDesktop
// re-creating one, OnDesktopDestroyed forgetting a workspace). Those call GetDesktopsNow, which always asks
// Windows, on the caller's thread, and keeps the answer.
public sealed class PlacementCache(
    IVirtualDesktopService os,
    TimeSpan memory,
    Func<DateTimeOffset>? clock = null,
    Action<Action>? background = null) : IVirtualDesktopService
{
    readonly Func<DateTimeOffset> now = clock ?? (() => DateTimeOffset.UtcNow);
    // How a refresh is run: on the thread pool in the app, inline or held for later in tests.
    readonly Action<Action> runInBackground = background ?? (work => Task.Run(work));
    readonly Dictionary<WindowHandle, (Guid Desktop, DateTimeOffset At)> desktops = [];
    readonly Dictionary<WindowHandle, (bool Pinned, DateTimeOffset At)> pinned = [];
    (Guid Id, DateTimeOffset At)? current;

    // The desktop list, the moment it was learned, and the generation it belongs to. Read and written under
    // `listGate`, because a refresh lands on a pool thread while the UI thread reads. Immutable lists only, so
    // a list handed out is never changed under its reader.
    readonly object listGate = new();
    IReadOnlyList<DesktopInfo>? list;
    DateTimeOffset listAt;
    long generation;
    bool refreshing;
    // Every question to Windows takes the next number, and an answer is kept only if no LATER question's answer
    // was kept already: a slow refresh landing after a quicker GetDesktopsNow cannot put the older list back.
    long asked;
    long kept;
    readonly System.Reactive.Subjects.Subject<System.Reactive.Unit> desktopsChanged = new();

    public Result Initialize() => os.Initialize();

    // From memory, refreshed in the background once it is older than `memory`. Asked on this thread only when
    // nothing is known yet (the first call, at start-up).
    public Result<IReadOnlyList<DesktopInfo>> GetDesktops()
    {
        IReadOnlyList<DesktopInfo>? known;
        bool stale;
        lock (listGate)
        {
            known = list;
            stale = known is not null && now() - listAt >= memory;
        }
        if (known is null) return GetDesktopsNow();
        if (stale) StartRefresh();
        return Result.Success(known);
    }

    // Always Windows' answer right now, kept for the next GetDesktops. A failure is not kept (the class rule
    // above): the old list stays, still due for a refresh.
    public Result<IReadOnlyList<DesktopInfo>> GetDesktopsNow()
    {
        var question = Ask();
        var answer = os.GetDesktops();
        if (answer.IsSuccess) Keep(answer.Value, question);
        return answer;
    }

    public IObservable<System.Reactive.Unit> DesktopsChanged => desktopsChanged.AsObservable();

    // A desktop this app made is on the list from now on, at the end, where Windows puts a new one.
    //
    // Each change below moves the generation on BEFORE Windows is asked to make it (Changing), so no answer to a
    // question asked before the change began can land, and again after (Rewrite). A refresh can still land in
    // between, while the change is half made (VirtualDesktopService.Create is two COM calls: make, then name),
    // with the new desktop already on it and maybe still unnamed. So the rewrite replaces, never adds twice:
    // one id twice in the list makes OverviewBuilder's dictionary throw on every rebuild (code review, round 1).
    public Result<DesktopInfo> Create(string name) =>
        Changing(() => os.Create(name)).Tap(made => Rewrite(known => [.. known.Where(d => d.Id != made.Id), made]));

    public Result Rename(Guid desktopId, string name) =>
        Changing(() => os.Rename(desktopId, name)).Tap(() => Rewrite(known => [.. known.Select(d => d.Id == desktopId ? d with { Name = name } : d)]));

    // A switch that succeeded has changed the current desktop, whether or not the OS has said so yet.
    public Result Switch(Guid desktopId) => os.Switch(desktopId).Tap(() => current = (desktopId, now()));

    // Removing a desktop moves its windows to another one and may change the current desktop, so everything
    // about where windows are is up for asking again.
    public Result Remove(Guid desktopId) => Changing(() => os.Remove(desktopId)).Tap(() =>
    {
        desktops.Clear();
        current = null;
        Rewrite(known => [.. known.Where(d => d.Id != desktopId)]);
    });

    // The same for a removal that names where to land: the windows moved and the current desktop changed.
    public Result Remove(Guid desktopId, Guid fallbackDesktopId) => Changing(() => os.Remove(desktopId, fallbackDesktopId)).Tap(() =>
    {
        desktops.Clear();
        current = null;
        Rewrite(known => [.. known.Where(d => d.Id != desktopId)]);
    });

    public Result MoveWindow(WindowHandle window, Guid desktopId) => os.MoveWindow(window, desktopId).Tap(() => desktops.Remove(window));
    public Result<Guid> DesktopOf(WindowHandle window) => Remembered(desktops, window, () => os.DesktopOf(window));

    public Result Pin(WindowHandle window) => os.Pin(window).Tap(() => pinned.Remove(window));

    // Unpinning puts the window back on one desktop, so its desktop is as stale as its pinned state.
    public Result Unpin(WindowHandle window) => os.Unpin(window).Tap(() =>
    {
        pinned.Remove(window);
        desktops.Remove(window);
    });

    public Result<bool> IsPinned(WindowHandle window) => Remembered(pinned, window, () => os.IsPinned(window));

    public Result<Guid> CurrentDesktop() =>
        current is { } known && now() - known.At < memory
            ? known.Id
            : os.CurrentDesktop().Tap(id => current = (id, now()));

    // The OS's own notice of a change, by whatever means, updates the memory on its way to the subscribers,
    // so a handler that asks for the current desktop in response is answered from memory and answered right.
    //
    // A switch to a desktop the list does not have means a desktop was made outside this app (Task View's
    // "New desktop" switches to it), so the list is refreshed straight away rather than when it lapses.
    public IObservable<Guid> CurrentChanged => os.CurrentChanged.Do(id =>
    {
        current = (id, now());
        bool unknown;
        lock (listGate)
        {
            unknown = list is not null && list.All(d => d.Id != id);
            // The generation moves on, so a refresh already under way (asked, perhaps, before the desktop existed)
            // is dropped when it lands instead of keeping the old list and stamping it fresh (code review, round 1).
            if (unknown)
            {
                generation++;
                listAt = DateTimeOffset.MinValue;
            }
        }
        if (unknown) StartRefresh();
    });

    // A desktop destroyed behind our back moved its windows exactly as Remove does, so the same things are
    // forgotten on the way to the subscribers, and the desktop leaves the list. A subscriber about to act on
    // the close asks GetDesktopsNow, so it never rests on this alone (WorkspaceManager.OnDesktopDestroyed).
    public IObservable<Guid> Destroyed => os.Destroyed.Do(gone =>
    {
        desktops.Clear();
        current = null;
        Rewrite(known => [.. known.Where(d => d.Id != gone)]);
    });

    // Changes the remembered list the way this app (or Windows' own notice) just changed the real one. The
    // generation moves on, so a refresh already under way cannot land the list from before the change.
    // Moves the generation on before a change is made, then makes it.
    T Changing<T>(Func<T> change)
    {
        lock (listGate) generation++;
        return change();
    }

    // The generation and number of a question about to be put to Windows.
    (long Generation, long Number) Ask()
    {
        lock (listGate) return (generation, ++asked);
    }

    void Rewrite(Func<IReadOnlyList<DesktopInfo>, IReadOnlyList<DesktopInfo>> change)
    {
        lock (listGate)
        {
            generation++;
            if (list is not null) list = change(list);
        }
    }

    // Keeps a list Windows gave, unless the app changed the list after the question was asked (the answer may
    // predate that change): then the answer is dropped and the list is marked for another refresh. A list that
    // differs from the one handed out pulses DesktopsChanged, from the background runner, so a subscriber that
    // redraws never runs in the middle of the caller's own work.
    // An answer to a question older than one already kept is dropped as well, without the mark: the list kept is
    // newer than it.
    void Keep(IReadOnlyList<DesktopInfo> answer, (long Generation, long Number) question)
    {
        bool changed;
        lock (listGate)
        {
            if (question.Generation != generation)
            {
                listAt = DateTimeOffset.MinValue;
                return;
            }
            if (question.Number < kept) return;
            changed = list is not null && !list.SequenceEqual(answer);
            list = answer;
            listAt = now();
            kept = question.Number;
        }
        if (changed) runInBackground(() => desktopsChanged.OnNext(System.Reactive.Unit.Default));
    }

    // One refresh at a time, run by the background runner; its answer goes through Keep.
    void StartRefresh()
    {
        (long Generation, long Number) question;
        lock (listGate)
        {
            if (refreshing) return;
            refreshing = true;
            question = (generation, ++asked);
        }
        runInBackground(() =>
        {
            try
            {
                var answer = os.GetDesktops();
                if (answer.IsSuccess) Keep(answer.Value, question);
            }
            finally
            {
                lock (listGate) refreshing = false;
            }
        });
    }

    // The remembered answer while it is young, otherwise the OS's, which is remembered only when it succeeds.
    Result<T> Remembered<T>(Dictionary<WindowHandle, (T Value, DateTimeOffset At)> known, WindowHandle window, Func<Result<T>> ask)
    {
        var at = now();
        if (known.TryGetValue(window, out var hit) && at - hit.At < memory) return hit.Value;
        // A miss is the moment to drop every lapsed entry, so windows that closed do not pile up.
        known.Where(k => at - k.Value.At >= memory).Select(k => k.Key).ToList().ForEach(k => known.Remove(k));
        return ask().Tap(value => known[window] = (value, at));
    }
}
