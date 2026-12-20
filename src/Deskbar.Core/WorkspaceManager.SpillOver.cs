using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;

namespace Deskbar.Core;

// SPILL-OVER PAST A LIMIT (Deskbar task ee23c798, layer 3 of 3 against crowded workspaces; the other two park task
// windows and give a task its own workspace). Petre asked for "options for how to avoid overcrowding workspaces, maybe
// open new workspaces", picked all three layers in that order, and for this one picked, from the mockup
// (https://claude.ai/artifact/TKB2LerbLoUWcRexWZY5NU), "A: new window goes to iam.ge 2" over the recommended "the oldest
// window moves out".
//
// The rule: a NEW window that lands in a workspace already holding AppState.SpillLimitInEffect windows (10 unless set,
// 0 turns it off) goes on to the workspace's spill-over workspace instead, "iam.ge 2":
//   1. Which windows count: the workspace's row on the bar (WindowsByWorkspace's Running), less Deskbar's own windows
//      (task windows, Manage) and less the new window itself. A window pinned to every desktop is in no row. A window
//      minimised to the tray has left the row, so it does not count either.
//   2. Where it goes: the first workspace of the chain (iam.ge, then its spills in list order) that is not full, so a
//      window opened while iam.ge 2 is full but iam.ge has room again fills iam.ge first. With every one full, a new
//      spill is made, named "iam.ge 2", "iam.ge 3", ... (the first free number), right below the last of the chain.
//   3. The new spill is a THROWAWAY (Workspace.BrokenOut, the break-out's rule): it goes by itself once its last window
//      closes or is moved out (RemoveEmptiedBreakOuts), and a rename makes it a proper workspace. Workspace.Spill and
//      BrokenOutFrom = iam.ge say what it is the overflow of.
//   4. It sits in iam.ge's group, so one colour and one bracket show the two belong together. An ungrouped iam.ge gets a
//      group named after it, the task workspace's step 1 (NewThrowawayBesideCurrent), and the group dissolves when the
//      spill goes, since a group left with one member always does (WithoutMember). A group of one Petre made himself is
//      put back (keepsGroupOfOne, as for a task workspace). A PINNED iam.ge is never grouped (SetWorkspacePinned), so its
//      spill is pinned beside it instead (PinnedLikeFront) and takes its colour.
//   5. You go with the window only when you were standing on iam.ge as it arrived: then the window you just opened is
//      in front of you, and leaving it on a desktop you are not looking at would lose it. A window placed into a full
//      iam.ge while you are elsewhere (placement memory, a rule, the folder tier) goes to iam.ge 2 without moving you,
//      the standing rule that this app never yanks the desktop for a window you are not in.
//
// Windows do not come back from iam.ge 2 when iam.ge drops below the limit (Petre's pick on the mockup's question 3):
// that would be more windows moving on their own, which is what this whole design keeps down.
//
// PLACEMENT MEMORY AND THE FOLDER TIER (the brief: "a window remembered for iam.ge counts as iam.ge whichever half it is
// in"). SpillHome maps a spill to iam.ge, and the three places that WRITE where something lives use it: RosterAdd (the
// workspace half of placement memory), RecordHomes (the folder tier's homes, from a by-hand move and from the 5s
// snapshot) and the folder tier's "already home" check (TakeHome). So a VS Code window for an iam.ge folder that sits in
// iam.ge 2 is home and is left alone, a window moved into iam.ge 2 by hand teaches "iam.ge", and the next time it opens it
// is placed in iam.ge, where this rule then decides again. The spill move itself writes no roster (Place with roster:
// false): Deskbar making room is not Petre saying where the app lives.
//
// Traced with a "spill:" prefix, so "why did that window open in iam.ge 2" is answered from the trace.
public sealed partial class WorkspaceManager
{
    /// <summary>
    /// The workspace a spill-over workspace is the overflow of (<see cref="Workspace.BrokenOutFrom"/>), or
    /// <paramref name="workspaceId"/> itself for any other workspace. What placement memory and the folder tier record
    /// instead of a spill, so iam.ge 2 is never remembered as a place of its own (see the header).
    /// </summary>
    public Guid SpillHome(Guid workspaceId) =>
        State.Workspaces.FirstOrDefault(w => w.Id == workspaceId) is { Spill: true, BrokenOutFrom: { } home }
        && State.Workspaces.Any(w => w.Id == home)
            ? home
            : workspaceId;

    // `spill-limit <n>` and the Windows tab's box: the number of windows a workspace holds before a new one spills over,
    // 0 for off. Refused below 0 and above 100 rather than clamped, so a caller never believes it set something it did
    // not; 100 is far past any desk and only catches a typo. A no-op when unchanged, as SetTileGap is.
    public Result SetSpillLimit(int limit) =>
        limit is < 0 or > 100
            ? Result.Failure("The spill-over limit must be between 0 (off) and 100 windows.")
            : State.SpillLimitInEffect == limit
                ? Result.Success()
                : Result.Success().Tap(() => Persist(State with { SpillLimit = limit }));

