using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// THE CPU | MEM | DISK MINI READING in Manage's Servers tab (server-first placement PR 4, layout B of the mockup
// .claude-mockups/manage-servers/index.html): three level bars in the bar's design B (FloatingBar.ServerLoad.cs), each filled
// from the bottom in its stat's hue over a track of the same hue at alpha 0x38, then the numbers as text, "cpu 34 | mem 61 |
// disk 48". A busy server's bars get an amber ring, as the bar's busy button does. Used by a server's grid row and by the
// overflow card's "This PC now".
//
// One meter is made once and repainted in place (Show), so a repaint every second costs no new elements. The brushes are
// frozen statics (a static WPF brush that is not frozen takes the first thread's affinity and throws on any other).
internal sealed class LoadMeter
{
    // The bar's hues (FloatingBar.ServerLoad.cs, StatsStrip): CPU blue, memory violet, disk green.
    static readonly Color[] Hues = [Color.FromRgb(0x4C, 0xC2, 0xFF), Color.FromRgb(0xB4, 0x8C, 0xFF), Color.FromRgb(0x6E, 0xE7, 0xA6)];
    static readonly Brush[] Fills = Hues.Select(h => Frozen(h)).ToArray();
    static readonly Brush[] Tracks = Hues.Select(h => Frozen(Color.FromArgb(0x38, h.R, h.G, h.B))).ToArray();
    static readonly Brush BusyRing = Frozen(Color.FromArgb(0x8C, 0xFF, 0xB4, 0x54));

    // The mockup's size: 4 DIP wide, 16 high, a DIP apart.
    const double BarWidth = 4, BarHeight = 16;

    readonly Border ring;
    readonly IReadOnlyList<Border> fills;
    readonly TextBlock text;

    public LoadMeter()
    {
        var bars = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        fills = Enumerable.Range(0, 3).Select(i =>
        {
            var fill = new Border { Background = Fills[i], CornerRadius = new CornerRadius(1), VerticalAlignment = VerticalAlignment.Bottom };
            bars.Children.Add(new Border
            {
                Width = BarWidth,
                Height = BarHeight,
                Background = Tracks[i],
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(0, 0, 1, 0),
                Child = fill,
            });
            return fill;
        }).ToList();
        ring = new Border { Child = bars, BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(3), BorderBrush = Brushes.Transparent };
        text = new TextBlock { FontSize = 12, Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        Element = new StackPanel { Orientation = Orientation.Horizontal, Children = { ring, text } };
    }

    /// <summary>The meter's element, to place in a grid or a line.</summary>
    public StackPanel Element { get; }

    /// <summary>Paints the three levels (percent) and their text; <paramref name="busy"/> rings them amber.</summary>
    public void Show(LoadLevels levels, bool busy)
    {
        fills.Zip(new[] { levels.Cpu, levels.Memory, levels.Disk }).ToList()
            .ForEach(pair => pair.First.Height = Math.Round(BarHeight * Math.Clamp(pair.Second, 0, 100) / 100, 1));
        ring.BorderBrush = busy ? BusyRing : Brushes.Transparent;
        text.Text = ServerRowViews.Text(levels);
    }

    static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(Theme.Paint(color));
        brush.Freeze();
        return brush;
    }
}
