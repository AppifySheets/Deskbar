---
name: deskbar-server-setup
description: Use when asked to set up, add, onboard or prepare another Windows PC as a Deskbar server, so that tasks' Claude sessions run there ("start using another PC for work", "pair IT-PC120", "make this PC a server"); when a server will not pair or a paired server's hosted starts never begin; or when Open Claude on a hosted session cannot reach the server over SSH.
---

# Set up another PC as a Deskbar server

A Deskbar server is an always-on Windows PC that runs the Claude sessions of another PC's tasks
(the client). The client dials it on Deskbar's own link (port 47821, encrypted, paired once with a
code), sends it starts, and gets back status lines, questions, transcripts and pull requests. The
server needs its own signed-in Claude Code and GitHub access: Deskbar never sends a credential.
What the user sees is in
[Claude sessions on another PC](https://github.com/AppifySheets/Deskbar/blob/main/docs/features/manage.md#claude-sessions-on-another-pc);
the design is
[the remote sessions design](https://github.com/AppifySheets/Deskbar/blob/main/docs/superpowers/specs/2026-12-07-remote-sessions-design.md).

Most of the work happens ON the new server, so do it from a Claude Code session running there.
A session on the client can only check, pair (`remote pair`) and verify. If you run on the client
and the server has no Claude session yet, ask the user to start one there (the first steps below
are theirs anyway) and hand it this skill. A server with no clone of the Deskbar repo reads it with
`gh api repos/AppifySheets/Deskbar/contents/.claude/skills/deskbar-server-setup/SKILL.md -H "Accept: application/vnd.github.raw"`.

`$D` below is `$APPDATA/Deskbar/deskbar.cmd` in Git Bash. On a Store install of Deskbar,
`deskbar` is on the PATH instead.

## Who does what

| Step | Who | Where |
| --- | --- | --- |
| Install Claude Code and sign in, sign in to gh | the user | server desktop |
| Anything elevated (OpenSSH, machine-wide installs), every UAC prompt | the user, running your script elevated | server desktop |
| Survey, user-level installs, Claude config, Deskbar server settings | you | server session |
| `remote code`, handed over in a task ask | you | server session |
| `remote pair <endpoint> <code>` | the user, with the ask's Run button | client |
| The live hosted start that proves it | you, then the user watches | client task |

Your shell is not elevated. Write admin steps into a script under your job's tmp folder and ask
the user (`deskbar.cmd task ask`) to run it in an elevated PowerShell, with the exact command line.
A `winget` install that needs UAC blocks until the user clicks the prompt on the server's desktop:
say so in the same ask.

## 1. Survey the server first

Run these and note every gap before changing anything:

```powershell
hostname; whoami; whoami /groups | Select-String S-1-5-32-544   # local admin? (decides the SSH key file)
& "$env:USERPROFILE\.local\bin\claude.exe" --version             # Claude Code, and where it lives
gh auth status; git config --global user.name
Get-Process Deskbar* | Select-Object Path -First 1                # Deskbar running, which build
Get-ItemProperty HKCU:\Software\Microsoft\Windows\CurrentVersion\Run | Select-Object Deskbar
Get-NetFirewallProfile | Format-Table Name, Enabled
powercfg /query SCHEME_CURRENT SUB_SLEEP STANDBYIDLE | Select-String "Current AC"   # 0x0 = never sleeps on AC
Get-ItemProperty HKLM:\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU -ErrorAction SilentlyContinue | Select-Object UseWUServer
Get-NetIPAddress -AddressFamily IPv4 | Format-Table InterfaceAlias, IPAddress
```

In Git Bash on a domain PC `~` may be a mapped drive (`Z:\`), not the profile: use
`C:\Users\<name>\.claude` explicitly for Claude's config.

## 2. Prerequisites on the server

1. A desktop logon that stays signed in. Background sessions run in the desktop logon, even when
   started over SSH. Sleep and hibernate on AC set to never. On a domain PC check the update
   policy: a forced restart outside active hours ends every hosted session, and only IT can move it.
   If sleep is on, ask the user before changing a machine-wide setting, then
   `powercfg /change standby-timeout-ac 0` and `powercfg /change hibernate-timeout-ac 0` (no elevation needed).
2. Claude Code, signed in by the user at that PC (`claude`, then `/login`). Never copy
   `.credentials.json` from another PC. Same account on both PCs means one shared usage meter.
3. GitHub: `gh auth status` must show the user's login (if not, the user runs `gh auth login`),
   then `gh auth setup-git` and prove it with `git ls-remote https://github.com/<owner>/<repo>.git HEAD`
   for a private repo the client works in.
4. Deskbar installed, started with Windows (the HKCU `Run` value `Deskbar`), and at a release whose
   link protocol matches the client's. A protocol mismatch refuses the link with "Update the older
   Deskbar"; different releases with the same protocol pair fine, but features such as Restart on
   are only offered to a server new enough. Simplest rule: put both PCs on the latest release
   (`gh release list -R AppifySheets/Deskbar -L 1`; a Store install updates through the Store).
   Updating Deskbar restarts it, so ask before updating a server that already runs sessions.
5. In the server's Deskbar: Teach Claude Code about Deskbar, then Claude tasks on
   (`"$D" claude-skill on`, then `"$D" claude-tasks on`; tasks stay off while the skill is off).
   A hosted session reports to its task through these hooks.

The user's own Claude setup (CLAUDE.md, hooks, skills, plugins, settings) is optional and personal:
ask whether they want it on the server. When they do: merge, never overwrite (`settings.json` is already there), back up
each file first, rewrite the other PC's profile path to this one's, drop entries that name the
other machine (its MCP servers on 127.0.0.1, its repos, its secrets), and keep this PC's Deskbar
hook entries. Hooks that call `python` need a real Python (the Store stub does not count) by full
path, since processes started before the install keep the old PATH. Behind TLS inspection `uv`
fails with `invalid peer certificate: UnknownIssuer`: use `--native-tls` and set
`UV_NATIVE_TLS=1` in settings' `env`.

## 3. Turn the server role on

```bash
D="$APPDATA/Deskbar/deskbar.cmd"
"$D" remote root 'D:\repos'      # where the client's repos get cloned; create the folder first
"$D" remote server on
"$D" remote status               # expect "state": "listening" and an "endpoint" ip:47821
```

Do not clone repos up front: the server finds or makes its own clone under the root on the first
start. It also trusts each folder in Claude Code before starting there.

Check the endpoint is an address the CLIENT can reach. Deskbar prefers this PC's Tailscale address
and otherwise picks a private one; change it in Settings, Servers tab, This PC as a server, Listen on
(there is no command for it). A Tailscale adapter showing only `169.254.x.x` is not connected (for
example signed in under another Windows user); a LAN address reached through a subnet router works.

Firewall: if any profile is Enabled, Windows asks once whether Deskbar may accept connections, and
the user must allow it on the server's desktop (on an account that is not a local admin, that takes
admin credentials). A domain policy can suppress the prompt and block the port silently, and a
third-party endpoint product can block it too.
"No answer from <endpoint>. Is Deskbar running there with the role on, and does its firewall let
Deskbar in?" on the client means one of these.

## 4. Pair

On the server: `"$D" remote code` gives `{code, endpoint}`, valid once, for ten minutes. Give it to
the user through `deskbar.cmd task ask` with the client command in a `cmd` block, never in a
GitHub issue, comment or file:

```cmd
cd /d %USERPROFILE%
%APPDATA%\Deskbar\deskbar.cmd remote pair 10.0.0.5:47821 123456
```

Then `"$D" remote status` on the server must show `"state": "connected"` with the client as peer,
and on the client the server's entry shows connected with a load report. "That PC did not prove it
showed this code" means a wrong address or an expired code: make a new code. One server serves one
client: pairing a second client replaces the first.

## 5. SSH, only for Open Claude

The link does not need SSH. Open Claude on a hosted session opens a terminal on the client that runs
`ssh -t -l <server login> <host> <claude.exe path> attach <short id>`. For that, as an elevated
script the user runs on the server:

- `Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0` fails with `0x800f0950` on a PC
  that takes updates from WSUS without Features on Demand. Use
  `winget install --id Microsoft.OpenSSH.Preview --exact --silent --scope machine --accept-package-agreements --accept-source-agreements`
  (sshd in `C:\Program Files\OpenSSH`, with its own firewall rule), then
  `Set-Service sshd -StartupType Automatic; Start-Service sshd`.
- The client's public key is `%USERPROFILE%\.ssh\id_ed25519.pub` on the client (none: the user runs
  `ssh-keygen -t ed25519` there). It goes in `C:\ProgramData\ssh\administrators_authorized_keys` when the
  account is a local admin (then `icacls <file> /inheritance:r /grant *S-1-5-32-544:F /grant *S-1-5-18:F`,
  or sshd ignores it; the SIDs work in any Windows language), else in `~\.ssh\authorized_keys`.
- `HKLM:\SOFTWARE\OpenSSH` `DefaultShell` = `C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe`.

An SSH logon does not get the user's PATH, which is why Deskbar uses claude.exe's full path. Prove
it from the client: `ssh -l <login> <host> "$env:USERPROFILE\.local\bin\claude.exe --version"`.

## 6. Repos with .mcp.json servers

A repo whose `.mcp.json` lists MCP servers stops a background session at Claude Code's "approve N
new project MCP servers" question: no transcript, the row has no pid, and `enableAllProjectMcpServers` does not get past
it. Let the first start happen. With both PCs on a current release the question shows on the
client's task page with answer buttons; the answer crosses the link, the server writes it into the
clone's `.claude\settings.local.json` and starts the session again. No clone made by hand is
needed. With an older server, answer it on the server instead: the waiting session shows in the
server's own tasks panel, "Running for <client>", whose Open Claude attaches a terminal where the
question is.
Each approved server must also be able to run there: `uvx` for one started with uvx, `npx` (Node)
for one started with npx. Check with `claude mcp list` in the clone afterwards.

## 7. Prove it end to end

On the client, start a throwaway task in a repo that is on GitHub and pushed, pinned to the
server: `deskbar.cmd task start <id> --on <server machine name>` (a pin, so overflow cannot run it
on the client and fake a pass). Then check:

- the task shows the server's chip, and its status line is not "Waits for a server: ...";
- the session itself reports `hostname` = the server;
- on the server `"$D" remote hosted` lists it, with its worktree under the root folder;
- a status line it sets and a comment from the client both arrive;
- Open Claude on it opens a terminal attached on the server (if SSH was set up).

Take the pin off afterwards (`--on auto`) if the task stays.

## Common mistakes

| Symptom | Cause | Fix |
| --- | --- | --- |
| Pair times out, "No answer from ..." | wrong Listen on address, firewall, Deskbar not running there | check `remote status` on the server, allow Deskbar, pick a reachable address |
| "speaks link protocol N" | releases too far apart | update the older Deskbar |
| Hosted start never begins, no transcript | `.mcp.json` approval question | answer it on the task's page; section 6 |
| "Workspace not trusted" | a folder Claude never trusted, started outside Deskbar | run `claude` there once, or let Deskbar start it |
| Start runs on the client instead | repo not pushed, uncommitted changes, or not on GitHub | push; the status line says which |
| `'claude' is not recognized` over SSH | SSH logon has no user PATH | full path to claude.exe |
| Sessions end overnight | forced update restart on a domain PC | ask IT for the restart policy |
| Machine or account name in a public issue | carelessness | keep them out of public repos; the pairing code only ever goes through task ask |
