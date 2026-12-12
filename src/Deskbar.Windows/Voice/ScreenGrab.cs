using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;

namespace Deskbar.Windows.Voice;

/// <summary>A rectangle in physical screen pixels, as Windows reports monitors (left and top inclusive, right and bottom not).</summary>
public sealed record PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>
/// Every screen at once: the virtual desktop's rectangle, its pixels as top-down 32-bit BGRA rows at full resolution, and
/// each monitor's rectangle in the same physical coordinates.
/// </summary>
public sealed record DesktopShot(PixelRect Bounds, byte[] Bgra, IReadOnlyList<PixelRect> Monitors);

// A PICTURE OF ALL THE SCREENS WHILE A VOICE NOTE RECORDS (Deskbar task 7387962b; Petre: "i think it would be better if i
// was offered to take a screenshot as i'm speaking, with the ability to select what i want to highlight", then "Outline
// the area on the whole screen", "it's both screens"). This file is the pixel half: one call copies the whole virtual
// desktop, every monitor in one picture. The App's ScreenSnip freezes it under an overlay, lets the user drag the area to
// outline, and makes the picture.
//
// GDI, not Windows.Graphics.Capture: a BitBlt from the screen DC copies what is on every monitor right now, with no
// capture session, no yellow border and no permission prompt. The app is PerMonitorV2 (app.manifest), so the virtual
// desktop, the monitors and the copy are all physical pixels and line up. The cursor is not in the picture (BitBlt never
// draws it); CAPTUREBLT brings in layered windows (the bar, menus, tooltips), which is what the user sees.
//
// NO WPF HERE (and none should be made with these bytes on a pool thread: ScreenSnip turns them into a bitmap on the UI
// thread), because a WPF object made on a thread without a dispatcher leaks a window class atom (CLAUDE.md's "Not enough
// memory resources" trap). Measured on Petre's PC on 2026-12-12: a locked session grabs one screen as pure black and the
// other as the lock screen; two screens scaled took about 130 ms.
public static class ScreenGrab
{
    /// <summary>All the screens as they are now. Failure when there is nothing to copy (no desktop, a GDI failure).</summary>
    public static Result<DesktopShot> Desktop() =>
        Result.Try(() =>
        {
            var monitors = Monitors();
            if (monitors.Count == 0) throw new InvalidOperationException("Windows reported no screen.");
            var bounds = new PixelRect(monitors.Min(m => m.Left), monitors.Min(m => m.Top), monitors.Max(m => m.Right), monitors.Max(m => m.Bottom));
            return new DesktopShot(bounds, Copy(bounds), monitors);
        }, e => $"The screens could not be copied: {e.Message}");

    static IReadOnlyList<PixelRect> Monitors()
    {
        var found = new List<PixelRect>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(monitor, ref info))
                found.Add(new PixelRect(info.rcMonitor.Left, info.rcMonitor.Top, info.rcMonitor.Right, info.rcMonitor.Bottom));
            return true;
        }, 0);
        return found;
    }

    // The rectangle through a top-down 32-bit DIB section. Every GDI object is released in the finally, in reverse order,
    // whether the copy worked or not.
    static byte[] Copy(PixelRect bounds)
    {
        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var header = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = bounds.Width, biHeight = -bounds.Height, biPlanes = 1, biBitCount = 32,
        };
        var bitmap = CreateDIBSection(memory, ref header, 0, out var bits, 0, 0);
        var old = bitmap == 0 ? 0 : SelectObject(memory, bitmap);
        try
        {
            if (bitmap == 0) throw new InvalidOperationException("no bitmap for the copy");
            if (!BitBlt(memory, 0, 0, bounds.Width, bounds.Height, screen, bounds.Left, bounds.Top, SrcCopy | CaptureBlt))
                throw new InvalidOperationException($"BitBlt failed ({Marshal.GetLastWin32Error()})");
            GdiFlush();
            var pixels = new byte[bounds.Width * bounds.Height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return pixels;
        }
        finally
        {
            if (bitmap != 0)
            {
                SelectObject(memory, old);
                DeleteObject(bitmap);
            }
            DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    const int SrcCopy = 0x00CC0020;
    const int CaptureBlt = 0x40000000;

    delegate bool MonitorEnumProc(nint monitor, nint dc, nint rect, nint data);

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor, rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(nint dc, nint clip, MonitorEnumProc proc, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(nint monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] static extern nint GetDC(nint window);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BITMAPINFOHEADER header, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll", SetLastError = true)] static extern bool BitBlt(nint dest, int x, int y, int w, int h, nint src, int sx, int sy, int rop);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
}
