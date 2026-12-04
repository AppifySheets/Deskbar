using System.IO;
using System.Runtime.InteropServices;
using Deskbar.App;
using Deskbar.Core.Domain;
using Deskbar.Windows.Monitoring;

namespace Deskbar.Windows.Tests;

// Report 33 (Deskbar-reports #33): on a Windows Server 2022 machine, a remote desktop shadow window's button on the bar
// showed Windows' generic window picture (IDI_APPLICATION) instead of mstsc's icon. The window answers no icon of its
// own, its class is registered with the stock icon, and IconCache drew the class icon ahead of the exe's. These tests
// build exactly that window: a raw Win32 window whose class names the stock icon, or which set the stock icon as its
// own, attributed to an exe that has a real icon (explorer.exe, present on every Windows machine and CI runner).
public class IconCacheStockIconTests
{
    static readonly string Explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    [Fact]
    public void A_class_with_only_the_stock_icon_gives_way_to_the_exe_icon() => StaThread.Run(() =>
        WithRawWindow(classIcon: Stock, window =>
        {
            var drawn = IconCache.For(window, Explorer, null);

            Assert.NotNull(drawn);
            // The very instance the exe lookup keeps, so the exe's icon and not a copy of the stock picture.
            Assert.Same(IconCache.For(Explorer), drawn);
            Assert.StartsWith("exe", IconCache.SourceOf(window, Explorer, null));
        }));

    [Fact]
    public void A_window_that_set_the_stock_icon_as_its_own_is_still_asked_and_drawn_with_the_exe_icon() => StaThread.Run(() =>
        WithRawWindow(classIcon: nint.Zero, window =>
        {
            SendMessage(window.Value, WM_SETICON, NativeMethods.ICON_BIG, Stock);

            var drawn = IconCache.For(window, Explorer, null);

            Assert.Same(IconCache.For(Explorer), drawn);
            // Not taken as its own icon: the window keeps being asked until the probe deadline, as one that answers
            // nothing is, in case it sets a real icon later.
            Assert.True(IconCache.IsPending(window, Explorer));
        }));

    [Fact]
    public void The_stock_icon_is_still_drawn_when_nothing_else_has_one() => StaThread.Run(() =>
        WithRawWindow(classIcon: Stock, window =>
        {
            // No exe path, as for an elevated process's window: the stock picture beats an empty button, as before.
            var drawn = IconCache.For(window, null, null);

            Assert.NotNull(drawn);
            Assert.StartsWith("stock", IconCache.SourceOf(window, null, null));
        }));

    // --- a raw Win32 window, its class registered with the given icon ----------------------------------------------

    static readonly nint Stock = NativeMethods.LoadIcon(nint.Zero, NativeMethods.IDI_APPLICATION);

    const uint WM_SETICON = 0x0080;
    const int WS_OVERLAPPEDWINDOW = 0x00CF0000;

    // Kept in a field so the garbage collector cannot take the delegate Windows calls back into.
    static readonly WndProc DefaultProc = DefWindowProc;

    // Never shown (no WS_VISIBLE, no ShowWindow), so nothing reaches the screen or any bar watching it.
    static void WithRawWindow(nint classIcon, Action<WindowHandle> test)
    {
        var instance = GetModuleHandle(null);
        var className = "DeskbarStockIconTest" + Guid.NewGuid().ToString("N");
        var windowClass = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = DefaultProc,
            hInstance = instance,
            hIcon = classIcon,
            lpszClassName = className,
        };
        Assert.NotEqual(0, RegisterClassEx(ref windowClass));
        var hwnd = CreateWindowEx(0, className, "stock icon test", WS_OVERLAPPEDWINDOW, -32000, -32000, 100, 100,
            nint.Zero, nint.Zero, instance, nint.Zero);
        try
        {
            Assert.NotEqual(nint.Zero, hwnd);
            test(new WindowHandle(hwnd));
        }
        finally
        {
            if (hwnd != nint.Zero) DestroyWindow(hwnd);
            UnregisterClass(className, instance);
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate nint WndProc(nint hwnd, uint message, nint wparam, nint lparam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public uint cbSize, style;
        public WndProc lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public nint hIconSm;
    }

    [DllImport("user32.dll", EntryPoint = "RegisterClassExW", CharSet = CharSet.Unicode)]
    static extern ushort RegisterClassEx(ref WNDCLASSEX windowClass);

    [DllImport("user32.dll", EntryPoint = "UnregisterClassW", CharSet = CharSet.Unicode)]
    static extern bool UnregisterClass(string className, nint instance);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    static extern nint CreateWindowEx(int exStyle, string className, string title, int style, int x, int y, int width,
        int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll", EntryPoint = "DefWindowProcW", CharSet = CharSet.Unicode)]
    static extern nint DefWindowProc(nint hwnd, uint message, nint wparam, nint lparam);

    [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    static extern nint SendMessage(nint hwnd, uint message, nint wparam, nint lparam);

    [DllImport("user32.dll")]
    static extern bool DestroyWindow(nint hwnd);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    static extern nint GetModuleHandle(string? moduleName);
}
