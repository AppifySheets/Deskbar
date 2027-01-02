# Decisions already made, do not relitigate

This file holds the full text moved out of [CLAUDE.md](../../CLAUDE.md) on 2026-11-29 to make every session's start-up cheaper. CLAUDE.md keeps a short form of each rule and links here; this is the reasoning and history behind it.

## Releases and tests

- **Shipped and in daily use.** One branch per topic, PR, merge, and no long-lived feature
  branch. (History: this line was written on 2026-10-03, when v1.17.0 was out and about 180 PRs
  had merged. 2.0 and later have shipped since.)
- **Every merge to main that changes `src/` releases itself** (Petre: "release on merge so").
  The push to main runs `release.yml`, which numbers the release one above the last (see the
  version decision below) and, while `SIGNING_CERT_THUMBPRINT`
  is unset, publishes it unsigned with notes collected from the `## Release notes` section of
  every PR merged since the last published release. A burst of merges releases once, from the
  newest commit: a newer merge cancels the older build, and nothing is lost because the newer
  release's notes cover the older PRs (`scripts/ReleaseNotes.psm1`, Petre's call on 2026-11-07,
  "cheaper, less time on ci"). So
  write that section for users in every PR that changes `src/`, and do not start a release by
  hand after a merge; check the run instead (`gh run list --workflow Release`). Once the variable
  is set, a merge only drafts, and `scripts/sign-release.ps1` on Petre's machine signs and
  publishes, because the signing key sits on a token. `workflow_dispatch` still builds a draft by
  hand, for a retry. The guard job reverts an unsigned publish to a draft once the variable is
  set. Never re-publish a release whose tag's commit does not carry this workflow: the guard does
  not cover it, and that commit's own workflow rebuilds the exe and replaces it unsigned.
- **Tests: about 980 green**, the great majority in `Deskbar.Core.Tests` and over a hundred
  in `Deskbar.Windows.Tests` (which constructs real WPF windows on an STA thread per
  test). Do not trust this number to the digit. The suite runs on CI, on every push to a pull
  request, and not on Petre's machine (2026-12-10: "if any tests are running locally, they should
  move to ci"). Locally only one test runs, one being written or one CI failed, with a filter
  naming it, through `pwsh scripts/test-hidden.ps1`: the script runs
  `dotnet test Deskbar.sln --filter "Category!=Integration&Category!=Screen"` on a hidden Win32
  desktop, so the test windows never reach his screen. It builds on the visible desktop first and
  gives each run its own desktop with an 8 MB heap inside a job object; an uncapped one took
  40 MB of the session's desktop heap and starved his session on 2026-11-25. Never run `Deskbar.Windows.Tests` on his
  own desktop: his Deskbar tiles every test window, rearranging his windows for the length of
  the run and failing the tiling tests at random (measured 2026-11-22). `StaThread.Run` refuses
  to open a window there while a Deskbar runs. `Category=Screen` (four tests that read real
  pixels, windows or monitors) cannot run on a hidden desktop; CI runs them, with
  `Category!=Integration` as before. `Deskbar.Core.Tests` opens no windows and runs anywhere.
- **Integration tests mutate the real machine**. They create/switch/delete real virtual
  desktops, and one spawns `winver`. Run them deliberately, never as a routine check while
  Petre is working.
- **All work happens in a git worktree**, one per topic, never in the main checkout (Petre,
  2026-11-19: "all work has to be done in a worktree"). Several sessions work in this repo at once,
  and in a shared checkout one session's branch switch or uncommitted files land in another's work.

## Decisions

- **Projects are the bar's groups** (task 715d31b6, 2026-12-20, Petre: "GPH is the project that
  needs the snooze and other goodies; projects in the settings is not needed, just use the
  workspace groups"). The first design kept projects as a list of their own in Settings, arguing
  that a project is about attention and a group about layout; in use it was a second copy of the
  groups, and GPH, a group already, never got its line. So `AppState.Projects` is worked out from
  the groups (`TaskProjects.FromGroups`), the project's id is the group's id, and there is no
  Settings page or `project set` to edit them. Do not bring back a separate list.
