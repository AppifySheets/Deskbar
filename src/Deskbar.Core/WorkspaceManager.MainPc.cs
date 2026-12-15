using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.Core;

// The main PC as this PC last read it (AppState.MainPcId and friends; MainPc in Core says what the main PC is). The app
// reads the login's gist (App.MainPc.cs) and hands the answer here; through Persist like every other setting, so it is
// saved at once and StateChanged tells Manage to redraw its line.
public sealed partial class WorkspaceManager
{
    /// <summary>
    /// Stores what the gist said: <paramref name="mark"/>, or None for "no PC is main", and the gist's id (None when there is
    /// no gist). The read time is stamped on every call, but nothing is written when only the time would change and the
    /// last stamp is under an hour old: a read every minute must not rewrite state.json every minute.
    /// </summary>
    public void RememberMainPc(Maybe<MainPcMark> mark, Maybe<string> gistId, DateTimeOffset now)
    {
        var id = mark.Map(m => (Guid?)m.MachineId).GetValueOrDefault();
        var name = mark.Map(m => (string?)m.Name).GetValueOrDefault();
        var gist = gistId.Map(g => (string?)g).GetValueOrDefault();
        var setAt = mark.Map(m => (DateTimeOffset?)m.SetAt).GetValueOrDefault();
        var same = State.MainPcId == id && State.MainPcName == name && State.MainPcGistId == gist && State.MainPcSetAt == setAt;
        var fresh = State.MainPcReadAt is { } read && now - read < TimeSpan.FromHours(1);
        if (same && fresh) return;
        Persist(State with { MainPcId = id, MainPcName = name, MainPcGistId = gist, MainPcReadAt = now, MainPcSetAt = setAt });
    }
}
