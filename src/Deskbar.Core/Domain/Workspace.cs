using System.Text.Json.Serialization;
using Deskbar.Core.Bookmarks;
using Deskbar.Core.Tiling;

namespace Deskbar.Core.Domain;

// LEGACY: one screen's columns-of-rows tile sizes, as older builds stored them. Only migration reads it
// (JsonPersistenceStore turns each into a ScreenTileLayout on load).
public sealed record ScreenTileSizes(string Screen, TileSizes Sizes);

// One screen's stored split tree layout. Screen is an opaque key: the Tiler builds it from the screen's monitor
// bounds as "L,T,R,B", and this layer only stores and clears by it.
//
// HandSized: the user dragged a separation (or pulled a tile's outer edge in) on this screen, so the sizes are theirs.
// A tile that then closes leaves its space open instead of growing its neighbours, whatever the workspace's
// TileKeepsSpace says (Tiler.Resize.cs). Petre: "when i resize windows in the tiled setup, and then i close one of the
// windows, keep the opening, don't increase the size of the smaller window automatically". Uneven shares alone cannot
// say this: a new window's third-wide landing column is uneven too, and nobody chose it. Stored, because the sizes
// themselves outlive a restart. It goes with the sizes: "Even out tiles", "Reset to grid" and untiling clear it.
public sealed record ScreenTileLayout(string Screen, TileLayout Layout, bool HandSized = false);

// A named group of windows, backed 1:1 by a Windows virtual desktop.
// DesktopId is the *live* desktop's GUID -- persisted so we can re-bind to the same
// desktop after an app restart, but desktops don't survive reboots, so reconcile
// logic (WorkspaceManager) may re-create the desktop and update this.
// Petre: "i also want different colors for different workspaces in the lanes", "configurable,
// along with shortcuts".
//
// Color is an optional "#RRGGBB" string, and Shortcut an optional chord like "Ctrl+Alt+1".
// Both are appended as OPTIONAL positional parameters so every existing construction site and
// every state.json written before this keeps working untouched.
//
// Why Shortcut lives on the workspace rather than staying implicit: the old Ctrl+Alt+1..9 bound
// by LIST POSITION, so reordering workspaces silently changed what each chord did. Naming the
// chord here makes the binding survive reordering, which is the whole point of being able to
// reorder. Those positional chords have since been removed and nothing reads Shortcut yet -- it
// is the groundwork for per-workspace direct jumps, done right, if they are wanted back.
public sealed record Workspace(Guid Id, string Name, Guid? DesktopId, string? Color = null, string? Shortcut = null)
{
    // FOLDED: the row is drawn as its name line alone, with no icons. Petre: "now i'm not working on
    // deskbar and i want to minimize it, to a single line, so i don't see any icons in it."
    //
    // This replaced "Minimize row" (#52, #111), which scaled the row to 0.43 of its height and kept every
    // icon, only smaller. That answered "this row matters less" and not "I do not want to see this row's
    // windows", and two ways of making a row smaller that disagree would be one too many, so the shrink
    // went and a minimized row from an older state.json loads folded.
    //
    // A property OF THE WORKSPACE rather than of the bar, which is what makes it survive a restart
    // without a second store to keep in step -- and it is a fact about the workspace anyway
    // ("I am not working on this right now"), not about the window that draws it. The bar decides
    // when a folded row still shows its icons (while it is the workspace you are on); this only
    // records the wish.
    //
    // Stored under its OLD name, "Minimized", so every state.json written before the rename keeps its
    // rows the way they were. Renaming the key would have unfolded every minimized row on the first
    // start of the new build for no reason anyone could see.
    //
    // An init property rather than another positional parameter: the list of those is already
    // five long and every one of them is optional, so a sixth would be one more thing to count
    // past at every construction site. Defaults to false, so a state.json without the key loads
    // with every row unfolded -- no migration, same pattern as everything in AppState.
    [JsonPropertyName("Minimized")]
    public bool Folded { get; init; }

