# Claude sessions on a Linux VPS

[Deskbar task 3be7b39b](https://deskbar.app/task#3be7b39b-a62a-4253-bd90-e3c7196bf071)

Status: design, for the user to approve. Nothing is built.

## Why

The user, 2026-12-12, on adding machines that run Claude sessions: "or vps, linux". Today only a
Windows PC running the whole Deskbar can host sessions for this PC (the remote sessions design,
[2026-12-07-remote-sessions-design.md](2026-12-07-remote-sessions-design.md), steps 1 to 4 shipped,
IT-PC094 paired). A Linux VPS is cheaper, always on, and needs no desktop. The 12-07 design left
room for it ("Linux later"): the protocol lives in `Deskbar.Core`, and a Linux host is a console
program around it.

This design says what that console program is, what each Windows-only piece becomes, how the VPS is
reached, which repos may run there and how the box is signed in. It builds on two open tasks and does
not redo them: [Deskbar task 12bb31f2](https://deskbar.app/task#12bb31f2-d40a-476b-9fb1-9cd0531478c0) (several servers,
server-first placement, the server's load report) and
[Deskbar task 5602b339](https://deskbar.app/task#5602b339-6495-46f6-bab0-935ad6ebe131) (mark hosted tasks, keep them out of this
PC's limits).

## What the code is today (measured on main at 498149a0)

The 12-07 design hoped the server role would sit in Core. Part of it does:

| Piece | Where | Free of Windows? |
|---|---|---|
| The link: `LinkServer`, `LinkClient`, pairing, certificate, `ListenAddresses`, messages | `Deskbar.Core/Remote` (net10.0) | Yes. `TcpListener` + `SslStream` + a hand-made WebSocket upgrade. `ListenAddresses` reads `NetworkInterface`, which works on Linux, and already prefers the tailnet's 100.64/10 address. |
| Hosted records, outbox, call tickets, clone resolution: `HostedBook`, `HostedOutbox`, `HostedCalls`, `HostedClones`, `SessionHosting` | `Deskbar.Core/Remote` | Mostly. `HostedClones.SamePath` and the repo locks compare paths case-insensitively and trim `\`, which is wrong on a case-sensitive file system. |
| The server role itself: `RemoteHosting` (clone, worktree, trust, `claude --bg`, rows, proxying hooks), `HostedQuestionRelay`, `RemoteLinkHost` | `Deskbar.App/Remote` (WPF project) | No WPF calls inside them, but they live in the WPF exe. `RemoteHosting` and `RemoteLinkHost` take the whole `WorkspaceManager` (Core, but built from the virtual-desktop and window-monitor services) for their settings; `RemoteHosting` takes `ClaudeSessions.Live` and `BusyHold` as delegates and calls `ClaudeTrustFile` (App); `HostedQuestionRelay` runs on a WPF dispatcher scheduler. |
| The hook path of a hosted session | `RemoteControl` (Core), wired in `App.xaml.cs` | Portable code, but a hosted hook reaches `RemoteHosting.Hosted` only through `RemoteControl`'s dispatch (with the keep-warm split and question settling on the way), and `RemoteControl` is built around a `WorkspaceManager`. |
| Briefing and help text | `SessionBriefing`, `ControlUsage`, `MailContext` (Core), run on the client when it answers a hosted session's proxied SessionStart; `HostedAway.Briefing` when the client is away | Hardcode `%APPDATA%\Deskbar\deskbar.cmd`. `StartHosted` carries an empty briefing; the session gets its briefing from the proxied hook. |
| Secrets | `DpapiSecretStore` (App), behind `ISecretStore` (Core) | No: DPAPI. |
| Local control channel | `ControlPipeServer`, `PipeTrust`, `ControlClient`, `ControlConsole`, `WaiterHold` (`Deskbar.Windows`, a `-windows` project) | No: a hand-built `PipeSecurity`, P/Invoke peer checks, `WaitNamedPipeW`. The wire format (`ControlWire`) is in Core and portable. The pipe name carries the Windows session id. |
| Running `claude` and `git` | `ClaudeCli`, `ClaudeLocator`, `GitCli`, `ToolLocator` (`Deskbar.Windows`), behind `IClaudeCli` / `IGit` (Core) | No: they look for `claude.exe`, `git.exe`, read the registry PATH and split on `;`. The process start itself is portable. |
| Hooks | `ClaudeHooks`, `ClaudeSkill` (App) write `.cmd` scripts in `%APPDATA%\Deskbar` and point `~/.claude/settings.json` at them | No. And the scripts are not one-line calls: the permission hook runs a slot-folder protocol in cmd (make a slot, poll for the answer file, keep an alive file fresh, check a 32-hex code), and the hold and retry hooks loop. The permission card relay depends on the first. |
| Paths | `FolderPath.Normalise` (Core), used by `RemoteControl.Folder` and the held-launch match in `RemoteHosting` | No: turns `/` into `\`, maps `/x/...` to `X:\...`, compares ignoring case. |
| Keep-warm, reserve stop, busy pause | `ClaudeSessions.KeepWarm`, `ReserveStop`, `MachineBusy` (App) | Not built for hosted sessions yet: that is step 5 of the 12-07 design. |
| Load and processes | `SystemStats` (PDH, `GlobalMemoryStatusEx`), `ProcessTree`, `ProcessCommandLine`, `SessionProcesses` | No: P/Invoke into the PEB, Windows command-line quoting. `MachineLoad` (the busy decision) is pure Core. |
| SQLite | Core references `SQLitePCLRaw.bundle_winsqlite3` | Windows' own SQLite. The host never opens the task store, so it is only a packaging matter (see Builder notes). |

There is no headless entry point. `Deskbar.Cli` is a pipe client and targets
`net10.0-windows10.0.19041.0`. Open Claude on a hosted session does not exist yet either (12-07 step 7;
`ClaudeTaskActions` skips the attach for a start sent to the server). Core's tests run only on the
Windows CI runner, so nothing checks that Core really works on Linux.

## Decisions for the user

1. **One server role, two hosts.** The server role (`RemoteHosting`, `RemoteLinkHost`,
   `HostedQuestionRelay`) and the pipe client (`ControlClient`, `ControlConsole`, `WaiterHold`) move
   out of the WPF exe and `Deskbar.Windows` into a new library, `Deskbar.Hosting` (net10.0), which
   both the Windows app and the Linux host use. Settings reach it through an `IHostSettings`
   interface (work root, listen address, port, the role switch, tasks and permission cards in
   effect, busy thresholds) instead of the whole `WorkspaceManager`. The alternative,
   a separate Linux copy of `RemoteHosting`, would drift from the Windows one within a month: every
   step 5 to 8 change would have to be made twice. (My pick; the move is a refactor PR with no
   behaviour change, which is the cheapest moment to do it.)
2. **The Linux host is hosted-only.** It has no task list, no workspaces, no bar and no Manage. Every
   session on it belongs to a task on a client PC, so every hook call and task command goes to the
   client or the outbox, exactly as a hosted session on IT-PC094 does today. Its own settings live in
   one file and a few console commands. (My pick: everything else in Deskbar is about a desktop that a
   VPS does not have.)
   Its hook path is the same `RemoteControl` the Windows app runs, built over a headless
   `WorkspaceManager` whose desktop and window services are empty. The hook verbs, `proxy-wait`, the
   permission verbs and the task verbs then take the very code path they take on IT-PC094, keep-warm
   split and question settling included, and the window verbs already answer "not available on the
   server" to a hosted session. The alternative, a slim dispatcher of its own, would copy that path
   and drift from it. (My pick; the builder checks that nothing in `WorkspaceManager`'s start needs a
   real desktop.)
3. **The hook scripts' logic moves into `deskbar ctl`.** The permission, hold and retry hooks are
   loops and a file protocol written in cmd. Porting them to `sh` would give the protocol two
   hand-written copies to keep in step; moving the loops into the portable C# client gives one, and
   the scripts on both OSes become a single line that passes the hook's environment along. Linux
   starts with the C# version; Windows switches when it is proven, and may keep the cmd loops if a
   waiting `ctl` process costs too much memory there (the waiters were measured at about 30 MB each on
   2026-12-12). (My pick.)
4. **A dedicated unprivileged user on the VPS, no sudo, no docker group.** Sessions run in auto mode
   and run whatever they decide to; on a VPS the blast radius is the whole box and every secret on
   it. Membership of the `docker` group is root by another name, so Docker, where a repo needs it, is
   rootless Docker for that user. (My pick.)
5. **Reached only over the headscale tailnet.** The link port and SSH listen on the tailnet address;
   the public interface takes nothing but the tailnet's own traffic. (The task's direction; details
   below.)
6. **A repo that needs Windows never goes to a Linux host**, detected from its project files, with a
   per-repo override. (Below.)

## Design

### The Linux host program

- A new console project, `Deskbar.Host` (net10.0, published self-contained and single-file for
  `linux-x64`, later `linux-arm64` if a VPS calls for it). It is the composition root: it builds
  the link server, `Deskbar.Hosting`'s server role, the local control channel and the Linux
  implementations of the interfaces below, and runs until it is stopped.
- The same binary is its own client, as `Deskbar.exe ctl` is on Windows: `deskbar ctl <verb>` sends
  a request to the running host. A symlink `~/.local/bin/deskbar` points at it, so hooks and
  sessions call `deskbar`.
- It runs as a systemd **user** service (`~/.config/systemd/user/deskbar-host.service`,
  `Restart=on-failure`, `RestartForceExitStatus=75` so a clean exit with 75 after an update restarts
  it, `UMask=0077`), with lingering turned on for the user
  (`loginctl enable-linger`) so it starts at boot and survives SSH logouts.
- Settings: `~/.config/deskbar/host.json` holds the work root (default `~/work`), the listen address
  (default: the tailnet address `ListenAddresses` picks), the port (47821, as on Windows), the busy
  thresholds, and the three switches `RemoteHosting` checks before it takes a start or relays a card
  (the server role, Claude tasks and permission cards in effect), all on by default because a host
  has no other job. State goes to `~/.local/state/deskbar/` (hosted records, outbox, task mirror,
  trace log), secrets to `~/.local/share/deskbar/secrets/`. XDG variables are honoured when set.
- Console commands for what Manage does on Windows:
  - `deskbar pair` opens a pairing window in the running host and prints the one-time code and the
    address to type into this PC's Manage, as the server's Manage shows them today.
  - `deskbar status` prints the link (connected, last seen, the client's version), the hosted
    sessions and the load.
  - `deskbar unpair` forgets the client key.
- Logs: the host writes the trace lines it writes on Windows to stdout, so `journalctl --user -u
  deskbar-host` is the trace log. No marker file is needed on a headless box.

### What each Windows-only piece becomes

| Piece | On Linux |
|---|---|
| Named pipe with `PipeSecurity` and P/Invoke peer checks | `NamedPipeServerStream` with `PipeOptions.CurrentUserOnly` and no custom security. On Linux .NET implements it as a Unix domain socket and refuses a peer of another user at connect time; the service's `UMask=0077` keeps the socket file itself owner-only (.NET 11 does that by itself; .NET 10 leaves it to the umask). The pipe name is `Deskbar.Control.<uid>` instead of the Windows session id. `ControlWire` is unchanged, so the client half is the same code minus `WaitNamedPipeW`, which becomes a connect with a timeout. |
| DPAPI secret store | Files under `~/.local/share/deskbar/secrets/`, directory `0700`, files `0600`, written to a temp file and renamed. No keyring: a headless box has no unlocked Secret Service, and DPAPI's CurrentUser scope protects against the same thing a `0600` file does (another account), not against the user's own processes. |
| `ClaudeLocator`, `GitCli`, `ToolLocator` | Look for `claude`, `git` and `gh` on `PATH`, then `~/.local/bin`. A systemd service gets a minimal `PATH`, so the host resolves full paths once at start and logs them, the same lesson the SSH spike taught on Windows. |
| `claude attach` in Windows Terminal | Not on the host: Open Claude runs on the client. It is not built for any server yet (12-07 step 7). When it is, it opens `ssh -t <user>@<host> <claude path> attach <short id>`, with the path from HostInfo, so the same code serves a Windows and a Linux server. |
| `.cmd` hook scripts | POSIX `sh` scripts (Claude Code runs hooks with `sh -c`) under `~/.local/share/deskbar/hooks/` (`0700`), the same six, each one line, `exec deskbar ctl <verb> --entry "$CLAUDE_CODE_ENTRYPOINT" ...` with the hook JSON on stdin. The waiting and the permission slot protocol run inside `ctl` (decision 3). `ClaudeHooks.Sync` gets the script folder and extension from the host; the settings it writes are the same events. |
| Briefing and help text that names `deskbar.cmd` | The client answers a hosted session's proxied SessionStart with `SessionBriefing`, so the client has to know which OS the session runs on. `HostedCallRunner` passes the server's OS (from HostInfo) into the hook's `RemoteControl.Execute`, and `SessionBriefing`, `ControlUsage` and `MailContext` name `deskbar` for a Linux server and the shim for a Windows one. `HostedAway.Briefing`, the server's own answer while the client is away, is written by the host and names its own command. Without this a Linux session is told to run a `.cmd` that does not exist. |
| `SystemStats` (PDH, `GlobalMemoryStatusEx`) | `/proc/stat` (CPU from the delta of two samples a second apart; steal time reported apart, see Load) and `/proc/meminfo` (`MemTotal`, `MemAvailable`). When the host runs under a cgroup memory limit, `memory.max` caps the total. `ISystemStats` moves to Core so both readers sit behind one interface. |
| `ProcessTree`, `ProcessCommandLine`, `SessionProcesses` | `/proc/<pid>/stat` for the parent, `/proc/<pid>/cmdline` for the arguments (NUL-separated, so no quoting to parse), `/proc/<pid>/status` (`VmRSS`) for memory. `ClaudeSessionProcess.Runs` gets a second parser for the Linux daemon's argument form, which the spike records. |
| Paths | A small `HostPaths` per OS: separator, case rule (ordinal on Linux), how a client's relative path (always sent with `\`) maps under the work root. `FolderPath.Normalise` (which today turns `/` into `\` and `/x/...` into `X:\...`), `HostedClones.SamePath`, `SafeRelative` and the repo locks take it instead of assuming Windows. Translating a proxied call's folder back to the client's folder stays on the client, which knows both roots. Worktrees go to `<clone>/.claude/worktrees/remote-<branch>`, as on Windows. |
| WPF dispatcher scheduler (`HostedQuestionRelay`, `RunControl`) | An `EventLoopScheduler`, one thread, which gives the server role and the control requests the same single-threaded guarantee the UI thread gives them today. |

### The protocol: HostInfo and the load report

- No protocol bump. `LinkServer` refuses any peer on another protocol number, so version 3 would cut
  every paired Windows server off until both ends update, and the protocol's own comment says later
  steps add features without one. Instead `Welcome` gains an optional `HostInfo` (OS, `windows` or
  `linux`; machine name; the full path of its `claude`; its Deskbar version), announced by a new
  `LinkFeatures` entry, `host-info`. The client stores it per server and reads a server without the
  feature as Windows, which is the only kind of server that predates it.
- The load report is task 12bb31f2's message, not a second one. Its shape, so both hosts send the
  same thing: CPU percent, memory in use and total, the count of Claude sessions it runs and their
  memory, and, where the OS reports it, CPU steal. Sent every 15 s with the `HostedRows`. The Windows
  server fills it from PDH, the Linux host from `/proc`. Whichever task lands first builds the message;
  the other uses it.
- Steal time matters on a VPS: when the provider oversells the CPU, `top` shows the guest idle while
  a build crawls. The busy decision counts steal as busy. (My call.)

### Getting to the VPS

- The VPS joins the existing headscale tailnet as a node: `tailscale up --login-server <headscale
  URL> --authkey <pre-auth key>`, with a pre-auth key made on the headscale server for that one node.
  `ListenAddresses` then binds the link to the 100.64/10 address with no setting.
- Firewall (ufw): deny all incoming by default; allow the tailnet's UDP port on the public interface
  so the node can connect directly; allow everything else only on `tailscale0`. SSH listens on the
  tailnet address once a tailnet login has been tried; the provider's web console stays the way back
  in if the tailnet breaks.
- A headscale ACL lets only this PC reach the VPS on 22 and 47821.
- This PC's Manage takes the VPS's tailnet name (when headscale's MagicDNS is on) or its 100.x address,
  as it takes an IP for IT-PC094.
- Open Claude, once 12-07 step 7 builds it: `ssh -t <user>@<vps> <claude path> attach <short id>`.
  On Linux an SSH login and the service run as the same user, so this needs nothing the Windows
  server did not; the spike confirms it.

### Which repos may run there

- A repo **needs Windows** when any project file under it (`*.csproj`, `*.vbproj`, `*.fsproj`, and
  `Directory.Build.props`), outside `bin`, `obj`, `node_modules`, `.git` and `.claude`, has a
  `TargetFramework` or `TargetFrameworks` value containing `-windows`, or sets `UseWPF` or
  `UseWindowsForms` to true; or when it has a `*.vcxproj`. Deskbar itself and the XAF Windows projects
  match on the first rule.
- A repo with one Windows project and others that build anywhere (an XAF solution with a Blazor and a
  WinForms front end) counts as needing Windows. A session there may need to build the whole solution,
  and on Linux it cannot. The override covers the repo where that is wrong.
- The client decides, from its own checkout, at the moment of placement, and caches the answer per repo
  and HEAD commit. The scan reads file names and a few XML elements, not whole trees.
- Override per repo folder, next to the run-on setting: `deskbar remote os <folder> any|windows|auto`
  (default `auto`, which is the detection). Manage shows the detected answer and the override.
- Placement (12bb31f2's server list) skips every server whose `HostInfo` says `linux` for a repo that
  needs Windows. When no Windows server has room, the start goes to this PC or waits, by 12bb31f2's
  rules, and the status line says "Needs Windows".

### Logins on a headless box

All of them are done by the user once over SSH, as the user runs them on IT-PC094. This PC never sends a
credential, and nothing secret travels over the link.

- **Claude Code**: see "Claude Code on Linux" below for the sign-in route and where it is stored.
- **GitHub**: `gh auth login` with the device code flow (the URL opens on this PC, the code is typed
  there), then `gh auth setup-git` so `git clone` and `push` use it. A fine-grained token limited to
  the repos that may run there is the tighter choice, and the one I would take for a VPS: the box is
  more exposed than a PC on the office LAN.
- **Docker**, where a repo needs it: rootless Docker for the host user; `docker login` writes
  `~/.docker/config.json`, `0600`.
- **Repo secrets that are not in git** (`.env`, `appsettings.Development.json`, a dev certificate):
  a folder per repo, `~/.config/deskbar/repo-secrets/<owner>/<repo>/`, laid out like the repo. When
  the host makes a clone or a worktree, it copies each file there to the same path inside it, but
  only if `git check-ignore` says the path is ignored, so a secret can never be staged by a session
  that runs `git add -A`. The user fills the folder over `scp`; nothing fills it over the link.
- **Repos with personal credentials** (the ones kept on this PC for IT-PC094 too) stay off the VPS
  the same way: their run-on setting stays `here`.

### Claude Code on Linux

From Claude Code's documentation, read 2026-12-12 ([authentication](https://code.claude.com/docs/en/authentication.md),
[agent view](https://code.claude.com/docs/en/agent-view.md), [hooks](https://code.claude.com/docs/en/hooks.md),
[setup](https://code.claude.com/docs/en/setup.md)). Where the docs are silent the spike measures it.

- **Sign-in**: `claude` then `/login` over SSH. The login URL is printed to open on this PC, and the
  code it shows is pasted back into the SSH terminal. The credentials go to
  `~/.claude/.credentials.json` (`0600`). `claude auth status --text` shows when the login ends; the
  host runs it daily and shows the date in `deskbar status` and in the load report, because an
  unattended session whose login expired just stops making progress.
- `claude setup-token` (a one-year token set as `CLAUDE_CODE_OAUTH_TOKEN`) also works on a Max plan,
  but the docs aim it at CI, it cannot open Remote Control, and it needs renewing every year. The
  plain `/login` is the route. (My pick.)
- **Background sessions are documented on Linux.** The per-user supervisor is started by Claude Code
  itself on the first `claude --bg` or `claude agents`, with no unit or install step of its own
  (`claude daemon status|logs|stop` look after it). The supervisor is then a child of whatever started
  it. If that is the host, it sits in the host's systemd cgroup, and **a restart of `deskbar-host`
  (an update, a crash) would kill the supervisor and every session with it**, since systemd stops the
  whole cgroup by default. So the host never lets the supervisor start in its own unit: before its
  first `claude` call it makes sure the supervisor is running in a unit of its own,
  `claude-supervisor.service`, a user service whose only job is to start it and then stay out of the
  way. Which call starts the supervisor without a terminal is for the spike to find (the docs say an
  exiting `claude agents` no longer leaves one behind since 2.1.295), as is whether it survives an
  SSH logout under lingering. If the spike finds otherwise, the fallback is `KillMode=process` on the
  host's unit.
- Sessions inherit `PATH` from whatever starts them, so both units set `PATH` to include
  `~/.local/bin` explicitly.
- **Hooks run under `sh -c`**, not bash, so the hook scripts are POSIX `sh` with a
  `#!/bin/sh` line.
- **Trust**: `--bg` with no terminal refuses an untrusted folder, as it did on Windows. Trust is the
  folder's entry under `projects` in `~/.claude.json`, keyed by the absolute path. `ClaudeTrustFile`
  already writes that entry on Windows; the spike confirms the field name and the Linux key.
- **Transcripts**: `/home/deskbar/work/owner/repo` becomes `~/.claude/projects/-home-deskbar-work-owner-repo`,
  the same rule `ClaudeTranscript.Encode` applies, so the transcript mirror (12-07 step 6) needs no
  change.
- **Updates**: the native installer puts `claude` in `~/.local/bin` (a link into
  `~/.local/share/claude/versions`) and updates itself in the background. The supervisor moves to a
  new version without interrupting sessions. The host user owns that folder, so this works with no root.

### Setup, start to finish

An install script, `scripts/linux-host/install.sh`, run as the host user over SSH. It does only what
needs no root: downloads the release's `deskbar-host-linux-x64` asset, checks its SHA-256 against the
release, puts it in `~/.local/share/deskbar/`, links `~/.local/bin/deskbar`, writes the systemd unit,
the hooks and the Claude settings, and prints the steps that need the user or root:

1. As root, once: create the user, `loginctl enable-linger <user>`, install `git`, `tailscale`, `ufw`
   and (if needed) rootless Docker's packages, and apply the firewall rules above.
2. As the user: sign in to Claude Code, `gh`, and Docker; fill the repo-secrets folders.
3. `systemctl --user enable --now deskbar-host`, then `deskbar pair` and type the code into this PC's
   Manage.

Updates: the host checks the GitHub release feed as the Windows app does, downloads the new asset
beside the old, and restarts itself through systemd (`Restart=on-failure` after a clean exit with a
chosen code). Hosted sessions are `--bg` sessions under Claude's own supervisor, which runs in its own
unit (see "Claude Code on Linux"), so they outlive the host process, as they outlive a Deskbar
restart on Windows.

The release workflow gains a job on `ubuntu-latest` that publishes the Linux asset and attaches it to
the same release. CI gains a Linux leg that runs the tests of `Deskbar.Core` and `Deskbar.Hosting`,
so a Windows-only assumption in shared code fails a pull request instead of a VPS.

## Order of work

Each step is its own pull request and leaves the app working:

1. **Spike, thrown away**, on a throwaway VPS on the tailnet: sign in to Claude Code over SSH; start
   `claude --bg` from a systemd user service with lingering and no login session; check
   `claude agents --json`, `claude stop`, and `claude attach` over `ssh -t`; record the daemon's
   process and argument shape, which shell runs a hook, the trust key in `~/.claude.json` and the
   transcript folder name for a Linux path. Write it up in `docs/superpowers/notes/`, as the Windows
   SSH spike was.
2. **Extract `Deskbar.Hosting`** (refactor, no behaviour change on Windows): move `RemoteHosting`,
   `RemoteLinkHost`, `HostedQuestionRelay`, the pipe client (`ControlClient`, `ControlConsole`,
   `WaiterHold`) and the agents poll and busy hold they need out of the WPF project and
   `Deskbar.Windows`, behind `IHostSettings`, a trust-file interface, a scheduler and `ISystemStats`;
   `HostPaths` for the path rules, `FolderPath` included. It may take two pull requests. Add the Linux
   CI leg for Core and Hosting tests here, and fix what it finds.
3. **HostInfo and the load report** on the link, as a feature, no protocol bump, sent by the Windows
   server too. Shared with 12bb31f2. The client renders a hosted session's briefing and help for the
   server's OS.
4. **Hook loops into `ctl`**: the permission slot protocol and the hold and retry waits in portable
   C#, with tests; the Windows `.cmd` scripts unchanged for now.
5. **`Deskbar.Host`**: the console program, the headless `WorkspaceManager` under `RemoteControl`, the
   Linux implementations, the one-line `sh` hooks, `pair` and `status`, the systemd units. Tested end
   to end against the spike's VPS.
6. **Needs-Windows detection and the override** on the client, respected by placement.
7. **Install script, Linux release asset, self-update**, and a short page under `docs/features/`.

Keep-warm, the reserve stop and the busy pause for hosted sessions (12-07 step 5) are not built for any
server yet. When they are, they go into `Deskbar.Hosting`, not the WPF project, so the Linux host gets
them with no extra work. The same holds for the transcript mirror (step 6) and Open Claude (step 7).
5. **Needs-Windows detection and the override** on the client, respected by placement.
6. **Install script, Linux release asset, self-update**, and a short page under `docs/features/`.

The smallest useful result is 1 to 5 with one repo set to run on the VPS by hand (`remote run-on`),
as IT-PC094 started. Measure it by what a hosted session on IT-PC094 does today: a task started here
runs on the VPS, its status line, questions and permission cards reach this PC, and with this PC
asleep its reports wait in the outbox and arrive when it wakes. The overnight keep-warm measure of
the 12-07 design applies once step 5 of that design lands.

## Left to the builder

- How `Deskbar.Host` stays out of the Windows-only packages: the host never opens the task store, so
  `winsqlite3` must not be initialised there; moving the SQLite bundle reference from Core to the
  projects that open the store is the clean way.
- The exact shape of `IHostSettings` and the other interfaces the extraction introduces.
- The `HostInfo` field names, and the load message's, agreed with 12bb31f2's builder.
- The scan depth and cache of the needs-Windows detection.
- Test strategy within the repo's rules: Core and Hosting logic unit-tested and run on Linux in CI;
  the Linux readers (`/proc`) tested against captured files.
