using System.Runtime.InteropServices;
using CSharpFunctionalExtensions;

namespace Deskbar.Windows.Voice;

/// <summary>
/// One screen's picture: which screen (its index in Windows' monitor order), its pixels as top-down 32-bit BGRA rows at
/// <paramref name="Width"/> by <paramref name="Height"/>, already scaled down to fit <see cref="ScreenGrab.LongEdge"/>,
/// and a coarse fingerprint for telling whether the screen changed.
/// </summary>
public sealed record ScreenFrame(int Screen, int Width, int Height, byte[] Bgra, byte[] Fingerprint);

// SCREENS WHILE A VOICE NOTE RECORDS (Deskbar task 7387962b; Petre on task a9fee2c1: "it should see my screens, maybe take
// screenshots every second as i'm recording the voice note"). This file is the pixel half: one call grabs every screen,
// scaled down as it is copied, and fingerprints it. The App's ScreenWatch decides which grabs are worth keeping.
//
// GDI, not Windows.Graphics.Capture: StretchBlt from the screen DC copies what is on the screen right now, every monitor,
// with no capture session, no yellow border and no permission prompt, and it scales while it copies (HALFTONE, so text
// stays legible), so a 4K screen never sits in memory at full size. The app is PerMonitorV2 (app.manifest), so the
// monitor rectangles and the copy are both physical pixels. The cursor is not in the picture (BitBlt never draws it).
// CAPTUREBLT includes layered windows (the bar, menus, tooltips), which is what the user saw.
//
// THE FINGERPRINT is the average luminance of a 32 by 18 grid of cells, one byte each. Two frames whose cells differ by
// more than ChangedCell in at least ChangedCells cells show something new; fewer is a clock ticking, the recording's own
// level meter or a blinking caret, which are not worth a picture.
public static class ScreenGrab
{
    /// <summary>
    /// A screen is scaled down to fit this many pixels on its longer side: about what Claude reads an image at, so
    /// nothing a session could see is lost, and a 2560 by 1440 screen becomes about 400 KB of pixels, not 14 MB.
    /// </summary>
    public const int LongEdge = 1568;

    /// <summary>The fingerprint grid.</summary>
    public const int GridWidth = 32, GridHeight = 18;

    /// <summary>A cell whose average luminance moved by more than this (of 255) changed.</summary>
    public const int ChangedCell = 10;

    /// <summary>At least this many changed cells (about 1% of the grid) make a frame show something new.</summary>
    public const int ChangedCells = 6;

    /// <summary>Every screen as it is now, in Windows' monitor order. Empty on any failure (a locked session has no screen to copy).</summary>
    public static IReadOnlyList<ScreenFrame> All() =>
        Result.Try(() => Monitors().Select((bounds, i) => Grab(i, bounds)).Where(f => f is not null).Select(f => f!).ToList())
            .GetValueOrDefault([]);

    /// <summary>Whether <paramref name="next"/> shows something <paramref name="last"/> did not (see the header).</summary>
    public static bool Changed(byte[] last, byte[] next) =>
        last.Length != next.Length || last.Zip(next).Count(p => Math.Abs(p.First - p.Second) > ChangedCell) >= ChangedCells;

    static IReadOnlyList<RECT> Monitors()
    {
        var found = new List<RECT>();
        EnumDisplayMonitors(0, 0, (monitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfoW(monitor, ref info)) found.Add(info.rcMonitor);
            return true;
        }, 0);
        return found;
    }

    // One monitor through a top-down 32-bit DIB section sized to the scaled picture. Every GDI object is released in the
    // finally, in reverse order, whether the copy worked or not.
    static ScreenFrame? Grab(int index, RECT bounds)
    {
        var width = bounds.Right - bounds.Left;
        var height = bounds.Bottom - bounds.Top;
        if (width <= 0 || height <= 0) return null;
        var scale = Math.Min(1.0, LongEdge / (double)Math.Max(width, height));
        var w = Math.Max(1, (int)Math.Round(width * scale));
        var h = Math.Max(1, (int)Math.Round(height * scale));

        var screen = GetDC(0);
        var memory = CreateCompatibleDC(screen);
        var header = new BITMAPINFOHEADER
        {
            biSize = Marshal.SizeOf<BITMAPINFOHEADER>(), biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32, biCompression = 0,
        };
        var bitmap = CreateDIBSection(memory, ref header, 0, out var bits, 0, 0);
        var old = SelectObject(memory, bitmap);
        try
        {
            SetStretchBltMode(memory, Halftone);
            SetBrushOrgEx(memory, 0, 0, 0);
            if (bitmap == 0 || !StretchBlt(memory, 0, 0, w, h, screen, bounds.Left, bounds.Top, width, height, SrcCopy | CaptureBlt)) return null;
            GdiFlush();
            var pixels = new byte[w * h * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            return new ScreenFrame(index, w, h, pixels, Fingerprint(pixels, w, h));
        }
        finally
        {
            SelectObject(memory, old);
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    // The average luminance of each grid cell, sampling every second pixel each way (plenty for an average, a quarter of
    // the work).
    static byte[] Fingerprint(byte[] bgra, int width, int height)
    {
        var sums = new long[GridWidth * GridHeight];
        var counts = new int[GridWidth * GridHeight];
        for (var y = 0; y < height; y += 2)
        {
            var row = y * GridHeight / height * GridWidth;
            for (var x = 0; x < width; x += 2)
            {
                var i = (y * width + x) * 4;
                var cell = row + x * GridWidth / width;
                sums[cell] += (bgra[i] * 29 + bgra[i + 1] * 150 + bgra[i + 2] * 77) >> 8;
                counts[cell]++;
            }
        }
        return sums.Select((sum, cell) => (byte)(counts[cell] == 0 ? 0 : sum / counts[cell])).ToArray();
    }

    const int Halftone = 4;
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
    [DllImport("gdi32.dll")] static extern int SetStretchBltMode(nint dc, int mode);
    [DllImport("gdi32.dll")] static extern bool SetBrushOrgEx(nint dc, int x, int y, nint previous);
    [DllImport("gdi32.dll")] static extern bool StretchBlt(nint dest, int x, int y, int w, int h, nint src, int sx, int sy, int sw, int sh, int rop);
    [DllImport("gdi32.dll")] static extern bool GdiFlush();
}
