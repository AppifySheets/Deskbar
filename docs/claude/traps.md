# Traps that have already cost time

This file holds the full text moved out of [CLAUDE.md](../../CLAUDE.md) on 2026-11-29 to make every session's start-up cheaper. CLAUDE.md keeps a short form of each rule and links here; this is the reasoning and history behind it.

- **The window list only ever loses windows.** `HIDE` does not mean gone, and
  `WINEVENT_OUTOFCONTEXT` events get dropped under load. `WindowMonitor.Resync` on the 5s
  sweep repairs the drift; its gone-for-real half must key off `IsWindow`, never "absent
  from the candidate list", or a tray-minimised window loses its rename ledger entry.
- **Never cache a lookup failure that can succeed later.** A window's icon arrives
  asynchronously, and caching the first null kept a placeholder for the window's whole life.
- **`ShowWindowAsync` is asynchronous**, and the name is the whole trap. A move issued right
  after an un-maximize ran while the window was still maximized, was ignored, and the
  re-maximize put it back: "i drag the vscode window in ec workspace to the left and it does
  nothing". Wait for the state to settle, with a bounded wait, never a synchronous
  `ShowWindow` into another process's thread.
- **A minimized window's rectangle is nonsense.** `GetWindowRect` reports the iconic
  rectangle at -32000,-32000, so anything computed from it is garbage and `SetWindowPos`
  writes a position nothing reads. Its real rectangle is `rcNormalPosition` in
  `WINDOWPLACEMENT`, in workspace coordinates rather than screen ones (#107).
- **A Chromium PWA shares the browser's process** when the browser was already running, so
  it shares its command line too. Anything per-window has to come from the WINDOW.
- **Topmost is a shared band, not a rank.** The taskbar and the Start menu are ordinary
  topmost windows, so the bar re-asserts `HWND_TOPMOST` on foreground change *and* on a 1s
  timer (a second taskbar click changes no foreground window, so the event alone is not
  enough). It is NOT a z-band problem and `uiAccess` is not needed, and that was claimed three
  times and was wrong each time.
- **Re-entrancy in the bar's rebuild.** COM calls pump the message queue on STA threads and
  `Dispatcher.Invoke` runs inline, so a rebuild can re-enter itself and double every row.
  Guarded; keep it that way.
- **Static WPF brushes must be frozen** or they take thread affinity and throw.
- **A Debug Deskbar build can migrate the real profile.** (History: written before 2.0 shipped.
  The 1.x parts no longer apply; the current rule is README's Development section, a scratch
  `DESKBAR_APPDATA` for a Debug build.) Until 2.0 is on main, run a Debug
  Deskbar build on this machine with `DESKBAR_APPDATA` set to a scratch folder, for example
  `%TEMP%\deskbar-dev`, and with the 1.x app exited first (the override does not stop the
  running-1.x check, which uses the old mutex). Otherwise the first start copies the real `%APPDATA%\TaskSpaces`
  profile and swaps the autostart value, and the 1.x builds from main stop seeing later changes.
- An **exact-title rename lapses** the moment the app rewrites its own title. Prefer
  "Rename all *app* windows", which keys on the process.
- **`DESKBAR_APPDATA` does not reach a packaged app.** The Store package is started through a
  broker, so it never sees a variable the launching process set (measured 2026-10-24, see
  `docs/superpowers/notes/2026-10-24-store-package-spike.md`). A test install of the Store
  package on this machine therefore runs against the real profile, performs the autostart
  takeover (deletes the direct build's Run value and Start shortcut), and its startup task
  fires at the next sign-in. Test the package elsewhere: a VM, Windows Sandbox or a CI runner.
- **"Not enough memory resources" from `HwndWrapper..ctor` is window class names, not memory.**
  WPF registers a class per window, the session has 16,320 class name slots, and Windows keeps
  the free ones in a list per processor. After the table has been full once, some processors
  refuse every name while others have thousands, so it fails at random and a probe from one
  thread proves whatever you hoped (it was read as a leak first, then as needing a reboot; both
  wrong, measured 2026-11-25). `pwsh scripts/user-atoms.ps1` measures per processor and
  `-Repair` fixes it in under a second; a running Deskbar does the same every 30 seconds
  (`ClassNameSlots`). Never fill the table to see how much room it has: filling it is what
  breaks it. `docs/superpowers/notes/2026-11-25-user-atom-table-full.md` has the rest.
