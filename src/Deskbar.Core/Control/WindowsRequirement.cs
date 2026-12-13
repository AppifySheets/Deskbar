using CSharpFunctionalExtensions;

namespace Deskbar.Core.Control;

// Which Windows Deskbar runs on, and how much of it.
//
// FULL: Windows 11 (build 22000, 21H2, or later) and Windows Server 2022 (build 20348). The README says so, and
// the Store package enforces the Windows 11 half through its manifest (TargetDeviceFamily MinVersion="10.0.22000.0",
// so the Store never offers it to an older Windows; Server has no Store anyway).
//
// Server 2022 is let through on purpose. Petre runs Deskbar on a Server 2022 machine and it worked there until an
// earlier version of this check refused it ("used to work and should continue working on this server"). The interop
// library (Slions.VirtualDesktop) ships a provider of its own for build 20348, between its Windows 10 one (10240)
// and its first Windows 11 one (22000), so the desktops there are driven by COM interfaces the library knows.
//
// WITHOUT DESKTOPS: Windows 10 from version 2004 (build 19041, the platform the projects target) to 22H2 (19045,
// the last). This used to be refused outright: Deskbar was never built or tested against Windows 10's virtual-desktop
// API (the interop library says desktop names are not supported there, and a workspace IS a named desktop). But
// Petre has a Windows 10 Pro PC with no TPM, so no way to Windows 11, that he wants as a SERVER for Claude sessions
// (Deskbar task 86c23055), and the server role, the tasks and the control pipe need no desktops at all. So on
// Windows 10 the app starts in the compatibility mode it already had for a desktop API it does not recognise: tray
// and Manage, no bar, no switcher, no window moves, and the desktop API is never touched, rather than tried and
// trusted. App.OnStartup reads Support and gives the manager NoDesktops in place of VirtualDesktopService.
//
// REFUSED: anything older than build 19041. The message says what is needed and how to stop it coming back.
//
// Pure, so the cut-offs and the wording are settled in WindowsRequirementTests. The version handed in is
// Environment.OSVersion.Version, which on .NET 5 and later is the real one (RtlGetVersion), not the
// compatibility-shimmed value older .NET reported without a manifest entry.
public static class WindowsRequirement
{
    // Windows 11 kept the 10.0 version number; only the build tells it from Windows 10.
    public const int FirstWindows11Build = 22000;

    // Windows Server 2022, also 10.0. The lowest build with the full app. Windows 10's last release is 19045 (22H2),
    // and the builds between 20348 and 22000 were only ever Insider previews, so "20348 or later" gives Server 2022 and
    // Windows 11 the whole app and leaves every Windows 10 to compatibility mode, with no edition check.
    public const int WindowsServer2022Build = 20348;

    // Windows 10 version 2004, the windows10.0.19041.0 the projects target. The lowest build Deskbar starts on.
    public const int LowestWindows10Build = 19041;

    // How much of the app this Windows gets. Full, or WithoutDesktops (compatibility mode from the start).
    public enum Support { Full, WithoutDesktops }

    public static Result<Support> Check(Version osVersion) =>
        IsFull(osVersion) ? Support.Full
        : IsWindows10(osVersion) ? Support.WithoutDesktops
        : Result.Failure<Support>(MessageFor(osVersion));

    // A major version above 10 is a newer Windows, whatever its build number.
    static bool IsFull(Version v) =>
        v.Major > 10 || (v.Major == 10 && v.Build >= WindowsServer2022Build);

    static bool IsWindows10(Version v) =>
        v.Major == 10 && v.Build >= LowestWindows10Build;

    // Says what is needed, what this PC has (by build, which is accurate for Windows 10 and Server alike), and how to
    // stop the message coming back: a copy set to start with Windows would show it at every sign-in. On Windows 10
    // that box is on Task Manager's "Startup" tab ("Startup apps" is Windows 11's name).
    static string MessageFor(Version v) =>
        $"Deskbar needs Windows 10 version 2004 or later.\n\n" +
        $"This PC runs build {v.Build} of Windows, and Windows 10 version 2004 is build {LowestWindows10Build}. " +
        "Update Windows to start Deskbar here.\n\n" +
        "If it is set to start with Windows, turn that off on Task Manager's Startup tab.";
}
