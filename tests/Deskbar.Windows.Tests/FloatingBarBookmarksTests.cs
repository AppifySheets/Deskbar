using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CSharpFunctionalExtensions;
using Deskbar.App;
using Deskbar.Core.Bookmarks;
using Deskbar.Core.Domain;
using Deskbar.Windows.Shell;

namespace Deskbar.Windows.Tests;

// Bookmark chips on the bar (docs/superpowers/specs/2026-11-26-workspace-bookmarks-design.md, Task 8): faded icons
// after a workspace's windows, a click that opens them there, the chip menu and the row menu's two items. Nothing
// here starts a program or opens a page: the opener's starts are fakes that record the call, and the clipboard is a
// fake too (ruling P1), so the tests never touch Petre's real clipboard.
//
// The harness: GEPHA (current, holding "Remote Desktop Manager") and Sparrow ("Beeper", C:\beeper.exe).
public class FloatingBarBookmarksTests
{
    static IEnumerable<DependencyObject> Descendants(DependencyObject node) =>
        LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>()
            .SelectMany(child => new[] { child }.Concat(Descendants(child)));

    // Every Button in tree order; the literals match FloatingBar's IconTag and BookmarkTag.
    static IReadOnlyList<Button> Buttons(DependencyObject root) => Descendants(root).OfType<Button>().ToList();

    static IReadOnlyList<Button> Chips(DependencyObject root) => Buttons(root).Where(b => b.Tag is "bookmark").ToList();

    static IReadOnlyList<string> ChipNames(DependencyObject root) => Chips(root).Select(AutomationProperties.GetName).ToList();

    static IReadOnlyList<string> IconTitles(DependencyObject root) =>
        Buttons(root).Where(b => b.Tag is "icon").Select(AutomationProperties.GetName).ToList();

    static Grid RowNamed(Panel rows, string name) =>
        rows.Children.OfType<Border>().Select(b => b.Child).OfType<Grid>()
            .Single(row => AutomationProperties.GetName(row) == name);

    static Guid Id(Harness harness, string name) => harness.Manager.State.Workspaces.Single(w => w.Name == name).Id;

    static Bookmark Link(string url, string? name = null) => BookmarkRules.Link(url, name).Value;

    static Bookmark Program(string name, string exe) => new(Guid.NewGuid(), name, BookmarkKind.Program, exe);

    static Bookmark Added(Harness harness, string workspace, Bookmark bookmark)
    {
        Assert.True(harness.Manager.AddBookmark(Id(harness, workspace), bookmark).IsSuccess);
        return bookmark;
    }

    static IReadOnlyList<string> Headers(ContextMenu menu) => menu.Items.OfType<MenuItem>().Select(i => i.Header as string ?? "").ToList();

    static MenuItem Item(ContextMenu menu, string header) => menu.Items.OfType<MenuItem>().Single(i => i.Header as string == header);

    static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

    // What the fake starts were asked, in order.
    sealed class Started
    {
        public List<string> Calls { get; } = [];

        public BookmarkStarts Starts => new(
            Program: (exe, _, _) => { Calls.Add($"program {exe}"); return Result.Success<int?>(null); },
            App: id => { Calls.Add($"app {id}"); return Result.Success(); },
            Link: url => { Calls.Add($"link {url}"); return Result.Success(); });
    }

    static BarUnderTest ShowBar(Harness harness, Started? started = null, Func<string?>? clipboard = null, Action<string>? said = null,
        LinkWindows? links = null)
    {
        var bar = new FloatingBar(harness.Manager)
        {
            ShowRefusal = said ?? (_ => { }),
            Left = -32000,
            Top = -32000,
            BookmarkOpener = new BookmarkOpener(harness.Manager, (started ?? new Started()).Starts, () => new HashSet<string>(), links),
            ClipboardText = clipboard ?? (() => null),
            BookmarkSources = new FakeSources(),
            // As in App.xaml.cs: setting the opener does not redraw, TimeToday's init (after it) does, and that redraw
            // is the first one drawn with the opener (so a running program's chip is hidden).
            TimeToday = _ => TimeSpan.Zero,
        };
        bar.Show();
        return new BarUnderTest(bar);
    }

    // Disk and shell lookups that answer nothing: a drop of a link, or a .txt, never reaches them.
    sealed class FakeSources : IBookmarkSources
    {
        public Maybe<ShortcutTarget> ResolveShortcut(string lnkPath) => Maybe<ShortcutTarget>.None;
        public string? DescribeExe(string exePath) => null;
        public string? NameOfApp(string appId) => null;
        public string? ReadText(string path) => null;
    }

    // A DragEventArgs cannot be built by hand (its constructor is internal), so reflection makes one and the event is
    // raised on the row container exactly as OLE would raise it.
    static string Drag(BarUnderTest bar, string workspace, IDataObject data, RoutedEvent kind)
    {
        var container = RowNamed(bar.Rows, workspace);
        var args = (DragEventArgs)typeof(DragEventArgs)
            .GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single()
            .Invoke([data, DragDropKeyStates.None, DragDropEffects.Copy | DragDropEffects.Link | DragDropEffects.Move, container, new Point(5, 5)]);
        args.RoutedEvent = kind;
        container.RaiseEvent(args);
        return args.Effects.ToString();
    }

    static DataObject LinkDrag(string url)
    {
        var data = new DataObject();
        data.SetData("UniformResourceLocatorW", url + "\0");
        data.SetData("FileGroupDescriptorW", BookmarkDropDataTests.Descriptor("Portainer.url"));
        return data;
    }

    [Fact]
    public void Dropping_a_link_on_a_row_adds_it_there() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        using var bar = ShowBar(harness);

        var effects = Drag(bar, "Sparrow", LinkDrag("https://portainer.local:9443/"), DragDrop.DragOverEvent);
        Drag(bar, "Sparrow", LinkDrag("https://portainer.local:9443/"), DragDrop.DropEvent);