    // Whether this workspace's windows are kept tiled in a grid (docs/superpowers/specs/2026-11-08-tiling-design.md).
    //
    // A property OF THE WORKSPACE for the reason Folded is: it survives a restart without a second store to
    // keep in step, and it is a fact about the workspace ("I work in a grid here"), not about the bar or any
    // window. Tiling acts only when this is on AND the copy may tile; see TilingGate.
    //
    // Init property defaulting to false, so a state.json written before tiling has no key and loads untiled,
    // with no migration.
    public bool Tiled { get; init; }

    // PINNED: this workspace gets an item on every screen strip, in the bar's header and on Windows' taskbar
    // that takes you into it, and, while you are in it, back to where you came from
    // (docs/superpowers/specs/2026-11-20-pinned-workspaces-design.md). Petre: "i'd have a messengers workspace
    // pinned and i'd go to it each time i need to do something there, and have a simple way to go back", "i
    // need to jump in and out of the messengers".
    //
    // Nothing about the workspace's WINDOWS changes: none is pinned to all desktops by this. What each item
    // reads and where it goes is WorkspaceJumps.Of.
    //
    // On the workspace for the reason Folded and Tiled are, and an init property defaulting to false for the
    // same reason: a state.json without the key loads with nothing pinned, with no migration.
    public bool Pinned { get; init; }

    // THE WORKSPACE'S FOLDER: where a Claude session for one of its tasks starts when the task has no session of its
    // own yet (ClaudeStart.NewTaskFolders lists it ahead of the folders guessed from earlier sessions and open VS Code
    // windows). Task 6edcc65a, Petre: "New workspace: option to set its folder path; default to a single repos folder
    // and offer a subfolder in it". The New workspace dialog asks for it (NewWorkspaceDialog); null is "no folder",
    // which is every workspace made before this and behaves exactly as before.
    //
    // A full path as the user chose it, not checked against the disk on load: a folder on a drive that is not plugged
    // in comes back once it is, and the session start reports a folder that is really gone.
    //
    // On the workspace for the reason Folded and Pinned are, and an init property defaulting to null for the same
    // reason: a state.json without the key loads with no folder, with no migration.
    public string? Folder { get; init; }

    // A THROWAWAY MADE BY A BREAK-OUT (Deskbar task 8299224a, WorkspaceManager.BreakOut.cs). Petre: "when i close the
    // last window in the broken-out workspace, it should remove the workspace with it; unless i've renamed the
    // workspace and made it a proper thing, not a throwaway".
    //
    // Set when "Break out to a new workspace" makes this workspace, cleared by a rename (RenameWorkspace), which is the
    // statement that it is meant to stay. While set, the workspace goes away by itself once nothing is left in it
    // (WorkspaceManager.RemoveEmptiedBreakOuts).
    //
    // Persisted, so a break-out made before a restart is still a throwaway after it. An init property defaulting to
    // false for the reason Folded is: a state.json without the key loads with every workspace kept, with no migration,
    // and a workspace broken out by an older build is never taken away.
    public bool BrokenOut { get; init; }

    // WHERE A THROWAWAY CAME FROM (Deskbar task 81f2c1ae, Petre: "don't add a breakout workspace as a workspace
    // selectable for the task; use the same workspace as the one that we broke out from"). The workspace that was in
    // front when the break-out, a task's own workspace or a link's workspace was made, or null when that was an unnamed
    // desktop. Read only while BrokenOut is set (WorkspaceManager.TaskHomeOf): a task added while standing in the
    // throwaway goes to this workspace instead, and the task workspace menu leaves the throwaway out. A rename ends the
    // throwaway status and clears this with it.
    //
    // Persisted for the reason BrokenOut is; an init property defaulting to null, so a throwaway made by an older build
    // loads without one and TaskHomeOf falls back to its group (see there).
    public Guid? BrokenOutFrom { get; init; }