    // Called from OnAppeared after every placement tier, and after a late placement (OnTitleChanged), so the workspace
    // asked about is where the tiers put the window. Never throws, for the reason OnAppeared's callers give: a throw
    // here would cost the window event.
    void SpillIfFull(WindowInfo window)
    {
        try
        {
            var limit = State.SpillLimitInEffect;
            if (limit <= 0 || IsOurs(window.Handle)) return;
            // A window back from the tray is not new (KeepNewWindowOff has the same check, and clears the mark after this).
            if (hiddenBefore.Contains(window.Handle)) return;
            if (!WorkspaceOf(window.Handle).TryGetValue(out var landed)) return;
            if (!WindowsByWorkspace().TryGetValue(out var overview)) return;

            int Holding(Guid id) =>
                overview.Workspaces.FirstOrDefault(g => g.Workspace.Id == id)?.Running
                    .Count(r => r.Window.Handle != window.Handle && !IsOurs(r.Window.Handle)) ?? 0;

            if (Holding(landed.Id) < limit) return;

            var root = SpillHome(landed.Id);
            var chain = Chain(root);
            var target = chain.FirstOrDefault(w => w.Id != landed.Id && Holding(w.Id) < limit);
            var standingThere = landed.DesktopId is { } desk && desktops.CurrentDesktop().Map(c => c == desk).GetValueOrDefault(false);
            trace?.Invoke($"spill: '{landed.Name}' holds {Holding(landed.Id)} of {limit}, {window.ProcessName} 0x{window.Handle.Value:X} goes to " +
                          (target is null ? "a new spill-over workspace" : $"'{target.Name}'") + (standingThere ? ", you with it" : ""));

            var into = target is not null ? Result.Success(target) : NewSpill(chain);
            var moved = into
                .Bind(w => Place(window, w.Id, roster: false).Map(() => w))
                .Tap(w => heldAWindow.Add(w.Id))
                .Tap(w => { if (standingThere) SwitchInto(window.Handle, w.Id); })
                .TapError(e => trace?.Invoke($"spill: {window.ProcessName} 0x{window.Handle.Value:X} stays in '{landed.Name}': {e}"));
            // A spill made for a window that could not be moved (an elevated window refuses the move) is taken away
            // again, or every such window would leave another empty one behind (BreakOut's rule).
            if (target is null && into.IsSuccess && moved.IsFailure)
                RemoveThrowaway(into.Value.Id);
        }
        catch (Exception ex)
        {
            trace?.Invoke($"spill: check failed for 0x{window.Handle.Value:X}: {ex.Message}");
        }
    }

    // The workspace and its spills, in list order: where a new window may go (see step 2 of the header).
    IReadOnlyList<Workspace> Chain(Guid root) =>
        State.Workspaces.Where(w => w.Id == root || (w.Spill && w.BrokenOutFrom == root)).ToList();

    // Steps 3 and 4 of the header: a new spill right below the last of `chain`, in the root's group (one made for an
    // ungrouped root), with the root's settings, marked a spill. The caller moves the window in.
    Result<Workspace> NewSpill(IReadOnlyList<Workspace> chain)
    {
        var root = chain[0];
        var name = SpillName(root.Name, State.Workspaces.Select(w => w.Name));
        var madeGroup = root.GroupId is null && !root.Pinned;
        var group = madeGroup
            ? CreateGroup(BreakOutName.For(root.Name, "Group", State.Groups.Select(g => g.Name)), root.Id).Map(g => (Guid?)g.Id)
            : Result.Success(root.GroupId);
        if (group.IsFailure) return Result.Failure<Workspace>(group.Error);
        // Read after the group was made, which persisted a new state: the index is the last of the chain's place now.
        var lastId = chain[^1].Id;
        var index = State.Workspaces.ToList().FindIndex(w => w.Id == lastId) + 1;
        trace?.Invoke($"spill: making '{name}' below '{chain[^1].Name}'" + (madeGroup ? ", grouping it with its workspace" : ""));
        var made = InsertWorkspace(name, index, group.Value)
            .Map(w => PinnedLikeFront(w, root.Pinned))
            .Map(w => TakeSettings(w, root))
            .Map(w => MarkSpill(w, root));
        // A group made for a spill that never came is undone: the root leaves it, which dissolves it.
        if (made.IsFailure && madeGroup) LeaveGroup(root.Id);
        // A group of one already there is noted, so the removal puts it back (keepsGroupOfOne, as for a task workspace).
        if (made.IsSuccess && !madeGroup && group.Value is { } joined && State.Workspaces.Count(w => w.GroupId == joined) == 2)
            keepsGroupOfOne[made.Value.Id] = joined;
        return made;
    }

    // The throwaway mark, the spill mark and the origin in one persist, on the record as it stands now. A pinned root's
    // colour goes with it (a pinned workspace has no group to share one through); otherwise the group's colour answers.
    Workspace MarkSpill(Workspace made, Workspace root)
    {
        Workspace Marked(Workspace w) => w with
        {
            BrokenOut = true,
            BrokenOutFrom = root.Id,
            Spill = true,
            Color = root.Pinned ? root.Color : w.Color,
        };
        Persist(State with { Workspaces = State.Workspaces.Select(w => w.Id == made.Id ? Marked(w) : w).ToList() });
        return State.Workspaces.FirstOrDefault(w => w.Id == made.Id) ?? Marked(made);
    }

    /// <summary>
    /// "<paramref name="root"/> 2", or the first higher number not taken among <paramref name="taken"/>, compared
    /// without case as workspace names are.
    /// </summary>
    public static string SpillName(string root, IEnumerable<string> taken)
    {
        var names = taken.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Enumerable.Range(2, names.Count + 1).Select(n => $"{root} {n}").First(name => !names.Contains(name));
    }
}
