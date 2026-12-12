using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Path = System.Windows.Shapes.Path;
using CSharpFunctionalExtensions;
using Deskbar.Windows.Voice;

namespace Deskbar.App.Voice;

// A SCREENSHOT TAKEN WHILE SPEAKING, WITH THE AREA THAT MATTERS OUTLINED (Deskbar task 7387962b; Petre: "i think it would be
// better if i was offered to take a screenshot as i'm speaking, with the ability to select what i want to highlight ...
// instead of image per second", then "Outline the area on the whole screen" and "it's both screens").
//
// THE FLOW. While a note records, the camera in its listening line (or Ctrl+Shift+M) calls Take:
//   1. every screen is copied at once (ScreenGrab.Desktop, on the pool: raw bytes only, no WPF object there);
//   2. back on the UI thread the copy becomes one frozen bitmap, and each monitor gets an overlay window showing its part
//      of that frozen picture, dimmed, with a line of help at the top;
//   3. the user drags a rectangle on any screen: it stays bright and gets a red edge while dragged. Letting go makes the
//      picture: BOTH SCREENS, the whole virtual desktop as it was at the press, with that rectangle outlined in red. A
//      plain click (no drag) makes the same picture with nothing outlined. Esc (which the box hands over, VoiceNote.Key)
//      or a right-click takes nothing;
//   4. the picture goes back to the VoiceNote, which keeps it until the words land and then puts it among the box's
//      waiting pictures, the way a paste does.
// The recording carries on the whole time: the microphone is never paused for a screenshot.
//
// THE OVERLAYS NEVER TAKE THE KEYBOARD (ShowActivated false and WS_EX_NOACTIVATE, as ArrivalLabel does): the box keeps
// its focus, so the bar's add box does not end its typing (which would tear its row down and stop the recording) and the
// box's own keys still reach the note. WS_EX_TOOLWINDOW keeps them out of the bar's window list.
//
// THE PICTURE is the desktop scaled to at most TaskImageFiles.MaxWidth wide (two 4K screens side by side are 7680 px), as
// a JPEG at quality 85. The outline is drawn after the scaling, at a fixed width in the output's own pixels, so it shows
// the same however wide the desktop is. All of that is WPF on the UI thread, where a dispatcher already lives.
static class ScreenSnip
{
    /// <summary>The outline's width in the picture's own pixels.</summary>
    public const double OutlineWidth = 6;

    /// <summary>A drag shorter than this (in screen pixels, either way) is a click: the picture with nothing outlined.</summary>
    public const int ClickSlop = 8;

