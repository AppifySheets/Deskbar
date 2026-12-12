namespace Deskbar.Core.Tests;

// TESTS THAT HOLD ON ONE OS ONLY. Core's tests run on Windows and, since the Linux host design (docs/superpowers/specs/
// 2026-12-12-linux-session-host-design.md, step 2), on a Linux CI leg too (ci.yml). Most of them are pure and run on both.
// A few resolve real paths (Path.GetFullPath, Path.Combine) written in one OS's form, D:\work on Windows, /home/u/work on
// Linux; those are tagged with these, so each OS skips the other's instead of every such test growing two versions.
// Skipped, not passed: the run's summary still counts them, so a test silently skipped everywhere would show.
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows paths; runs on the Windows CI leg.";
    }
}

public sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows paths; runs on the Windows CI leg.";
    }
}

public sealed class PosixFactAttribute : FactAttribute
{
    public PosixFactAttribute()
    {
        if (OperatingSystem.IsWindows()) Skip = "Linux paths; runs on the Linux CI leg.";
    }
}
