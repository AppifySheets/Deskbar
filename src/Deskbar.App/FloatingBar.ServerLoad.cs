using System.Collections.Immutable;
using System.Reactive;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Remote;

namespace Deskbar.App;

// THE PAIRED SERVERS' LOAD ON THE STATS LINE (server-first placement PR 2, docs/superpowers/specs/2026-12-12-server-first-
// placement-design.md, "Host info and the load report"). Petre picked design B of the mockup
// .claude-mockups/server-load/server-load-buttons.html: after this PC's cells, a hairline, then one 20 DIP button per paired
// server, a two-character tag on top and three level bars under it (CPU, MEM, DISK), each filled from the bottom to its
// value in the stat's hue over a track of the same hue at alpha 0x38. No history and no GPU: the level now is what a glance
// at "where can a session go" needs. Each server takes 22 DIP of the line and the hairline 7, so two take about 51 DIP: on
// a wide bar their names stay beside their values, but on a 226 DIP bar the cells drop under StatsStrip's switch (about 214
// DIP) and the names go inside the graphs, as on any narrow bar.
//
// ACROSS THE SEAM this PC's strip gets a left margin as wide as the servers' panel (CentreStatsOnSeam), so the strip stays
// centred on the bar and its four cells still split two a screen at the seam (StatsStrip.FitToSeam); the margin is empty
// space on the left screen, the price of keeping the split.
//
// What each button shows is decided in Core (ServerLoadViews.Of: the tag, the levels, the look and the tooltip's lines), so
// this file only draws it:
//   * Normal: the tag in the label grey, the bars in their hues.
//   * Busy (the server's own verdict is set): an amber wash and rim, the tag amber.
//   * Unreachable (not connected, or no report yet): the whole button at 42%, hollow bars; its tooltip says since when and
//     the last readings.
//   * Filter on (the tasks panel lists only this server's tasks): a blue rim and a blue tag, over any of the above.
// A click is TasksBoard.ShowOnServer through OpenServer, the same toggle a server chip on a task line makes.
//
// WHEN IT REPAINTS: whenever the link says something changed (a load report, a status; IRemoteLink.Changed, which fires on a
// pool thread with the link's locks held, so it only queues a BeginInvoke), and with every stats sample of this PC, once a
// second, which is what keeps the filter's rim and an unreachable server's "since" current without a subscription to the
// tasks panel. A button is repainted in place and rebuilt only when the set of servers changes, so an open tooltip
// survives the repaint; a view equal to the last one painted is skipped.
public partial class FloatingBar
{
    // The paired servers now (IRemoteLink.Servers, with their last load). Null in the tests that do not care: no buttons.
    internal Func<IReadOnlyList<ServerLink>>? PairedServers { get; init; }

    // Which server the tasks panel's filter is on, while the panel is open (TasksBoard.ServerFilter); none when it is off.
    internal Func<Maybe<Guid>>? ServerFilter { get; init; }

    // Pulses when a server's status or load may have changed (IRemoteLink.Changed). Any thread; repainted on the dispatcher.
    internal IObservable<Unit>? ServersChanged
    {
        init
        {
            var subscription = value?.Subscribe(_ => Dispatcher.BeginInvoke(PaintServers));
            Closed += (_, _) => subscription?.Dispose();
        }
    }