        Assert.NotEqual("None", effects);
        var added = harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks.Single();
        Assert.Equal("Portainer", added.Name);
        Assert.Equal("https://portainer.local:9443/", added.Target);
    });

    [Fact]
    public void The_readout_says_where_the_bookmark_goes() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        using var bar = ShowBar(harness);

        Drag(bar, "Sparrow", LinkDrag("https://portainer.local:9443/"), DragDrop.DragOverEvent);

        Assert.Equal("→ bookmark in Sparrow", bar.Bar.ReadoutText);
    });

    [Fact]
    public void A_refused_drop_says_why_and_adds_nothing() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        using var bar = ShowBar(harness);
        var data = new DataObject();
        data.SetData(DataFormats.FileDrop, new[] { @"C:\notes.txt" });

        // No Drop is raised: with the effect None OLE never delivers one, and a refusal that did reach Drop would go to
        // Report, which is a modal MessageBox and would block this test.
        var effects = Drag(bar, "Sparrow", data, DragDrop.DragOverEvent);

        Assert.Equal("None", effects);
        Assert.StartsWith("can't bookmark: ", bar.Bar.ReadoutText);
        Assert.Empty(harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks);
    });

    // The refusal is a modal box in the real bar, so it must wait until Drop has returned: a box raised inside the OLE
    // Drop handler freezes the program that started the drag.
    [Fact]
    public void A_refused_drop_is_said_only_after_drop_returns() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        var said = new List<string>();
        using var bar = ShowBar(harness, said: said.Add);
        Drag(bar, "Sparrow", LinkDrag("https://portainer.local:9443/"), DragDrop.DropEvent);

        // The same link again is a duplicate, which is refused.
        Drag(bar, "Sparrow", LinkDrag("https://portainer.local:9443/"), DragDrop.DropEvent);

        Assert.Empty(said);
        bar.Bar.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
        Assert.Single(said);
        Assert.Contains("already has this bookmark", said[0]);
    });

    [Fact]
    public void A_window_drag_still_takes_the_old_path() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        using var bar = ShowBar(harness);
        var data = new DataObject();
        data.SetData("Deskbar.DraggedWindow", new DraggedWindow(harness.First.Handle, "workspace:other"));

        var effects = Drag(bar, "Sparrow", data, DragDrop.DragOverEvent);

        Assert.Equal("Move", effects);
        Assert.Equal("→ move to Sparrow", bar.Bar.ReadoutText);
    });

    [Fact]
    public void The_window_menu_offers_bookmark_for_a_desktop_app() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        using var bar = ShowBar(harness);
        var icon = Buttons(RowNamed(bar.Rows, "Sparrow")).Single(b => b.Tag is "icon");

        var menu = FloatingBar.MenuOf(icon)!;
        Click(Item(menu, "Bookmark in this workspace"));

        var added = harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks.Single();
        Assert.Equal(BookmarkKind.Program, added.Kind);
        Assert.Equal(@"C:\beeper.exe", added.Target);
    });

    // Once bookmarked, the same item undoes it. A running program's chip is hidden, so the menu must not keep offering
    // an add the manager refuses as a duplicate (Petre's first live try with Remote Desktop Manager).
    [Fact]
    public void A_bookmarked_windows_menu_offers_to_remove_the_bookmark() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        using var bar = ShowBar(harness);
        Button Icon() => Buttons(RowNamed(bar.Rows, "Sparrow")).Single(b => b.Tag is "icon");
        Click(Item(FloatingBar.MenuOf(Icon())!, "Bookmark in this workspace"));

        var headers = Headers(FloatingBar.MenuOf(Icon())!);
        Assert.DoesNotContain("Bookmark in this workspace", headers);
        Click(Item(FloatingBar.MenuOf(Icon())!, "Remove bookmark from Sparrow"));

        Assert.Empty(harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks);
    });

    [Fact]
    public void The_window_menu_has_no_bookmark_item_for_an_explorer_window() => StaThread.Run(() =>
    {
        var harness = Harness.Build(extraWorkspace: true);
        using var bar = ShowBar(harness);
        var icon = Buttons(RowNamed(bar.Rows, "Archive")).Single(b => b.Tag is "icon");

        Assert.DoesNotContain("Bookmark in this workspace", Headers(FloatingBar.MenuOf(icon)!));
    });

    [Fact]
    public void A_workspace_shows_its_bookmarks_after_its_windows() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "GEPHA", Link("https://alpha.org", "Alpha"));
        Added(harness, "GEPHA", Link("https://beta.org", "Beta"));
        using var bar = ShowBar(harness);

        var row = Buttons(RowNamed(bar.Rows, "GEPHA"));
        Assert.Equal(["Alpha", "Beta"], ChipNames(RowNamed(bar.Rows, "GEPHA")));
        var lastIcon = row.ToList().FindLastIndex(b => b.Tag is "icon");
        var firstChip = row.ToList().FindIndex(b => b.Tag is "bookmark");
        Assert.True(lastIcon >= 0 && firstChip > lastIcon, $"icon at {lastIcon}, first chip at {firstChip}");
        // Only the workspace that has them.
        Assert.Empty(Chips(RowNamed(bar.Rows, "Sparrow")));
    });

    // The same in a row drawn as icons (Sparrow is not the workspace you are on, so it is not the titled list).
    [Fact]
    public void An_icon_row_puts_its_chips_in_the_same_line_as_its_windows() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        using var bar = ShowBar(harness);

        var chip = Chips(RowNamed(bar.Rows, "Sparrow")).Single();
        var icon = Buttons(RowNamed(bar.Rows, "Sparrow")).Single(b => b.Tag is "icon");
        Assert.Same(VisualTreeHelper.GetParent(icon), VisualTreeHelper.GetParent(chip));
    });

    // The workspace you are on is drawn as its titled list (one window per line, with its title), and there the chips
    // get an icon line of their own under the list rather than a place in a window's line (ruling P12).
    [Fact]
    public void A_titled_row_puts_its_chips_on_a_line_of_their_own() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "GEPHA", Link("https://alpha.org", "Alpha"));
        Added(harness, "GEPHA", Link("https://beta.org", "Beta"));
        using var bar = ShowBar(harness);

        var chips = Chips(RowNamed(bar.Rows, "GEPHA"));
        var icon = Buttons(RowNamed(bar.Rows, "GEPHA")).Single(b => b.Tag is "icon");
        Assert.Same(VisualTreeHelper.GetParent(chips[0]), VisualTreeHelper.GetParent(chips[1]));
        Assert.NotSame(VisualTreeHelper.GetParent(icon), VisualTreeHelper.GetParent(chips[0]));
    });

    [Fact]
    public void A_chip_is_not_an_icon() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        using var bar = ShowBar(harness);

        Assert.DoesNotContain("Alpha", IconTitles(bar.Rows));
        Assert.Contains("Alpha", ChipNames(bar.Rows));
    });

    [Fact]
    public void A_folded_row_shows_no_chips() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        Assert.True(harness.Manager.SetWorkspaceFolded(Id(harness, "Sparrow"), true).IsSuccess);
        using var bar = ShowBar(harness);

        Assert.Empty(ChipNames(bar.Rows));
    });

    [Fact]
    public void An_empty_workspace_with_bookmarks_shows_its_chips() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        harness.Monitor.Initial.Remove(harness.Second);
        harness.Monitor.Pump.OnNext(new WindowEvent(WindowEventKind.Disappeared, harness.Second));
        using var bar = ShowBar(harness);

        Assert.Empty(IconTitles(RowNamed(bar.Rows, "Sparrow")));
        Assert.Equal(["Alpha"], ChipNames(RowNamed(bar.Rows, "Sparrow")));
    });

    [Fact]
    public void A_running_program_hides_its_chip() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Program("Beeper", @"C:\beeper.exe"));
        Added(harness, "Sparrow", Program("Other", @"C:\other.exe"));
        using var bar = ShowBar(harness);

        Assert.Equal(["Other"], ChipNames(RowNamed(bar.Rows, "Sparrow")));
    });

    [Fact]
    public void Clicking_a_chip_opens_it_through_the_opener() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        var started = new Started();
        Added(harness, "Sparrow", Link("https://alpha.org/", "Alpha"));
        using var bar = ShowBar(harness, started);

        Chips(RowNamed(bar.Rows, "Sparrow")).Single().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

        Assert.Equal(["link https://alpha.org/"], started.Calls);
        Assert.Equal([harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").DesktopId!.Value], harness.Desktops.Switched);
    });

    // A chip's face (the faded part: picture, outline, link dot) and its outline.
    static Grid Face(Button chip) => (Grid)((Grid)chip.Content).Children[0];

    static System.Windows.Shapes.Rectangle Outline(Button chip) => Face(chip).Children.OfType<System.Windows.Shapes.Rectangle>().Single();

    // Option B: once the browser window a clicked link went into is noted, the chip is drawn open, full strength with a
    // solid outline, and redrawn so without anything else happening. The other link stays at rest.
    [Fact]
    public void An_opened_link_chip_is_drawn_at_full_strength_with_a_solid_outline() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Link("https://alpha.org/", "Alpha"));
        Added(harness, "Sparrow", Link("https://beta.org/", "Beta"));
        var receiver = new System.Reactive.Subjects.Subject<LinkWindow>();
        using var bar = ShowBar(harness, links: new LinkWindows(
            _ => System.Reactive.Linq.Observable.Take(receiver, 1), _ => true, System.Reactive.Linq.Observable.Never<WindowHandle>()));
        Button Chip(string name) => Chips(RowNamed(bar.Rows, "Sparrow")).Single(c => AutomationProperties.GetName(c) == name);
        Assert.Equal(0.5, Face(Chip("Alpha")).Opacity);
        Assert.NotEmpty(Outline(Chip("Alpha")).StrokeDashArray);

        Chip("Alpha").RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        receiver.OnNext(new LinkWindow(new WindowHandle(0x123), 1));

        // The redraw is posted, not run inside the note (it can come from inside a WinEvent callback): nothing changes
        // until the dispatcher runs it.
        Assert.Equal(0.5, Face(Chip("Alpha")).Opacity);
        bar.Bar.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

        Assert.Equal(1.0, Face(Chip("Alpha")).Opacity);
        Assert.Empty(Outline(Chip("Alpha")).StrokeDashArray);
        Assert.Equal(0.5, Face(Chip("Beta")).Opacity);
        Assert.NotEmpty(Outline(Chip("Beta")).StrokeDashArray);

        // Option A: the open chip sits on a light backing (a black favicon looked the same opened as at rest); the
        // resting one has none.
        Assert.Single(Face(Chip("Alpha")).Children.OfType<Border>(), b => b.Background is SolidColorBrush { Color.A: > 0 } && b.Child is null && b.Width is double.NaN);
        Assert.DoesNotContain(Face(Chip("Beta")).Children.OfType<Border>(), b => b.Width is double.NaN);
    });

    [Fact]
    public void The_chip_menu_has_open_open_all_rename_and_remove() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        using var bar = ShowBar(harness);

        var menu = FloatingBar.MenuOf(Chips(bar.Rows).Single())!;

        Assert.Equal(["Open", "Open all bookmarks", "Rename…", "Colour", "Remove"], Headers(menu));
    });

    [Fact]
    public void Remove_takes_the_chip_off_the_row() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        using var bar = ShowBar(harness);

        Click(Item(FloatingBar.MenuOf(Chips(bar.Rows).Single())!, "Remove"));

        Assert.Empty(ChipNames(bar.Rows));
        Assert.Empty(harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks);
    });

    [Fact]
    public void The_row_menu_offers_open_all_only_with_bookmarks() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        using var bar = ShowBar(harness);

        var withBookmarks = Headers(bar.Bar.WorkspaceMenu(Id(harness, "Sparrow"), "Sparrow", folded: false));
        var without = Headers(bar.Bar.WorkspaceMenu(Id(harness, "GEPHA"), "GEPHA", folded: false));

        Assert.Contains("Open all bookmarks", withBookmarks);
        Assert.DoesNotContain("Open all bookmarks", without);
        // The clipboard item is always there, after Insert after… and before the group items.
        Assert.Contains("Bookmark link from clipboard", without);
        Assert.True(withBookmarks.ToList().IndexOf("Insert after…") < withBookmarks.ToList().IndexOf("Open all bookmarks"));
    });

    [Fact]
    public void Bookmark_link_from_clipboard_is_enabled_only_for_a_web_link() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        var clipboard = "https://x.org ";
        using var bar = ShowBar(harness, clipboard: () => clipboard);

        var menu = bar.Bar.WorkspaceMenu(Id(harness, "Sparrow"), "Sparrow", folded: false);
        var item = Item(menu, "Bookmark link from clipboard");
        Assert.True(item.IsEnabled);

        // Read again when the menu opens: the clipboard changes while a kept menu lives.
        clipboard = "hello";
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert.False(item.IsEnabled);

        clipboard = "https://x.org ";
        menu.RaiseEvent(new RoutedEventArgs(ContextMenu.OpenedEvent));
        Assert.True(item.IsEnabled);
    });

    [Fact]
    public void Bookmark_link_from_clipboard_adds_a_link_named_after_the_host() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        using var bar = ShowBar(harness, clipboard: () => "  https://portainer.local:9443/x \n");

        Click(Item(bar.Bar.WorkspaceMenu(Id(harness, "Sparrow"), "Sparrow", folded: false), "Bookmark link from clipboard"));

        var added = harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks.Single();
        Assert.Equal(("portainer.local", BookmarkKind.Link, "https://portainer.local:9443/x"), (added.Name, added.Kind, added.Target));
        Assert.Equal(["portainer.local"], ChipNames(RowNamed(bar.Rows, "Sparrow")));
    });

    [Fact]
    public void A_clipboard_that_throws_or_holds_no_link_offers_nothing()
    {
        Assert.Equal(Maybe<string>.None, FloatingBar.ClipboardLink(() => throw new System.Runtime.InteropServices.COMException("busy")));
        Assert.Equal(Maybe<string>.None, FloatingBar.ClipboardLink(() => null));
        Assert.Equal(Maybe<string>.None, FloatingBar.ClipboardLink(() => "javascript:alert(1)"));
        Assert.Equal("https://x.org", FloatingBar.ClipboardLink(() => " https://x.org\t").Value);
    }

    // --- the bookmark's colour (Petre: "i want to be able to change color of the bookmark", then "not change the icon")

    static IReadOnlyList<Border> Bands(Button chip) =>
        Descendants(chip).OfType<Border>().Where(b => b.Tag is FloatingBar.ChipBandTag).ToList();

    static Image Picture(Button chip) => Descendants(chip).OfType<Image>().Single();

    // The colour goes AROUND the icon: the outline in it and a rimmed band under the icon. The picture, a letter tile
    // here, is the very same image an uncoloured chip on that bookmark draws.
    [Fact]
    public void A_coloured_chip_draws_its_outline_and_band_in_the_colour_and_leaves_the_picture() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        var plain = Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        using var bar = ShowBar(harness);
        var before = Picture(Chips(bar.Rows).Single()).Source;
        var resting = ((SolidColorBrush)Outline(Chips(bar.Rows).Single()).Stroke).Color;
        Assert.Empty(Bands(Chips(bar.Rows).Single()));

        Assert.True(harness.Manager.SetBookmarkColor(Id(harness, "Sparrow"), plain.Id, "#2E86DE").IsSuccess);
        var chip = Chips(bar.Rows).Single();

        Assert.Equal(Color.FromRgb(0x2E, 0x86, 0xDE), ((SolidColorBrush)Outline(chip).Stroke).Color);
        Assert.NotEqual(resting, ((SolidColorBrush)Outline(chip).Stroke).Color);
        Assert.Equal(Color.FromRgb(0x2E, 0x86, 0xDE), ((SolidColorBrush)Assert.Single(Bands(chip)).Background).Color);
        // Dashed at rest, as before.
        Assert.NotEmpty(Outline(chip).StrokeDashArray);
        // The letter tile is untouched: the same cached picture, its host-derived fill and all.
        Assert.Same(before, Picture(chip).Source);
    });

    // "let's make it the color i set": an open chip's backing is a tint of its own colour; with none, the faint white lift.
    [Fact]
    public void An_open_chip_with_a_colour_sits_on_a_tint_of_it() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        var alpha = Added(harness, "Sparrow", Link("https://alpha.org/", "Alpha"));
        Assert.True(harness.Manager.SetBookmarkColor(Id(harness, "Sparrow"), alpha.Id, "#2E86DE").IsSuccess);
        var receiver = new System.Reactive.Subjects.Subject<LinkWindow>();
        using var bar = ShowBar(harness, links: new LinkWindows(
            _ => System.Reactive.Linq.Observable.Take(receiver, 1), _ => true, System.Reactive.Linq.Observable.Never<WindowHandle>()));

        Chips(bar.Rows).Single().RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        receiver.OnNext(new LinkWindow(new WindowHandle(0x123), 1));
        bar.Bar.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

        var backing = Face(Chips(bar.Rows).Single()).Children.OfType<Border>().Single(b => b.Width is double.NaN);
        Assert.Equal(Color.FromArgb(0x60, 0x2E, 0x86, 0xDE), ((SolidColorBrush)backing.Background).Color);
    });

    // "when i have the same icon twice in the bar ... like with running apps that are repeated on the same workspace":
    // chips of one row drawn with the same picture wear the windows' ordinal band, in its palette, and nothing else. A
    // unique picture gets none, and a chip with its own colour keeps its own band and uses up no number.
    [Fact]
    public void Chips_with_the_same_picture_wear_the_ordinal_band_and_nothing_else() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        // Same host, same first letter: the same letter tile, so the same picture.
        Added(harness, "Sparrow", Link("https://portainer.local/a", "Portainer A"));
        var own = Added(harness, "Sparrow", Link("https://portainer.local/c", "Portainer C"));
        Added(harness, "Sparrow", Link("https://portainer.local/b", "Portainer B"));
        Added(harness, "Sparrow", Link("https://github.com/", "GitHub"));
        Assert.True(harness.Manager.SetBookmarkColor(Id(harness, "Sparrow"), own.Id, "#2E86DE").IsSuccess);
        using var bar = ShowBar(harness);
        Button Chip(string name) => Chips(RowNamed(bar.Rows, "Sparrow")).Single(c => AutomationProperties.GetName(c) == name);
        IReadOnlyList<Border> Ordinal(string name) =>
            Descendants(Chip(name)).OfType<Border>().Where(b => b.Tag is FloatingBar.ChipOrdinalTag).ToList();
        var restingOutline = ((SolidColorBrush)Outline(Chip("GitHub")).Stroke).Color;

        Assert.Equal(Color.FromRgb(0x4F, 0xC3, 0xF7), ((SolidColorBrush)Assert.Single(Ordinal("Portainer A")).Background).Color);
        Assert.Equal(Color.FromRgb(0xFF, 0xB7, 0x4D), ((SolidColorBrush)Assert.Single(Ordinal("Portainer B")).Background).Color);
        Assert.Empty(Ordinal("Portainer C"));
        Assert.Single(Bands(Chip("Portainer C")));
        Assert.Empty(Ordinal("GitHub"));
        // The band only: the outline stays the resting one.
        Assert.Equal(restingOutline, ((SolidColorBrush)Outline(Chip("Portainer A")).Stroke).Color);
    });

    // The Colour submenu is the workspace picker (#97): the palette strip and Custom…, then Default, which clears.
    [Fact]
    public void The_colour_submenu_is_the_palette_custom_and_default() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        var alpha = Added(harness, "Sparrow", Link("https://alpha.org", "Alpha"));
        Assert.True(harness.Manager.SetBookmarkColor(Id(harness, "Sparrow"), alpha.Id, "#2E86DE").IsSuccess);
        using var bar = ShowBar(harness);

        var colour = Item(FloatingBar.MenuOf(Chips(bar.Rows).Single())!, "Colour");
        var entries = colour.Items.OfType<MenuItem>().ToList();

        // The swatch strip (a header that is a panel of buttons), then the two named entries.
        Assert.IsType<StackPanel>(entries[0].Header);
        Assert.Equal(WorkspacePalette.Swatches.Count, ((StackPanel)entries[0].Header).Children.Count);
        Assert.Equal(["Custom…", "Default"], entries.Skip(1).Select(i => i.Header as string));
        Assert.DoesNotContain(entries, i => i.Header as string is "Transparent" or "By position");

        // A swatch sets the colour; Default clears it.
        ((Button)((StackPanel)entries[0].Header).Children[0]).RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        Assert.Equal(WorkspacePalette.Swatches[0].Hex.ToUpperInvariant(),
            harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks.Single().Color);
        Click(entries[2]);
        Assert.Null(harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks.Single().Color);
    });

    // --- dragging a chip (the second bookmarks PR) ---------------------------------------------------------------

    static DataObject ChipDrag(Harness harness, string workspace, Bookmark bookmark, FrameworkElement chip) =>
        new(DraggedBookmark.DragFormat, new DraggedBookmark(Id(harness, workspace), bookmark.Id, chip));

    [Fact]
    public void A_chip_dropped_on_another_row_moves_the_bookmark_there() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        var alpha = Added(harness, "GEPHA", Link("https://alpha.org", "Alpha"));
        using var bar = ShowBar(harness);
        var chip = Chips(RowNamed(bar.Rows, "GEPHA")).Single();

        var effects = Drag(bar, "Sparrow", ChipDrag(harness, "GEPHA", alpha, chip), DragDrop.DragOverEvent);
        Assert.Equal("Move", effects);
        Assert.Equal("→ move to Sparrow", bar.Bar.ReadoutText);
        Drag(bar, "Sparrow", ChipDrag(harness, "GEPHA", alpha, chip), DragDrop.DropEvent);

        Assert.Empty(harness.Manager.State.Workspaces.Single(w => w.Name == "GEPHA").Bookmarks);
        Assert.Equal(alpha.Id, harness.Manager.State.Workspaces.Single(w => w.Name == "Sparrow").Bookmarks.Single().Id);
        Assert.Equal(["Alpha"], ChipNames(RowNamed(bar.Rows, "Sparrow")));
    });

    [Fact]
    public void A_chip_over_a_row_that_has_the_same_bookmark_is_refused_and_said() => StaThread.Run(() =>
    {
        var harness = Harness.Build();
        var alpha = Added(harness, "GEPHA", Link("https://alpha.org", "Alpha"));
        Added(harness, "Sparrow", Link("https://alpha.org", "Same"));
        using var bar = ShowBar(harness);
        var chip = Chips(RowNamed(bar.Rows, "GEPHA")).Single();

        var effects = Drag(bar, "Sparrow", ChipDrag(harness, "GEPHA", alpha, chip), DragDrop.DragOverEvent);
        Drag(bar, "Sparrow", ChipDrag(harness, "GEPHA", alpha, chip), DragDrop.DropEvent);

        Assert.Equal("None", effects);
        Assert.Equal("can't move: Sparrow already has this bookmark", bar.Bar.ReadoutText);
        Assert.Single(harness.Manager.State.Workspaces.Single(w => w.Name == "GEPHA").Bookmarks);
    });

    // A chip is not a window: a row that takes windows only (the pinned row has no workspace) says so and takes nothing,
    // and a window-only surface never sees the chip's format as a window.
    [Fact]
    public void A_chip_drag_is_never_taken_for_a_window_drag() => StaThread.Run(() =>
    {
        var data = new DataObject(DraggedBookmark.DragFormat, new DraggedBookmark(Guid.NewGuid(), Guid.NewGuid(), new Button()));

        Assert.False(data.GetDataPresent(DraggedWindow.DragFormat));
        Assert.True(BookmarkDropData.From(data).HasNoValue);
    });
}