- **A PR never touches the version, and each release is one more than the last** (issue #327,
  then task 32690a7e). Nerdbank.GitVersioning builds the version from `version.json`, which in the
  repository holds only the `major.minor` line, so a local build is `major.minor.<git height>`.
  A release is numbered by the Release workflow instead: the highest existing release of that
  `major.minor` plus one (2.5.432, then 2.5.433), written into the runner's own copy of
  `version.json` and never committed (`scripts/ReleaseVersion.psm1`). The git height jumped by
  every commit a PR landed and every merge that did not release, which is why Petre asked for
  this on 2026-11-25. The no-PR-bumps rule replaced "every PR bumps `VersionPrefix`",
  which made each merge conflict with every other open PR and kept "Rebase and merge" out of
  reach. So: do not edit a version file (there is none), and put no version in the PR title.
  Give a PR that changes `src/` a `## Release notes` section written for users: the merge
  releases it, as the Releasing section of `README.md` describes, never a release created by
  hand. A PR with the `no-release` label, or one that changes nothing under `src/`, gets no
  release and uses no number; its change ships with the next release. A minor bump (2.6.0) is
  one PR that edits `version.json`, and its first release is x.y.0. A build from a branch reports
  `2.5.<height>-g<hash>`, a patch that says nothing about the release numbers; only a build
  from `main` is a public release. Builds need the full git history (a shallow clone fails).
- **Built on Windows' virtual desktops**, never `ShowWindow(SW_HIDE)`. Hidden windows can be
  orphaned by a crash; a virtual desktop cannot lose one. This is also why the app is
  Windows-only by design rather than by omission.