    // A SPILL-OVER WORKSPACE (Deskbar task ee23c798, WorkspaceManager.SpillOver.cs). Set on "iam.ge 2", the throwaway
    // made when iam.ge held more windows than AppState.SpillLimit and a new one opened there. Always set together with
    // BrokenOut, and BrokenOutFrom then names the full workspace (iam.ge), never an unnamed desktop. What it adds to a
    // plain throwaway:
    //   - placement memory and the folder tier treat it as BrokenOutFrom's half: a window moved here, by Deskbar or by
    //     hand, is remembered as iam.ge's, and a window here whose folder lives in iam.ge is already home (SpillHome);
    //   - it is where the next new window goes when iam.ge is full again, before a third one ("iam.ge 3") is made.
    // A break-out made FROM iam.ge is a throwaway with the same BrokenOutFrom but not a spill: a window broken out on its
    // own is work set apart, not iam.ge's overflow, and new windows never spill into it.
    //
    // Cleared with BrokenOut by a rename (RenameWorkspace): a renamed spill is a proper workspace of its own from then on.
    // Persisted for the reason BrokenOut is; an init property defaulting to false, so no older state.json needs a
    // migration.
    public bool Spill { get; init; }

    // A PARKED WORKSPACE (Deskbar task 878ffef8): where the task windows of one workspace group wait while their tasks
    // do not need Petre (TaskWindowParking, WorkspaceManager.Parking.cs). One per group, in that group; for a workspace
    // in no group, one right below it, with BrokenOutFrom naming it. Always a throwaway as well (BrokenOut), so it goes
    // once its last window has gone back, and a rename makes it a proper workspace and clears this too. Left out of the
    // Win+Ctrl+Tab switcher (ByRecentUse) unless it is in front.
    //
    // Persisted, so a parked workspace still counts as one after a restart; an init property defaulting to false, so a
    // state.json without the key loads unchanged.
    public bool Parking { get; init; }

    // FOLDERS NOT TO OFFER (Deskbar task fe32c1a1, Petre: "offered folders should allow changing, possibly through right
    // click on the workspace"). While the workspace has no Folder, a task on it with no session yet is offered folders
    // GUESSED from earlier sessions and open editors (ClaudeStart.NewTaskFolders), and one stray session in an odd folder
    // (Deskbar's own AppData folder, say) put that folder on the pick list for good. "Don't offer this" on the pick list
    // or on the row menu's Folders submenu adds the folder here, and the guesses leave it out from then on. "Offer
    // hidden folders again" empties the list.
    //
    // Stored in WorkspaceFolders.Normal's form (no trailing separator) and compared without case, as NewTaskFolders
    // compares folders. A ValueList for the reason Bookmarks is one; an init property defaulting to empty, so a
    // state.json without the key loads with nothing hidden, with no migration.
    public ValueList<string> HiddenFolders { get; init; } = [];

    // The bookmarks in this workspace's row: links, programs and Store apps one click opens
    // (docs/superpowers/specs/2026-11-26-workspace-bookmarks-design.md). A fact about the workspace, so it sits
    // here for the reason Folded and Pinned do and survives a restart with no second store.
    //
    // A ValueList, not an IReadOnlyList, for the reason TileSizes is one: the record compares by contents. Init
    // property defaulting to empty, so a state.json from before bookmarks loads with none, with no migration. A
    // bookmark that cannot be read is dropped at load (BookmarkConverter), never the whole file.
    public ValueList<Bookmark> Bookmarks { get; init; } = [];

    // LEGACY: the columns-of-rows sizes older builds stored here, one entry per screen. Only migration reads it:
    // Load turns each entry into a TileLayouts entry (JsonPersistenceStore.MigrateTileSizes) and empties this, so a
    // saved state always writes it as []. Kept as a property, rather than dropped, so a state.json from an older
    // build still has somewhere to land.
    //
    // A ValueList, not a plain list: a record compares a list member by reference, so two workspaces holding
    // the same entries would be unequal. ValueList compares by contents, which keeps the record's generated
    // equality right for every property, this one and any added later.
    public ValueList<ScreenTileSizes> TileSizes { get; init; } = [];

