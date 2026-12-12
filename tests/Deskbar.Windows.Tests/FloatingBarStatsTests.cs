using System.Collections.Immutable;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core;
using Deskbar.Core.Abstractions;
using Deskbar.Core.Persistence;
using Deskbar.Windows.Performance;
using Xunit.Abstractions;

namespace Deskbar.Windows.Tests;

// The stats line above the now-playing line (Petre: "let's show system stats, cpu, memory, disk, gpu", then "b":
// a sparkline each, and a click for Task Manager). Every bar here gets a FakeStats or none, so nothing depends on
// the load of whoever runs the suite; the one test that reads the real counters only checks they are in range.
public class FloatingBarStatsTests(ITestOutputHelper output)
{
    sealed class FakeStats : ISystemStats
    {
        public readonly Subject<SystemSample> Next = new();
        public IObservable<SystemSample> Samples => Next;
    }

    static SystemSample Sample(double cpu = 23, double memory = 61, double disk = 4, double? gpu = 12) =>
        new(cpu, memory, 20UL << 30, 32UL << 30, disk, gpu is { } g ? g : Maybe<double>.None, 120L << 30, 953L << 30);

    static WorkspaceManager Manager()
    {
        var desktops = new PulsingDesktops { CurrentId = Guid.NewGuid() };
        desktops.Desktops.Add(new DesktopInfo(desktops.CurrentId, "Work"));
        var manager = new WorkspaceManager(desktops, new StubMonitor(), new StubTitles(), new StubStore());
        Assert.True(manager.Start().IsSuccess);
        return manager;
    }

    static FloatingBar Bar(ISystemStats? stats, Action? openTaskManager = null, WorkspaceManager? manager = null, Action? detachStats = null)
    {
        manager ??= Manager();
        var bar = new FloatingBar(manager)
        {
            Left = -32000,
            Top = -32000,
            SendShellKeys = _ => { },
            Stats = stats,
            OpenTaskManager = openTaskManager ?? (() => { }),
            DetachStats = detachStats,
        };
        bar.ShowBar();
        bar.UpdateLayout();
        return bar;
    }

    static Border Line(FloatingBar bar) => (Border)bar.FindName("StatsLine")!;
    // The line is a DockPanel since server-first placement PR 2: the paired servers' buttons dock at its right, this PC's
    // one big button fills the rest (its last child).
    static Button Button(FloatingBar bar) => (Button)((DockPanel)Line(bar).Child).Children[^1];
    static UniformGrid Grid(FloatingBar bar) => (UniformGrid)Button(bar).Content;

