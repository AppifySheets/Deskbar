using CSharpFunctionalExtensions;
using Deskbar.Core.Domain;
using Deskbar.Core.Tasks;
using System.Text.Json;
using System.Text.Json.Serialization;
using Deskbar.Core.Rules;

namespace Deskbar.Core.Persistence;

// The single unit of persistence -- everything under %APPDATA%\Deskbar\state.json.
// Inventory maps workspace id -> the apps that belong to it. It is the workspace half of
// placement memory: identity -> workspace, written on every placement, read to put a window
// back where you last had it.
public sealed record AppState(
    IReadOnlyList<Workspace> Workspaces,
    IReadOnlyList<WorkspaceRule> WorkspaceRules,
    IReadOnlyList<RenameRule> RenameRules,
    IReadOnlyDictionary<Guid, IReadOnlyList<InventoryEntry>> Inventory)
{
    // Manual renames that survive restarts (spec §Persistence). Init property with a
    // default so older state.json files (no such key) deserialize to empty, no migration.
    public IReadOnlyList<PersistedRename> PersistedRenames { get; init; } = [];

    // Task 11 (floating icon bar): position + visibility of the always-on-top bar,
    // same init-property/no-migration pattern as PersistedRenames above. Null means
    // "never configured" -- older state.json files (no such key) and brand-new installs
    // both deserialize to null, which the App composition root treats as hidden at the
    // default bottom-right position (spec: "older files load with it hidden/default").
    public FloatingBarState? FloatingBar { get; init; }

    // The same position, once per MONITOR LAYOUT (#150). Petre: "it needs to redraw, readjust, maybe
    // have its own place for each layout, as windows already does i think."
    //
    // ADDITIVE, and that is the point rather than a detail. FloatingBar above stays exactly what it
    // was -- the last position, whatever layout it was on -- so an older build reads the position it
    // expects and a state.json written before this key loads with no migration. This list is the
    // extra knowledge: the same position remembered per arrangement, so coming back to the desk
    // restores where the bar WAS at the desk instead of a legal-but-wrong clamp derived from the
    // laptop layout.
    //
    // A list rather than a dictionary, because the keys are long generated strings (see
    // MonitorLayoutKey) and a hand-edited state.json is something this project actually relies on:
    // a list of two-field objects stays readable and diffable, while a dictionary keyed by
    // "0,0,2560,1440|2560,0,1920,1080" reads as line noise.
    public IReadOnlyList<BarPlacement> BarPlacements { get; init; } = [];

    // Petre: "shrink by twenty percent", and he wanted it adjustable rather than baked in.
    // A uniform scale applied to the whole bar; read through BarScaling.Clamp, which supplies
    // the default and tolerates whatever a hand-edited file contains. Null means "never
    // configured" -- same init-property/no-migration pattern as FloatingBar above.
    public double? BarScale { get; init; }

    // Petre: "when i leave the floating window i want it to fade away, still be visible, but much
    // dimmer, so i can see what's behind it better."
    //
    // How dim the bar sits when the pointer is elsewhere. Read through BarFading.Clamp, which
    // supplies the default and tolerates whatever a hand-edited file contains -- same
    // init-property/no-migration pattern as BarScale above, and 1.0 is the honest way to say
    // "never fade", so no separate on/off flag is needed.
    public double? BarIdleOpacity { get; init; }

    // The two halves of the fade's timing, and the hover dwell (#151). Petre: "make things
    // configurable, like dimming opacity, timeout, etc."
    //
    // All three were consts in the App layer, and the fade pair's own comment admitted what they were:
    // a starting point chosen to be lived with rather than a measurement. Same nullable/no-migration
    // pattern as BarIdleOpacity above, and null carries real meaning rather than being a stand-in for
    // a number: it means "whatever the app decides", so changing a default in code still reaches
    // everybody who never touched the knob.
    //
    // Read through BarFading.ClampGraceSeconds, BarFading.ClampDurationMs and HoverDwelling.ClampMs,
    // which tolerate whatever a hand-edited file contains. Nothing reads these properties directly.
    public double? BarFadeGraceSeconds { get; init; }
    public double? BarFadeDurationMs { get; init; }

    // Null here means something more specific than "the default": it means INHERIT WINDOWS' own
    // MouseHoverTime, which is what the taskbar's thumbnails wait for. See HoverDwelling.
    public double? HoverDwellMs { get; init; }

    // Points added to every piece of bar text (Petre: "increase font size by one more and make it
    // configurable"). Same nullable/no-migration pattern as the settings above, read through BarText.Clamp,
    // and null means BarText.Default rather than zero.
    public double? BarTextOffset { get; init; }

    // How blurred the bar's frost is, docked or floating, in screen pixels (Petre: "it's too blurry", "make it a setting?").
    // Same nullable/no-migration pattern as the settings above, read through FrostBlur.Clamp, and null means
    // FrostBlur.Default, so a later change of default reaches everyone who never moved the slider.
    public double? FrostBlur { get; init; }

    // The fewest lines the current workspace's window list is drawn with (Petre: "at least 5 slots tall", "make
    // that number 5 configurable"). Same nullable/no-migration pattern, read through WindowListLines.Clamp, and
    // null means WindowListLines.Default.
    public int? WindowListMinimumLines { get; init; }

    // The bottom strip's items that are switched OFF in Manage > Settings (see StripItem for why the hidden ones
    // are kept rather than the shown ones). Empty, the default, shows everything; a state.json written before
    // this setting existed has no such field and reads as empty, so nothing needs migrating.
    //
    // A name this build does not know (an item a newer build added) is skipped on load rather than failing the
    // whole file; see KnownNamesOnlyConverter. This build's next save drops it, so that item shows again in the
    // newer build, the same known limit as for fields nested inside records (see Extra).
    [JsonConverter(typeof(KnownNamesOnlyConverter<StripItem>))]
    public IReadOnlyList<StripItem> HiddenStripItems { get; init; } = [];

    // How big the bar draws its icons, read through IconScaling.Clamp; null means 100%.
    public double? IconScale { get; init; }

    // The two placements the Inventory above cannot express (Petre: "last placement IS the
    // rule"). Inventory already records identity -> workspace on every Place(), but a
    // PINNED window belongs to no single workspace and a DETACHED one belongs to none at
    // all, so both needed somewhere to live. Without this, Windows' HWND-keyed pin was
    // simply lost whenever an app recycled its window -- an Electron app closing to tray
    // does that routinely, which is exactly how Petre's pinned Beeper reappeared inside a
    // workspace after a restart.
    //
    // InventoryEntry rather than a bare identity string: identical shape to Inventory's
    // values, human-readable in state.json, and RosterIdentity.Of(entry) derives the
    // identity anyway. Init properties with empty defaults, so older state.json files load
    // without migration (same pattern as PersistedRenames and FloatingBar).
    // LEGACY. Windows a child workspace OS-pinned so it could show its parent's windows (#42), and the
    // desktop each one came from. Child workspaces are gone and nothing writes this any more, but a
    // state.json written by a version that still had them can list pins from a crash, and a pinned
    // window with no one left to unpin it would stay on every desktop for good. So the next start
    // still unpins each one and puts it back where it came from (WorkspaceManager.RepairInheritedPins),
    // then clears the list. This, InheritedPin and the repair can go in a later release, once no
    // state.json written by a version with child workspaces is still around.
    //
    // Raw hwnds rather than roster identities, and that is right HERE while being wrong everywhere
    // else in this file: those windows belong to processes that outlive our crash, so their handles
    // are still valid on the next start -- and a handle is exactly what Unpin and MoveWindow need.
    // Anything that no longer exists is simply dropped.
    public IReadOnlyList<InheritedPin> InheritedPins { get; init; } = [];

    public IReadOnlyList<InventoryEntry> PinnedApps { get; init; } = [];
    public IReadOnlyList<InventoryEntry> DetachedApps { get; init; } = [];

    // Which workspace each CONTAINER lives in (#132): the folder a VS Code window has open, the
    // project a JetBrains IDE has loaded, the session Remote Desktop Manager is showing.
    //
    // The Inventory above cannot express this and never could. It keys on exe path plus arguments, so
    // seven VS Code windows started with no arguments are ONE identity: whatever it remembers is
    // remembered for all of them, which is why placement memory deliberately stands down when two
    // live windows share an identity. That left the reboot case with no answer at all, which is #132.
    //
    // Written two ways: at once when Petre moves a window by hand, and from a SNAPSHOT of where windows
    // sit, taken on the 5s sweep once a position has held still. He asked for the second one -- "it
    // should take a snapshot of where windows are, rather than where they're moved" -- over my objection
    // that a snapshot would memorise the pile a reboot leaves behind. What makes it safe is ordering,
    // not luck: the container tier corrects a window in milliseconds while learning needs two sweeps, so
    // correction always wins and the snapshot sees the corrected state. See
    // WorkspaceManager.SnapshotContainerHomes, and the two tests named for that race.
    //
    // Init property with an empty default, so a state.json written before this key loads with no
    // migration -- same pattern as everything above it.
    public IReadOnlyList<ContainerHome> ContainerHomes { get; init; } = [];

    // The windows the app watched open and that have not been moved since, which the snapshot above
    // therefore does not learn from: where a window opens is where Petre happened to be standing, not
    // where its project lives. See OpenedWindow for why this has to survive a restart. Same
    // init-property/no-migration pattern as everything above it.
    public IReadOnlyList<OpenedWindow> OpenedWindows { get; init; } = [];

    // Apps whose windows are named after the CONTAINER each one has open (#136), by process name.
    // Petre: "that rename to SPS is bad. let's do smart-rename for windows that are in folders."
    //
    // It replaces what a rename rule can do for these apps rather than extending it. A rule gives one
    // name to every window of an app, which is exactly the wrong shape for an editor: seven VS Code
    // windows all reading "VSC" tell you nothing about which is which, and the "SPS" in his file was a
    // second rename stacked on top of the first, keyed on the title the first one had already written.
    //
    // Process names, and only ones TitleToken.Knows: an app whose title shape is unknown has no
    // container to be named after.
    public IReadOnlyList<string> NameByFolder { get; init; } = [];

    // The apps that keep a WORKSPACE memory, by process name ("Beeper", "obs64"), opted in one by one
    // from a window's icon menu ("Remember <app>'s workspace") or `deskbar.cmd remember-workspace`.
    //
    // Petre, 2026-11-22, after mstsc opened on another workspace: "placement memory has to always consider
    // the context that the window is in. i can't think of anything other than code windows moving to their
    // corresponding workspaces", and then "let's keep memory, but only for specific apps". So memory is
    // opt-in. An app not listed here opens where it is opened, and a drag moves that one window without
    // deciding where the app goes next time. See PlacementMemory.For for the whole reasoning.
    //
    // Process names rather than identities (path plus arguments): a Store app such as Teams lives in a
    // versioned folder, so an identity dies with every update, and eleven dead Teams entries in his file
    // were the proof. The roster still decides WHICH workspace; this list only decides whether it is used.
    //
    // Empty by default, which is the point: memory is something an app is given, not something every app
    // picks up from a drag. A state.json written before this key loads with it empty, so memory is off for
    // every app until one is opted in.
    public IReadOnlyList<string> RememberedApps { get; init; } = [];

    // The apps whose three most recently used windows a new window splits LAST, by process name ("Code"), opted in
    // from a window's icon menu ("Split <app> windows last") or `deskbar.cmd split-last`. Spec
    // docs/superpowers/specs/2026-11-23-split-recent-app-windows-last-design.md.
    //
    // Petre, 2026-11-23: "i think what i need is that the vscode windows are not affected, or at least not the current
    // one when oepning a new browser or other window", "so i don't get interrupted", "maybe the last few vscode windows
    // that were active, last 3". The Tiler (Tiler.SplitLast.cs) still splits the tile last used, unless it is one of
    // those three; then another tile gives the room, and they are split only when nothing else is free.
    //
    // Process names, like RememberedApps and for the same reason: the setting is about an app, survives restarts, and
    // cannot attach to an unrelated window the way a recycled handle could. Empty by default.
    public IReadOnlyList<string> SplitLastApps { get; init; } = [];

    // The screens new windows are kept off, each with the apps allowed to open there anyway (Domain/KeptClearScreen.cs
    // has Petre's words, task c32c28bc). Set from a right-click on the screen's strip or `deskbar.cmd keep-clear`.
    // Empty by default: no screen is kept clear until one is marked.
    public IReadOnlyList<KeptClearScreen> KeptClearScreens { get; init; } = [];

    // The order Petre arranged the bar's icons in, as a sequence of app identities (exe path plus
    // arguments). Petre: "go with the first-seen order, with the possibility of dragging those icons."
    //
    // Identities rather than window handles because handles die with a restart, and an arrangement that
    // vanished every time the app restarted would not be an arrangement. Written only when he drags an
    // icon, never by the app on its own: a window with no saved place is simply drawn in the order it was
    // first seen. See WorkspaceManager.MoveWindowInOrder. Same init-property/no-migration pattern as
    // everything above it.
    public IReadOnlyList<string> IconOrder { get; init; } = [];

    // Where the current workspace's titled list is: the workspace's OWN ROW expands into it (the default), or
    // it is a separate section at the bottom of the bar below every row (this, when true). Petre: "let's try
    // both", then, of the first version of the row (a section right under it), "let's attempt expanding the
    // current workspace, instead of adding a new bar below it", "but holding positions". Either way the bar's
    // top edge stays put (see FloatingBar.AnchorFromPosition), and an expanded row stays put while the pointer
    // is over the bar.
    //
    // STORED THE OTHER WAY ROUND from how it started, and that is the migration. It was ExpandCurrentWorkspace,
    // off by default, so the bottom list was what a new install showed, and on another of Petre's machines that
    // read as the current workspace drawn twice. Then: "make window list at the bottom of the bar non-default".
    // Flipping that bool's default would have changed nothing for existing installs, because every state.json
    // already holds an explicit "ExpandCurrentWorkspace": false (the store writes every property). A NEW name
    // with false as its default is read as false by every existing file, which has no such key, so every
    // install lands on the expanded row; the old key is simply no longer read. The cost is that anyone who had
    // chosen the bottom list gets the row once, and chooses again.
    public bool WindowListAtBottom { get; init; }

    // The third place for the list: a strip along the top of every screen (WindowListPlace.Screens), and THE
    // DEFAULT, for every install, new or old. Petre, the day the strips shipped (2.4.126): "let's make the strip
    // the default for all users, with the next update".
    //
    // Stored as its NEGATION, which is the migration, for the reason WindowListAtBottom gives above. 2.4.126
    // stored the choice as "WindowListOnScreens", and every file it wrote holds that key explicitly (false for
    // nearly everyone), so flipping that bool's default would have changed nothing. This NEW name with false as
    // its default is read as false by every existing file, which has no such key, so every install lands on the
    // screens; the old key is simply no longer read. The cost, as last time: anyone who had chosen the row or the
    // bottom gets the screens once, and chooses again.
    //
    // A second bool rather than a third value of the first still holds: an older build, which knows only
    // WindowListAtBottom, reads a file this build wrote and lands on the row or the bottom, whichever was chosen
    // last, because WindowListAtBottom is left untouched when the screens are chosen.
    public bool WindowListOffScreens { get; init; }

    // The one reading of the two bools above: the screens unless turned off, else the bottom, else the row. Not
    // stored.
    [JsonIgnore]
    public WindowListPlace WindowListPlace =>
        !WindowListOffScreens ? WindowListPlace.Screens
        : WindowListAtBottom ? WindowListPlace.Bottom
        : WindowListPlace.Row;

    // The reading most callers want, kept under its old name so they did not all have to change: only the
    // row expands the current workspace's own line. Not stored.
    [JsonIgnore] public bool ExpandCurrentWorkspace => WindowListPlace == WindowListPlace.Row;

    // Whether an expanded bar's window lines are SPLIT for the click: the left two thirds bring the window up,
    // the right third switches to the workspace (the bar's LineOf). Petre: "just don't activate it on the right
    // half", then "make this a setting, enabled by default", then "maybe a third of the line is the bar, rest is
    // the app itself". Stored as its NEGATION, for the reason WindowListAtBottom
    // is: false is what every existing state.json reads for a key it does not have, so the split is on for
    // every install, new or old, until someone turns it off.
    public bool WholeWindowLines { get; init; }

    // The reading the bar wants. Not stored.
    [JsonIgnore] public bool SplitWindowLines => !WholeWindowLines;

    // Whether a COLLAPSED bar is clicked as a whole, its icons included: the click switches to the workspace and
    // lands on the window that was in front there last time, and the bar opens so a window is picked from its
    // list (FloatingBar.GroupRow, `wholeRow`). Petre: "clicking a collapsed bar, i want it to not let me select
    // what to open, but the entire bar is selected, with its previously active programs", then "make this
    // default, config option to disable". Stored as its NEGATION for the reason WholeWindowLines is: every
    // existing state.json lacks the key and reads false, so the whole-bar click is on until someone turns it off.
    public bool CollapsedIconsPickWindow { get; init; }

    // The reading the bar wants. Not stored.
    [JsonIgnore] public bool CollapsedBarSwitchesWhole => !CollapsedIconsPickWindow;

    // Whether the setting above has anything to act on: wherever, once the click has switched, the new
    // workspace's windows are there to be picked by name. On the row, the row opens into its titled list; on the
    // screens, each strip shows that workspace's windows as tabs. Petre, with the strips on: "i want to not be
    // able to click and activate individual windows in collapsed workspaces", then "that by default, possibility
    // to change in the menu". Not at the bottom, which keeps the old rule: there an icon on a row is still the
    // only way the setting was ever meant to leave a window reachable in one click. Not stored.
    [JsonIgnore] public bool CollapsedBarClickApplies => WindowListPlace != WindowListPlace.Bottom;

    // Whether the FLOATING bar stays on top of a full-screen window (a video, a game) on its screen instead of
    // stepping behind it (FloatingBar.StepAsideIfCovered). Petre: "can we always hide it?", then "i may want to
    // have that as an option", "in the rightclick". Stored as the exception, so a state.json without the key
    // reads false and the bar steps aside: the default he asked for, and what the docked bar has always done.
    // Docked, this is ignored: the shell's own full-screen notice moves a docked bar out of the way regardless.
    public bool FloatingBarOverFullScreen { get; init; }

    // Whether Deskbar writes its Claude Code skill (ClaudeSkill in the app). Petre: "can you do it so that deskbar
    // advertises this to other claude users?", "yes, add a skill for claude per user". On by default, and stored as
    // its NEGATION for the reason WholeWindowLines is: every existing state.json lacks the key and reads false.
    public bool NoClaudeSkill { get; init; }

    // The reading the app wants. Not stored.
    [JsonIgnore] public bool ClaudeSkill => !NoClaudeSkill;

    // Whether Claude Code sessions keep their tasks in the task list: Deskbar's hooks on SessionStart, UserPromptSubmit
    // and SessionEnd (ClaudeHooks in the app; design docs/superpowers/specs/2026-11-22-tasks-board-design.md, "Who gets
    // it"). Petre chose a setting of its own, on by default, over reusing ClaudeSkill and over off by default. Stored as
    // its NEGATION for the reason NoClaudeSkill is: every existing state.json lacks the key and reads false, which is on.
    public bool NoClaudeTasks { get; init; }

    // The stored choice, what Manage's box and `claude-tasks on|off` set. Not stored.
    [JsonIgnore] public bool ClaudeTasks => !NoClaudeTasks;

    // What actually happens: the task hooks write into the same files as the skill, so turning "Teach Claude Code about
    // Deskbar" off turns them off too. The choice above is kept, so turning the teaching back on brings them back.
    [JsonIgnore] public bool ClaudeTasksInEffect => ClaudeSkill && ClaudeTasks;

    // Whether only the sessions Deskbar started get a task (task 00cf2ab1; a user, 2026-12-08: "ignore session which are
    // started in vs code, only show tasks which are started by deskbar"). A session the user opens by hand in VS Code or
    // a terminal is then told nothing at its start and nothing with its prompts, is never marked attended, and is not
    // adopted two minutes after the list shows it (RemoteControl.IsLeftOut, SessionKeeper.Adoptable), unless it joins a
    // task itself (`task join`), which it still can. A task such a session already has stays until the user closes it.
    // Deskbar's own sessions are unaffected: it starts and resumes them as background jobs (ClaudeHookEvent.Background),
    // and the one it opens in a terminal is known by its first prompt. OFF by default, and stored as it reads: every
    // existing state.json lacks the key, which is off. Off because the repo owner's rule of task a1ebbf15 ("every
    // background claude goes on the tasks, whoever started it", SessionKeeper.Adoptable) stays the default; this is for a
    // user who asks the opposite. Manage's box and `claude-own-sessions-only on|off`.
    public bool ClaudeOwnSessionsOnly { get; init; }

    // What actually happens: the setting only changes how Deskbar answers the task hooks, so it needs sessions to keep
    // their tasks. The choice above is kept, so turning the tasks back on brings it back as it was.
    [JsonIgnore] public bool ClaudeOwnSessionsOnlyInEffect => ClaudeTasksInEffect && ClaudeOwnSessionsOnly;

    // Whether a task's first session may be asked to shorten a long title the user typed (Deskbar task 07485e7f; the user:
    // "make keeping titles an option"). OFF by default: a title he typed stays as he typed it, and Deskbar's first message
    // never asks the session to rename it (ClaudeStart.TitleAsk). ON restores task e487e2e6's behaviour: a title past 60
    // characters (and not short at the source) is asked to become a few words, his own words kept as the chat's first
    // message. Stored as it reads, so every existing state.json, which lacks the key, is off. Manage's box and
    // `claude-shorten-titles on|off`.
    public bool ClaudeShortensTitles { get; init; }

    // What actually happens: the ask is part of the first message of a session on a task, so it needs the tasks on. The
    // choice above is kept, so turning the tasks back on brings it back as it was.
    [JsonIgnore] public bool ClaudeShortensTitlesInEffect => ClaudeTasksInEffect && ClaudeShortensTitles;

    // Whether Deskbar resumes the Claude Code sessions of open tasks that are no longer running (ClaudeSessions in the
    // app; design docs/superpowers/specs/2026-11-23-tasks-open-claude-sessions-design.md, "Keeping open tasks running"
    // and "The setting"): after a reboot, a crash or a closed VS Code window, `claude --bg --resume` brings each back.
    // The spec asks for a switch that turns the automatic resume off without turning off the rest of the feature, so
    // the board still follows Claude's list of live sessions and unknown sessions still get tasks. On by default, and
    // stored as its NEGATION for the reason NoClaudeSkill is: every existing state.json lacks the key and reads false.
    public bool NoClaudeResume { get; init; }

    // The stored choice, what Manage's box and `claude-resume on|off` set. Not stored.
    [JsonIgnore] public bool ClaudeResume => !NoClaudeResume;

    // What actually happens: resuming is part of the task feature, so it only runs while that is in effect. The choice
    // above is kept, so turning the tasks back on brings the resume back as it was.
    [JsonIgnore] public bool ClaudeResumeInEffect => ClaudeTasksInEffect && ClaudeResume;

    // Whether Deskbar keeps waiting sessions' prompt caches warm (task c7626c04, KeepWarm in Core, ClaudeSessions in the
    // app; design docs/superpowers/specs/2026-11-29-keep-warm-while-held-design.md): about 50 minutes after the last call
    // of a session whose task asks the user something, or whose work the cap holds, one tiny turn keeps its cache alive,
    // so the answer does not reload the whole conversation. On by default, stored as its NEGATION for the reason
    // NoClaudeResume is: every existing state.json lacks the key and reads false. Manage's box and `keep-warm on|off`.
    public bool NoClaudeKeepWarm { get; init; }

    // The stored choice. Not stored.
    [JsonIgnore] public bool ClaudeKeepWarm => !NoClaudeKeepWarm;

    // What actually happens: a round resumes sessions, so it runs only while the automatic resume does.
    [JsonIgnore] public bool ClaudeKeepWarmInEffect => ClaudeResumeInEffect && ClaudeKeepWarm;

    // Whether a background Claude session's permission questions are put on its task's page, with Allow and Deny, beside
    // Claude Code's own terminal dialog (Allow / Deny from a task's page; RemoteControl.Permission, PermissionDesk). It
    // adds a PermissionRequest hook to ~/.claude/settings.json, which decides what Claude may run on the machine, so it is
    // OFF by default (the PM's ruling) and stored as it reads: every existing state.json lacks the key, which is off.
    public bool ClaudePermissions { get; init; }

    // What actually happens: the hook lives in the same files as the task hooks and answers only for a session with a
    // task, so it needs sessions to keep their tasks. The choice above is kept, so turning the tasks back on brings it back.
    [JsonIgnore] public bool ClaudePermissionsInEffect => ClaudeTasksInEffect && ClaudePermissions;

    // Whether a session that writes a plan picks for itself how to carry it out, subagent-driven or native, instead of
    // asking the user (task 1d9b2ce5; PlanExecution in Core, RemoteControl.ToolRan). The superpowers writing-plans skill
    // ends every plan with that question, and most users cannot tell which to pick, so Petre asked (2026-11-28) for the
    // session to decide and for the choice to be a setting that is ON by default. Stored as its NEGATION for the reason
    // NoClaudeResume is: every existing state.json lacks the key and reads false. Manage's box and
    // `claude-plan-choice on|off`.
    public bool NoClaudePlanChoice { get; init; }

    // The stored choice. Not stored.
    [JsonIgnore] public bool ClaudePlanChoice => !NoClaudePlanChoice;

    // What actually happens: the line reaches a session through the task hooks (a PostToolUse entry on the Skill tool,
    // ClaudeHooks.SkillEntry), so it needs sessions to keep their tasks. The choice above is kept, so turning the tasks
    // back on brings it back as it was.
    [JsonIgnore] public bool ClaudePlanChoiceInEffect => ClaudeTasksInEffect && ClaudePlanChoice;

    // Whether Deskbar plays Windows' notification sound when a task starts waiting on the user (Deskbar-reports #12,
    // QuestionChime in Core, QuestionChimes in the App): Manage's "Play a sound when a task asks you something" and
    // `question-sound on|off`. OFF by default, as the report asked for a mild beep for those who want one, and stored as it
    // reads: every existing state.json lacks the key, which is off.
    public bool QuestionSound { get; init; }

    // Whether Deskbar keeps the manager session running (task 21fa2d8a, ManagerKeeper in Core, ManagerActions.Tick in the
    // App), so it stays in the Claude phone app over remote control: the stored manager resumed, with no turn, when Claude
    // Code's daemon retires it. Manage's "Keep the manager running for the phone app" and `manager-keep on|off`.
    // On by default, as the user asked for it always, and stored as its NEGATION for the reason NoClaudeResume is: every
    // existing state.json lacks the key and reads false.
    public bool NoKeepManagerRunning { get; init; }

    // The stored choice. Not stored.
    [JsonIgnore] public bool KeepManagerRunning => !NoKeepManagerRunning;

    // What actually happens: the manager is part of the task feature, so it is kept only while that is in effect.
    [JsonIgnore] public bool KeepManagerRunningInEffect => ClaudeTasksInEffect && KeepManagerRunning;

    // THE TEAM INTAKE (part 2 of the PR comment watch, docs/superpowers/specs/2026-12-09-pr-comment-watch-design.md, "team
    // intake"): the repositories, "owner/repo" each, whose open issues with the label `claude` and no assignee this PC's
    // Claude inbox (ClaudeInbox in Core, built in App.Inbox.cs) takes, assigning them to its own login and claiming them.
    // Manage's "Team intake" box and `intake list|add|remove` set it, both through TeamIntake.Normalised, so it holds no
    // blanks, no malformed lines and no repository twice in two cases. Empty in every state.json that predates it.
    public IReadOnlyList<string> TeamIntakeRepos { get; init; } = [];

    // THE USER'S CLAUDE DUET CHAT (Deskbar-reports #174 and #175, DuetChat in Core): the id of the cloud session the project
    // assistants send what needs the user. Settings' "Claude Duet chat" box and `duet-chat <id or link>|off` set it, both
    // through DuetChat.Id. Null in every state.json that predates it and while it is off: nothing is sent to Duet.
    public string? DuetChatId { get; init; }

    // The threads this PC's Claude inbox leaves for good, by IssueLink.Key ("owner/repo#n", lower case): another PC's claim
    // on them was earlier than this PC's (ClaudeInbox's take, "this PC lost"). Kept here so a restart does not take the
    // thread again and post a second claim; ClaudeInbox reads it back as a set every tick. Only ever grows: a lost thread is
    // another PC's for good, and each entry is a few dozen bytes.
    public IReadOnlyList<string> InboxLeftAlone { get; init; } = [];

    // THE TASK-ISSUE SWITCHES (spec docs/superpowers/specs/2026-12-10-task-issue-design.md, "Which repository, and when the
    // issue is opened"): per owner and per "owner/repo", lower case, whether Deskbar keeps a GitHub issue for the tasks
    // working in that repository. `task-issues on|off|clear <owner|owner/repo>` sets them (WorkspaceManager.SetTaskIssueSwitch);
    // TaskIssueRepos.IsOn reads them. None in every state.json that predates it, as the property is simply absent there.
    public IssueRepoSwitches TaskIssueSwitches { get; init; } = IssueRepoSwitches.None;

    // MERGE IS ENOUGH (Deskbar#1409, Tasks/MergeIsEnough.cs): the repositories, "owner/name" in lower case, whose merged pull
    // request ends the change with no deploy step: no hollow ring, no deploy reminder, `task done` right after the merge.
    // `repo set <owner/name> --merge-is-enough|--no-merge-is-enough` sets it (WorkspaceManager.SetMergeIsEnough); TaskService
    // reads it fresh through its MergeIsEnoughRepos delegate. Empty in every state.json that predates it.
    public IReadOnlyList<string> MergeIsEnoughRepos { get; init; } = [];

    // The model Deskbar names when it starts a Claude Code session on a task (ClaudeStart.Arguments; design
    // docs/superpowers/specs/2026-11-25-session-model-pick-design.md), what `claude-model <name>` sets. Null in every
    // state.json that predates it, and null or blank means ClaudeStart.DefaultModel: a start always names a model, so
    // there is no value that hands the choice back to Claude Code's own settings.
    public string? ClaudeTaskModel { get; init; }

    // THE ONE REPOS FOLDER (task 6edcc65a): the folder the New workspace dialog offers a workspace's folder inside, as a
    // subfolder named after the workspace or one already there. Null until a workspace is made with a folder; until
    // then the dialog guesses it (WorkspaceFolders.GuessReposFolder). Creating a workspace with a folder stores that
    // folder's parent here, so the next dialog starts where the last one ended.
    public string? ReposFolder { get; init; }

    // THE REMOTE LINK'S SETTINGS (docs/superpowers/specs/2026-12-07-remote-sessions-design.md, plan
    // docs/superpowers/plans/2026-12-07-remote-sessions-link.md task 6). All default so that a state.json written before
    // the link existed loads unchanged, with the role off.
    //
    // The role switch, "Run Claude sessions for another PC": when true this PC listens for the other one (the client
    // always dials the server, never the other way). A machine may be server and client at once.
    public bool RemoteServer { get; init; }

    // Whether the Claude inbox (ClaudeInbox, App.Inbox.cs) takes threads labelled `claude` on this PC (`me`, its
    // WorkspaceManager.MachineId): only on THE MAIN PC, the one the person picked (MainPc in Core says why and where it is
    // kept), and never on a PC that runs sessions for another one, paired or not.
    // History: every PC with the same gh login used to take, and the first claim won the thread (InboxRules.EarliestClaim).
    // A server is always on and answers first, so it won and made the task on a board nobody reads: stock PR 754 on
    // 2026-12-13 on a paired server, which Deskbar #1250 stood down only while a client was paired, then stock-deploy#595
    // on 2026-12-14 on an unpaired one, which that rule did not cover. Hence a main PC named by the person: one PC takes,
    // every other one never does, and before anybody picks, none does.
    public bool ClaudeInboxInEffect(Guid me) => ClaudeTasksInEffect && !RemoteServer && MainPcId == me;

    // THE MAIN PC AS THIS PC LAST READ IT (MainPc in Core; App.MainPc.cs reads the login's gist once a minute and stores the
    // answer here through WorkspaceManager.RememberMainPc). Kept in state so that a PC that cannot reach GitHub, or has just
    // started, carries on with the last answer instead of guessing.
    //   MainPcId      the main PC's machine id (WorkspaceManager.MachineId on that PC); null while nobody is main.
    //   MainPcName    its machine name, for Manage's line; null with the id.
    //   MainPcReadAt  when the gist was last read successfully; null before the first read, so Manage can tell "not read
    //                 yet" from "nobody picked".
    //   MainPcSetAt   when the person made that PC main (MainPcMark.SetAt). The Claude inbox on the main PC counts another
    //                 machine's claim under the login from before this as left over (Deskbar task ee1dd4d3); null in a
    //                 state.json from before it was kept, until the next read fills it in, and then every claim counts.
    //   MainPcGistId  the gist's id once found or made, so a read is one call rather than a search of every gist; null
    //                 until then, and dropped when the gist is gone.
    // All null in every state.json that predates the main PC, which reads as "nobody picked": no inbox until the person picks.
    public Guid? MainPcId { get; init; }
    public string? MainPcName { get; init; }
    public DateTimeOffset? MainPcReadAt { get; init; }
    public DateTimeOffset? MainPcSetAt { get; init; }
    public string? MainPcGistId { get; init; }

    // "Root folder for remote work": where the server puts the work the other PC sends. Null until set.
    public string? RemoteWorkRoot { get; init; }

    // The private address the server listens on. Null means ListenAddresses.Default (the Tailscale address when there is
    // one); the link never binds 0.0.0.0 or ::.
    public string? RemoteListenAddress { get; init; }

    // The server's port. Null means LinkEndpoint.DefaultPort.
    public int? RemotePort { get; init; }

    // WHERE EACH REPO'S TASK SESSIONS RUN (remote sessions step 3, plan
    // docs/superpowers/plans/2026-12-10-remote-sessions-step3.md, PR C; SessionHosting in Core): by repo folder key
    // (SessionHosting.KeyOf, lower case), a word: "here", "server", or a server's machine name or label. A repo not named
    // here is "auto" since server-first placement PR 3 (docs/superpowers/specs/2026-12-12-server-first-placement-design.md):
    // servers first, this PC as the overflow, and plain this PC while no server is paired. An older "busy" reads as auto.
    // Set only by `remote run-on` until PR 4 gives it a Manage control. Null in every state.json that predates it.
    public IReadOnlyDictionary<string, string>? SessionHosts { get; init; }

    // THE SPILL-OVER LIMIT (Deskbar task ee23c798, WorkspaceManager.SpillOver.cs). Petre: "options for how to avoid
    // overcrowding workspaces, maybe open new workspaces", and he picked "the new window goes to iam.ge 2". When a new
    // window lands in a workspace that already holds this many windows, it goes to "<name> 2" instead, made on demand
    // beside it and removed once empty. Null in every state.json before it, which reads as the default (on, at
    // DefaultSpillLimit); 0 turns spill-over off. What `spill-limit` and the Windows tab's box set.
    public int? SpillLimit { get; init; }

    /// <summary>The default spill-over limit (see SpillLimit).</summary>
    public const int DefaultSpillLimit = 10;

    // The limit in force: the stored number, or the default when never set. 0 means off. Not stored.
    [JsonIgnore] public int SpillLimitInEffect => SpillLimit ?? DefaultSpillLimit;


    // THE OVERFLOW LINE (server-first placement PR 3, SessionPlacement in Core): when no server has room for a start under auto,
    // it runs on this PC only while overflow is on and this PC is under all three lines: the CPU and memory averages over
    // the busy hold's window, and the sessions in a turn. Each can be set stricter than this PC's ordinary gates. Stored as "off" so every state.json before it reads as on. Null lines
    // are this PC's ordinary gates: the machine-busy hold's CPU and memory thresholds and the session cap (Petre,
    // 2026-12-13: "start sessions that are held when there's availability and don't wait for the remote server to be
    // available"). Set by `remote overflow`.
    public bool OverflowOff { get; init; }
    public int? OverflowCpu { get; init; }
    public int? OverflowMemory { get; init; }
    public int? OverflowSessions { get; init; }

    // What placement reads of the overflow settings. Not stored.
    [JsonIgnore] public Remote.OverflowSettings Overflow =>
        new(!OverflowOff, OverflowCpu ?? BusySettings.Cpu, OverflowMemory ?? BusySettings.Memory, OverflowSessions ?? ClaudeMaxSessionsInEffect);

    // THIS SERVER'S LABELS (server-first placement PR 3): words the person gives a server so a task can ask for it with
    // `task start <id> --on <label>`. Sent to the client in the Welcome's HostInfo.Labels, beside the OS, which counts as a
    // label of its own. Lower case, each once. Set by `remote labels`; null when none.
    public IReadOnlyList<string>? RemoteLabels { get; init; }

    // WHAT EACH MACHINE IS FOR, in the person's words (Deskbar task baf4e710): read by the placement check
    // (Remote.PlacementCheck) on the PC that keeps the task list, beside what it assumes of this PC and the servers. Petre:
    // "it may actually need the remote pc, when it's about migrations in stock repo, for example": the check cannot know
    // that from a task's words, so he says it once here. Set by `remote hints`; null when none.
    public string? PlacementHints { get; init; }

    // This machine's id on the link, made on first use (WorkspaceManager.MachineId) and kept. It exists instead of using
    // the machine name because the id survives a rename of the PC, so a peer still recognises the same PC.
    public Guid? MachineId { get; init; }

    // THE CAP ON RUNNING SESSIONS (C1 of the limit-resume fix, 2026-11-28). When the five-hour limit reset that day, the
    // keeper resumed 132 limit-stopped sessions in about nine minutes, each with a cold prompt cache rewriting its whole
    // conversation, and the limit was used up again in six minutes. Nothing capped how many ran at once. So every start and
    // wake Deskbar makes on its own goes only while fewer than this many task sessions are running (ClaudeRunning in Core;
    // ClaudeSessions applies it), and the rest wait their turn. The user's own click and his own comment are not capped.
    // Stored as the number; 0 in every state.json that predates it, which reads as the default. What
    // `claude-max-sessions <n>` and Manage's box set.
    public int ClaudeMaxSessions { get; init; }

    /// <summary>The default cap on running task sessions (see ClaudeMaxSessions).</summary>
    public const int DefaultClaudeMaxSessions = 10;

    // The cap in force: the stored number, or the default for 0 (never set). At least 1 always. Not stored.
    [JsonIgnore] public int ClaudeMaxSessionsInEffect => ClaudeMaxSessions <= 0 ? DefaultClaudeMaxSessions : ClaudeMaxSessions;

    // THE LAST USAGE READING (step 1 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md, UsageMeter): both
    // windows of the account's usage limit as the probe last read them, each with its share used, its reset and when it
    // was read. Kept here so the bar's usage line and `deskbar.cmd usage` have something to say right after a restart,
    // and so the pace of the design's step 3 can tell a stale reading from a fresh one. Null until the first reading and
    // in every state.json that predates it. ClaudeSessions writes it (WorkspaceManager.RecordUsage), merged with the last
    // so a reading that names one window keeps the other.
    public Tasks.UsageReading? Usage { get; init; }

    // WHAT THE DEAD RECKONING LEARNS ITS RATE FROM (UsageReckoning.Remember, Deskbar task 4ac85cbd): the five-hour window's
    // readings and the rate the window before taught, so a restart learns the window's rate again on its first sum instead
    // of pricing points at a guess for the half hour or more the window needs to teach one. Written with each reading
    // (WorkspaceManager.RecordUsage), read when ClaudeSessions starts and after an account switch. Null in every state.json that predates it,
    // which is a start with nothing learned, as before, so no migration.
    public Tasks.ReckoningMemory? ReckoningMemory { get; init; }

    // WHICH CLAUDE ACCOUNT Usage AND ReckoningMemory BELONG TO (Deskbar task c8971750, ClaudeSessions.Account.cs): the key
    // ClaudeAccounts.KeyOf gives (accountUuid/organizationUuid, no email). ClaudeSessions compares it with the signed-in
    // account at its first look after a start, so a /login made while Deskbar was closed drops the old account's figures
    // too. Null in every state.json that predates it: the first look then only records the account, as before.
    public string? UsageAccount { get; init; }

    // THE RATE EACH CLAUDE ACCOUNT LAST TAUGHT, by the same key as UsageAccount (Deskbar task d93834c0): dollars a point
    // differ between accounts ($4.01 on one, $1.90 to $3 on another), so a switch files the old account's rate here and
    // starts the new one from its own (WorkspaceManager.ForgetUsage), not from UsageReckoning.Start. An entry is written only by a
    // switch away from its account; while the account is signed in, ReckoningMemory is the fresher record. Null in every
    // state.json that predates it: the first switch to each account then starts from Start.
    public IReadOnlyDictionary<string, Tasks.ReckoningRate>? UsageAccountRates { get; init; }

    // WHEN THAT ACCOUNT TOOK OVER (Deskbar task f6fc30fc): the moment Deskbar saw the switch to UsageAccount. A prompt cache
    // belongs to one account, so every session's last call before it is cold, however recent (ResumeCompaction.Warm):
    // keep-warm leaves such a session alone, and a big one is compacted before a wake. Kept here, not in memory, because
    // a restart within the hour after a switch would otherwise count the old account's caches as warm again. Null in
    // every state.json that predates it, and while no switch has been seen: no call is cold for that reason.
    public DateTimeOffset? UsageAccountSince { get; init; }

    // THE USAGE INVESTIGATOR (step 2 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, UsageInvestigations in
    // Core). The model its session runs on: `usage-investigator-model <model>` sets it, null or blank is the default
    // (Sonnet; Haiku is the cheaper choice). The investigations a local day may start sessions for: 0, in every state.json
    // that predates it, reads as the default of four. And the investigations of the last two days, for the cooldown and
    // the one alert each may send. All three load as their defaults from a state.json without them, so no migration.
    public string? UsageInvestigatorModel { get; init; }
    public int UsageInvestigationsPerDay { get; init; }
    public IReadOnlyList<Tasks.UsageInvestigation>? UsageInvestigations { get; init; }

    // The model and the day's cap in force. Not stored.
    [JsonIgnore] public string UsageInvestigatorModelInEffect =>
        string.IsNullOrWhiteSpace(UsageInvestigatorModel) ? Tasks.UsageInvestigations.DefaultModel : UsageInvestigatorModel;
    // 0 (never set) is the default; -1 is a cap of none set by hand (WorkspaceManager.SetUsageInvestigationsPerDay).
    [JsonIgnore] public int UsageInvestigationsPerDayInEffect =>
        UsageInvestigationsPerDay switch { 0 => Tasks.UsageInvestigations.PerDay, < 0 => 0, var n => n };

    // THE MEMORY INVESTIGATOR (docs/superpowers/specs/2026-12-05-memory-investigator-design.md, MemoryInvestigations in Core):
    // the same three settings as the usage investigator's, kept apart because it is a second investigator with its own
    // cooldown and day. Model: null or blank is the default (Sonnet). Per day: 0, in every state.json that predates it, reads
    // as the default of four, -1 is none set by hand. The records of the last two days. No migration: all load as defaults.
    public string? MemoryInvestigatorModel { get; init; }
    public int MemoryInvestigationsPerDay { get; init; }
    public IReadOnlyList<Tasks.UsageInvestigation>? MemoryInvestigations { get; init; }

    // The model and the day's cap in force. Not stored.
    [JsonIgnore] public string MemoryInvestigatorModelInEffect =>
        string.IsNullOrWhiteSpace(MemoryInvestigatorModel) ? Tasks.MemoryInvestigations.DefaultModel : MemoryInvestigatorModel;
    [JsonIgnore] public int MemoryInvestigationsPerDayInEffect =>
        MemoryInvestigationsPerDay switch { 0 => Tasks.MemoryInvestigations.PerDay, < 0 => 0, var n => n };

    // THE USAGE AUDIT (docs/superpowers/specs/2026-12-07-usage-audit-design.md, UsageAudits in Core): which task holds the
    // audit of which range, so a second audit of the same window adds a line to the same task; and the explainers' records,
    // the investigators' kind (UsageInvestigation) for the keeper that stops them, kept apart from the investigations so an
    // explainer never counts as an open investigation. Audits kept 14 days, explainers two like the investigations; null
    // in every state.json that predates them.
    public IReadOnlyList<Tasks.UsageAuditRecord>? UsageAudits { get; init; }
    public IReadOnlyList<Tasks.UsageInvestigation>? UsageExplainers { get; init; }

    // THE USAGE ALARM (step 1 of docs/superpowers/specs/2026-11-29-usage-watch-design.md, section 2; UsageAlarm in Core):
    // the thresholds Petre set by hand with `usage-alarm <signal> <value>|off|default`, by signal name ("fast-burn"). A
    // signal not named here trips at its default (UsageAlarm.Defaults), one named with null is off. Null in every
    // state.json that predates it, which is every signal at its default, so no migration. Read with UsageAlarm.Threshold.
    public IReadOnlyDictionary<string, double?>? UsageAlarm { get; init; }

    // THE PACE (step 3 of docs/superpowers/specs/2026-11-29-usage-pacing-design.md, UsagePace): under ClaudeMaxSessions,
    // Deskbar's own work is capped to what the five-hour window can afford until it resets, with room kept for Petre.
    // Stored as "off" so every state.json that predates it reads as on, the design's default. What Manage's "Pace sessions
    // to the usage limit" box and `usage-pace on|off` set.
    public bool UsagePaceOff { get; init; }

    // The share of the five-hour window and of the week Deskbar's own work never spends (UsagePace, section 5 of the
    // design). Null means the default (15 and 10); 0 is a real choice, no reserve. What Manage's two boxes and
    // `usage-reserve <percent>` and `usage-reserve-week <percent>` set.
    public int? UsageReserve { get; init; }
    public int? UsageReserveWeek { get; init; }

    // The reserves in force. Not stored.
    [JsonIgnore] public int UsageReserveInEffect => UsageReserve ?? Tasks.UsagePace.DefaultReserve;
    [JsonIgnore] public int UsageReserveWeekInEffect => UsageReserveWeek ?? Tasks.UsagePace.DefaultWeekReserve;

    // What the pace reads of the settings. Not stored.
    [JsonIgnore] public Tasks.PaceSettings PaceSettings =>
        new(!UsagePaceOff, ClaudeMaxSessionsInEffect, UsageReserveInEffect, UsageReserveWeekInEffect);

    // THE MACHINE-BUSY HOLD (Deskbar task c454d19a, MachineLoad and BusyPause in Core): while the CPU or memory average over
    // the window stays at or over its threshold, Deskbar's own work waits (the pace is 0) and working background sessions
    // are asked to finish their step and wait. Stored as "off" so every state.json that predates it reads as on. Null
    // thresholds and window mean the measured defaults (80% CPU, 90% memory, 2 minutes). What Manage's "Hold Deskbar's
    // work while the machine is busy" box and `machine-busy`, `machine-busy-cpu`, `machine-busy-memory` and
    // `machine-busy-minutes` set.
    public bool MachineBusyOff { get; init; }
    public int? MachineBusyCpu { get; init; }
    public int? MachineBusyMemory { get; init; }
    public int? MachineBusyMinutes { get; init; }

    // CLOSED TASKS' WORKTREES ARE REMOVED BY DEFAULT (Deskbar task f3a15645, WorktreeSweep in Core, the spec
    // docs/superpowers/specs/2026-12-05-done-task-cleanup-design.md). Stored as "off" so every state.json that predates it reads
    // as on, as MachineBusyOff does. Only `worktree-cleanup on|off` sets it: the spec gives it no Manage box. A deliberate
    // `cleanup` still runs with it off.
    public bool NoWorktreeCleanup { get; init; }

    // Whether Deskbar sweeps by itself. Not stored.
    [JsonIgnore] public bool WorktreeCleanup => !NoWorktreeCleanup;

    // What the machine-busy hold reads of the settings. Not stored.
    [JsonIgnore] public Tasks.BusySettings BusySettings =>
        new(!MachineBusyOff, MachineBusyCpu ?? Tasks.MachineLoad.DefaultCpu, MachineBusyMemory ?? Tasks.MachineLoad.DefaultMemory,
            MachineBusyMinutes ?? Tasks.MachineLoad.DefaultMinutes);

    // What a start passes to `--model`. Not stored.
    [JsonIgnore] public string ClaudeTaskModelInEffect =>
        string.IsNullOrWhiteSpace(ClaudeTaskModel) ? Tasks.ClaudeStart.DefaultModel : ClaudeTaskModel;

    // Whether the focused window, and the window in front on each other screen, get an outline on the screen itself
    // (FocusRings in Core, WindowRings in the app). Petre: "can you give each active window a ring, same in color as
    // in the bar?", then "go with proposed", where the proposal was on by default with a box in Manage. Stored as its
    // NEGATION for the reason NoClaudeSkill is: every existing state.json lacks the key and reads false, which is on.
    public bool NoFocusRing { get; init; }

    // The reading the app wants. Not stored.
    [JsonIgnore] public bool FocusRing => !NoFocusRing;

    // Whether the band behind the bar's workspace rows lets the desktop show through (85% of the bar's colour kept,
    // BarSurface.SeeThrough and FloatingBar.Surface.cs in the app) or is as flat as the rest of the bar. Petre picked
    // it over a grain texture: "let's take that instead, 85%". Stored as its NEGATION for the reason NoFocusRing is:
    // every existing state.json lacks the key and reads false, which is on.
    public bool NoSeeThrough { get; init; }

    // The grain's setting, which 2.5.120 shipped and this replaced: true when the user unticked the grain, which
    // meant "a flat bar", so it still means a flat bar here, rather than a bar that turns see-through on update.
    // Only read; SetSeeThrough clears it once the user chooses again.
    public bool NoGrain { get; init; }

    // The reading the app wants. Not stored.
    [JsonIgnore] public bool SeeThrough => !NoSeeThrough && !NoGrain;

    // The theme's name (ThemePalette: "midnight" or "paper", Deskbar task a9475f99). A name rather than the enum, so a
    // state.json from a version with more themes still loads here: a name this one does not know reads as Midnight, and
    // so does a file without the key. The app draws in it from its next start (Theme.cs says why).
    public string? Theme { get; init; }

    // The reading the app wants. Not stored.
    [JsonIgnore] public Theming.DeskbarTheme ThemeInEffect => Theming.ThemePalette.Named(Theme) ?? Theming.DeskbarTheme.Midnight;

    // Whether the previous workspace's item ("↩ <previous>", WorkspaceJumps.BackItem) is drawn at the end of every
    // screen strip, in the current workspace's titled list and as a button on Windows' taskbar. A user did not want
    // it and had no way to turn it off, so it is a choice (Manage's box, `previous-workspace on|off`).
    //
    // NULL MEANS NOBODY HAS CHOSEN, and then the default depends on the desk (WorkspaceJumps.BackItemWanted): on
    // when the window list is on the screen strips AND Windows' taskbar auto-hides, off otherwise. Petre: "make it
    // on by default if top strip is used", "and taskbar is autohide". With both, the strips are where you look
    // and the taskbar is mostly out of sight, so the item is the quickest way back; without them it is clutter.
    // The same shape as QuietTaskbarChoice: a fact of the machine decides until a choice is made, and a choice
    // holds whatever the desk does after. Pinned workspaces' own items are not affected: pinning is something the
    // user opts into, and an item that flips to "↩ <previous>" inside a pinned workspace is part of it.
    public bool? PreviousWorkspaceItemChoice { get; init; }

    // Petre: "i want it configurable" -- the Alt+Tab-style workspace switcher's chord.
    //
    // Stored as the TEXT the user typed, not as a parsed Chord: state.json stays readable
    // and hand-editable, Chord.Parse stays the single place that decides what a shortcut
    // means, and no serializer has to know about virtual-key codes. Same init-property/
    // no-migration pattern as everything above -- an older state.json with no such key
    // deserializes straight to the default.
    //
    // Nothing reads this property directly; WorkspaceManager.SwitcherShortcut does, and
    // falls back to the default for anything unusable.
    public string SwitcherShortcut { get; init; } = DefaultSwitcherShortcut;

    // Petre: "i think ctrl+tab was commonly used for something, give me other something+tab".
    // He was right -- Ctrl+Tab moves between tabs in browsers, VS Code, Rider, Explorer and
    // Office, and a global hotkey is EXCLUSIVE, so binding it takes that away from all of them
    // for as long as Deskbar runs.
    //
    // Win+Ctrl+Tab was chosen by MEASUREMENT, not by guessing. Every *+Tab candidate was tried
    // against RegisterHotKey on a real machine, and this was the only one whose forward AND
    // reverse (+Shift) halves were both free: Alt+Tab, Win+Tab, Ctrl+Alt+Tab and Win+Alt+Tab
    // are all already owned by the shell or something running.
    //
    // It also turns out to be the mnemonically right answer. Win+Ctrl is Windows' OWN
    // virtual-desktop prefix -- Win+Ctrl+Left/Right switches desktop, Win+Ctrl+D creates one,
    // Win+Ctrl+F4 closes one -- and a Deskbar workspace IS a virtual desktop. So
    // Win+Ctrl+Tab ("walk them by recent use") lands directly beside Win+Ctrl+arrows ("walk
    // them in order"), which is the association a user already has.
    //
    // One caveat worth knowing rather than discovering: releasing the Win key on its own opens
    // Start. Pressing Tab while it is held is what prevents that, so the gesture is safe, but
    // it is the reason a Win-based chord needs a real key press to confirm rather than just a
    // successful registration.
    public const string DefaultSwitcherShortcut = "Win+Ctrl+Tab";

    // QUICK FIND's chord (docs/superpowers/specs/2026-11-04-quick-find-design.md, "The shortcut"): the box
    // that finds any window, tab or app. Stored as text for the same reasons as SwitcherShortcut above, read
    // through WorkspaceManager.QuickFindShortcut, which falls back to the default for anything unusable.
    // Same init-property/no-migration pattern: an older state.json loads with the default.
    public string QuickFindShortcut { get; init; } = DefaultQuickFindShortcut;

    // The app had held to exactly ONE global hotkey, and the reason was the price of eleven exclusive chords
    // that bound by list position, not a rule that only one may ever exist. One more for the feature Petre
    // reaches for most is a small price. Chosen the way Win+Ctrl+Tab was, by measurement: of six candidates
    // tried against RegisterHotKey on his machine, Win+Ctrl+F, Win+Ctrl+Q and Win+Alt+F were taken and this
    // was the first free one (docs/superpowers/notes/2026-11-04-quick-find-probes.md). PowerToys binds it to
    // Command Palette by default; anyone running that changes it on Manage > Shortcuts.
    public const string DefaultQuickFindShortcut = "Win+Alt+Space";


    // Petre, on the update check (#71): "an opt-out setting -- this would be the app's only
    // phone-home behaviour."
    //
    // Opt-OUT rather than opt-in, and default ON: an update check nobody knows to switch on is an
    // update check that never runs, and the whole point is that a portable exe cannot update
    // itself. Defaulted here by the initializer rather than as a nullable, because unlike
    // BarScale there is no third state worth distinguishing -- "never configured" and "on" want
    // exactly the same behaviour, and an older state.json with no such key gets it.
    //
    // What it gates is the network call and nothing else. Everything about the check is inert
    // without it: no request leaves the machine, and nothing is announced.
    public bool CheckForUpdates { get; init; } = true;

    // How often the automatic check offers an ordinary update (task 5e1e1a12, Deskbar.Core.Updates.UpdateCadence).
    // UpdateEveryRelease: offer each release as soon as it is out, the way every copy did before. Off by default:
    // every merge to main releases, and Petre wants that stream on his copy only, so everyone else gets at most one
    // ordinary offer a day (critical releases still come at once). A box in Manage for the GitHub copy.
    // LastUpdateOffer: when the automatic check last showed an offer, which is what the day counts from. Null until
    // the first successful check of a build with this rule, which stamps it. LastUpdateOfferVersion: the version
    // that offer was for, so a critical release is offered at once only until an offer has covered it. A
    // state.json without these keys loads as off and never stamped, so no migration.
    public bool UpdateEveryRelease { get; init; }
    public DateTimeOffset? LastUpdateOffer { get; init; }
    public string? LastUpdateOfferVersion { get; init; }

    // Install updates by themselves (Deskbar.Core.Updates.AutoInstall has the rules). OFF by default and opt-in, a box
    // in Manage under the check: the app has never replaced itself without a yes, and a copy starts doing so only when
    // its owner asks. On, a release the cadence above would offer is downloaded quietly and Deskbar restarts into it
    // once the user has been away from the keyboard and mouse for a few minutes. It means nothing while CheckForUpdates
    // is off, nor in the Store copy or a test build. A state.json without the key loads as off, so no migration.
    public bool AutoUpdate { get; init; }

    // Whether the bar docks to a screen edge as an app bar, the way the taskbar does, so windows keep
    // clear of it (see the docking section of FloatingBar). Petre, once it worked: "make this a config
    // setting and disable by default" ("docking i mean").
    //
    // OFF by default, so nobody's screen loses a strip they did not ask to give up. A setting rather than
    // a menu item: it is a choice about how the app sits on the desk, made once, not something reached
    // for in passing. Which edge is decided when it docks (the side the bar is nearer to) and remembered
    // in FloatingBarState.DockedEdge while docked.
    public bool DockBar { get; init; }

    // Whether Deskbar holds Windows' "Show flashing on taskbar apps" off while it runs, and puts it back when it
    // stops (TaskbarFlashing in Core, TaskbarFlashingSwitch in the app). Petre, whose auto-hidden taskbar "keeps
    // popping up when i don't need it" because a flashing app holds it up: "set the flashing off, so that without
    // deskbar taskbar still does its thing".
    //
    // NULL means nobody chose, and then it FOLLOWS AUTO-HIDE: on while Windows' taskbar auto-hides, off while it
    // is always shown (TaskbarFlashing.Wanted). Petre, 2026-11-19, after his taskbar kept coming up with the box
    // unticked: "can you do a default for that if the taskbar is hidden?". A flash only holds an auto-hidden
    // taskbar up, so that is the one case where the default does anything anyone can see, and Deskbar puts the
    // Windows setting back when it stops, so nothing stays changed. True or false is a choice made with Manage's
    // box, and it then holds whatever auto-hide does.
    //
    // A NEW KEY, not the old bool `QuietTaskbar` made nullable. Builds 2.4.77 to 2.5.0 wrote `"QuietTaskbar":
    // false` into every state.json whether anyone unticked anything or not, so a stored false there cannot be
    // told apart from a real choice, and reading it as one would keep the default from ever reaching the people
    // it is for. The old key is no longer read; it rides along in Extra, so a downgrade still finds it. This is
    // only the wish; what the switch was before Deskbar took hold is in a marker file, not here
    // (TaskbarFlashing.MarkerName).
    public bool? QuietTaskbarChoice { get; init; }

    // Docked ACROSS the line between two screens rather than on one screen's edge. Petre: "let's try docking it
    // so that it shows in the middle of the two monitors", "so left half is on the left, right on the right, as
    // an option". Off by default, and only meaningful with DockBar on and a second screen beside the bar's.
    public bool DockAcrossScreens { get; init; }

    // The Deskbar Pro reminder's two dates (ProReminder in Core.Licensing has the schedule). Since: the local
    // date of the first start of a build that has the reminder, stamped once by the app and never moved, so
    // the two quiet weeks count from then for new and existing copies alike. DismissedOn: the local date
    // "Not now" was last pressed, so the line stays away for the rest of that day. Both null until set, and a
    // state.json without them loads as never stamped and never dismissed, so no migration.
    public DateOnly? ProReminderSince { get; init; }
    public DateOnly? ProReminderDismissedOn { get; init; }

    // The manager session Deskbar last started (Deskbar.Core.Tasks.ManagerSession): its full session id and the local
    // day it was started on, so a click or `task manager` after a restart attaches to or resumes today's manager
    // instead of starting a second one. Null until the first start; a state.json without the key loads null, so no
    // migration. The record is a positional record with a DateOnly, which System.Text.Json reads and writes as is.
    public Tasks.ManagerRecord? Manager { get; init; }

    // The space left between tiled windows and around the grid's edge, in pixels at 100% scaling (the tiler
    // scales it by each monitor's DPI). Read as written: SetTileGap keeps it within 0..64, and a state.json
    // without the key loads the default, so no migration.
    public const int DefaultTileGap = 8;
    public int TileGap { get; init; } = DefaultTileGap;

    // There is no tiling on/off switch any more: ExperimentalTiling was removed on 2026-11-19 and tiling is
    // always available (see TilingGate). Its key in an older state.json is simply ignored on load.

    // The groups workspaces belong to. Membership lives on the workspace as GroupId; this holds the
    // group's own name and colour. (Older files also record an anchor workspace per group, from the
    // child workspaces that were removed; Migrated turns those into plain groups.)
    //
    // Empty by default, so a state.json written before groups loads without migration in the
    // deserializer's sense. It still needs Migrated below, because older files record nesting a
    // different way.
    public IReadOnlyList<Group> Groups { get; init; } = [];

    // The stats line (CPU, memory, disk, GPU) pulled out of the bar into its own small always-on-top window, and where
    // that window sits (DIPs, screen coordinates). The owner wants the numbers while a game or another full-screen window
    // covers the bar. Null means the stats were never detached, which is every state.json written before this key and
    // every fresh install: the line stays on the bar. Shown false keeps the position for the next time it is detached.
    public DetachedStatsState? DetachedStats { get; init; }

    // Where the tasks window (the app's TasksWindow, "a separate page for all tasks") was last left: its rectangle on
    // screen in device pixels and whether it was maximized. Null until it is first closed or moved, which is every
    // state.json written before this key: the window then opens beside the bar. Device pixels rather than DIPs, because
    // the screen it sat on may have its own scale; the window turns them into DIPs with that screen's DPI when it
    // opens there, and ignores them when no screen holds them any more.
    // OBSOLETE (a comment, not [Obsolete], because warnaserror): the floating tasks window is gone, replaced by the
    // docked panel below (TasksPanel). Nothing writes this after the panel is wired in; it stays only so old state
    // files still load, and it is ignored.
    public TasksWindowState? TasksWindow { get; init; }

    // The docked tasks panel (docs/superpowers/specs/2026-11-23-tasks-panel-design.md): whether it is open and how wide
    // it is, in DIPs. Null until it is first opened or resized, which is every state.json written before this key:
    // read it as TasksPanelState.Default (closed, default width) via `State.TasksPanel ?? TasksPanelState.Default`.
    public TasksPanelState? TasksPanel { get; init; }

    // Whether the tasks panel's view is the Inbox, with no panel state read as the default, which is the Inbox (task
    // 43a11881). The one way to ask outside the panel's own code: a `TasksPanel?.Inbox ?? false` or a
    // `{ TasksPanel.Inbox: true }` pattern reads a profile that never touched the panel as the List, and the review of
    // that change found exactly that miss in the permission hook. Not written to the file.
    [JsonIgnore]
    public bool TasksInbox => (TasksPanel ?? TasksPanelState.Default).Inbox;

    // The width of the manager's dock (task f171bca6, ManagerDockLayout), in DIPs, as the user last dragged it. Null
    // until the first drag, which is every state.json written before this key: read it as ManagerDockLayout.DefaultWidth.
    public double? ManagerDockWidth { get; init; }

    // Whether the manager's own docked panel (the app's TasksBoard.DockManager, task 71aae045: "open the manager session
    // separately from the main tasks, as a separate docked panel") was open when last left, so a start reopens it the way
    // TasksPanel.Open reopens the tasks panel. False in every state.json written before this key: closed.
    public bool ManagerDockOpen { get; init; }

    // The workspaces folded in the tasks panel's Inbox (task 3bec9b6d, "ability to collapse workspaces"): a click on a
    // workspace's caption hides that workspace's lines in every section and every tab (Petre picked "everywhere" over
    // "this section only"), until a click on any of its captions shows them again. Free tasks and those whose workspace is
    // gone are one run with no workspace; they fold under Guid.Empty (InboxWorkspaceGroups.FoldKey). Kept across opens and
    // restarts like the Filter sheet's boxes. Here and not in TasksPanelState because that record is compared by value
    // (WorkspaceManager.SaveTasksPanel, and a loaded one against the one saved), and a list inside it compares by reference,
    // so a reload would never equal what was saved. An empty default, so an older file loads with nothing folded.
    // Also holds InboxWorkspaceGroups.WithOthersKey while the With others section is folded (Deskbar task f61c239a).
    public IReadOnlyList<Guid> InboxFoldedWorkspaces { get; init; } = [];

    // The projects (step 1 of the project assistant design, 2026-12-16; Tasks/TaskProjects.cs has the model): since Deskbar
    // task 715d31b6 (2026-12-20, "just use the workspace groups") they are the bar's groups, worked out on every read
    // (TaskProjects.FromGroups), in the order their lines are drawn at the top of the Inbox (InboxProjects). Never written
    // to state.json: a group renamed, made, emptied or removed on the bar is the project renamed, made or gone at once,
    // with nothing to keep in step. Cheap: a pass over the workspaces (a few dozen).
    [JsonIgnore]
    public IReadOnlyList<TaskProject> Projects => TaskProjects.FromGroups(Workspaces, Groups);

    // LEGACY, read once: the projects as Settings kept them before they became the bar's groups (2026-12-16 to
    // 2026-12-20), under the key "Projects" they were written with. Migrated's ProjectsOntoGroups moves what hung off each
    // one's id to its group's id and clears this, so it is null in everything this build writes (WhenWritingNull keeps the
    // key out of new files), as Group.AnchorWorkspaceId is.
    [JsonPropertyName("Projects")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<TaskProject>? LegacyProjects { get; init; }

    // The projects open in the Inbox (InboxProjects): a project's tasks are folded under its line by default, and a click
    // on the line opens it until the next click. The OPEN ones are kept, not the folded ones, so a project starts folded.
    // A project that is gone leaves an id nothing reads, as a gone workspace does in InboxFoldedWorkspaces.
    public IReadOnlyList<Guid> InboxOpenProjects { get; init; } = [];

    // Each project's snooze (Deskbar task c6dc34b6, Tasks/ProjectSnoozes.cs): its once-only end, its every-weekend switch
    // and what the sweep last applied to its tasks, by project id. Only projects with something to keep have an entry
    // (ProjectSnoozes.Sweep drops the rest). Null in every older state.json: no project sleeps.
    public IReadOnlyDictionary<Guid, Tasks.ProjectSnooze>? ProjectSnoozes { get; init; }

    // THE PROJECT ASSISTANTS (step 2 of the project assistant design, 2026-12-16; plan
    // docs/superpowers/plans/2026-12-16-project-assistants.md). Each project has its own assistant, the manager machinery
    // limited to that project, running in its own folder under the manager folder (ManagerSession.AssistantFolderIn).
    // Its day's record is kept here by project id, the same ManagerRecord the single manager kept in Manager above, which
    // nothing writes once the assistants run. A group removed from the bar leaves an entry nothing reads (small, one per
    // group there ever was). Null in every state.json that predates the assistants: none.
    public IReadOnlyDictionary<Guid, Tasks.ManagerRecord>? Assistants { get; init; }

    // Each project's do-next list as its assistant last wrote it (`task project-next -`, TaskProjects.ProjectNext), by
    // project id. Apart from the assistant's record on purpose: a new day starts a new record, and the list should stay on
    // the project's line until the new day's assistant writes its own. Null in every older state.json: none written.
    public IReadOnlyDictionary<Guid, Tasks.ProjectNext>? ProjectNext { get; init; }

    // Each project's wake memory (Tasks/AssistantWakes.cs): the things already seen waiting and when its assistant was last
    // woken. Apart from the day's record so a new day does not make yesterday's questions news again. Null in every older
    // state.json: each project is seeded silently the first time it is looked at.
    public IReadOnlyDictionary<Guid, Tasks.AssistantWatch>? AssistantWatches { get; init; }

    // Whether the manager's docked panel makes room (task 4c4a78ce, the owner: "manager should have a checkbox for whether
    // it's on top of other windows or has other windows readjust their sizes; it should be off by default, meaning it should
    // cover the windows, not have them resize"). Off, the panel sits over the windows on the edge, topmost, and reserves
    // nothing, so no window is resized or moved for it; ticked (the page's "Make room"), it registers as an app bar as it
    // did before, and maximized windows, Snap and new windows keep clear of it. False in every state.json written before
    // this key: covers.
    public bool ManagerDockMakesRoom { get; init; }

    // Where a task window (the app's TaskDetailWindow, task dca4ebeb: "a separate view that will open a task in,
    // especially for longer tasks") was last left. ONE place shared by every task window (Petre: "remember size and
    // position"): the next task opened lands where the last one was closed or moved to. Null until a task window is first
    // closed or moved, which is every state.json written before this key; the window then opens at a default size,
    // centred on the screen in front. See TaskWindowState for the coordinates.
    public TaskWindowState? TaskWindow { get; init; }

    // The task windows open when the app was last left, each with its own place (Deskbar task de17bc89, Petre: "open
    // tasks should return to their places after deskbar is restarted"). TaskWindow above is the one place a NEW task
    // window opens at; this is the list a start reopens, every window where it was. Kept current as windows open, move
    // and close (so a crash loses only the last moves), and written whole by the board's Shutdown just before the
    // windows close with the app, which is when each one's workspace is read. Empty in every state.json written
    // before this key: nothing reopens.
    public IReadOnlyList<OpenTaskWindow> OpenTaskWindows { get; init; } = [];

    // The project assistants taken out of the dock into windows of their own (Deskbar task 1aae707f, "make it possible to
    // undock the iam.ge and other assistants so i can open multiple assistants as well"). An entry means that assistant
    // opens in its own window, at its own last place, until it is docked again; Open says whether the window is on screen,
    // so a start reopens it. Empty in every state.json written before this key: every assistant opens in the dock.
    public IReadOnlyList<AssistantWindow> AssistantWindows { get; init; } = [];

    // Whether the tasks window shows its Matrix (Covey's 2 by 2) rather than its List (Task 12, Ruling 28: "a List /
    // Matrix switch in the toolbar (remembered)"). False, the List, in every state.json written before this key.
    public bool TasksMatrix { get; init; }

    // VOICE NOTES (docs/superpowers/specs/2026-12-12-voice-notes-design.md, "Settings"): Manage's "Voice notes" section.
    // VoiceLanguage: which language a note is in, or Detect (the default, the enum's first member) to let Whisper choose
    // between English and Georgian for each note (Core.Voice.VoiceRoute). Stored by name, like every enum here.
    // VoiceKeepRecordings: whether the recording is kept with the task as a WAV and a play chip in the thread (on by
    // default, the owner's pick in the design); off, the WAV is deleted once its words are in the box. A state.json
    // without these keys loads as Detect and on, so no migration.
    public Voice.VoiceLanguage VoiceLanguage { get; init; }
    public bool VoiceKeepRecordings { get; init; } = true;

    // Manage's "Park task windows that don't need you" (Deskbar task 878ffef8, TaskWindowParking): a task window whose
    // task does not need Petre goes to its group's Parked workspace, and comes back when the task asks him something.
    // On by default, since Petre asked for it; off, the parked windows come back and nothing parks.
    public bool ParkTaskWindows { get; init; } = true;

    // VoiceMicrophone: which microphone a note records from (Deskbar task 7387962b, Core.Voice.MicrophonePick's header),
    // its endpoint id and the name it had when picked, so Manage can still name it while it is unplugged. Null, the value
    // in every state.json written before this key, is the Windows default capture device, as voice notes always used.
    public Voice.Microphone? VoiceMicrophone { get; init; }
    // VoiceGemini (pull request 2 of voice notes): which notes go to Google's Gemini CLI instead of Whisper. GeorgianOnly
    // (the default, the enum's first member, so a state.json without the key loads as it), Always or Never; Core.Voice.
    // VoiceRoute has the table and the fallback to Whisper when the CLI is missing, fails or times out.
    public Voice.VoiceGemini VoiceGemini { get; init; }


    // The version of the build that last saved this file, e.g. "2.1.44". JsonPersistenceStore stamps it on every
    // Save and StateVersionGate.Check refuses to load a file whose stamp is from a newer MAJOR version than the
    // running build. Within a major an older copy (the lagging Microsoft Store build) loads a newer file and
    // keeps what it understands; Extra below is what stops it dropping the rest. A stamp newer at any part also
    // makes the older build copy the file aside first (JsonPersistenceStore.KeepCopyIfNewer). Init property with no
    // default, so files written before this key load as null, which passes.
    public string? WrittenBy { get; init; }

    // Top-level fields of state.json this build does not know. A build that does not know a field an older or
    // newer build wrote carries it through Save unchanged, so switching between the Store copy and the GitHub
    // copy within a major loses no top-level setting (see "Shared state and version lag" in
    // docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md).
    //
    // A Workspace and a Bookmark carry a bag of their own (Workspace.Extra, Bookmark.Extra, added after 2.6.48
    // dropped every bookmark, Deskbar task 0bd17709). Other nested records (a rule, the bar's state) have none, so
    // a field a newer build adds INSIDE one of them is still dropped by an older save; the copy KeepCopyIfNewer
    // makes is what keeps it recoverable. Null when the file had nothing unknown,
    // which is the normal case and keeps the record's equality unaffected. The type is a mutable dictionary
    // because System.Text.Json fills extension data only into IDictionary or JsonObject; nothing here writes it.
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? Extra { get; init; }

    // --- asking about groups ------------------------------------------------------------------
    //
    // Every surface asks these rather than working membership out for itself. The bar, the
    // switcher and the move logic all need the same answers, and when they each computed their own
    // the answers drifted: that is how #85 happened, with the bar grouping rows one way and the
    // move operations reordering another.

    public Group? GroupOf(Guid workspaceId) =>
        Workspaces.FirstOrDefault(w => w.Id == workspaceId)?.GroupId is { } group
            ? Groups.FirstOrDefault(g => g.Id == group)
            : null;

    // The members of a group, in list order, which is the order the box draws them.
    public IReadOnlyList<Workspace> MembersOf(Guid groupId) =>
        Workspaces.Where(w => w.GroupId == groupId).ToList();

    // The list position a group's colour comes from when it has no colour of its own: its first
    // member's. Lane colours follow list position, and a group has one colour (#90), so it needs one
    // position rather than one per member.
    //
    // -1 for a group with no members at all, which the callers already handle as "no colour": every
    // surface that paints a lane accepts a null brush, because a hand-edited state.json has always
    // been able to produce one.
    //
    // Here rather than in the bar and the switcher separately, because both need the same answer and
    // #85 is what two surfaces computing their own answer looks like.
    public int ColourSlotOf(Group group) =>
        Workspaces.ToList().FindIndex(w => w.Id == MembersOf(group.Id).FirstOrDefault()?.Id);

    // Turns a pre-groups state.json into one that uses groups, and is a no-op on anything already
    // migrated or on a file that never had nesting.
    //
    // Before groups, a nested workspace carried ParentId pointing at its parent workspace. That
    // shape cannot express a group with a name and no parent workspace, so each distinct parent
    // becomes an ANCHORED group: the anchor is the parent, the name starts as the parent's name,
    // and the members are the parent together with its children.
    //
    // The parent joins its own group, which is the part worth stating. Under ParentId the parent
    // was outside the relationship and merely pointed at from below; a group is a set, and the
    // parent is in it. The anchored group this step produces is turned into a plain group by WithoutAnchors.
    //
    // ParentId is CLEARED on every workspace once this has run. Nesting no longer exists, so the old
    // reason for leaving it (a downgrade to an older build finding its nesting where it expects it)
    // is gone, and a stale ParentId is harmful: this step runs whenever Groups is empty, so a user who
    // later ungrouped everything would have the groups rebuilt from the leftover ParentIds on the next
    // start.
    AppState GroupsFromParentIds()
    {
        // Nothing to migrate, which also makes running it twice a no-op: the first run clears every
        // ParentId, so the second finds none and cannot build a second set of groups.
        if (Workspaces.All(w => w.ParentId is null)) return this;

        var cleared = this with { Workspaces = Workspaces.Select(w => w with { ParentId = null }).ToList() };

        // Groups already exist, so they win: the ParentIds are stale (an older build left them on the
        // records beside the groups it built from them) and are only cleared.
        if (Groups.Count > 0) return cleared;

        var parents = Workspaces
            .Where(w => w.ParentId is not null)
            .Select(w => w.ParentId!.Value)
            .Distinct()
            // A ParentId naming a workspace that no longer exists is dropped rather than turned
            // into a group with a missing anchor: the children simply come out ungrouped, which is
            // what the bar already drew for them.
            .Where(parent => Workspaces.Any(w => w.Id == parent))
            .ToList();

        if (parents.Count == 0) return cleared;

        var groups = parents
            .Select(parent => new Group(Guid.NewGuid(), Workspaces.Single(w => w.Id == parent).Name) { AnchorWorkspaceId = parent })
            .ToList();

        // parent id -> group id, for both the anchor itself and its children.
        var groupOf = groups.ToDictionary(g => g.AnchorWorkspaceId!.Value, g => g.Id);

        return this with
        {
            Groups = groups,
            Workspaces = Workspaces
                .Select(w => (w.ParentId ?? w.Id) is var key && groupOf.TryGetValue(key, out var group)
                    ? w with { GroupId = group, ParentId = null }
                    : w with { ParentId = null })
                .ToList(),
        };
    }

    // Brings any state.json, however old, up to the current shape. Three steps, each a no-op when it has
    // nothing to do, so running the whole thing twice changes nothing the second time (the manager
    // persists after loading and the next load migrates again).
    //
    //   1. GroupsFromParentIds: the pre-groups ParentId nesting becomes groups. Today's behaviour, and
    //      what it produces still carries the legacy anchor.
    //   2. WithoutAnchors: child workspaces are gone, so an anchored group becomes a plain named group.
    //   3. ProjectsOntoGroups: the projects Settings kept become the bar's groups (Deskbar task 715d31b6).
    //      After the group steps, so it matches against the groups as they will be drawn.
    public AppState Migrated() => GroupsFromParentIds().WithoutAnchors().ProjectsOntoGroups();

    // Moves what hung off each old project's id (LegacyProjects, from Settings) to the id of the group it becomes
    // (TaskProjects.MatchGroup: same name, else most shared workspaces): open in the Inbox, its snooze and its do-next
    // list. Then clears the old list, so a second run is a no-op.
    //
    // ONLY THE OLD IDS MOVE: a key that is no old project's id passes through as it is. That matters because an OLDER
    // build always wrote "Projects": [] (it had no ignore condition), so after this build saved group-keyed maps, an older
    // build's save (the Store copy, a Debug build on the real profile) brings back an empty list; a migration that kept
    // only mapped keys would then wipe every group's snooze and open state on the next start. An old project no group
    // matches (on Petre's machine Infra and Personal, never groups on the bar) is dropped with what hung off it. On a
    // clash (two old projects matching one group, or an entry under the group's id already) the entry already under the
    // group's id wins, then the earlier old project.
    //
    // THE ASSISTANTS' day records and wake memory are NOT carried: a record names a Claude session that runs in a folder
    // named by the OLD id (ManagerSession.AssistantFolderIn), so the group's assistant would resume and look for
    // transcripts in the wrong folder. Dropped, each group's assistant starts a fresh record and seeds its wake memory
    // silently, as on a new day. A session still running in an old folder is refused by the pipe ("no longer exists").
    //
    // THE SNOOZE keeps its applied marks: its tasks still carry the old id in TaskItem.SleepsWithProject, and the sweep
    // moves those marks to the group's id first (TaskBoard.RemarkProjectSleepers), so the sweep does not take every open
    // task again and a task Petre woke by hand stays awake.
    //
    // FOLDS: a group's id in InboxFoldedWorkspaces was its caption folded; it is a project now, folded by default through
    // InboxOpenProjects, so the old mark is dropped (otherwise the group button's view would keep it folded for good).
    AppState ProjectsOntoGroups()
    {
        if (LegacyProjects is null) return this;
        var groups = Projects;
        var legacy = LegacyProjects.Select(p => p.Id).ToHashSet();
        // Old id -> new id, for the old projects a group matches.
        var map = LegacyProjects
            .Select(p => (Old: p.Id, New: TaskProjects.MatchGroup(p, groups)))
            .Where(x => x.New.HasValue)
            .ToDictionary(x => x.Old, x => x.New.Value);
        // A key as it is after the move: a mapped old id becomes its group's, another old id goes, anything else stays.
        Maybe<Guid> KeyOf(Guid id) => map.TryGetValue(id, out var to) ? to : legacy.Contains(id) ? Maybe<Guid>.None : id;
        IReadOnlyDictionary<Guid, T>? Moved<T>(IReadOnlyDictionary<Guid, T>? byOld) =>
            byOld?
                // Entries already under a current key first, so they win a clash (see above); then the old list's order.
                .OrderBy(kv => legacy.Contains(kv.Key) ? 1 : 0)
                .Select(kv => (Key: KeyOf(kv.Key), kv.Value))
                .Where(x => x.Key.HasValue)
                .DistinctBy(x => x.Key.Value)
                .ToDictionary(x => x.Key.Value, x => x.Value);
        var groupIds = groups.Select(g => g.Id).ToHashSet();
        return this with
        {
            LegacyProjects = null,
            InboxOpenProjects = InboxOpenProjects.Select(KeyOf).Where(k => k.HasValue).Select(k => k.Value).Distinct().ToArray(),
            InboxFoldedWorkspaces = InboxFoldedWorkspaces.Where(id => !groupIds.Contains(id)).ToArray(),
            ProjectSnoozes = Moved(ProjectSnoozes) is { Count: > 0 } snoozes ? snoozes : null,
            Assistants = Assistants?.Where(kv => !legacy.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value),
            AssistantWatches = AssistantWatches?.Where(kv => !legacy.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value),
            ProjectNext = Moved(ProjectNext),
        };
    }

    // Turns every anchored group into a plain named group without changing what the bar drew.
    //
    // An anchored group used to draw its anchor at the head of its box wherever the list kept it, and
    // took its lane colour from the anchor's list position. Without anchors the list order IS the drawn
    // order and the colour follows the first member, so this writes down both facts:
    //
    //   * the anchor moves to the front of its block, and the blocks are flattened back into the list;
    //   * a group with no colour of its own, whose first member now sits at a different list position
    //     than its colour came from (its anchor's, or its first member's for a plain group, which the
    //     reordering can also shift), gets the palette colour of the OLD position, so it keeps the
    //     colour it was showing. A group whose position did not change keeps following its position.
    //
    // An anchor that names no workspace (a hand-edited file) is simply dropped: there is nothing to
    // move and no colour to preserve. Returns this when no group has an anchor, which is what makes
    // running it twice a no-op.
    AppState WithoutAnchors()
    {
        if (Groups.All(g => g.AnchorWorkspaceId is null)) return this;

        // Where each colourless group's colour came from, read BEFORE the list is reordered: the anchor's
        // list position for an anchored group whose anchor exists, else the first member's (what
        // ColourSlotOf answers, since it no longer knows anchors). EVERY such group is asked, plain ones
        // too, because promoting an anchor shifts the rows between and can move a plain group's first
        // member. A group with no members has no slot (-1 would be taken for a real position) and is
        // left out. DistinctBy: a hand-edited file can hold two groups with one Id; the first wins.
        var listed = Workspaces.ToList();
        var oldSlots = Groups
            .Where(g => g.Color is null)
            .DistinctBy(g => g.Id)
            .Select(g => (g.Id, Slot: g.AnchorWorkspaceId is { } anchor && listed.FindIndex(w => w.Id == anchor) is var at and >= 0
                ? at
                : listed.FindIndex(w => w.GroupId == g.Id)))
            .Where(x => x.Slot >= 0)
            .ToDictionary(x => x.Id, x => x.Slot);

        // The rows in stored order (Blocks), each anchor explicitly first in its block. MembersOf no longer knows
        // about anchors and answers plain list order, so this is where the anchor is promoted, once.
        var workspaces = Blocks()
            .SelectMany(block => block.FirstOrDefault()?.GroupId is { } id
                    && Groups.FirstOrDefault(g => g.Id == id)?.AnchorWorkspaceId is { } anchor
                    && block.Any(w => w.Id == anchor)
                ? block.Where(w => w.Id == anchor).Concat(block.Where(w => w.Id != anchor))
                : block)
            .ToList();

        var groups = Groups
            .Select(g => g with
            {
                AnchorWorkspaceId = null,
                Color = g.Color is null
                    && oldSlots.TryGetValue(g.Id, out var oldSlot)
                    && workspaces.FindIndex(w => w.GroupId == g.Id) != oldSlot
                        ? WorkspacePalette.For((string?)null, oldSlot)
                        : g.Color,
            })
            .ToList();

        return this with { Workspaces = workspaces, Groups = groups };
    }

    // The bar's top-level rows in STORED order: a lone ungrouped workspace, or a whole group as one
    // box with its members inside. The bar then draws the pinned rows first (WorkspaceManager's
    // DrawnBlocks); only the drawing moves them, so the stored order is the one to keep or rewrite.
    //
    // Deliberately the same walk FloatingBar does, down to treating a GroupId that names no group as
    // ungrouped, because a move that disagreed with the drawing about what sits beside what is
    // exactly the bug #85 reported. It is the reason this lives on the state rather than in the bar
    // or the manager: the order is a fact about the state, and two surfaces computing it separately
    // is how they drifted.
    public IReadOnlyList<IReadOnlyList<Workspace>> Blocks()
    {
        var drawn = new HashSet<Guid>();
        var blocks = new List<IReadOnlyList<Workspace>>();

        Workspaces.ToList().ForEach(w =>
        {
            if (!drawn.Add(w.Id)) return;
            if (w.GroupId is not { } id || Groups.All(g => g.Id != id)) { blocks.Add([w]); return; }

            var members = MembersOf(id);
            members.ToList().ForEach(m => drawn.Add(m.Id));
            blocks.Add(members);
        });

        return blocks;
    }

    public static AppState Empty { get; } = new([], [], [], new Dictionary<Guid, IReadOnlyList<InventoryEntry>>());
}

// One remembered position, tagged with the monitor layout it was chosen on (#150).
//
// Layout is a MonitorLayoutKey string, and it is opaque on purpose: nothing reads it apart from
// comparing it with today's, so nothing has to keep a parser in step with how the key is built.
// The Bar half is the identical FloatingBarState the single position uses, so a remembered layout
// carries the same anchors and explicit width as the live one, and restoring one is the same code
// path rather than a second, thinner one that would drift.
public sealed record BarPlacement(string Layout, FloatingBarState Bar);

// Task 11: the floating bar's persisted position (DIPs, screen coordinates) and
// whether it should be shown. Left/Top are the bar's own Window.Left/Top at the
// moment it was dragged or hidden -- restored verbatim then clamped into whichever
// monitor's work area contains that point (FloatingBar.xaml.cs), since the monitor
// layout itself isn't part of what we persist.
public sealed record FloatingBarState(double Left, double Top, bool Visible)
{
    // Petre: "when adding more windows, the floating window should grow to the left, not to the
    // right... it'll be stacked next to the right edge of the screen."
    //
    // The bar's width follows its content, so the edge that must stay put is the RIGHT one --
    // and that means the right edge, not Left, is what a restore should reproduce. Restoring
    // Left would put the left edge back and let the right edge land wherever this session's
    // width reaches, which for a bar parked against the screen edge is off it.
    //
    // An init property with no default so files written before this key load as null, which
    // PositionFromState reads as "fall back to Left". Left and Top are still written too, so
    // going back to an older build does not lose the position.
    public double? Right { get; init; }

    // The vertical twin of Right, and it exists for exactly the same reason on the other axis
    // (#50): the bar's HEIGHT follows its content too -- a workspace inserted from the bar's own
    // menu, a row wrapping onto another line -- so the bottom edge is what a restore has to
    // reproduce. Restoring Top instead would put the top edge back where it was and let the bottom
    // land wherever this session's rows reach, which for a bar parked at the bottom of the work
    // area is off it.
    //
    // Init property with no default, so files written before this key load as null, which
    // PositionFromState reads as "fall back to Top". Top is still written too, so going back to an
    // older build does not lose the position.
    public double? Bottom { get; init; }

    // Petre: "make the floatingwindow resizeable in width and persist it in settings."
    //
    // Null means "never resized", which is every state.json written before this key and every
    // fresh install -- and it is not merely a missing value, it selects a different LAYOUT: the
    // bar stays SizeToContent and rows wrap at the fixed five icons, exactly as they always have.
    // A width here switches both, to an explicit width and a wrap that fits it.
    //
    // Stored as the WINDOW's width, BarScale included, because that is what gets assigned back to
    // Window.Width on the next start. Changing the scale therefore keeps the bar the same size on
    // screen rather than rescaling a number that was chosen by eye at the old scale.
    public double? Width { get; init; }

    // Docked to a screen edge as an app bar, the way the taskbar is: "left" or "right" of the screen the
    // bar is on, or null when it floats. Petre: "can i dock the app floating window like taskbar, to the
    // side of the screen, and have windows respect it?"
    //
    // While docked, Left/Top/Right/Bottom above keep the FLOATING position, not the docked one, so
    // undocking puts the bar back where it floated before. The docked geometry is not stored at all: it
    // is asked of the shell every time, because what the shell grants depends on what else is docked.
    // Same init-property/no-migration pattern as the rest of this record.
    public string? DockedEdge { get; init; }
}

// Where the detached stats window sits and whether it is up (AppState.DetachedStats). Left/Top are the window's own
// Window.Left/Top in DIPs, clamped into whichever monitor holds that point every time it is shown.
public sealed record DetachedStatsState(bool Shown, double Left, double Top);

// Where the tasks window sits (AppState.TasksWindow): its rectangle in device pixels, and whether it was maximized (the
// rectangle is then the one it returns to).
// Kept only so old state files load (see the note on AppState.TasksWindow); nothing writes it once the panel is wired in.
public sealed record TasksWindowState(int Left, int Top, int Width, int Height, bool Maximized);

// The docked tasks panel (AppState.TasksPanel): open or not, and its width in DIPs (clamped by TasksPanelLayout.Clamp
// against the screen it docks to when it is shown, never here).
// Where a task window sits (AppState.TaskWindow): WINDOWPLACEMENT's rcNormalPosition in device pixels (Left, Top,
// Right, Bottom, workspace coordinates, the ones SetWindowPlacement takes back), and whether it was maximized (the
// rectangle is then the one it restores to). Read and written only through Get/SetWindowPlacement, never mixed with
// screen coordinates, so the workspace-versus-screen offset (NativeMethods.WINDOWPLACEMENT) cancels out; and
// SetWindowPlacement itself pulls a rectangle no screen holds any more back onto one.
public sealed record TaskWindowState(int Left, int Top, int Right, int Bottom, bool Maximized);

// One task window left open (AppState.OpenTaskWindows, Deskbar task de17bc89): which task, where the window sat (its
// own rectangle, in TaskWindowState's coordinates), whether it was minimized, and the workspace whose desktop it was
// on. Workspace is null when the window was on an unnamed desktop or had not been placed yet; a start then puts the
// window on its task's workspace, as a quiet open does. A workspace deleted since is read the same way.
//
// ParkedFrom (Deskbar task 878ffef8): while the window waits on its group's Parked workspace (TaskWindowParking), the
// workspace it left, which it goes back to when its task asks Petre something. Kept here so a restart does not forget
// it; null for a window that is not parked, and in a state.json written before parking existed.
public sealed record OpenTaskWindow(Guid Task, TaskWindowState Place, Guid? Workspace, bool Minimized)
{
    public Guid? ParkedFrom { get; init; }
}

// One undocked assistant (AppState.AssistantWindows, Deskbar task 1aae707f): its project, where its window sits or last sat
// (null until it was first placed), whether it is open, whether it is minimized, and the workspace its desktop belongs to
// (null on an unnamed desktop, or before the shell placed it).
public sealed record AssistantWindow(Guid Project, TaskWindowState? Place, Guid? Workspace, bool Minimized, bool Open);

public sealed record TasksPanelState(bool Open, double Width)
{
    // Whether the workspace filter is on "Current workspace" (TaskWorkspaceFilter.Current, task ed1a01fc): the one filter
    // kept across opens and restarts, because it is a way of working rather than a look at the moment, and the panel
    // reopens at every start. Every other filter still starts over on a fresh open. An init property, so a file written
    // before it loads as false, and no migration.
    public bool CurrentWorkspace { get; init; }

    // Whether the workspace filter is on the Inbox's group button (TaskWorkspaceFilter.CurrentGroup, task 6f96cb6e): the
    // tasks of every workspace in the group of the one in front. Kept for the same reason as CurrentWorkspace, and never
    // true together with it (TasksBoard.FilterWorkspace writes both). An init property, so an older file loads as false.
    public bool CurrentGroup { get; init; }

    // Whether the "Subtasks" checkbox is UNticked (task 173ef268): subtasks folded into their parent's line, which still
    // counts them ("· 8 subtasks"), instead of drawn under it. Kept across opens and restarts for the same reason as
    // CurrentWorkspace: it is how Petre likes the list, not a look at the moment. Stored as the hiding, so false (an
    // older file, or a property the serializer leaves out) means today's behaviour, subtasks shown.
    public bool HideSubtasks { get; init; }

    // Whether the "Text" tick beside the tasks panel's search box is on (Deskbar task b1db5946, Petre: "have a tick near
    // search to include text, search in titles only by default"): ticked, the typed words are also looked for in the
    // status line, the question, the description and the comments; unticked, in the title alone (TaskSearch.InText).
    // Kept across opens and restarts like the other checkboxes, since it is how he searches, not a look at the moment.
    // An init property, so an older file loads as false: titles only, the new default.
    public bool SearchInText { get; init; }

    // Whether the "Closed" tick beside it is on (Deskbar task 43592bc5, Petre: "when searching, add a checkbox next to text
    // for searching inside closed as well"): ticked, typed words also find closed tasks, listed after the open matches.
    // Kept across opens and restarts as "Text" is. An older file loads as false: a word search finds open tasks only.
    public bool SearchInClosed { get; init; }

    // Whether the Inbox's "By workspace" checkbox is UNticked (task 522f234d, "make grouping by workspace in the tasks
    // optional", after task 5fbb78ea grouped each section by workspace under "Everywhere"): the lines then keep the List's
    // order inside each section, with no workspace captions. Kept across opens and restarts for the same reason as
    // HideSubtasks, and stored as the turning off for the same reason too: false, which an older file loads as, is the
    // grouping 5fbb78ea shipped.
    public bool UngroupWorkspaces { get; init; }

    // Whether the Inbox's "Open in windows" checkbox is ticked (task 2d8215a1, Petre: "open tasks separately from the
    // inbox, not inside it; as an option, unchecked by default"): a task opened while the Inbox is the panel's view (its
    // line clicked or Entered, a bar line clicked, the "Claude started" notice, a Stats line, "Open parent") opens in a
    // window of its own (TasksBoard.OpenWindow) instead of as a page inside the panel. Kept across opens and restarts like
    // the other checkboxes of the Filter sheet. An init property, so an older file loads as false: today's page.
    public bool TasksInWindows { get; init; }

    // Whether the Inbox's "Keep Claude lines when full" checkbox is ticked (task 700c05fa; task a0dabf4c added it as
    // "Claude lines on the bar"). Unticked, the default, the bar draws the Claude tasks that need him as lines while they
    // fit and, once it is full, folds them kind by kind into one small button per kind (Tasks.BarKinds.FoldOrder,
    // FloatingBar.KindButtons.cs). Ticked, it never folds them. An older file loads it as false: the folding bar. The
    // name is the switch's first meaning, kept so a saved tick still means "lines".
    public bool ClaudeLinesOnBar { get; init; }

    // The task whose page the Inbox showed when the app was last left (Deskbar task 7328dd4f, Petre: "when deskbar
    // restarts, bring back the open convo in the inbox strip"). Written by TasksBoard.Shutdown with the panel's open
    // flag, read once by TasksBoard.Restore, which opens that page again if the panel reopens on the Inbox and the task
    // still exists. Null for a list, a manager's page, a closed panel, and every file written before this key. Only the
    // page on top is kept, not the subtask pages under it, so after a restart back goes to the list.
    public Guid? OpenPage { get; init; }

    // GONE: StartedTaskStaysInPanel, Manage's "Open a started task in its own window" unticked (Deskbar task bf20f870).
    // Since task bb7c200c an add box's start opens neither the task's window nor the panel (the bar's "running · pending"
    // chip lists it), so there was nothing left to choose. A file that still has the key loads as before: an unknown key
    // is skipped (JsonPersistenceStoreTests).

    // Whether the "Claude working" chip is on (task 93fa0b9b, 2026-11-25, Petre: "just like with current workspace"):
    // kept across opens and restarts for the same reason. An init property, so an older file loads as false. Only READ
    // since the three-way switch replaced the chip (task 10b49554): a file written before it, with the chip on, opens on
    // the switch's "Claude" part (ClaudeSwitch). A save writes ClaudeFilter and turns this off.
    public bool ClaudeWorking { get; init; }

    // The three-way Claude switch (task 10b49554, Petre's option B): off, every task with a live session, only working,
    // only idle. Kept across opens and restarts as the chip before it was. Off in a file written before it.
    public Tasks.ClaudeSessionFilter ClaudeFilter { get; init; }

    // The Filter sheet's "Waiting for merge" chip (Deskbar task 4d890f8c): only the tasks whose mark is WaitsForMerge, the
    // ones the Claude tab lists under "Waiting for merge". Kept across opens and restarts as the Claude switch is, since
    // it is how the user likes to look at the list, and a chip under the folded sheet says it is on. An init property, so
    // a file written before it loads as false (no filter), and an older build skips the unknown key.
    public bool WaitingForMergeOnly { get; init; }

    /// <summary>The switch as a fresh open starts it: ClaudeFilter, or the old chip's "on" read as every live task.</summary>
    [JsonIgnore]
    public Tasks.ClaudeSessionFilter ClaudeSwitch =>
        ClaudeFilter != Tasks.ClaudeSessionFilter.Off ? ClaudeFilter
        : ClaudeWorking ? Tasks.ClaudeSessionFilter.Any
        : Tasks.ClaudeSessionFilter.Off;

    // The widths of the full task line's resizable columns (task 3df2d28f, Tasks.TaskColumnWidths), as Petre dragged them
    // in the header. Null until he first drags one, and in a file written before it: the defaults then (ColumnWidths).
    public Tasks.TaskColumnWidths? Columns { get; init; }

    // The widths the lines are drawn with: the saved ones, or the defaults. Widths saved before the Cost column existed
    // (task b6afd4f1) have no Cost; the record's parameter default fills it on load, and a zero here (a reader that left it
    // out) is read as that default too, so an old file never shows the column zero wide.
    [JsonIgnore]
    public Tasks.TaskColumnWidths ColumnWidths => Columns switch
    {
        null => Tasks.TaskColumnWidths.Default,
        { Cost: < Tasks.TaskColumnWidths.MinWidth } saved => saved with { Cost = Tasks.TaskColumnWidths.DefaultCost },
        { } saved => saved,
    };

    // How the List and the Inbox order the lines inside each group (task b6afd4f1, Tasks.TaskSort): the Cost and Age
    // headers' clicks and the Inbox's Sort button set it, one setting for both views. Kept across opens and restarts like
    // the Subtasks checkbox, since it is how Petre wants to read the list. Own (your order) in a file written before it.
    public Tasks.TaskSort Sort { get; init; }

    // Whether List or Matrix was picked over the Inbox view (Deskbar task 740a2231 made the Inbox: three tabs, Needs you,
    // Claude and Notes, over the List's own lines). THE INBOX IS THE DEFAULT (task 43a11881, Petre: "make Inbox the
    // default, not the List"), so what is stored is leaving it: false, which is a fresh profile, a file written before
    // this key, and a panel state saved without it, means the Inbox. Picking List or Matrix sets it, picking Inbox
    // clears it; Stats is not remembered either way, as before.
    //
    // The key is new on purpose. Until this change the file stored `Inbox`, opt in, and every save wrote it, so each
    // profile that had never picked the Inbox carries "Inbox": false. Reading that as "List chosen" would keep all of them
    // on the List, which is the opposite of the ask; nobody had chosen the List over an Inbox that was a day old, it was
    // only the old default. So the old key is not read at all (Inbox below is JsonIgnore) and every profile starts on the
    // Inbox once, the Matrix ones too: AppState.TasksMatrix still remembers the Matrix, and its button brings it back.
    public bool InboxLeft { get; init; }

    // The view as everything reads and sets it: the Inbox unless List or Matrix was picked. Not written to the file
    // (InboxLeft is), so `with { Inbox = on }` keeps working for every caller.
    [JsonIgnore]
    public bool Inbox
    {
        get => !InboxLeft;
        init => InboxLeft = !value;
    }

    // What an absent AppState.TasksPanel means: closed, at the default width. Callers use this, not their own copy.
    public static readonly TasksPanelState Default = new(false, Tasks.TasksPanelLayout.DefaultWidth);
}