- **The floating bar is the main surface** and is always on. The tray switcher panel and
  Settings' Windows tab were both deleted once the bar covered their jobs. Left-click the
  tray opens Settings; right-click gives Settings, Check for updates (#110) and Exit, plus an
  update item while one is available.
- **The tile jumps, `Win+Ctrl+Shift+arrows`** (2027-01-02, Petre: "i think jumping to those tiled windows could be
  earier first, before starting to move the mouse"): four more global chords, registered only while a workspace is
  tiled so nobody else pays for them. Not `Win+Ctrl+Alt+arrows`: FancyZones takes those in a keyboard hook when it
  overrides Windows Snap by relative position, so they would register and never arrive. `Core/Domain/TileShortcuts.cs`
  has the check, `Tiler.Jump.cs` the rules for which window is next.
- **Two global hotkeys, each earned**: quick find's `Win+Alt+Space` (2.3.0, Petre: "i want a quick
  find for opening running apps"; spec `docs/superpowers/specs/2026-11-04-quick-find-design.md`) and
  the switcher's below. The two can never be set to one chord. Do not add another without the same
  case being made, as the tile jumps above were.
- **The switcher's hotkey**: `Win+Ctrl+Tab` (configurable on Settings → Shortcuts),
  walking workspaces most-recently-used first, committing on modifier release. It was
  chosen by trying every `*+Tab` chord against `RegisterHotKey`: the only one with both
  its forward and reverse halves free, and it neighbours Windows' own `Win+Ctrl+←/→`.
  `Ctrl+Alt+arrows` and `Ctrl+Alt+1..9` were removed: eleven exclusive chords was too high
  a price, and the digits bound by *list position*, so reordering silently changed them. If
  keyboard direct-jump returns it must bind a NAMED chord to a workspace id
  (`Workspace.Shortcut` and `Chord` exist for it), never to an index.
- **No launching, no restore prompt.** `RehydratePrompt`, `AppLauncher`,
  `PendingPlacements`, `StartWorkspace` and friends are deleted. "no, bad, don't want
  this". The **roster stays**: it is the workspace half of placement memory. Two launches
  exist since, both only at a caller's request and both through `ProgramStarter`:
  `deskbar.cmd start` (2.1.21) and the icon menu's "Restart all … windows" with its
  `restart-app` twin (2.1.32), which learns each window's folder-to-workspace seat, ends the
  app's processes, waits for them to go and starts the exe bare, so VS Code restores its own
  session and the folder tier puts the windows back. Nothing starts on its own, and no prompt.
- **Membership identity = exe path + args.** Chromium browsers key on
  `--profile-directory` plus `--app-id` (so a PWA is not the browser); Firefox is
  deliberately excluded because its args are too generic. Do not "fix" that.
- **Workspace memory is opt-in per app** (2026-11-22). Petre, after mstsc opened on another
  workspace (the fourth report of that shape, after the Run box, Snipping Tool and Notepad): "placement
  memory has to always consider the context that the window is in. i can't think of anything other
  than code windows moving to their corresponding workspaces", then "let's keep memory, but only for
  specific apps". So `AppState.RememberedApps` (process names) decides whether the roster's workspace
  is applied, set from the icon menu's "Remember <app>'s workspace" or `remember-workspace`. Not opted
  in, an app opens where it was opened and a drag teaches nothing about its next window. The context
  tiers stay automatic: the folder tier, launched-by, plus rules and `start`. Pins and detaches stay
  automatic too, because neither sends a window away from where he is. Do not go back to adding
  names to `StayWhereOpened` one report at a time; that cycle is what this ended.
- **Placement memory stands down when another live window shares the identity.** Four
  browser windows on one profile are one identity, so "put it back" has no single answer; a
  new one stays where it was opened. Memory restores an app *coming back*; it does not herd
  extra windows of one already open.
- **Own windows appear in the bar** (`WINEVENT_SKIPOWNPROCESS` is not used). Three
  carve-outs stop the app placing, renaming or rostering itself, and the bar's own hwnd
  opts out via `WindowMonitor.Ignore`.
- Bar rows: icons from the **left** edge, the workspace name in a **fixed 58 DIP gutter on
  the right** (same on every row, wrapping inside it), lane tinted per workspace by
  *position*. Every row is laid out over **every known screen** in reading order, one equal
  lane each with a hairline between, so a screen's region is at the same x on every row and
  the boundary cannot wander. Auto and shared-width gutters were both tried and rejected:
  each row then split a different width in half and the hairlines disagreed (#70, #99, #103).
- **Workspaces can be grouped** (#83, #84): a group has one colour settable from any of its
  rows, one caption, a shared lane and a bracket down its left edge.
  Child workspaces (a nested workspace borrowing its parent's windows) were removed on 2026-11-20:
  Petre never found them useful and the borrowing pinned other programs' windows to every desktop.
  Existing ones load as ordinary groups.
- **The window list has three places, and one of them is a strip on every screen**
  (`AppState.WindowListPlace`: the workspace's row, the bottom of the bar, or the screens).
  **The screens are the default** for every install, existing ones included (Petre, 2026-11-19: "let's make the
  strip the default for all users"), stored as `WindowListOffScreens` so files that lack the key land there.
  On the screens, each connected screen gets a `ScreenStrip`, 24 DIP high along its top edge,
  registered with the shell as an app bar so maximized windows, Snap and new windows start
  below it. The docked bar then sits under the strip, not over it. The bar builds the tabs, with
  the same code as a window button, and the strips only host them, so a tab cannot drift from a
  button. `ScreenStrips` owns the set and `StripPlan` (in Core) decides which strips exist. The
  strips stay while the bar is minimized, because taking them away would move every screen's
  work area twice. A strip is tied to its screen's rectangle and never asks Windows which
  screen it is on: the nearest-screen answer is the wrong one while a screen wakes. Design:
  `docs/superpowers/specs/2026-11-19-screen-strips-design.md`; measurements:
  `docs/superpowers/notes/2026-11-19-screen-strips-probes.md`. Read the comments in
  `ScreenStrip.cs` and `ScreenStrips.cs` before changing the dock, the guard or the pin.
- **The ordinal colour band groups windows by their ARTWORK**, fingerprinted from the icon's
  pixels (#105). Three cheaper keys were measured wrong on Petre's machine and the reasoning
  is in `IconCache.ArtworkKeyOf`: process name, the command line's `--app-id`, and the
  window's AppUserModelID. Read that comment before replacing it with something cheaper.
- **The band carries a dark rim** for the same reason the attention dot does: no palette is
  legible on artwork nobody chose (sky blue vanished on an Edge icon).
- **The tasks window is a panel docked just inside the bar, never a floating window** (spec
  `docs/superpowers/specs/2026-11-23-tasks-panel-design.md`). It is a second shell app bar, and it is always
  registered AFTER the bar's, every time the bar registers, so the bar stays the outer strip (an Explorer restart
  is the case this guards against). When the bar announces is one pure rule, `BarStripNotices.Next` in Core, with
  a test per case; change it there, never with a condition in `FloatingBar`. It is pinned to every virtual
  desktop, topmost, a tool window, never tiled.
  Its width is 460 DIP by default, 360 at the least and half the screen at the most; lines go slim below 692 and
  the Matrix switch shows from 780. A floating bar gets the panel on its nearer screen edge, a minimized bar takes
  it away, and a full-screen app makes it leave the topmost band. `AppState.TasksWindow` is ignored now. Do not
  bring the floating mode back.
- **Other programs drive the app through a named pipe, never by touching its state** (#180).
  The running copy owns state.json, the desktops and the window list, so a second process
  editing them would race it. `ControlPipeServer` listens CurrentUserOnly; the same exe started
  as `ctl <command>` is the client (the release is one file, so no second exe), and
  `%APPDATA%\Deskbar\deskbar.cmd` wraps it because PowerShell does not wait for a GUI exe
  (measured: no output, no exit code). Requests run on the UI thread via the dispatcher.
  - Every menu command has a remote twin calling the same `WorkspaceManager` method.
    `ControlUsage` is the one list of them: `help` prints it and a test fails if a dispatched
    command is missing. Add a menu item, add its command there.
  - A move is all or nothing on its selectors (exit 3, nothing created), and `--wait` retries
    only that. Following the active window stays the default; `--no-follow` is the opt-out.
  - `delete` never closes windows without `--close-windows`. The tray's Settings, updates and
    Exit are deliberately not exposed.
  - To test it live, `deskbar.cmd help` against the running build. Move a throwaway window
    you opened yourself, by the hwnd that appeared, with `--no-follow`: a fresh window has
    focus, and without it the move takes Petre's screen along (it did, once).

- **`PackageIdentity.IsPackaged` (in `Deskbar.Windows.Packaging`) is the one switch for
  Store-build behaviour**, and every switch on it carries a one-line comment naming
  `docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md`. What changes under
  the package: Settings' box drives the startup task instead of the Run value; no Run value and
  no Start menu shortcut are written; `deskbar.cmd` points at the `deskbar` alias; updates come
  from the Store, not GitHub; child processes (`start`, `restart-app`, dock pins) break away
  from the package; and the first packaged start takes over from a direct copy by deleting its
  Run value and shortcut once. The Store build is Deskbar Pro and nothing is gated yet.
- **On a Store machine `deskbar` is on the PATH**, a console program with output and exit
  codes, so a session can run `deskbar windows` and `deskbar move ...` instead of the
  `deskbar.cmd` shim. The shim still exists and works.
- **A task's Inbox page reads the session's transcript, and only reads it** (2026-11-26). The page shows Claude's messages and
  steps among the comments (`ClaudeChat`, `ChatStreamPanel`), read from the `.jsonl` Claude Code writes, for the one
  session `ClaudeChatSource` picks, only while that page is open, off the UI thread about every 2 seconds
  (`InboxTranscript`). Deskbar never starts, stops or writes to a session for it, and nothing from a transcript is ever
  written anywhere (no cache, no trace line). Step labels are redacted before they are cut (`ClaudeChat.Redact`: Authorization
  and Bearer values, `token=`, `key=`, `password=`, `secret=`, long hex or base64 runs), and Deskbar's own `deskbar.cmd task ...`
  calls are left out of the steps. The stream is updated in place and moved into a rebuilt page: a poll must never call `Draw`.
- **The other side finishing a filed issue never marks the asker's task done** (2026-12-15, Deskbar task f1539add).
  A comment carrying `<!-- deskbar:done -->`, or the filed issue closed by another login, starts the asker's session
  (`IssueStep.Finished`, `WatchNudge.StartsNew`), which tells its user, closes the issue and runs `task done`. When no
  session can take it, the task goes to its user waiting, with the outcome as status line and question
  (`TaskService.FinishedWithoutSession`); so does a start that was accepted and failed later, its folder gone or untrusted,
  Claude Code missing or a capped start failing in the queue (Deskbar task 1a2af3a6, `StartForReply`'s `failedLater`). Not done directly: a close can be "not planned", the asker may disagree that it
  is finished, and a task can still hold a pull request or a deploy.
- The product name is settled: Deskbar, chosen on 2026-10-18 after a clearance search. The
  former name, TaskSpaces, and the candidates Spacebar and Virtual Taskbar were rejected. Do
  not reopen it.
- The user's Claude Duet chat (their main channel, a cloud session) has one writer per project:
  that project's assistant, through SendMessage to the session id the user saved (Deskbar
  task 1b38d16d; `AppState.DuetChatId`, Settings' "Claude Duet chat" box, `duet-chat`). Task sessions never write to it. They report the way they always have, `task ask`
  and comments, which wake the assistant (`AssistantWakes`); the assistant sends Duet only what needs
  the user now, one message per wake. A task in no project has no assistant, so its question
  stays on the board: a task session runs without Remote Control, which a send to a cloud session needs. The rule lives in two briefing lines: the wake line of
  `ManagerSession.Briefing` and the colleague line of `SessionBriefing`. No Duet session id is written
  into the code, because the chat is each user's own. It is never looked up by name either: ListAgents
  does not list the Duet chat, and assistants told to find it there sent the user's alerts to a task
  session with Duet in its title ([reports 174](https://github.com/AppifySheets/Deskbar-reports/issues/174)
  and [175](https://github.com/AppifySheets/Deskbar-reports/issues/175)). With no address set, nothing is sent.

- **An assistant undocks into an ordinary window; the dock stays one** (2026-12-23, "make it possible to undock the iam.ge
  and other assistants so i can open multiple assistants as well"). Not several docks side by side: each strip would take
  another 640 DIP from the screen. Undocked is remembered per assistant (`AppState.AssistantWindows`) until its Dock button
  is pressed, and an unsent message stays with the assistant it was written to. The rules are in `TasksBoard.Assistants.cs`.

- **A recurring task's next run takes over from the last one** (2026-12-22, "we need hourly checks even if previous ones
  had a question or didn't end", "and i need to be alerted"). A last run that is finished, idle or silent for 30 minutes
  is ended and the new one starts; an open question stays with the user and holds nothing back. A run that is really
  working is never ended: that time is skipped, and the skip is an alert, a question of Deskbar's on the task, so it
  reaches the bar, the Inbox and the project's assistant. Always on, no setting. The rules are in `RecurringRuns.cs`.

- **personalized-health pull requests are held until their own "Tests passed" is green** (the user, 2026-12-22: "Soft
  guard, no upgrade", [report 194](https://github.com/AppifySheets/Deskbar-reports/issues/194)). GitHub cannot require the
  check there, a private repository on the free plan. The merge loop, the merge commands and `task ask` hold them; in
  every other repository the loop still merges whatever the checks say. The rules are in `RepoWatch.TestsHold.cs`.
