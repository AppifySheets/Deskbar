# Remote sessions: the SSH spike

[Deskbar task 925c4b3e](https://deskbar.app/task#925c4b3e-3418-4b58-b215-c3e1ef5f4304)

Step 1 of the order of work in `docs/superpowers/specs/2026-12-07-remote-sessions-design.md`,
measured on 2026-12-10 against a real server PC (Windows 11, Claude Code 2.1.341, the user signed
in at its desktop through RDP) from the client PC.

## Setup that it took

- OpenSSH server. `Add-WindowsCapability ... OpenSSH.Server` failed with `0x800f0950` on a PC that
  takes updates from a domain WSUS without Features on Demand. Microsoft's Win32-OpenSSH MSI
  (`winget install Microsoft.OpenSSH.Preview`) worked instead; its sshd lives in
  `C:\Program Files\OpenSSH`, not System32.
- The client's key goes in `C:\ProgramData\ssh\administrators_authorized_keys` for an account in
  the local Administrators group (ACL: SYSTEM and Administrators only, or sshd ignores the file),
  and in `~/.ssh/authorized_keys` otherwise.
- `HKLM\SOFTWARE\OpenSSH\DefaultShell` set to Windows PowerShell.
- The network: the server was not a node on the client's tailnet. It sat on an office subnet that
  the tailnet routes through a subnet router, so the client reached it by its LAN address, and its
  short name did not resolve over the tailnet's DNS. The link's address field therefore has to
  take a plain IP address or host name, not only a Tailscale name.

## What was measured

1. **`claude agents --json` from an SSH login lists the desktop logon's sessions.** All of them:
   the VS Code extension's interactive sessions and the `--bg` sessions, each with `pid`, `cwd`,
   `kind` (`interactive` / `background`), `status` (`idle` / `busy`), `sessionId`, `name`, and for
   background sessions the short `id`. `--all` adds finished background sessions with a `state`
   (`done`).
2. **`claude --bg` started from an SSH login runs in the desktop logon.** The SSH shell ran in
   Windows session 0; the session it started ran in the desktop's session (3), as a child of the
   per-user `claude.exe` that supervises background sessions. So a background session does not
   inherit the SSH logon. This undoes one of the reasons the design gave against approach 2
   ("a process started over SSH has no desktop"). The others stand: hooks would need the client
   awake for every call, and keep-warm would stop when the client sleeps.
3. **`claude attach <short id>` over `ssh -tt` works.** It drew the session's conversation (the
   test session's prompt and its answer), and Ctrl+Z dropped back to the shell with the session
   still running. Open Claude on a hosted session can therefore be
   `ssh -t <user>@<server> claude attach <short id>` in a terminal on the client, as the design's
   first option says. No pseudo-console streaming is needed.
4. **`claude --bg` refuses a folder that is not trusted** ("Workspace not trusted. Run `claude` in
   <folder> once and accept the trust prompt"), and refuses the home folder outright ("trusted one
   session at a time"). The server must trust each clone before its first start, which the design
   already has (`TrustBeforeStart` against the server's own `~/.claude.json`).
5. **`claude --bg -n <name> <prompt>`** prints `backgrounded · <short id> · <name>`, which is how the
   server learns the id of a session it started.
6. **An SSH login does not get the user's PATH** with this sshd build: `claude` was not found
   although `~\.local\bin` is on the user's Path. Anything run over SSH uses the full path
   (`%USERPROFILE%\.local\bin\claude.exe`).
7. A background session opens a Remote Control link (`/rc active` in its header) on its own, which
   is unrelated to Deskbar's link and needs nothing from it.

## Consequences for the order of work

- Step 7 (Open Claude) is `ssh -t ... claude attach <short id>` with the full path to `claude.exe`
  on the server; the spike settles it.
- Step 3's start on the server must trust the folder first and must read the short id from the
  `--bg` output.
- Manage's server address takes any host name or IP address.