    // The samples arrive through the dispatcher, as the real ones do from their pool thread.
    static void Push(FloatingBar bar, FakeStats stats, SystemSample sample)
    {
        stats.Next.OnNext(sample);
        bar.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.Background);
        bar.UpdateLayout();
    }

    // Each cell: a top line with the value, in a shrink-only Viewbox, at the right, then the graph. The label is
    // on the top line at the left (Beside) or inside the graph over the sparkline, whichever StatsStrip.FitNames
    // chose for the strip's width.
    static IEnumerable<(TextBlock Label, Viewbox Box, TextBlock Value, bool Beside)> Heads(FloatingBar bar) =>
        Grid(bar).Children.OfType<StackPanel>()
            .Where(cell => cell.Visibility == Visibility.Visible)
            .Select(cell => (Top: (System.Windows.Controls.Grid)cell.Children[0], Graph: (System.Windows.Controls.Grid)cell.Children[1]))
            .Select(c => (Label: c.Top.Children.OfType<TextBlock>().Concat(c.Graph.Children.OfType<TextBlock>()).Single(),
                Box: c.Top.Children.OfType<Viewbox>().Single(), c.Top))
            .Select(c => (c.Label, c.Box, Value: (TextBlock)c.Box.Child, Beside: c.Label.Parent == c.Top));

    static IEnumerable<string> Values(FloatingBar bar) => Heads(bar).Select(h => h.Value.Text);

    [Fact]
    public void Without_a_stats_source_there_is_no_line() => StaThread.Run(() =>
    {
        var bar = Bar(null);
        Assert.Equal(Visibility.Collapsed, Line(bar).Visibility);
        bar.Close();
    });

    // Hidden until there is something to show, rather than four empty graphs reading 0%.
    [Fact]
    public void The_line_appears_with_the_first_sample() => StaThread.Run(() =>
    {
        var stats = new FakeStats();
        var bar = Bar(stats);
        Assert.Equal(Visibility.Collapsed, Line(bar).Visibility);

        Push(bar, stats, Sample());
        output.WriteLine(string.Join(" ", Values(bar)));

        Assert.Equal(Visibility.Visible, Line(bar).Visibility);
        Assert.Equal(["23%", "61%", "4%", "12%"], Values(bar));
        bar.Close();
    });

    // Petre, on a narrower bar: "MEM8%" while Task Manager said 98%, the value's first digit lost to the
    // clip. Labels sit beside the values where both fit ("text and values same line") and inside the graphs
    // where they do not, so at every width every label shows, no value is cut, and no value shrinks below
    // 75% of its size. Sharing the line at 180 DIP shrank "98%" to 40%, and at 130 DIP to nothing, which is
    // why those widths put the labels inside the graphs. 226 DIP is Petre's own bar by its trace, where the labels
    // used to stay inside by one DIP; 218 and 210 sit either side of the switch. (Inside a 26 DIP cell at 130 DIP, "MEM" loses its
    // last 2 DIP to the clip, as it did before the labels ever left the graphs; only a label beside its
    // value is held to being whole.)
    [Theory]
    [InlineData(273, true)]
    [InlineData(233, true)]
    [InlineData(226, true)]
    [InlineData(218, true)]
    [InlineData(210, false)]
    [InlineData(180, false)]
    [InlineData(130, false)]
    public void At_any_width_every_value_is_whole_and_every_label_shows(double width, bool beside) => StaThread.Run(() =>
    {
        var stats = new FakeStats();
        var bar = Bar(stats);
        Push(bar, stats, Sample(cpu: 62, memory: 98, disk: 100, gpu: 100));

        Line(bar).Width = width;
        bar.UpdateLayout();
        Heads(bar).ToList().ForEach(h =>
        {
            output.WriteLine($"{width}: {h.Label.Text} {(h.Beside ? "beside" : "inside")} value '{h.Value.Text}' box {h.Box.ActualWidth:0.0} of {h.Value.ActualWidth:0.0} clip {LayoutInformation.GetLayoutClip(h.Box)?.Bounds.ToString() ?? "none"}");
            Assert.Equal(beside, h.Beside);
            Assert.True(h.Box.ActualWidth >= 0.75 * h.Value.ActualWidth, $"{h.Label.Text}'s value shrank to {h.Box.ActualWidth / h.Value.ActualWidth:P0}");
            Assert.Equal(Visibility.Visible, h.Label.Visibility);
            if (h.Beside) Assert.Null(LayoutInformation.GetLayoutClip(h.Label));
            Assert.Null(LayoutInformation.GetLayoutClip(h.Box));
            Assert.Null(LayoutInformation.GetLayoutClip(h.Value));
        });
        Assert.Equal(["62%", "98%", "100%", "100%"], Values(bar));
        bar.Close();
    });

    // A live bar is resized (its width setting, the text size, a move onto the seam), so the labels move inside
    // the graphs when it narrows and back beside the values when it widens again.
    [Fact]
    public void Narrowing_and_widening_the_bar_moves_the_labels_and_back() => StaThread.Run(() =>
    {
        var stats = new FakeStats();
        var bar = Bar(stats);
        Push(bar, stats, Sample());

        bool[] BesideAt(double width)
        {
            Line(bar).Width = width;
            bar.UpdateLayout();
            return Heads(bar).Select(h => h.Beside).ToArray();
        }

        Assert.All(BesideAt(273), Assert.True);
        Assert.All(BesideAt(150), Assert.False);
        Assert.All(BesideAt(273), Assert.True);
        bar.Close();
    });

    // No GPU counters: three cells sharing the width, not a GPU stuck at 0%.
    [Fact]
    public void Without_a_gpu_reading_the_line_has_three_cells() => StaThread.Run(() =>
    {
        var stats = new FakeStats();
        var bar = Bar(stats);
        Push(bar, stats, Sample(gpu: null));

        Assert.Equal(3, Grid(bar).Columns);
        Assert.Equal(["23%", "61%", "4%"], Values(bar));
        bar.Close();
    });

    // The tooltip carries what the cells have no room for: memory in gigabytes and the system drive's space.
    [Fact]
    public void The_tooltip_has_the_details() => StaThread.Run(() =>
    {
        var stats = new FakeStats();
        var bar = Bar(stats);
        Push(bar, stats, Sample());

        var tip = ((TextBlock)Button(bar).ToolTip).Text;
        output.WriteLine(tip);
        Assert.Contains("20.0 of 32.0 GB in use", tip);
        Assert.Contains("120.0 GB free of 953.0 GB", tip);
        Assert.Contains("Task Manager", tip);
        bar.Close();
    });

    [Fact]
    public void A_click_opens_task_manager() => StaThread.Run(() =>
    {
        var stats = new FakeStats();
        var opened = 0;
        var bar = Bar(stats, () => opened++);
        Push(bar, stats, Sample());

        Button(bar).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        Assert.Equal(1, opened);
        Assert.Equal("System stats", AutomationProperties.GetName(Button(bar)));
        bar.Close();
    });

    // The stats line can be detached into a window of its own (DetachedStatsWindow). While it is, the bar's line is
    // gone, the moment the state says so and not a sample later, and it comes back the same way.
    [Fact]
    public void The_line_is_hidden_while_the_stats_are_detached() => StaThread.Run(() =>
    {
        var stats = new FakeStats();
        var manager = Manager();
        var bar = Bar(stats, manager: manager);
        Push(bar, stats, Sample());
        Assert.Equal(Visibility.Visible, Line(bar).Visibility);

        manager.SaveDetachedStats(new DetachedStatsState(true, 0, 0));
        bar.UpdateLayout();
        Assert.Equal(Visibility.Collapsed, Line(bar).Visibility);

        // The bar goes on recording, and a new sample does not bring the line back while it is detached.
        Push(bar, stats, Sample(cpu: 50));
        Assert.Equal(Visibility.Collapsed, Line(bar).Visibility);

        manager.SaveDetachedStats(new DetachedStatsState(false, 0, 0));
        bar.UpdateLayout();
        Assert.Equal(Visibility.Visible, Line(bar).Visibility);
        Assert.Equal("50%", Values(bar).First());
        bar.Close();
    });

    // The line's own menu, ahead of the bar's background menu: one item that detaches. The item calls the seam App
    // hands the bar, so the click is counted here rather than a window opened, and it never starts Task Manager.
    [Fact]
    public void A_right_click_on_the_line_offers_to_detach() => StaThread.Run(() =>
    {
        var stats = new FakeStats();
        var detached = 0;
        var opened = 0;
        var bar = Bar(stats, () => opened++, detachStats: () => detached++);
        Push(bar, stats, Sample());

        var menu = Assert.IsType<ContextMenu>(Button(bar).ContextMenu);
        var item = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
        Assert.Equal("Detach stats into a window", item.Header);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Equal(1, detached);
        Assert.Equal(0, opened);
        bar.Close();
    });

    // A minute of history: the 61st sample pushes the first one out.
    [Fact]
    public void The_history_keeps_the_last_minute()
    {
        var history = Enumerable.Range(1, 61).Aggregate(ImmutableList<double>.Empty, (h, v) => FloatingBar.StatsWindow(h, v));
        Assert.Equal(FloatingBar.StatsHistory, history.Count);
        Assert.Equal(2, history[0]);
        Assert.Equal(61, history[^1]);
    }

    // The newest sample sits at the right edge and a filling history grows in from the right; 0% and 100% stay a
    // pixel inside the top and bottom.
    [Fact]
    public void Sparkline_points_grow_in_from_the_right()
    {
        var points = FloatingBar.SparkPoints([0, 50, 100], width: 59, height: 22);
        output.WriteLine(string.Join(" ", points));

        Assert.Equal(3, points.Count);
        Assert.Equal(59, points[^1].X, 6);
        Assert.Equal(57, points[0].X, 6);
        Assert.Equal(21, points[0].Y, 6);
        Assert.Equal(11, points[1].Y, 6);
        Assert.Equal(1, points[2].Y, 6);
        Assert.Empty(FloatingBar.SparkPoints([], 59, 22));
        Assert.Empty(FloatingBar.SparkPoints([5], 0, 22));
    }

    // Disk active time is the busiest disk, from idle time, with the _Total average left out.
    [Fact]
    public void Disk_is_the_busiest_physical_disk()
    {
        var (name, active) = StatsMath.BusiestDisk([("0 C:", 95), ("1 D:", 30), ("_Total", 62.5)], []);
        Assert.Equal("1 D:", name);
        Assert.Equal(70, active, 6);
        Assert.Equal(("", 0.0), StatsMath.BusiestDisk([], []));
        Assert.Equal(100, StatsMath.BusiestDisk([("0 C:", -3)], []).Active);
    }

    // Task 76016893: a disk whose idle counter is stuck at 0 read as 100% busy while Task Manager said 0%. A
    // disk that claims it was never idle is held to its % Disk Time, which a disk busy all second has at 100 or
    // more; below "never idle", and for a disk the disk-time list lacks, the idle reading stands.
    [Fact]
    public void A_disk_that_claims_it_was_never_idle_is_held_to_its_disk_time()
    {
        (string, double)[] idle = [("0 C:", 97), ("1", 0)];

        // The dead counter on a disk that did nothing: disk 1 says never idle, its disk time says 0.
        Assert.Equal(("0 C:", 3.0), Round(StatsMath.BusiestDisk(idle, [("0 C:", 2), ("1", 0)])));
        // The dead counter on a disk with a few background writes: their disk time, not 100, and no flicker.
        Assert.Equal(("1", 4.5), Round(StatsMath.BusiestDisk(idle, [("0 C:", 2), ("1", 4.5)])));
        // Really saturated: overlapping requests take disk time past 100, and the reading stays 100.
        Assert.Equal(("1", 100.0), StatsMath.BusiestDisk(idle, [("0 C:", 2), ("1", 340)]));
        // No disk time for disk 1: its idle reading stands.
        Assert.Equal(("1", 100.0), StatsMath.BusiestDisk(idle, [("0 C:", 2)]));
        // A healthy disk below "never idle" keeps its idle reading even where disk time reads lower.
        Assert.Equal(("0 C:", 3.0), Round(StatsMath.BusiestDisk([("0 C:", 97)], [("0 C:", 0.9)])));

        static (string, double) Round((string Name, double Active) d) => (d.Name, Math.Round(d.Active, 6));
    }

    // The tooltip names the disk the number came from, and says nothing extra when there is none.
    [Fact]
    public void The_tooltip_names_the_busiest_disk()
    {
        Assert.Contains("Disk 4% active (disk 0 C:)", StatsStrip.TipText(Sample() with { DiskName = "0 C:" }, ""));
        Assert.Contains("Disk 4% active\n", StatsStrip.TipText(Sample(), ""));
    }

    // Task Manager's GPU reading: per engine the sum over processes, then the busiest engine.
    [Fact]
    public void Gpu_is_the_busiest_engine_summed_over_processes()
    {
        var engines = new[]
        {
            ("pid_100_luid_0x00000000_0x0000D1B5_phys_0_eng_0_engtype_3D", 20.0),
            ("pid_200_luid_0x00000000_0x0000D1B5_phys_0_eng_0_engtype_3D", 15.0),
            ("pid_100_luid_0x00000000_0x0000D1B5_phys_0_eng_3_engtype_VideoDecode", 30.0),
            ("pid_300_luid_0x00000000_0x0000E000_phys_0_eng_0_engtype_3D", 10.0),
        };
        Assert.Equal(35, StatsMath.BusiestGpuEngine(engines).Value, 6);
        Assert.True(StatsMath.BusiestGpuEngine([]).HasNoValue);
        Assert.Equal(100, StatsMath.BusiestGpuEngine([("pid_1_luid_a_phys_0_eng_0_engtype_3D", 80), ("pid_2_luid_a_phys_0_eng_0_engtype_3D", 70)]).Value);
    }

    // The real counters on this machine: read, logged and range-checked. Reading counters changes nothing, so
    // it is safe as a routine test; a CI runner without GPU counters just reports no GPU.
    [Fact]
    public void The_real_counters_read_in_range()
    {
        using var stats = new SystemStats();
        var sample = stats.Samples.Take(2).Timeout(TimeSpan.FromSeconds(10)).LastAsync().Wait();
        output.WriteLine($"{sample}");

        Assert.InRange(sample.Cpu, 0, 100);
        Assert.InRange(sample.Memory, 1, 100);
        Assert.InRange(sample.Disk, 0, 100);
        Assert.True(sample.MemoryTotal > 0);
        Assert.True(sample.SystemDriveSize > 0);
        sample.Gpu.Tap(gpu => Assert.InRange(gpu, 0, 100));
    }
}
