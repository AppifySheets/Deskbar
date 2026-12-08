using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Deskbar.App;
using Xunit.Abstractions;

namespace Deskbar.Windows.Tests;

// The "<app> opened here · Break out · Undo" label a new tile carries for a few seconds (ArrivalLabel, task 33cb17a9). Rendered
// off-screen (RenderTargetBitmap), so no window is shown: the label's content is laid out and drawn on its own.
public class ArrivalLabelTests(ITestOutputHelper output)
{
    // Undo calls back exactly once per click: that call is what floats the window and gives the screen its layout back.
    [Fact]
    public void Undo_calls_back()
    {
        var calls = 0;
        StaThread.Run(() =>
        {
            var label = new ArrivalLabel("Microsoft Edge opened here", Color.FromRgb(0xFF, 0x5A, 0x5F), () => calls++, () => { });
            label.UndoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            label.Close();
        });
        Assert.Equal(1, calls);
    }

    // Break out (task ac32dd7a) calls its own callback once and leaves Undo's alone: the two are different moves, one
    // floats the window here, the other takes it to a new workspace.
    [Fact]
    public void Break_out_calls_back_and_not_undo()
    {
        var (undos, breakOuts) = (0, 0);
        StaThread.Run(() =>
        {
            var label = new ArrivalLabel("Microsoft Edge opened here", Color.FromRgb(0xFF, 0x5A, 0x5F), () => undos++, () => breakOuts++);
            label.BreakOutButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
            label.Close();
        });
        Assert.Equal((0, 1), (undos, breakOuts));
    }

    // The pill draws: its content has a size and ink in the workspace colour (the Undo fill) and in the dark ground. The
    // picture is also saved to the test output folder, to look at the label without running the app.
    [Fact]
    public void The_label_draws_a_dark_pill_with_an_undo_in_the_workspace_colour()
    {
        var (width, height, red, dark) = (0.0, 0.0, 0, 0);
        StaThread.Run(() =>
        {
            var label = new ArrivalLabel("Microsoft Edge opened here", Color.FromRgb(0xFF, 0x5A, 0x5F), () => { }, () => { });
            var content = (FrameworkElement)label.Content;
            content.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            content.Arrange(new Rect(content.DesiredSize));
            content.UpdateLayout();
            (width, height) = (content.ActualWidth, content.ActualHeight);
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width * 2), (int)Math.Ceiling(height * 2), 192, 192, PixelFormats.Pbgra32);
            bitmap.Render(content);
            var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
            bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
            var colours = Enumerable.Range(0, pixels.Length / 4).Select(i => (B: pixels[i * 4], G: pixels[i * 4 + 1], R: pixels[i * 4 + 2], A: pixels[i * 4 + 3])).ToList();
            red = colours.Count(c => c.A == 255 && c.R > 240 && c.G is > 80 and < 100 && c.B is > 85 and < 105);
            dark = colours.Count(c => c.A == 255 && c is { R: 0x11, G: 0x14, B: 0x1B });
            var path = Path.Combine(AppContext.BaseDirectory, "arrival-label.png");
            using (var file = File.Create(path))
            {
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(bitmap));
                png.Save(file);
            }
            output.WriteLine($"label {width:0}x{height:0} DIP, saved to {path}");
            label.Close();
        });
        // Wider since the Break out button sits beside Undo (task ac32dd7a).
        Assert.InRange(width, 200, 520);
        Assert.InRange(height, 26, 48);
        Assert.True(red > 100, $"Undo fill pixels: {red}");
        Assert.True(dark > 100, $"dark ground pixels: {dark}");
    }
}
