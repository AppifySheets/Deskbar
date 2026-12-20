using System.IO;
using System.Reflection;

namespace Deskbar.App;

// Instrumentation for #48 -- "first click on a workspace sometimes does nothing; second click
// works" -- and deliberately not a fix.
//
// That symptom has been declared fixed twice already: once by deferring rebuilds while a mouse
// button is down (a rebuild between press and release destroys the pressed Button, and a Button
// that no longer exists raises no Click), and once by listening on the bubbling MouseUp with
// handledEventsToo (ButtonBase marks a release handled even when it raises no Click, and
// MouseLeftButtonUp is a Direct event that then never travels). Both fixes are still in place, so
// either one has a hole or there is a third mechanism -- and the honest way to tell which is to
// make ONE failed click say where it was lost, rather than to reason about it a third time.
//
// Every stage of a click writes a line, so a failure reads as an absence: a press with no
// matching switch names the gap between them.
//
// OFF unless DESKBAR_TRACE=1 is in the environment, and the check is a static readonly bool, so
// a normal run pays one branch per call and touches no disk. Left in the tree afterwards rather
// than stripped: this is the third visit to this bug, and the next one should start with the log
// rather than with a fresh set of guesses.
//
// Nothing here may ever throw. It is called from mouse handlers on the dispatcher, and an
// exception on that path takes the process down -- which is exactly how the Run/ContentElement
// crash killed the app, in the very handler this traces.
//
// ---------------------------------------------------------------------------------------------
// WHEN THE BUG HAPPENS: WHAT TO DO
// ---------------------------------------------------------------------------------------------
//
// It is intermittent and nobody has made it happen on demand, so the trace has to be ON before it
// occurs. That is the whole reason this is an environment variable and not a menu item.
//
//   1. Turn it on permanently, once, by creating a marker file:
//
//          type nul > "%APPDATA%\Deskbar\trace.on"
//
//      Then restart Deskbar. To turn it off, delete that file and restart. (Under DESKBAR_APPDATA
//      the folder is the one AppPaths resolves there instead.) A trace.on in the 1.x folder,
//      %APPDATA%\TaskSpaces, also turns it on, so the start that migrates can be traced; delete
//      that one too to turn tracing off.
//
//      DESKBAR_TRACE=1 in the environment also works, but PREFER THE FILE. `setx` writes the
//      user-scope value, and a process only ever inherits its parent's environment block as
//      captured when that parent started -- so anything launched from a shell that predates the
//      setx runs with tracing OFF while every check of the setting insists it is on. That cost a
//      reproduction of #51 already: the dialog was slow, the trace was not recording, and nothing
//      said so.
//
//      Whichever switch is used, the log's first line names it. A log that does not begin with a
//      `--- trace on ...` line was not recording, and an empty log means the same.
//
//   2. Use the bar normally. When a click on a workspace does nothing, note ROUGHLY what time it
//      was and which workspace -- the log is timestamped and each line names the group, so
//      "Sparrow, about ten past two" is enough to find it.
//
//   3. The log is at  %TEMP%\deskbar-trace.log  and is appended to across restarts (past 256 MB it
//      moves to deskbar-trace.old.log, RollIfLarge below). It is
//      small: a handful of lines per click, nothing while idle.
//
// READING IT. One click should produce this, in order:
//
//   press source=Border icon=False clickTarget=True rebuilding=False pending=False
//   row-up group=Sparrow consumedByChild=False ourPress=True
//   switch group=Sparrow ok=True
//
// A lost click is an ABSENCE, and which line is missing names the mechanism:
//
//   * No `press` at all
//         The bar never saw the button go down. Not a bar bug: look at what else had the mouse
//         (a drag loop, a menu, another topmost window).
//
//   * `press` but no `row-up`
//         The release never reached the row's handler. This is the family both previous fixes
//         belong to. Check for a `REBUILD WHILE PRESSED` line in between: if it is there, the
//         deferral in Rebuild() has a hole and something is rebuilding despite a held button --
//         find its trigger and defer that too. If it is NOT there, the row survived and the
//         release went somewhere else, which points at the routing (ButtonBase handling the
//         release, or a child element that did not exist when the press landed).
//
//   * `row-up` with `ourPress=False`
//         The press was disowned: it started somewhere other than this row, so pressedRow does
//         not match. Look at the `press` line's source -- a press that begins on one row and
//         releases on another is correctly refused, but if BOTH lines name the same row then the
//         bookkeeping was reset mid-click, and the reset in OnPreviewMouseLeftButtonDown is the
//         place to look.
//
//   * `row-up` with `consumedByChild=True` but no `label-click`
//         A child Button swallowed the press and raised no Click of its own -- the exact
//         asymmetry the second fix was written for, recurring somewhere new.
//
//   * `switch ... ok=False`
//         The click WORKED and the switch was refused. Petre's "it happens when the app has been
//         idle" lead fits here: a stale virtual-desktop COM object, or the OS declining. The
//         error text is on the line. This one is invisible without the trace, because the failure
//         only raises a dialog behind a topmost bar.
//
//   * An `enter-row rebuild` immediately before a missing press
//         Moving between rows re-sorts the row just left, and that is newer than both previous
//         fixes. If this line keeps company with the failures, the pointer-driven rebuild needs
//         the same deferral a window-driven one gets.
//
// THEN: fix the stage the log names, and add the failing sequence to this comment as a worked
// example, so the fourth visit starts where the third finished.
//
// ---------------------------------------------------------------------------------------------
// WORKED EXAMPLES: the fourth and fifth mechanisms, both caught 2026-08-10
// ---------------------------------------------------------------------------------------------
//
// Petre could finally reproduce it -- "i clicked two edge icons in the taskspace left monitor, I had
// 2 misses" -- and the log named two causes that no amount of reasoning had reached. Neither was a
// hole in the two earlier fixes: both of those still hold.
//
// FOURTH: a click that became a DRAG.
//
//   press source=Image icon=True ...          <- eleven clicks like this, all fine
//   up source=Button ...
//   icon-click app=msedge hwnd=DB0FE2 ok=True
//   row-up group=TaskSpace consumedByChild=True ourPress=True
//   row-up group=TaskSpace consumedByChild=True ourPress=True   <- the twelfth: no press, no up
//
// The drag threshold is the system's four DIPs, which is six physical pixels at 150% scale, so a
// quick click on a 20px icon exceeds it. DoDragDrop then swallows the press, the icon never raises
// Click, and the drop lands back on the row it started from -- where the same-row branch used to
// return without doing anything. Fixed by treating a drag that ends where it began as the click it
// was (`drop-as-click`), and by refusing the stray release the drag leaves behind (`afterDrag=True`).
//
// FIFTH: a press Windows never delivered.
//
//   label-click TaskSpace                                          <- switch happens here
//   up source=TextBlock ... pressedRow=...6929(Personal)           <- no press line at all
//   row-up group=Personal consumedByChild=True ourPress=True       <- stood down, click lost
//
// Every instance landed 0.35-0.46s after a workspace switch. A switch animates for a few hundred ms
// and the app activates a window on the arriving desktop as it lands, so the bar is not the
// foreground window; the press is eaten before it arrives. Nothing here can prevent that, so the
// release is honoured alone (`orphan=True`), skipping the two press-derived guards -- which for an
// orphan describe the PREVIOUS click and can only mislead. Icons need their own handler for this,
// since ButtonBase raises Click only from a matched pair (`icon-orphan-click`).
//
// Measured after the fix, in one session: twelve orphan releases, nine rescued switches, three
// rescued icon clicks, no refusals. Presses 81, releases 82, orphans 12, presses with no release 11
// -- those last being drags, whose release the OLE loop eats. Every event accounted for.
//
// A SIXTH visit therefore starts by asking: is `orphan` False on the failing release? If it is, this
// is new. If it is True and nothing followed, the rescue itself is broken, which is a much smaller
// search.
static class ClickTrace
{
    // A MARKER FILE beside state.json, or the environment variable. Two switches because the
    // variable alone cost a reproduction: `setx DESKBAR_TRACE 1` writes the user-scope value,
    // but a process only ever inherits its PARENT's environment block, captured when that parent
    // started -- so anything launched from a shell that predates the setx runs with tracing off
    // while every check of the setting says it is on. Petre reproduced the slow dialog against a
    // build that was silently not recording, and nothing said so.
    //
    // The file has no such failure mode: it is either there or it is not, and the same check
    // answers for every process on the machine whatever launched it.
    //
    //     to enable:   type nul > "%APPDATA%\Deskbar\trace.on"     (then restart Deskbar)
    //     to disable:  del "%APPDATA%\Deskbar\trace.on"
    //                  and del "%APPDATA%\TaskSpaces\trace.on" if 1.x left one (see OldMarkerPath)
    //
    // Through AppPaths, so a build run under DESKBAR_APPDATA looks for its marker in the scratch
    // root like everything else it keeps, and a marker left in the real profile does not switch it on.
    static readonly string MarkerPath = Path.Combine(AppPaths.NewStateDir, "trace.on");