    // The hues the bars share with this PC's cells (StatsStrip), and the states' colours from the mockup.
    static readonly Color ServerCpuHue = Color.FromRgb(0x4C, 0xC2, 0xFF);
    static readonly Color ServerMemoryHue = Color.FromRgb(0xB4, 0x8C, 0xFF);
    static readonly Color ServerDiskHue = Color.FromRgb(0x6E, 0xE7, 0xA6);
    static readonly Brush ServerTagInk = FrozenServerBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF));
    static readonly Brush ServerBusyInk = FrozenServerBrush(Color.FromRgb(0xFF, 0xB4, 0x54));
    static readonly Brush ServerBusyWash = FrozenServerBrush(Color.FromArgb(0x2E, 0xFF, 0xB4, 0x54));
    static readonly Brush ServerBusyRim = FrozenServerBrush(Color.FromArgb(0x8C, 0xFF, 0xB4, 0x54));
    static readonly Brush ServerFilterInk = FrozenServerBrush(ServerCpuHue);
    static readonly Brush ServerFilterWash = FrozenServerBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    static readonly Brush ServerHollowRim = FrozenServerBrush(Color.FromArgb(0x59, 0xFF, 0xFF, 0xFF));
    static readonly Brush ServerHairline = FrozenServerBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));

    // The level bars' size in DIP, from the mockup: 4 wide, 20 high, a DIP apart.
    const double ServerBarWidth = 4, ServerBarHeight = 20;

    // The panel at the right of the stats line (built in BuildStats), its buttons by server, in the servers' order.
    StackPanel? serverLoadPanel;
    ImmutableList<ServerLoadButton> serverButtons = [];

    // One server's button and the parts a repaint changes.
    sealed class ServerLoadButton(Guid server, Button button, TextBlock tag, TextBlock tip,
        IReadOnlyList<(Border Track, Border Fill, Color Hue)> bars)
    {
        public Guid Server { get; } = server;
        public Button Button { get; } = button;
        public TextBlock Tag { get; } = tag;
        public TextBlock Tip { get; } = tip;
        public IReadOnlyList<(Border Track, Border Fill, Color Hue)> Bars { get; } = bars;
        public ServerLoadView? Painted { get; set; }
    }

    // The servers' part of the line: a hairline and the buttons, docked right of this PC's cells. Collapsed until a server is
    // paired.
    StackPanel BuildServerLoad()
    {
        serverLoadPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Visibility = Visibility.Collapsed,
        };
        serverLoadPanel.Children.Add(new Border { Width = 1, Margin = new Thickness(3, 3, 3, 3), Background = ServerHairline });
        // The panel's width changes as servers come and go; the strip's seam margin follows it.
        serverLoadPanel.SizeChanged += (_, _) => CentreStatsOnSeam();
        return serverLoadPanel;
    }

    // Across the seam, a left margin on this PC's strip as wide as the servers' panel, so the strip stays centred on the bar
    // (see the header); none off the seam or with no server shown.
    void CentreStatsOnSeam()
    {
        if (statsButton is null || serverLoadPanel is null) return;
        var room = AcrossSeam && serverLoadPanel.Visibility == Visibility.Visible ? serverLoadPanel.ActualWidth : 0;
        if (statsButton.Margin.Left != room) statsButton.Margin = new Thickness(room, 0, 0, 0);
    }

    // Draws every paired server's button from its view. On the UI thread.
    void PaintServers()
    {
        if (serverLoadPanel is null || PairedServers is null) return;
        var servers = PairedServers();
        var filter = ServerFilter?.Invoke() ?? Maybe<Guid>.None;
        var now = DateTimeOffset.Now;
        var views = servers
            .Select(s => ServerLoadViews.Of(s, filter.Map(id => id == s.Id).GetValueOrDefault(false), now))
            .ToList();

        // The set of servers changed (paired, unpaired, reordered): the buttons are made again, in the servers' order.
        if (!serverButtons.Select(b => b.Server).SequenceEqual(views.Select(v => v.Server)))
        {
            serverButtons.ForEach(b => serverLoadPanel.Children.Remove(b.Button));
            serverButtons = views.Select(v => MakeServerButton(v.Server)).ToImmutableList();
            serverButtons.ForEach(b => serverLoadPanel.Children.Add(b.Button));
        }
        serverButtons.Zip(views).ToList().ForEach(pair => PaintServer(pair.First, pair.Second));
        serverLoadPanel.Visibility = views.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    ServerLoadButton MakeServerButton(Guid server)
    {
        var tag = new TextBlock
        {
            FontWeight = FontWeights.SemiBold,
            FontSize = Text(7),
            HorizontalAlignment = HorizontalAlignment.Center,
            IsHitTestVisible = false,
        };
        var bars = new[] { ServerCpuHue, ServerMemoryHue, ServerDiskHue }
            .Select(hue => (Track: new Border
            {
                Width = ServerBarWidth,
                Height = ServerBarHeight,
                CornerRadius = new CornerRadius(1),
                Margin = new Thickness(0, 0, 1, 1),
            }, Fill: new Border
            {
                CornerRadius = new CornerRadius(1),
                VerticalAlignment = VerticalAlignment.Bottom,
                Background = FrozenServerBrush(hue),
            }, Hue: hue))
            .ToList();
        bars.ForEach(bar => bar.Track.Child = bar.Fill);
        var barRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        bars.ForEach(bar => barRow.Children.Add(bar.Track));
        var content = new StackPanel { IsHitTestVisible = false };
        content.Children.Add(tag);
        content.Children.Add(barRow);

        var tip = new TextBlock();
        var button = new Button
        {
            Content = content,
            Width = 20,
            Margin = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(0, 2, 0, 2),
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Template = ServerButtonTemplate,
            Focusable = false,
            ToolTip = tip,
        };
        button.Click += (_, _) =>
        {
            MarkPressConsumed();
            if (ClickTrace.On) ClickTrace.Write($"stats: show the tasks on server {server}");
            OpenServer?.Invoke(server);
            // The filter just turned on or off: the rim follows now rather than at the next sample.
            PaintServers();
        };
        return new ServerLoadButton(server, button, tag, tip, bars);
    }

    static void PaintServer(ServerLoadButton b, ServerLoadView view)
    {
        if (view == b.Painted) return;
        b.Painted = view;
        System.Windows.Automation.AutomationProperties.SetName(b.Button, $"Server load, {view.Tip.FirstOrDefault() ?? view.Tag}");

        var unreachable = view.Look == ServerLoadLook.Unreachable;
        var busy = view.Look == ServerLoadLook.Busy;
        b.Tag.Text = view.Tag;
        b.Tag.Foreground = view.Filtered ? ServerFilterInk : busy ? ServerBusyInk : ServerTagInk;
        b.Button.Opacity = unreachable ? 0.42 : 1;
        b.Button.Background = view.Filtered ? ServerFilterWash : busy ? ServerBusyWash : Brushes.Transparent;
        b.Button.BorderBrush = view.Filtered ? ServerFilterInk : busy ? ServerBusyRim : Brushes.Transparent;
        b.Tip.Text = string.Join("\n", view.Tip);

        // Hollow bars when there is nothing current to draw; else each filled from the bottom to its level.
        b.Bars.Zip(new[] { view.Cpu, view.Memory, view.Disk }).ToList().ForEach(pair =>
        {
            var ((track, fill, hue), level) = pair;
            track.Background = unreachable ? Brushes.Transparent : FrozenServerBrush(Color.FromArgb(0x38, hue.R, hue.G, hue.B));
            track.BorderBrush = unreachable ? ServerHollowRim : null;
            track.BorderThickness = new Thickness(unreachable ? 1 : 0);
            fill.Height = unreachable ? 0 : Math.Round(ServerBarHeight * level / 100, 1);
        });
    }

    static Brush FrozenServerBrush(Color color)
    {
        var brush = new SolidColorBrush(Theme.Paint(color));
        brush.Freeze();
        return brush;
    }

    // The stats line's hover and press, plus a rim the busy and filter looks colour through BorderBrush.
    static readonly ControlTemplate ServerButtonTemplate = Sealed((ControlTemplate)XamlReader.Parse(Theme.Xaml(
        """
        <ControlTemplate TargetType="Button" xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                         xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Grid>
            <Border Background="{TemplateBinding Background}" BorderBrush="{TemplateBinding BorderBrush}"
                    BorderThickness="{TemplateBinding BorderThickness}" CornerRadius="4" />
            <Border x:Name="Hover" Background="Transparent" CornerRadius="4" />
            <ContentPresenter Margin="{TemplateBinding Padding}" HorizontalAlignment="Center" VerticalAlignment="Center" />
          </Grid>
          <ControlTemplate.Triggers>
            <Trigger Property="IsMouseOver" Value="True">
              <Setter TargetName="Hover" Property="Background" Value="#1FFFFFFF" />
            </Trigger>
            <Trigger Property="IsPressed" Value="True">
              <Setter TargetName="Hover" Property="Background" Value="#33FFFFFF" />
            </Trigger>
          </ControlTemplate.Triggers>
        </ControlTemplate>
        """)));
}
