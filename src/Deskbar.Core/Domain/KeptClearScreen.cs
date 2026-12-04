using CSharpFunctionalExtensions;

namespace Deskbar.Core.Domain;

// A SCREEN NEW WINDOWS ARE KEPT OFF (task c32c28bc, 2026-12-04). Petre: "i don't want any windows opening on the
// spacedesk by default, can you do it so that it's not spacedesk specific? it's my teleprompter and should only hold
// what i want there". Of the two reaches offered he picked A, everywhere: a new window that opens on a kept-clear
// screen is moved to another one, in a tiled workspace or not (WorkspaceManager.KeptClear.cs for an untiled one,
// Tiler.Arrival.cs for a tiled one). What he puts there himself stays: a window dragged there by hand, or dropped on
// that screen's half of a bar row, and from then on every window of its APP may open there (AllowedApps), so the
// teleprompter app keeps opening where it belongs.
//
// Keyed by the MONITOR (its device interface path, IScreenLayout.MonitorIds), not by the display number: a wireless
// screen like spacedesk comes and goes, and Windows may give it another number when it returns.
//
// ModelIsUnique: no other connected monitor had the same model when the screen was marked. Only such an entry may be
// found by its model alone (ByModelAmong): with two identical monitors, the one left connected after the marked one is
// unplugged is NOT the marked one, and finding it by model would keep the wrong screen clear (review, 2026-12-04).
//
// AllowedApps are process names ("Teleprompter"), compared without case, like AppState.SplitLastApps and for the same
// reason: the setting is about an app, survives restarts, and cannot attach to an unrelated window the way a recycled
// handle could.
public sealed record KeptClearScreen(string MonitorId, IReadOnlyList<string> AllowedApps, bool ModelIsUnique = false)
{
    // The monitor's model in a device interface path: "\\?\DISPLAY#DELD107#5&2b778957&0&UID4354#{...}" -> "DELD107".
    // The whole path when it does not have that shape.
    public static string ModelOf(string monitorId) =>
        monitorId.Split('#') is { Length: > 2 } parts ? parts[1] : monitorId;

    // Which connected display (by number) this entry is: the one with exactly this path, or else the only connected
    // display of its model (ByModelAmong). WorkspaceManager.ResolvedKeptClear asks the two halves separately, so an
    // exact match always outranks another entry's match by model.
    public Maybe<int> ScreenAmong(IReadOnlyDictionary<int, string> connected) =>
        ExactlyAmong(connected).Or(() => ByModelAmong(connected));

    // The connected display with exactly this monitor path (the lowest number, should two report it).
    public Maybe<int> ExactlyAmong(IReadOnlyDictionary<int, string> connected) =>
        connected.Where(c => c.Value.Equals(MonitorId, StringComparison.OrdinalIgnoreCase)).Select(c => c.Key).Order().TryFirst();

    // The ONLY connected display of this entry's model, for an entry whose model was unique when it was marked. The
    // fallback is for a virtual or wireless monitor whose instance part can change between connections (not measured
    // yet for spacedesk). With two connected monitors of one model it answers nothing rather than guess.
    public Maybe<int> ByModelAmong(IReadOnlyDictionary<int, string> connected)
    {
        if (!ModelIsUnique) return Maybe<int>.None;
        var model = ModelOf(MonitorId);
        var sameModel = connected.Where(c => ModelOf(c.Value).Equals(model, StringComparison.OrdinalIgnoreCase)).Select(c => c.Key).ToList();
        return sameModel.Count == 1 ? sameModel[0] : Maybe<int>.None;
    }

    // Whether this monitor's model is the only one of its kind among `connected`: what ModelIsUnique records at marking.
    public static bool ModelIsUniqueAmong(string monitorId, IReadOnlyDictionary<int, string> connected) =>
        connected.Values.Count(c => ModelOf(c).Equals(ModelOf(monitorId), StringComparison.OrdinalIgnoreCase)) == 1;

    public bool Allows(string processName) =>
        AllowedApps.Any(a => a.Equals(processName, StringComparison.OrdinalIgnoreCase));
}