    // The same marker in the 1.x folder, %APPDATA%\TaskSpaces\trace.on, is honoured too. The start that
    // most needs a trace is the first start of 2.0, the one that migrates, and on that start the new
    // folder may not exist yet: the migration is what creates it. A marker left there by 1.x, or made
    // there on purpose before the update, therefore traces the migration itself. (A marker made in the
    // new folder before that start works as well; the migration's gate is the new state.json, so the
    // folder existing early does not stop the copy.)
    static readonly string OldMarkerPath = Path.Combine(AppPaths.OldStateDir, "trace.on");

    // Named once, because Announce reports which of the two switches turned tracing on.
    const string EnvironmentSwitch = "DESKBAR_TRACE";

    static readonly bool Enabled = SwitchedOn(
        Assembly.GetEntryAssembly()?.GetName().Name,
        Environment.GetEnvironmentVariable(EnvironmentSwitch) == "1", Exists(MarkerPath), Exists(OldMarkerPath));

    // Only Deskbar itself traces, decided by the entry assembly exactly as StartupRegistration.IsTheApp decides who may
    // write the Run value. A test host references this assembly and resolves the marker through AppPaths too, and
    // without DESKBAR_APPDATA that is the real profile: on a machine with trace.on in place, every run of
    // Deskbar.Windows.Tests (scripts/test-hidden.ps1 included, a hidden desktop hides windows, not files) appended the
    // tests' own bar, strip and click lines to the real %TEMP%\deskbar-trace.log, interleaved with the running
    // Deskbar's, so a log read afterwards described windows that never existed. Measured 2026-11-24: ClickTrace.On was
    // true inside testhost with %APPDATA%\Deskbar\trace.on present. The environment variable is refused there as well,
    // since a shell that set DESKBAR_TRACE for the app passes it to `dotnet test` too, and the log is the same file.
    // The `ctl` client is the same exe, so it keeps tracing as before.
    internal static bool SwitchedOn(string? entryAssembly, bool environment, bool marker, bool oldMarker) =>
        StartupRegistration.IsTheApp(entryAssembly) && (environment || marker || oldMarker);