    static readonly Brush Red = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)));
    static readonly Brush Dim = Frozen(new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)));

    static Session? open;

    // Set while the screens are being copied, before any overlay exists: a Cancel in that time (the recording stopped
    // during the copy's 100 ms or more) is remembered here, so no overlay opens over a note that has ended.
    static CancellationTokenSource? grabbing;

    /// <summary>Whether a snip is under way: the screens being copied, or the overlays up waiting for a drag.</summary>
    public static bool Open => open is not null || grabbing is not null;

    /// <summary>Ends a snip under way without a picture (Esc in the box, the recording ending).</summary>
    public static void Cancel()
    {
        grabbing?.Cancel();
        open?.Finish(null);
    }

    /// <summary>
    /// Copies the screens and lets the user mark an area (see the header). The picture, or None when the user cancelled
    /// (or a snip was already open), or a failure when the screens could not be copied. Call on the UI thread.
    /// </summary>
    public static async Task<Result<Maybe<TaskImageFiles.Pending>>> Take()
    {
        if (Open) return Result.Success(Maybe<TaskImageFiles.Pending>.None);
        var token = grabbing = new CancellationTokenSource();
        Result<FrozenDesktop> frozen;
        try
        {
            frozen = await Freeze();
        }
        finally
        {
            grabbing = null;
        }
        if (frozen.IsFailure) return Result.Failure<Maybe<TaskImageFiles.Pending>>(frozen.Error);
        if (token.IsCancellationRequested || open is not null) return Result.Success(Maybe<TaskImageFiles.Pending>.None);
        var (desktop, bounds, monitors) = frozen.Value;
        var session = new Session(bounds, monitors, desktop);
        open = session;
        var marked = await session.Answer;
        open = null;
        return marked is null
            ? Result.Success(Maybe<TaskImageFiles.Pending>.None)
            : Result.Try(() => Picture(desktop, bounds, marked.Area), e => $"The screenshot could not be made: {e.Message}").Map(Maybe.From);
    }

    // The screens as one frozen bitmap. A method of its own so the copy's raw bytes (66 MB for two 4K screens) are not
    // held by Take's state machine beside the bitmap's own copy for as long as the overlays are up.
    sealed record FrozenDesktop(BitmapSource Desktop, PixelRect Bounds, IReadOnlyList<PixelRect> Monitors);

    static async Task<Result<FrozenDesktop>> Freeze() =>
        (await Task.Run(ScreenGrab.Desktop)).Map(shot =>
        {
            var desktop = BitmapSource.Create(shot.Bounds.Width, shot.Bounds.Height, 96, 96, PixelFormats.Bgr32, null, shot.Bgra, shot.Bounds.Width * 4);
            desktop.Freeze();
            return new FrozenDesktop(desktop, shot.Bounds, shot.Monitors);
        });

    /// <summary>
    /// Where a rectangle dragged on a monitor's overlay lies on the desktop picture, in its pixels: the two corners as
    /// fractions of the overlay's size, mapped onto the monitor, made relative to the desktop's top-left. Null for a
    /// drag within <see cref="ClickSlop"/> (a click). Internal for the tests.
    /// </summary>
    internal static Int32Rect? AreaOf(PixelRect desktop, PixelRect monitor, Point fromFraction, Point toFraction)
    {
        int X(double f) => (int)Math.Round(monitor.Left - desktop.Left + Math.Clamp(f, 0, 1) * monitor.Width);
        int Y(double f) => (int)Math.Round(monitor.Top - desktop.Top + Math.Clamp(f, 0, 1) * monitor.Height);
        var (x1, x2) = (Math.Min(X(fromFraction.X), X(toFraction.X)), Math.Max(X(fromFraction.X), X(toFraction.X)));
        var (y1, y2) = (Math.Min(Y(fromFraction.Y), Y(toFraction.Y)), Math.Max(Y(fromFraction.Y), Y(toFraction.Y)));
        return x2 - x1 < ClickSlop && y2 - y1 < ClickSlop ? null : new Int32Rect(x1, y1, x2 - x1, y2 - y1);
    }

    /// <summary>How much the desktop is scaled down for the picture: to at most TaskImageFiles.MaxWidth wide.</summary>
    internal static double ScaleFor(int desktopWidth) => Math.Min(1.0, TaskImageFiles.MaxWidth / (double)desktopWidth);

    // The picture: the desktop scaled (ScaleFor), the area outlined after scaling, as a JPEG with a thumbnail.
    static TaskImageFiles.Pending Picture(BitmapSource desktop, PixelRect bounds, Int32Rect? area)
    {
        var scale = ScaleFor(bounds.Width);
        var width = Math.Max(1, (int)Math.Round(bounds.Width * scale));
        var height = Math.Max(1, (int)Math.Round(bounds.Height * scale));
        var visual = new DrawingVisual();
        using (var draw = visual.RenderOpen())
        {
            draw.DrawImage(desktop, new Rect(0, 0, width, height));
            if (area is { } a)
            {
                // Drawn half a pen outside the area, so the edge frames what was marked rather than covering its rim.
                var pen = new Pen(Red, OutlineWidth);
                pen.Freeze();
                var half = OutlineWidth / 2;
                draw.DrawRectangle(null, pen, new Rect(a.X * scale - half, a.Y * scale - half, a.Width * scale + OutlineWidth, a.Height * scale + OutlineWidth));
            }
        }
        var rendered = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rendered.Render(visual);
        rendered.Freeze();
        var encoder = new JpegBitmapEncoder { QualityLevel = 85 };
        encoder.Frames.Add(BitmapFrame.Create(rendered));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        var jpeg = stream.ToArray();
        return new TaskImageFiles.Pending(jpeg, true, ReportImages.Thumbnail(jpeg));
    }

    static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    // What a finished snip marked: the area to outline, or null for a click (the picture with nothing outlined).
    sealed record Marked(Int32Rect? Area);

    // One snip: an overlay per monitor, and the answer. The answer is set once: the first overlay to finish (or Cancel)
    // closes them all.
    sealed class Session
    {
        readonly TaskCompletionSource<Marked?> done = new();
        readonly List<Window> windows = [];
        readonly System.Windows.Threading.DispatcherTimer onTop;

        // What was marked, or null for nothing taken (Esc, a right-click, Cancel).
        public Task<Marked?> Answer => done.Task;

        public Session(PixelRect bounds, IReadOnlyList<PixelRect> monitors, BitmapSource desktop)
        {
            // The floating bar re-asserts HWND_TOPMOST every second (CLAUDE.md: topmost is a shared band), and the last
            // topmost window placed wins, so the overlays do the same, more often, for as long as they are up: the live
            // bar must not sit on the frozen picture and take the drag.
            onTop = new System.Windows.Threading.DispatcherTimer(TimeSpan.FromMilliseconds(250), System.Windows.Threading.DispatcherPriority.Normal,
                (_, _) => windows.ForEach(w => SetWindowPos(new WindowInteropHelper(w).Handle, HwndTopmost, 0, 0, 0, 0, SwpNoActivate | SwpNoMove | SwpNoSize)),
                System.Windows.Threading.Dispatcher.CurrentDispatcher);
            try
            {
                monitors.ToList().ForEach(monitor => windows.Add(Overlay(bounds, monitor, desktop)));
            }
            catch
            {
                // An overlay that could not be made (window class slots run out, say) takes the ones already up with it.
                Finish(null);
                throw;
            }
            onTop.Start();
        }

        public void Finish(Marked? answer)
        {
            if (!done.TrySetResult(answer)) return;
            onTop.Stop();
            windows.ForEach(w => w.Close());
        }

        Window Overlay(PixelRect desktopBounds, PixelRect monitor, BitmapSource desktop)
        {
            var image = new Image
            {
                Source = new CroppedBitmap(desktop, new Int32Rect(monitor.Left - desktopBounds.Left, monitor.Top - desktopBounds.Top, monitor.Width, monitor.Height)),
                Stretch = Stretch.Fill,
            };
            // The dim over everything but the area being dragged: the whole overlay minus the drag's rectangle.
            var hole = new RectangleGeometry();
            var whole = new RectangleGeometry();
            var dim = new Path { Fill = Dim, Data = new CombinedGeometry(GeometryCombineMode.Exclude, whole, hole), IsHitTestVisible = false };
            var edge = new Rectangle { Stroke = Red, StrokeThickness = 2, Visibility = Visibility.Collapsed, IsHitTestVisible = false, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            var help = new Border
            {
                Background = Frozen(new SolidColorBrush(Color.FromArgb(0xE6, 0x20, 0x20, 0x20))),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 6, 12, 6),
                Margin = new Thickness(0, 24, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "Drag around what matters: it is outlined on a picture of both screens. Click for no outline, Esc or right-click to cancel. The recording goes on.",
                    Foreground = Brushes.White,
                    FontSize = 13,
                },
            };
            var surface = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Cross, Children = { image, dim, edge, help } };
            var window = new Window
            {
                WindowStyle = WindowStyle.None,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                ShowActivated = false,
                Topmost = true,
                Title = "Deskbar screenshot",
                Content = surface,
                // Placed in physical pixels once its handle exists (SourceInitialized below); this is only a start.
                Left = 0, Top = 0, Width = 100, Height = 100,
            };
            // Placed in physical pixels over its monitor. Placed again after Show and after every DPI change: a move onto a
            // monitor of another scaling sends WM_DPICHANGED, and WPF then resizes the window by the DPI ratio
            // (FloatingBar.xaml.cs records the same), which would leave part of the live screen uncovered.
            void Place() => SetWindowPos(new WindowInteropHelper(window).Handle, HwndTopmost, monitor.Left, monitor.Top, monitor.Width, monitor.Height, SwpNoActivate);
            window.SourceInitialized += (_, _) =>
            {
                var hwnd = new WindowInteropHelper(window).Handle;
                SetWindowLongPtr(hwnd, GwlExStyle, GetWindowLongPtr(hwnd, GwlExStyle) | WsExNoActivate | WsExToolWindow);
                Place();
            };
            window.DpiChanged += (_, _) => window.Dispatcher.BeginInvoke(Place);
            window.SizeChanged += (_, _) => whole.Rect = new Rect(0, 0, surface.ActualWidth, surface.ActualHeight);

            Point? from = null;
            Point Fraction(Point p) => new(p.X / Math.Max(1, surface.ActualWidth), p.Y / Math.Max(1, surface.ActualHeight));
            surface.MouseLeftButtonDown += (_, e) =>
            {
                from = e.GetPosition(surface);
                surface.CaptureMouse();
                e.Handled = true;
            };
            surface.MouseMove += (_, e) =>
            {
                if (from is not { } start) return;
                var now = e.GetPosition(surface);
                var area = new Rect(start, now);
                hole.Rect = area;
                edge.Margin = new Thickness(area.X, area.Y, 0, 0);
                edge.Width = area.Width;
                edge.Height = area.Height;
                edge.Visibility = Visibility.Visible;
            };
            surface.MouseLeftButtonUp += (_, e) =>
            {
                if (from is not { } start) return;
                surface.ReleaseMouseCapture();
                from = null;
                e.Handled = true;
                Finish(new Marked(AreaOf(desktopBounds, monitor, Fraction(start), Fraction(e.GetPosition(surface)))));
            };
            // The capture lost mid-drag (Alt+Tab, a system dialog): the drag is dropped, so the rectangle stops following a
            // mouse with no button down.
            surface.LostMouseCapture += (_, _) =>
            {
                if (from is null) return;
                from = null;
                edge.Visibility = Visibility.Collapsed;
                hole.Rect = Rect.Empty;
            };
            surface.MouseRightButtonUp += (_, e) =>
            {
                e.Handled = true;
                Finish(null);
            };
            window.Show();
            Place();
            return window;
        }
    }

    const int GwlExStyle = -20;
    const nint WsExNoActivate = 0x08000000;
    const nint WsExToolWindow = 0x00000080;
    const uint SwpNoActivate = 0x0010;
    const uint SwpNoMove = 0x0002;
    const uint SwpNoSize = 0x0001;
    static readonly nint HwndTopmost = -1;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
}