// The chips' pictures (BookmarkIcons): a link's favicon is fetched once per origin, decoded on the UI thread, and
// stored only when it decoded (ruling R6). No real request: the fetcher gets a fake server, and what the fetch posts
// back to the UI thread is queued here and run by the test on its own STA thread.
public sealed class BookmarkIconsTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "deskbar-bookmark-icons-" + Guid.NewGuid().ToString("N"));
    readonly BlockingCollection<Action> posted = [];

    public void Dispose()
    {
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
    }

    sealed class FakeServer(byte[] body, string type) : HttpMessageHandler
    {
        public int Requests;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body) { Headers = { { "Content-Type", type } } },
            });
        }
    }

    // A real 32 px PNG, made here, so the decode has something it can read.
    static byte[] Png()
    {
        var bitmap = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Pbgra32, null, Enumerable.Repeat((byte)0xFF, 32 * 32 * 4).ToArray(), 32 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    static readonly Bookmark Portainer = BookmarkRules.Link("https://portainer.local:9443/x", "Portainer").Value;

    BookmarkIcons Icons(FakeServer server) =>
        new(new FaviconStore(folder), new FaviconFetcher(server, TimeSpan.FromSeconds(5)), posted.Add);

    // The tests take what the fetch posted back (`posted.TryTake`) and run it themselves, as the dispatcher would.
    bool Stored => Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any();

    [Fact]
    public void A_favicon_that_does_not_decode_is_not_saved() => StaThread.Run(() =>
    {
        var server = new FakeServer("not an image"u8.ToArray(), "image/x-icon");
        var icons = Icons(server);
        var arrived = 0;

        var first = icons.For(Portainer, () => arrived++);
        Assert.True(posted.TryTake(out var work, TimeSpan.FromSeconds(10)));
        work!();
        // The undecodable /favicon.ico starts the fallback: the page, which this server answers as image/x-icon too,
        // so it is no web page and nothing further is asked.
        Assert.True(posted.TryTake(out var fallback, TimeSpan.FromSeconds(10)));
        fallback!();

        Assert.False(Stored);
        Assert.Equal(0, arrived);
        // Tried for this run: the letter tile stays and no further request goes out.
        Assert.Same(first, icons.For(Portainer, () => arrived++));
        Assert.Equal(2, server.Requests);
    });

    // Portainer's case (option A, 2026-11-26): /favicon.ico answers 404 and the page names its logo in a <link>.
    sealed class PortainerServer(byte[] logo) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            lock (Paths) Paths.Add(request.RequestUri!.PathAndQuery);
            return Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/x" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""<head><link rel="icon" type="image/png" href="dist/logo.png"></head>""", System.Text.Encoding.UTF8, "text/html"),
                },
                "/dist/logo.png" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(logo) { Headers = { { "Content-Type", "image/png" } } } },
                _ => new HttpResponseMessage(HttpStatusCode.NotFound),
            });
        }
    }

    [Fact]
    public void A_missing_favicon_falls_back_to_the_icon_the_page_declares() => StaThread.Run(() =>
    {
        var server = new PortainerServer(Png());
        var icons = new BookmarkIcons(new FaviconStore(folder), new FaviconFetcher(server, TimeSpan.FromSeconds(5)), posted.Add);
        var arrived = 0;

        var tile = icons.For(Portainer, () => arrived++);
        Assert.True(posted.TryTake(out var first, TimeSpan.FromSeconds(10)));
        first!();
        Assert.False(Stored);
        Assert.True(posted.TryTake(out var second, TimeSpan.FromSeconds(10)));
        second!();

        Assert.Equal(["/favicon.ico", "/x", "/dist/logo.png"], server.Paths);
        Assert.True(Stored);
        Assert.Equal(1, arrived);
        Assert.IsAssignableFrom<BitmapSource>(icons.For(Portainer, () => arrived++));
        Assert.NotSame(tile, icons.For(Portainer, () => { }));
    });

    [Fact]
    public void A_favicon_that_decodes_is_saved_and_asks_for_a_redraw() => StaThread.Run(() =>
    {
        var server = new FakeServer(Png(), "image/png");
        var icons = Icons(server);
        var arrived = 0;

        var tile = icons.For(Portainer, () => arrived++);
        Assert.True(posted.TryTake(out var work, TimeSpan.FromSeconds(10)));
        work!();

        Assert.True(Stored);
        Assert.Equal(1, arrived);
        var favicon = icons.For(Portainer, () => arrived++);
        Assert.NotSame(tile, favicon);
        Assert.IsAssignableFrom<BitmapSource>(favicon);
    });

    [Fact]
    public void A_stored_favicon_is_never_fetched_again() => StaThread.Run(() =>
    {
        Assert.True(new FaviconStore(folder).Save(new Uri(Portainer.Target), Png()).IsSuccess);
        var server = new FakeServer(Png(), "image/png");

        var favicon = Icons(server).For(Portainer, () => { });

        Assert.IsAssignableFrom<BitmapSource>(favicon);
        Assert.Equal(0, server.Requests);
    });

    [Fact]
    public void Without_a_fetcher_a_link_is_its_letter_tile() => StaThread.Run(() =>
    {
        var icons = new BookmarkIcons();

        Assert.IsType<DrawingImage>(icons.For(Portainer, () => { }));
        Assert.Empty(posted);
    });

    // --- I2 of the Task 8 review: the decode is bounded --------------------------------------------------------------

    // A real PNG of the given size, uniform, so it compresses to almost nothing however large it is.
    static byte[] Png(int size)
    {
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Pbgra32, null, new byte[size * size * 4], size * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // A small real PNG whose header is rewritten to claim `width` x `height` (CRC fixed), with the original tiny image
    // data: the "small file that expands to gigabytes" case, without the test having to make gigabytes.
    static byte[] PngClaiming(int width, int height)
    {
        var bytes = Png(1);
        // Signature (8), IHDR length (4), "IHDR" (4), then width and height, big-endian.
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16), width);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20), height);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(29), Crc32(bytes.AsSpan(12, 17)));
        return bytes;
    }

    // The PNG chunk CRC (CRC-32, polynomial 0xEDB88320), bit by bit: short and only ever run on 17 bytes.
    static uint Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }

    [Fact]
    public void A_favicon_larger_than_256_px_is_refused_and_not_saved() => StaThread.Run(() =>
    {
        var server = new FakeServer(Png(300), "image/png");
        var icons = Icons(server);
        var arrived = 0;

        var first = icons.For(Portainer, () => arrived++);
        Assert.True(posted.TryTake(out var work, TimeSpan.FromSeconds(10)));
        work!();

        Assert.False(Stored);
        Assert.Equal(0, arrived);
        Assert.Same(first, icons.For(Portainer, () => arrived++));
    });

    [Fact]
    public void A_header_claiming_a_huge_image_is_refused_before_any_pixel_is_decoded() => StaThread.Run(() =>
    {
        Assert.Equal(Maybe<ImageSource>.None, BookmarkIcons.Decode(PngClaiming(60000, 60000)));
        // The rewrite itself is sound: the same bytes claiming 1 x 1 still decode.
        Assert.True(BookmarkIcons.Decode(PngClaiming(1, 1)).HasValue);
    });

    [Fact]
    public void A_favicon_of_256_px_or_less_decodes_to_its_own_size() => StaThread.Run(() =>
    {
        var image = (BitmapSource)BookmarkIcons.Decode(Png(256)).Value;

        Assert.Equal(256, image.PixelWidth);
        Assert.True(image.IsFrozen);
    });

    // Task fecb1600: the shape of hris.ifc.ge's /favicon.ico, rebuilt byte for byte in size. One frame, 254 x 256,
    // 32-bit, stored uncompressed as a BMP (header, colour rows, then the 1-bit AND mask), 268,350 bytes in all,
    // which is over the fetcher's old 256 KB cap. The fetcher now lets it through, so the decoder must read it too.
    static byte[] UncompressedIco(int width, int height)
    {
        var maskStride = (width + 31) / 32 * 4;
        var image = 40 + width * height * 4 + maskStride * height;
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        // ICONDIR: reserved, type 1 (icon), one entry.
        w.Write((short)0); w.Write((short)1); w.Write((short)1);
        // ICONDIRENTRY: a size of 256 is written as 0.
        w.Write((byte)(width % 256)); w.Write((byte)(height % 256)); w.Write((byte)0); w.Write((byte)0);
        w.Write((short)1); w.Write((short)32); w.Write(image); w.Write(22);
        // BITMAPINFOHEADER: the height counts the colour rows and the mask rows, so it is doubled.
        w.Write(40); w.Write(width); w.Write(height * 2); w.Write((short)1); w.Write((short)32);
        w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0);
        // Opaque red, BGRA, then an all-clear mask (the alpha channel decides).
        byte[] red = [0, 0, 0xFF, 0xFF];
        Enumerable.Range(0, width * height).ToList().ForEach(_ => w.Write(red));
        w.Write(new byte[maskStride * height]);
        return stream.ToArray();
    }

    [Fact]
    public void An_uncompressed_icon_over_256_KB_decodes() => StaThread.Run(() =>
    {
        var bytes = UncompressedIco(254, 256);
        Assert.Equal(268350, bytes.Length);

        var image = (BitmapSource)BookmarkIcons.Decode(bytes).Value;

        Assert.Equal(254, image.PixelWidth);
        Assert.Equal(256, image.PixelHeight);
    });

    // An .ico whose `count` entries all point at the same tiny PNG: 16 bytes an entry, so a 1 MB file can list 65,000
    // of them, and opening that took 28.8 s on the UI thread (measured for task fecb1600). Decode refuses an icon
    // listing more than MaxIconEntries before WPF opens it; one at the limit still decodes.
    static byte[] IcoListing(int count)
    {
        var png = Png(16);
        using var stream = new MemoryStream();
        using var w = new BinaryWriter(stream);
        w.Write((short)0); w.Write((short)1); w.Write((short)count);
        var offset = 6 + 16 * count;
        Enumerable.Range(0, count).ToList().ForEach(_ =>
        {
            w.Write((byte)16); w.Write((byte)16); w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32); w.Write(png.Length); w.Write(offset);
        });
        w.Write(png);
        return stream.ToArray();
    }

    [Fact]
    public void An_icon_listing_too_many_frames_is_refused_before_it_is_opened() => StaThread.Run(() =>
    {
        Assert.True(BookmarkIcons.TooManyIconEntries(IcoListing(BookmarkIcons.MaxIconEntries + 1)));
        Assert.Equal(Maybe<ImageSource>.None, BookmarkIcons.Decode(IcoListing(BookmarkIcons.MaxIconEntries + 1)));
        Assert.False(BookmarkIcons.TooManyIconEntries(IcoListing(BookmarkIcons.MaxIconEntries)));
        Assert.True(BookmarkIcons.Decode(IcoListing(BookmarkIcons.MaxIconEntries)).HasValue);
        // Another format is never read as an icon header, whatever its bytes 4 and 5 say.
        Assert.False(BookmarkIcons.TooManyIconEntries(Png(16)));
    });

    // "github too dim" (task 99d92467): a black favicon comes out of Decode drawn near-white, opacity untouched, so the
    // chip shows on the dark row. DarkArtworkTests in Core cover which favicons count as dark.
    [Fact]
    public void A_black_favicon_decodes_drawn_light() => StaThread.Run(() =>
    {
        var black = Enumerable.Range(0, 32 * 32).SelectMany(_ => new byte[] { 0x17, 0x17, 0x18, 0xFF }).ToArray();
        var bitmap = BitmapSource.Create(32, 32, 96, 96, PixelFormats.Pbgra32, null, black, 32 * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);

        var image = (BitmapSource)BookmarkIcons.Decode(stream.ToArray()).Value;
        var pixels = new byte[32 * 32 * 4];
        image.CopyPixels(pixels, 32 * 4, 0);

        Assert.All(Enumerable.Range(0, 32 * 32), i =>
        {
            Assert.InRange(pixels[i * 4 + 2], (byte)0xD0, (byte)0xF0);
            Assert.Equal(0xFF, pixels[i * 4 + 3]);
        });
    });

    // --- I1 of the Task 8 review: an app's icon is asked off the UI thread, and a miss waits ----------------------------

    static readonly Bookmark Calc = new(Guid.NewGuid(), "Calc", BookmarkKind.App, "Calc!App");
    static PinImage Opaque => new(2, 2, Enumerable.Repeat((byte)0xFF, 16).ToArray());
    static PinImage Blank => new(2, 2, new byte[16]);

    [Fact]
    public void An_app_icon_is_asked_off_the_ui_thread_and_redraws_when_it_arrives() => StaThread.Run(() =>
    {
        var uiThread = Environment.CurrentManagedThreadId;
        var askedOn = 0;
        var asks = 0;
        var arrived = 0;
        var icons = new BookmarkIcons(toUi: posted.Add, appImage: _ =>
        {
            askedOn = Environment.CurrentManagedThreadId;
            Interlocked.Increment(ref asks);
            return Opaque;
        });

        Assert.IsType<DrawingImage>(icons.For(Calc, () => arrived++));
        // Asked once, however many rebuilds come before the answer.
        Assert.IsType<DrawingImage>(icons.For(Calc, () => arrived++));
        Assert.True(posted.TryTake(out var work, TimeSpan.FromSeconds(10)));
        work!();

        Assert.NotEqual(uiThread, askedOn);
        Assert.Equal(1, asks);
        Assert.Equal(1, arrived);
        Assert.IsAssignableFrom<BitmapSource>(icons.For(Calc, () => arrived++));
        Assert.False(posted.TryTake(out _, TimeSpan.FromMilliseconds(200)));
    });

    [Fact]
    public void A_blank_app_icon_is_a_miss_asked_again_only_after_a_minute() => StaThread.Run(() =>
    {
        var clock = new DateTime(2026, 11, 26, 12, 0, 0, DateTimeKind.Utc);
        var asks = 0;
        var arrived = 0;
        var icons = new BookmarkIcons(toUi: posted.Add, now: () => clock,
            appImage: _ => Interlocked.Increment(ref asks) == 1 ? Blank : Opaque);

        icons.For(Calc, () => arrived++);
        Assert.True(posted.TryTake(out var first, TimeSpan.FromSeconds(10)));
        first!();
        Assert.Equal(0, arrived);
        Assert.IsType<DrawingImage>(icons.For(Calc, () => arrived++));

        // Within the minute: no second ask.
        clock += TimeSpan.FromSeconds(59);
        Assert.IsType<DrawingImage>(icons.For(Calc, () => arrived++));
        Assert.False(posted.TryTake(out _, TimeSpan.FromMilliseconds(200)));
        Assert.Equal(1, asks);

        // After it: asked again, and this time it answers.
        clock += TimeSpan.FromSeconds(2);
        icons.For(Calc, () => arrived++);
        Assert.True(posted.TryTake(out var second, TimeSpan.FromSeconds(10)));
        second!();
        Assert.Equal(2, asks);
        Assert.Equal(1, arrived);
        Assert.IsAssignableFrom<BitmapSource>(icons.For(Calc, () => arrived++));
    });

    [Fact]
    public void An_app_icon_lookup_that_throws_is_a_miss() => StaThread.Run(() =>
    {
        var arrived = 0;
        var icons = new BookmarkIcons(toUi: posted.Add, appImage: _ => throw new System.Runtime.InteropServices.COMException("no such app"));

        icons.For(Calc, () => arrived++);
        Assert.True(posted.TryTake(out var work, TimeSpan.FromSeconds(10)));
        work!();

        Assert.Equal(0, arrived);
        Assert.IsType<DrawingImage>(icons.For(Calc, () => arrived++));
    });

    // --- Task 99f335a6: an App chip draws the icon its app's window drew itself (BookmarkIcons.Learn) -------------------

    // A frozen 4 px picture of one colour, standing in for a window's own icon (WhatsApp's green outline).
    static BitmapSource WindowIcon(byte b, byte g, byte r)
    {
        var pixels = Enumerable.Range(0, 16).SelectMany(_ => new byte[] { b, g, r, 0xFF }).ToArray();
        var bitmap = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, pixels, 16);
        bitmap.Freeze();
        return bitmap;
    }

    static string? Print(ImageSource picture) => IconCache.Fingerprint((BitmapSource)picture);

    [Fact]
    public void A_window_icon_replaces_the_shell_picture_and_is_drawn_after_a_restart_without_asking_the_shell() => StaThread.Run(() =>
    {
        var green = WindowIcon(0x66, 0xD3, 0x25);
        var icons = new BookmarkIcons(toUi: posted.Add, appImage: _ => Opaque, appStore: new AppIconStore(folder));
        icons.For(Calc, () => { });
        Assert.True(posted.TryTake(out var work, TimeSpan.FromSeconds(10)));
        work!();
        Assert.NotEqual(Print(green), Print(icons.For(Calc, () => { })));

        Assert.True(icons.Learn(Calc.Target, green));
        Assert.Equal(Print(green), Print(icons.For(Calc, () => { })));

        // The next start: the stored picture is drawn at once, and the shell is never asked.
        var asks = 0;
        var restarted = new BookmarkIcons(toUi: posted.Add, appImage: _ => { Interlocked.Increment(ref asks); return Opaque; },
            appStore: new AppIconStore(folder));
        Assert.Equal(Print(green), Print(restarted.For(Calc, () => { })));
        Assert.False(posted.TryTake(out _, TimeSpan.FromMilliseconds(200)));
        Assert.Equal(0, asks);
    });

    [Fact]
    public void A_window_teaches_its_chip_once_a_run_and_an_unchanged_picture_is_not_learnt_again() => StaThread.Run(() =>
    {
        var green = WindowIcon(0x66, 0xD3, 0x25);
        var icons = new BookmarkIcons(toUi: posted.Add, appImage: _ => Opaque, appStore: new AppIconStore(folder));

        Assert.True(icons.Learn(Calc.Target, green));
        // A second window of the app with another icon (a badge, say) does not flip the chip within the run.
        Assert.False(icons.Learn(Calc.Target, WindowIcon(0x00, 0x00, 0xFF)));
        Assert.Equal(Print(green), Print(icons.For(Calc, () => { })));

        // After a restart with the app open, the same picture changes nothing, so nothing is written or redrawn.
        var file = Directory.EnumerateFiles(folder, "app_*.png").Single();
        var written = File.GetLastWriteTimeUtc(file);
        var restarted = new BookmarkIcons(toUi: posted.Add, appImage: _ => Opaque, appStore: new AppIconStore(folder));
        Assert.False(restarted.Learn(Calc.Target, WindowIcon(0x66, 0xD3, 0x25)));
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));
    });

    [Fact]
    public void A_blank_window_icon_is_not_learnt_and_does_not_use_up_the_run() => StaThread.Run(() =>
    {
        var icons = new BookmarkIcons(toUi: posted.Add, appImage: _ => Opaque);
        var blank = BitmapSource.Create(4, 4, 96, 96, PixelFormats.Bgra32, null, new byte[64], 16);
        blank.Freeze();

        Assert.False(icons.Learn(Calc.Target, blank));
        Assert.True(icons.Learn(Calc.Target, WindowIcon(0x66, 0xD3, 0x25)));
    });

    [Fact]
    public void A_shell_answer_arriving_after_the_window_taught_the_chip_does_not_replace_it() => StaThread.Run(() =>
    {
        var green = WindowIcon(0x66, 0xD3, 0x25);
        var arrived = 0;
        var icons = new BookmarkIcons(toUi: posted.Add, appImage: _ => Opaque);

        icons.For(Calc, () => arrived++);
        Assert.True(icons.Learn(Calc.Target, green));
        Assert.True(posted.TryTake(out var work, TimeSpan.FromSeconds(10)));
        work!();

        Assert.Equal(0, arrived);
        Assert.Equal(Print(green), Print(icons.For(Calc, () => arrived++)));
    });
}

// Which app ids, read for windows after a rebuild, redraw the rows (FloatingBar.HidesAnAppChip): only an id no window
// carried before, that is some App bookmark's target.
public sealed class HidesAnAppChipTests
{
    static readonly Workspace WithCalc = new Workspace(Guid.NewGuid(), "Tools", Guid.NewGuid())
    {
        Bookmarks = [new Bookmark(Guid.NewGuid(), "Calc", BookmarkKind.App, "Calc!App")],
    };

    static IReadOnlySet<string> Known(params string[] ids) => new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void A_new_id_of_an_app_bookmark_redraws() =>
        Assert.True(FloatingBar.HidesAnAppChip(["calc!app"], Known(), [WithCalc]));

    [Fact]
    public void An_id_already_open_does_not() =>
        Assert.False(FloatingBar.HidesAnAppChip(["Calc!App"], Known("Calc!App"), [WithCalc]));

    [Fact]
    public void An_id_no_bookmark_names_does_not() =>
        Assert.False(FloatingBar.HidesAnAppChip(["Other!App", null], Known(), [WithCalc]));
}
