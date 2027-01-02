# Deskbar: session briefing

Deskbar is a Windows tray utility, called TaskSpaces until 2.0. It **names Windows' own virtual
desktops** and adds what they lack: an always-on-top floating bar showing every desktop's windows
at once, `Win+Ctrl+Tab` to switch between them Alt+Tab style, per-desktop colours, short taskbar
names for windows, and, for the apps you choose, memory of where you last put each window. State
persists across reboots. Solution, projects, folders and namespaces are `Deskbar.*` (renamed in
their own mechanical PR after 2.0, design `docs/superpowers/specs/2026-10-19-deskbar-rename-design.md`). `TaskSpaces`
stays on purpose in the 1.x migration's literals (old AppData folder, mutex, Run value and shim,
which must match what 1.x wrote) and in the dated docs under `docs/superpowers`, which describe
the code as it was.

A **workspace** is a virtual desktop you have named. Unnamed ones still exist and the bar shows
them separately, so the words are not interchangeable: "virtual desktop" is the familiar anchor,
"workspace" is the app's object.

This file is short on purpose: every session loads it at start and after every compaction. The
full text and history behind each rule below lives in files it links to, read when the topic
comes up: [decisions](docs/claude/decisions.md), [traps](docs/claude/traps.md),
[pull requests](docs/claude/pull-requests.md), [instrumentation](docs/claude/instrumentation.md),
[Microsoft Store links](docs/store-links.md), [open threads](docs/claude/open-threads.md).
Add new detail there, and keep a rule here to a line or two.

## Current state