    // Internal so the debug dump can attach the log's tail (DebugDump).
    internal static readonly string LogPath = Path.Combine(Path.GetTempPath(), "deskbar-trace.log");

    static readonly Lock Gate = new();

    public static bool On => Enabled;

    static bool Exists(string path)
    {
        try { return File.Exists(path); }
        catch { return false; }
    }

    // Called once at startup, and it earns its place: an empty log is otherwise ambiguous between
    // "tracing is off" and "nothing happened yet", and telling those apart after the fact is
    // exactly what was missing when the first reproduction was lost. A log that starts with this
    // line is a log that was recording.
    public static void Announce()
    {
        if (!Enabled) return;
        lock (Gate) RollIfLarge();
        Write($"--- trace on (marker={Exists(MarkerPath)}, old-marker={Exists(OldMarkerPath)}, env={Environment.GetEnvironmentVariable(EnvironmentSwitch) == "1"}) pid={Environment.ProcessId} ---");
    }

    public static void Write(string message)
    {
        if (!Enabled) return;
        try
        {
            // Locked because WinEvent callbacks and the dispatcher can both reach this, and a
            // torn line is worse than no line when the whole point is reading a sequence.
            lock (Gate)
            {
                File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss.fff} {message}{Environment.NewLine}");
                // The size is looked at every RollCheckEvery lines, not on each: a stat per line would cost more than the line.
                if (++writtenSinceCheck >= RollCheckEvery) RollIfLarge();
            }
        }
        catch
        {
            // A trace that cannot write is not a reason to lose the app.
        }
    }

    // THE LOG IS KEPT TO ABOUT TWICE RollAt (task 68ad3647). It was only ever appended to, and on Petre's PC it had grown
    // past 1 GB by 2026-12-20, with tracing on all day: too large to open in an editor, and every reading of it (the
    // stall counts, the debug dump's tail) had to skip through it. So once it passes RollAt it becomes
    // deskbar-trace.old.log, replacing the previous old one, and a fresh log starts. Looked at once at startup (Announce)
    // and every RollCheckEvery lines after. The move can fail while another Deskbar process (a `ctl` client traces too)
    // has the file open for its line; that is ignored and tried again at the next check.
    const long RollAt = 256L * 1024 * 1024;
    const int RollCheckEvery = 20_000;
    static int writtenSinceCheck;

    // The older half after a roll (RollIfLarge).
    internal static readonly string OldLogPath = Path.Combine(Path.GetTempPath(), "deskbar-trace.old.log");

    // The caller holds Gate, so no line is written between the size check and the move.
    static void RollIfLarge()
    {
        writtenSinceCheck = 0;
        try
        {
            if (new FileInfo(LogPath) is { Exists: true, Length: > RollAt })
                File.Move(LogPath, OldLogPath, overwrite: true);
        }
        catch
        {
            // As Write: a log that cannot roll goes on growing until the next check, which is no reason to lose the app.
        }
    }
}