    // This workspace's tiling layouts as split trees (TileLayout), one entry per screen: the shape a drop made and
    // the splits the user dragged. Petre: "i want to be able to resize tiles by dragging the separation" and "keep my
    // sizes".
    //
    // On the workspace for the reason Tiled is: it survives a restart with no second store to keep in step, and it is
    // a fact about this workspace's layout. A screen that drops out keeps its entry, so plugging it back in restores
    // the layout. A plain layout (even, the automatic shape, no opening) is never stored, because no entry means
    // exactly that. "Even out tiles" evens every entry and keeps its shape (dropping one that is then plain); only
    // "Reset to grid", untiling and deleting the workspace forget them.
    //
    // A NEW property rather than a tree handed to ScreenTileSizes.Sizes: an older build reading a tree there would
    // crash on load, whereas it just ignores an unknown key (design, "Storing and migration"). Init property
    // defaulting to empty, so a state.json without the key loads with nothing stored; a null list loads as empty
    // too (ValueListConverter).
    public ValueList<ScreenTileLayout> TileLayouts { get; init; } = [];

    // Whether a tiled window that closes leaves its space empty for the next window to open into, instead of
    // the grid closing up around the gap. Only the Tiler acts on it, and only while the workspace is tiled.
    //
    // Init-only and false by default: a state.json written before this has no key and loads with it off, with
    // no migration, which is how tiling behaved before the switch existed. With it off, a screen the user sized by
    // hand still keeps the space (ScreenTileLayout.HandSized). Untiling deliberately leaves it
    // alone, so a user who tiles again finds their choice as they left it (unlike TileLayouts, it is a
    // preference, not a layout).
    public bool TileKeepsSpace { get; init; }

    // The group this workspace belongs to, or null for one that stands on its own.
    //
    // App-level metadata over flat OS desktops, which is the same move this app already makes by
    // NAMING them: Windows has no notion of a desktop belonging to a set, and inventing one here
    // costs nothing at the OS level because nothing at the OS level is asked to understand it.
    //
    // ONE LEVEL ONLY: a group holds workspaces, never other groups. Not a limitation of the model
    // but of what can be read at a glance on a bar ten rows tall. Deep nesting would need
    // collapsing, and collapsing needs a whole interaction nobody has asked for.
    //
    // This replaced ParentId (#42's original shape), where a nested workspace pointed straight at
    // its parent workspace. That could not express #84's groups, which have a name and no parent
    // workspace at all, so membership became a group id. AppState.Migrated converts older files, so
    // nothing has to be re-grouped by hand.
    public Guid? GroupId { get; init; }

    // Read by the migration only, and never written with a value. A state.json from before groups
    // records nesting as ParentId on the child, and this is what lets that file still be understood.
    //
    // AppState.Migrated turns it into groups and then CLEARS it: nesting no longer exists, so there is
    // no downgrade to keep it for, and a stale value would rebuild groups the user had since ungrouped
    // (the ParentId step runs whenever Groups is empty).
    //
    // Deliberately not used anywhere else: everything reads GroupId. Deleting this property would
    // silently drop every nesting in a file that has not been loaded since groups arrived, which is
    // data loss that looks like a rendering bug.
    public Guid? ParentId { get; init; }

    // Fields of this workspace in state.json that this build does not know, carried through a save unchanged, as
    // AppState.Extra does for the top level. Without it an older build drops anything a newer one added INSIDE a
    // workspace on its first save: that is how 2.6.48 lost every bookmark on 2026-11-27 (Deskbar task 0bd17709),
    // since Bookmarks is a field of the workspace and 2.6.48 had never heard of it. This bag only protects fields
    // added from now on; builds older than it still drop them, which is what state.json.from-<version>
    // (JsonPersistenceStore.KeepCopyIfNewer) is for.
    //
    // Every edit goes through `with`, which copies this reference, so an edited workspace keeps what it carried. A new
    // workspace has none. Null when the file had nothing unknown, the normal case, which leaves equality as it was.
    // A mutable dictionary only because System.Text.Json fills extension data into IDictionary; nothing writes it.
    [JsonExtensionData]
    public IDictionary<string, System.Text.Json.JsonElement>? Extra { get; init; }
}