- **Shipped and in daily use.** One branch per topic, PR, merge, no long-lived feature branch.
- **Every merge to main that changes `src/` releases itself.** Give such a PR a `## Release notes`
  section written for users; its merge releases it. Never start a release by hand after a merge:
  check the run (`gh run list --workflow Release`). A burst of merges releases once, from the
  newest. Never re-publish a release whose tag's commit does not carry this workflow: its own
  workflow rebuilds the exe unsigned. Signing, the guard and retries: README's Releasing section
  and [decisions](docs/claude/decisions.md#releases-and-tests).
- **Tests run on CI, not on Petre's machine** (2026-12-10: "if any tests are running locally,
  they should move to ci"). Before a push, build Release with `-warnaserror` and nothing more;
  every push to a pull request runs the whole suite on CI, and the pull request is ready once that
  run is green. Run tests here only for one you are writing or one CI failed, with a `--filter`
  naming it, never a whole project. Such a run goes through `pwsh scripts/test-hidden.ps1`, which
  uses a hidden desktop: never run `Deskbar.Windows.Tests` on his own desktop, his Deskbar tiles
  every test window. `Category=Screen` runs in CI only; `Deskbar.Core.Tests` runs anywhere.
- **Integration tests mutate the real machine** (real virtual desktops, `winver`). Run them
  deliberately, never as a routine check while Petre is working.
- **All work happens in a git worktree**, one per topic, never in the main checkout: several
  sessions work in this repo at once.

## How Petre works, and what that means for you

- **He live-tests continuously** and reports in short fragments, often a screenshot with three
  words. Restart the app after a change so he can see it:
  `src/Deskbar.App/bin/Debug/net10.0-windows10.0.19041.0/Deskbar.exe`, after stopping the running
  instance (or the build cannot overwrite it).
- **Never push to `main`, never merge.** Branch, PR, wait to be told it merged. Pushing a feature
  branch to open a PR is fine; anything beyond that needs asking.
- **Rebase an open pull request only when GitHub cannot rebase and merge it itself**, without
  being asked (Petre, 2026-12-04: "only do rebases if pr is still open AND it can't be rebase and
  merged from within gh"): `mergeable` CONFLICTING, `canBeRebased` false off the base's tip, or `mergeStateStatus`
  BEHIND where the repository requires it up to date. Merely behind main is not a reason: "Rebase
  and merge" rebases it. Check right before the rebase and again before the push with the GraphQL
  query in the `refresh-pr` skill's step 2 (`gh pr view` has no `canBeRebased`); merged, closed or
  landable by GitHub means leave it. When your prompt line, or the note right after
  `gh pr create`, says Deskbar watches the pull request, act on its nudge and arm no Monitor;
  otherwise run `bash scripts/watch-pr.sh <pr>` in a Monitor, re-arm it when it expires after 30
  minutes, and say in the final message that the watch ends with the session.
  **Mergeability comes before the pipeline**: a pull request GitHub cannot land outranks whatever
  you are doing, a CI run included. Rebase, build Release with `-warnaserror`, push with a lease at once;
  the test suites are CI's job, run locally only when CI fails. PRs merge with "Rebase and merge",
  never squash. Why: [pull requests](docs/claude/pull-requests.md).
- **Measure, do not theorise.** Every wrong answer here was a guess; throwaway probes settled what
  reasoning got wrong. In probes, call `SetProcessDpiAwarenessContext(-4)` before reading window
  geometry from PowerShell (or every rect is virtualised), and declare P/Invokes
  `CharSet.Unicode` (a `FindWindowW` without it silently returns 0, and the probe "proves"
  whatever you hoped).
- **C# goes through Serena first** (from `.mcp.json`), because it costs a fraction of the tokens:
  the overview of the 40 KB `TaskItem.cs` is 302 characters and one method's body 525. Its tools
  are deferred, so load them once with ToolSearch
  `select:mcp__serena__initial_instructions,mcp__serena__get_symbols_overview,mcp__serena__find_symbol,mcp__serena__find_referencing_symbols,mcp__serena__rename_symbol`
  and call `initial_instructions` once before the first C# lookup (Serena's manual, about 9 KB).
  Skip `onboarding`: it writes project memories into the worktree's gitignored `.serena/`, so
  every worktree would redo it. To read, call `get_symbols_overview` with `depth: 2` (depth 0 shows only the file-scoped
  namespace), then `find_symbol` with `include_body: true` for the member you need; read a whole
  file only when you need most of it. To find callers, `find_referencing_symbols` instead of Grep;
  to rename, `rename_symbol`. Small edits stay with Edit, which a ranged Read is enough for.
  Grep for text that is not a symbol (XAML, strings, docs), or when Serena is not connected.
  `.claude/settings.json` runs Serena's own start-up hook, which tells the session to read
  Serena's instructions. Its grep-and-read reminder was removed on 2026-12-12: in a week it
  refused about 2,000 calls, and nine in ten were followed by the same grep.
- He asks to be pushed back on. Do it with reasons, then do what he decides.
- **Every reference is a link he can click**, every time it comes up: a pull request is
  [Deskbar #306](https://github.com/AppifySheets/Deskbar/pull/306), not "#306", and the same goes
  for issues, workflow runs, releases, commits, Store and Partner Center pages, and files.
- **Microsoft Store**: Deskbar Pro is `9PJX26NGFPNF`. Every Store, Partner Center, Entra and
  workflow link he asks for by name, and the account traps, are in
  [docs/store-links.md](docs/store-links.md); when he asks for "the link" or the Store status,
  open the Product overview from there. Sign-ins and account pickers are always his clicks.

## Where the context lives

- Specs `docs/superpowers/specs/*.md` and plans `docs/superpowers/plans/*.md` (all complete) are
  behind reality: read them for intent. The code comments are the accurate record, long on
  purpose, and carry the reasoning behind decisions that look arbitrary.
- Virtual-desktop COM findings: `docs/superpowers/notes/2026-08-01-virtualdesktop-spike.md`.
  Manual test script: `docs/superpowers/notes/manual-test-script.md`. SDD ledgers (gitignored):
  `.superpowers/sdd/*/progress.md`, with every ruling and deferred minor from the original build.
- The Cloudflare plugin is off, or its skills load into every session. Work on the `relay/` worker
  turns it on for its worktree, `claude plugin enable cloudflare@cloudflare --scope local`, then restarts.

## Decisions already made, do not relitigate

Each has its reasoning in [decisions](docs/claude/decisions.md) or the code comment named.

- **A PR never touches the version** and puts none in its title. The Release workflow numbers each
  release one above the last of `version.json`'s `major.minor` (`scripts/ReleaseVersion.psm1`). A
  `no-release` label, or no change under `src/`, means no release. A minor bump is one PR editing
  `version.json`. Builds need the full git history.
- **Built on Windows' virtual desktops**, never `ShowWindow(SW_HIDE)`: a crash can orphan hidden
  windows, a virtual desktop cannot lose one. Windows-only by design.
- **The floating bar is the main surface**, always on. Tray: left-click opens Settings; right-click
  gives Settings, Check for updates, Exit, plus an update item while one is available.
- **Global hotkeys, each earned**: quick find `Win+Alt+Space`, the switcher `Win+Ctrl+Tab` (most
  recent first, commits on modifier release) and, only while a workspace is tiled, the four tile
  jumps `Win+Ctrl+Shift+arrows`. Never one chord for two of them, no more without the same case. A keyboard direct jump, if it returns, binds a NAMED chord to a
  workspace id (`Workspace.Shortcut`, `Chord`), never to a list position.
- **No launching, no restore prompt** ("no, bad, don't want this"). The roster stays. The only
  launches are at a caller's request through `ProgramStarter`: `deskbar.cmd start` and "Restart
  all … windows" / `restart-app`. Nothing starts on its own.
- **Membership identity = exe path + args.** Chromium keys on `--profile-directory` plus
  `--app-id` (a PWA is not the browser); Firefox is excluded on purpose. Do not "fix" that.
- **Workspace memory is opt-in per app** (`AppState.RememberedApps`). The context tiers (folder,
  launched-by, rules, `start`), pins and detaches stay automatic. Never go back to adding names to
  `StayWhereOpened` one report at a time.
- **Placement memory stands down when another live window shares the identity**: it restores an
  app coming back, it does not herd extra windows of one already open.
- **Own windows appear in the bar**; three carve-outs stop the app placing, renaming or rostering
  itself, and the bar's hwnd opts out via `WindowMonitor.Ignore`.
- **Bar rows**: icons from the left, the name in a fixed 58 DIP gutter on the right, every row
  laid over every known screen in equal lanes with a hairline between. Auto and shared-width
  gutters were tried and rejected.
- **Projects are the bar's groups** (`TaskProjects.FromGroups`): no separate list in Settings.
- **Groups** share one colour, caption, lane and bracket. Child workspaces were removed and load
  as groups.
- **The window list has three places** (`AppState.WindowListPlace`); the screens, a
  `ScreenStrip` app bar per screen, are the default. Read the comments in `ScreenStrip.cs` and
  `ScreenStrips.cs` before changing the dock, the guard or the pin.
- **The ordinal colour band groups windows by their icon's ARTWORK**; read `IconCache.ArtworkKeyOf`
  before replacing it with something cheaper. The band carries a dark rim, as the attention dot
  does.
- **The tasks window is a panel docked just inside the bar, never floating**, registered after
  the bar every time. When the bar announces is `BarStripNotices.Next` in Core, never a condition
  in `FloatingBar`.
- **A task's Inbox page only reads the session's transcript**: it never starts, stops or writes
  to a session, writes nothing from a transcript anywhere, redacts step labels
  (`ClaudeChat.Redact`), and a poll never calls `Draw`.
- **Other programs drive the app through the named pipe** (`ControlPipeServer`, `deskbar.cmd`),
  never by touching its state. Every menu command has a remote twin listed in `ControlUsage`: add
  a menu item, add its command there. To test live, move a throwaway window you opened, by its
  hwnd, with `--no-follow`, or the move takes Petre's screen along.
- **`PackageIdentity.IsPackaged` is the one switch for Store-build behaviour**, each use with a
  comment naming `docs/superpowers/specs/2026-10-24-deskbar-store-packaging-design.md`. On a
  Store machine `deskbar` is on the PATH, a console program; the shim still works.
- **The product name is Deskbar.** Do not reopen it.

## Traps that have already cost time

Short forms; the stories are in [traps](docs/claude/traps.md).

- **The window list only ever loses windows**: `HIDE` does not mean gone, and WinEvents drop under
  load. `WindowMonitor.Resync` repairs the drift; its
  gone-for-real half keys off `IsWindow`, never "absent from the candidate list".
- **Never cache a lookup failure that can succeed later** (an icon arrives asynchronously).
- **`ShowWindowAsync` is asynchronous**: wait, bounded, for the state to settle; never a
  synchronous `ShowWindow` into another process's thread.
- **A minimized window's rectangle is nonsense** (-32000,-32000); its real one is
  `rcNormalPosition` in `WINDOWPLACEMENT`, in workspace coordinates.
- **A Chromium PWA shares the browser's process** and command line; anything per-window comes
  from the WINDOW.
- **Topmost is a shared band, not a rank**: the bar re-asserts `HWND_TOPMOST` on foreground
  change and on a 1 s timer. It is not a z-band problem and `uiAccess` is not needed.
- **Re-entrancy in the bar's rebuild** can double every row. Guarded; keep it that way.
- **Static WPF brushes must be frozen** or they take thread affinity and throw.
- **A Debug build can touch the real profile**: start it with `DESKBAR_APPDATA` set to a scratch
  folder (README's Development section). That variable never reaches a packaged app, so test the
  Store package in a VM, Windows Sandbox or CI, never on this machine.
- An **exact-title rename lapses** when the app rewrites its title; prefer "Rename all *app*
  windows".
- **"Not enough memory resources" from `HwndWrapper..ctor` is window class name slots**, not
  memory: `pwsh scripts/user-atoms.ps1` measures, `-Repair` fixes. Never fill the table to probe it.

## Instrumentation, and start with it

Every right answer here came from a measurement. One switch turns on all four traces (clicks, row
geometry, bands and icons, screen strips): create `%APPDATA%\Deskbar\trace.on` and restart. The
log is `%TEMP%\deskbar-trace.log` (past 256 MB it moves to `deskbar-trace.old.log`); one with no
`--- trace on` line was not recording. Leave the
traces in. What each records and how to read it: [instrumentation](docs/claude/instrumentation.md).

## Open threads

**No real people's names in this repo**, screenshots and commit messages included. The other open
threads are in [open threads](docs/claude/open-threads.md).
