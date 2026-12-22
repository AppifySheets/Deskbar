using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using CSharpFunctionalExtensions;
using Deskbar.Core.Bookmarks;
using Deskbar.Core.Domain;
using Deskbar.Core.Rehydration;
using Deskbar.Windows.Shell;

namespace Deskbar.App;

// BOOKMARK CHIPS in a workspace's row (docs/superpowers/specs/2026-11-26-workspace-bookmarks-design.md, "Showing",
// option A of the mockup Petre picked): the programs, apps and web links a workspace is for, as faded icons after
// the row's windows, in the row's first screen lane, so one click starts them there.
//
// What a chip is, decided here and asserted by FloatingBarBookmarksTests:
//
//   * a Button with Tag "bookmark", NEVER the window icons' IconTag: that tag makes a press-drag move a WINDOW
//     (StartedOnIcon) and marks a Button as a window to the tests and the hover card. A chip is not a window;
//   * the same cell width as a window icon (IconCellWidth), so ChipLayout can wrap chips with the icons by the bar's
//     own arithmetic (see GroupRow);
//   * half strength with a dashed outline at rest, full strength under the pointer, so a chip never passes for a
//     running window ("A chip that could pass for a running window" is a non-goal in the spec);
//   * a link's chip is drawn OPEN instead, full strength on a light backing with a solid outline, while the browser window its last open
//     went into still lives (BookmarkOpener.IsLinkOpen, option B). Deskbar sees windows, not tabs, so a link chip never
//     hides the way a running program's does: Petre clicked two links, they opened as tabs in a browser already on
//     that workspace, and the chips still looked "not started". Open is the answer to that, and a click on an open
//     chip opens the link again, as before. The outline stays (solid) so the chip still reads as a bookmark;
//   * a link's chip carries a small light dot at the bottom right, so a web page reads apart from a program;
//   * the row's first chip carries a divider, a 2 DIP bar snapped to device pixels, at its own left edge and drawn
//     into the gap before it, so the divider costs no width the wrap would have to know about. Drawn only when
//     windows precede it ON ITS LINE: a row holding only chips has nothing to divide them from, and a crowded lane
//     puts its chips on lines of their own (ChipLayout.Split), where the line break is the separation.
//
// The second bookmarks PR added three things, each explained where it is built:
//
//   * a chip that remembers a screen sits in that screen's lane instead of the first (GroupRow, ChipLayout.LaneOf);
//   * the current workspace's chips also sit on every screen strip (FloatingBar.Strips.cs, FillStrips), built here
//     with `onStrip`;
//   * a chip can be dragged like a window icon, to a screen half of its row or onto another workspace's row
//     (ChipDropAt, DropChip; the row's DragOver and Drop in FloatingBar.xaml.cs), and wears its bookmark's colour
//     around the icon, never on it.
//
// A click switches to the workspace and starts the bookmark (BookmarkOpener.Open, the same call `deskbar.cmd
// bookmark open` makes). A middle-drag on a chip moves the bar like a middle-drag anywhere else (the bar's own
// preview handlers do it), and its right-click is the chip menu below. Failures go to Report, as every other
// click on the bar does.
public partial class FloatingBar
{
    // Opens bookmarks and decides which chips show (a running program's chip hides). Set by the composition root,
    // which hands the same object to the control pipe so a chip and `bookmark open` cannot differ. Left null (as most
    // tests leave it) every bookmark shows and a click says this copy cannot open them.
    //
    // Setting it does NOT redraw the rows by itself. The constructor has drawn them before an object initializer gets
    // here, so they first show every bookmark; the redraw that TimeToday's init makes, later in the same initializer
    // (App.xaml.cs), is the one that draws with the opener. A second redraw here would only repeat it at startup.
    //
    // It does subscribe the rows to the opener's OpenedLinks: a link's browser window noted after a click, or dropped
    // when that window closes, redraws the rows so its chip turns open or back to rest. The opener lives as long as the
    // bar, so the subscription is not undone.
    //
    // The redraw is POSTED, never run inline. A note is made on the foreground path, inside WindowMonitor.OnWinEvent,
    // and that callback raises its foreground stream outside its own try/catch: an exception from an inline rebuild
    // would unwind through user32's native frame and take the process down, and Rx would end this subscription for
    // good (review of dea775c7). Posted, the rebuild runs from the dispatcher like any other queued work.
    public BookmarkOpener? BookmarkOpener
    {
        get => bookmarkOpener;
        init
        {
            bookmarkOpener = value;
            value?.OpenedLinks.Changed.Subscribe(_ => Dispatcher.BeginInvoke(new Action(Rebuild)));
        }
    }

    readonly BookmarkOpener? bookmarkOpener;

    // The disk and shell lookups a drop or a window's "Bookmark this" asks (Task 9). Set by the composition root.
    public IBookmarkSources? BookmarkSources { get; init; }

    // The chips' pictures (BookmarkIcons below). The default fetches nothing and keeps nothing on disk: a link shows
    // its letter tile. The composition root passes one with the favicon store and the one fetcher.
    internal BookmarkIcons BookmarkIcons { get; init; } = new();

    // Where "Bookmark link from clipboard" reads the clipboard's text (ruling P1). A seam so the tests never touch the
    // real clipboard, which Petre's own session shares with the hidden test desktop.
    internal Func<string?> ClipboardText { get; init; } = ReadClipboard;

    const string BookmarkTag = "bookmark";
    const double ChipRestingOpacity = 0.5;
    const string NoBookmarkOpener = "This copy of Deskbar cannot open bookmarks.";

    // Frozen, as every static brush on this bar must be (CLAUDE.md, "Static WPF brushes must be frozen").
    static readonly Brush ChipOutline = Frozen(0x80, 0xFF, 0xFF, 0xFF);
    static readonly Brush ChipLinkDot = Frozen(0xC0, 0xFF, 0xFF, 0xFF);
    // A faint lift, enough that an opened chip reads as lit on the dark row. At 0x90 it was a white tile, and Petre:
    // "white background of github looks bad". (GitHub's black favicon is drawn near-white since, see DarkArtwork, but
    // the lift stays: it is what tells opened from resting for every chip.)
    static readonly Brush ChipOpenBacking = Frozen(0x38, 0xFF, 0xFF, 0xFF);
    // Bright and solid, so it reads as a bar between the windows and the chips. At 0x55 it was lost beside the dashed
    // outline 2 DIP away: Petre, on the first live try, "vertical bar between them, please".
    static readonly Brush ChipDivider = Frozen(0xC8, 0xFF, 0xFF, 0xFF);

    // Which chips each workspace row shows, worked out from ONE reading of the windows and the open app ids for the
    // whole rebuild (BookmarkOpener.ShowingNow), not one per row. With no opener every bookmark shows.
    Func<Workspace, IReadOnlyList<Bookmark>> ShowingBookmarks() =>
        BookmarkOpener?.ShowingNow() ?? (workspace => workspace.Bookmarks);

    // Every rebuild, from PaintPins: each open window of a packaged App bookmark's app (by its app id, read off the UI
    // thread in AskAppIds, or its package folder), whose own icon the bar has read, hands that icon to the chips' pictures (BookmarkIcons.Learn
    // has why). Dictionary lookups only, no Win32 call. While the app runs its chip is hidden (BookmarkRunning), so a
    // changed picture shows the next time the chip does; a redraw is asked only if a chip of that app is on a row now
    // anyway (a second app id on the same window, say), and Learn changes a picture at most once per app per run, so
    // this cannot loop.
    void TeachAppChips(IReadOnlyList<WindowInfo> windows)
    {
        // PACKAGED apps only (a package family in the app id): that is where the shell's picture, the package logo, and
        // the window's own icon can disagree. An unpackaged app's window may draw a per-document icon instead (File
        // Explorer shows the folder it is in), which would teach the chip whatever folder was open first, so every other
        // App bookmark keeps the shell's picture.
        var apps = manager.State.Workspaces.SelectMany(w => w.Bookmarks)
            .Where(b => b.Kind == BookmarkKind.App && PackagedPaths.FamilyOfAppId(b.Target) is not null)
            .Select(b => b.Target)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (apps.Count == 0) return;
        // A window is the app's by the same test that hides its chip (BookmarkRunning.IsAppWindow): its app id, or, for a
        // window that carries none (new Teams), its exe inside the app's package folder.
        var changed = windows
            .Select(w => (Window: w, Icon: IconCache.OwnIconOf(w.Handle, w.ProcessPath)))
            .Where(x => x.Icon is not null)
            .SelectMany(x => apps.Where(app => BookmarkRunning.IsAppWindow(app, x.Window, AppIdOf(x.Window))).Select(app => (Id: app, x.Icon)))
            .ToList()
            .Where(x => BookmarkIcons.Learn(x.Id, x.Icon!))
            .Select(x => x.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (changed.Count == 0) return;
        var showing = ShowingBookmarks();
        if (manager.State.Workspaces.Any(w => showing(w).Any(b => b.Kind == BookmarkKind.App && changed.Contains(b.Target))))
            Dispatcher.BeginInvoke(() => Rebuild());
    }

    // The lane key that means "the first lane", whatever its rank (LineOf). For a titled row's chip lines.
    const int FirstChipLane = int.MinValue;

    // One chip. `divider`: this is the lane's first chip and windows come before it in the lane. `onStrip`: the chip
    // is for a screen strip (FillStrips), where the strip's 24 DIP height caps the picture at 16 DIP.
    //
    // `ordinal`: this chip shares its picture with another chip of its row and has no colour of its own, so it wears the
    // windows' ordinal band in that number's colour (ChipOrdinals).
    Button ChipButton(Guid workspaceId, Bookmark bookmark, bool divider, bool onStrip = false, int? ordinal = null)
    {
        var size = onStrip ? Math.Min(20 * IconScale, StripChipPicture) : 20 * IconScale;
        // An opened link's chip (see the header): full strength at rest too, and its outline solid. Asked once per chip
        // per rebuild; the question is two user32 calls (BookmarkOpener.IsLinkOpen, LinkWindowSource.Alive).
        var open = BookmarkOpener?.IsLinkOpen(bookmark) ?? false;
        var resting = open ? 1.0 : ChipRestingOpacity;
        // The picture, the outline and (for a link) the dot. Faded as one, so the divider beside it is not.
        var face = new Grid { Width = size, Height = size, Opacity = resting, IsHitTestVisible = false };
        // An open chip sits on a light rounded backing, a small lit tile. Full strength alone was not enough: the GitHub
        // favicon is black, and on the dark row it looked the same opened as at rest (Petre: "github is started vs
        // isn't, i think it needs something"; he picked the backing, option A). Drawn first, under the picture. A later
        // round ("github too dim", task 99d92467) found the resting chip invisible too, and dark colourless favicons are
        // now drawn near-white at decode (DarkArtwork); the backing still marks the opened state.
        //
        // In the bookmark's OWN colour when it has one (Petre: "let's make it the color i set"): a 0x60 tint of it, enough
        // to read as that colour, not a solid block that would bury the icon. Without one, the faint white lift. The
        // automatic ordinal band (below) never tints the backing: it shows only as the band, as a window's does.
        if (open)
            face.Children.Add(new Border
            {
                Background = bookmark.Color is { } own ? Tint(own, ChipOpenTint) ?? ChipOpenBacking : ChipOpenBacking,
                CornerRadius = new CornerRadius(3),
            });
        var image = new Image { Width = size, Height = size, Source = BookmarkIcons.For(bookmark, Rebuild) };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        face.Children.Add(image);
        // THE BOOKMARK'S OWN COLOUR (Bookmark.Color; Petre: "i want to be able to change color of the bookmark", then
        // "not change the icon"): it never touches the picture, letter tile included. It shows only AROUND it, as the
        // outline's colour and a band under the icon, the same rimmed band an ordinal family wears (ColourBand), so a
        // chip reads as "this one is blue" without its artwork changing. An unreadable colour (only a hand edit could
        // store one, and Check refuses that) is no colour.
        var colour = bookmark.Color is { } hex ? Tint(hex, 0xFF) : null;
        var outline = new Rectangle { Stroke = colour ?? ChipOutline, StrokeThickness = 1, RadiusX = 3, RadiusY = 3 };
        // Dashed at rest; an open chip keeps WPF's default, an empty dash array, which is a solid line.
        if (!open) outline.StrokeDashArray = [2, 2];
        face.Children.Add(outline);
        if (colour is not null)
        {
            // Hung 3 DIP below the picture, into the cell's spare height, so it sits UNDER the icon rather than on it.
            var band = ColourBand(colour);
            band.Tag = ChipBandTag;
            band.Margin = new Thickness(0, 0, 0, -3);
            face.Children.Add(band);
        }
        // SAME PICTURE TWICE IN THE ROW (ChipOrdinals): exactly the windows' ordinal band, its palette, rim and place on
        // the icon's bottom edge, and nothing else (Petre: "like with running apps that are repeated on the same
        // workspace"). Only for a chip with no colour of its own, so the two bands never meet.
        else if (ordinal is { } number)
        {
            var band = ColourBand(OrdinalBands[(number - 1) % OrdinalBands.Count]);
            band.Tag = ChipOrdinalTag;
            face.Children.Add(band);
        }
        if (bookmark.Kind == BookmarkKind.Link)
            face.Children.Add(new Border
            {
                // A 4 DIP dot inside a 1 DIP dark rim, the rim for the reason the attention dot has one: it has to
                // hold on artwork nobody chose (a white favicon, say).
                Width = 6,
                Height = 6,
                CornerRadius = new CornerRadius(3),
                Background = ChipLinkDot,
                BorderBrush = AttentionDotRim,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
            });

        // The cell: a window icon's footprint (IconCellWidth wide, the icon plus its 2 DIP each side), the divider
        // standing at its left edge. The window icon before it ends 2 DIP short of this cell and the chip's face starts
        // 2 DIP in, so there is a 4 DIP gap; the divider is laid out at the cell's edge and drawn 1 DIP further left
        // (a render offset, which costs no width the wrap would have to know about), so it covers the middle 2 DIP of
        // the gap and stands clear of both the window's artwork and the dashed outline.
        //
        // 2 DIP wide and SNAPPED, because the 1 DIP line before it never reached the screen as a line. Measured
        // (BookmarkDividerPixelTests, rendered at the bar's default 0.9 scale): the bar's scale is a LayoutTransform on
        // the root, so 1 DIP is 0.9 px starting at a fractional x, and the line was smeared over two device pixels at
        // about a third and two thirds of its strength, 0x46 and 0x89 against the 0xC8 it was given, the dimmer half
        // against the window's artwork, where it read as the icon's own frame. Under the bar's idle fade that is next
        // to nothing, which is what Petre saw: no bar at all between the Edge icon and the first chip. Nothing clipped or
        // covered it; the pixels were there, too faint and too spread out. SnapsToDevicePixels puts the bar's edges on
        // whole pixels, so it lands as one full-strength column (0xCD measured) with a dark column either side, and
        // the 2 DIP keep it at least a pixel wide at any scale the bar allows, where a snapped 1 DIP line at 0.9 can
        // round to nothing.
        var cellWidth = onStrip ? size + 4 : IconCellWidth;
        var cell = new Grid { Width = cellWidth, Height = size + 4 };
        cell.Children.Add(face);
        if (divider)
            cell.Children.Add(new Border
            {
                Width = 2,
                Background = ChipDivider,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 1, 0, 1),
                RenderTransform = new TranslateTransform(-1, 0),
                SnapsToDevicePixels = true,
                IsHitTestVisible = false,
            });

        var button = new Button
        {
            Content = cell,
            Width = cellWidth,
            // The window icon's vertical margin, so a line of chips is as tall as a line of icons. On a strip, a little
            // air either side instead, and centred in the strip's height.
            Margin = onStrip ? new Thickness(2, 0, 2, 0) : new Thickness(0, 1, 0, 1),
            VerticalAlignment = onStrip ? VerticalAlignment.Center : VerticalAlignment.Stretch,
            Padding = new Thickness(0),
            // Transparent, not null: a null background takes no part in hit testing, so the gaps in the chip would
            // fall through to the row and switch workspace instead.
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Template = ShellButtonTemplate,
            Focusable = false,
            Tag = BookmarkTag,
            ToolTip = TooltipOf(bookmark),
        };
        AutomationProperties.SetName(button, bookmark.Name);
        button.MouseEnter += (_, _) => face.Opacity = 1.0;
        button.MouseLeave += (_, _) => face.Opacity = resting;

        // MarkPressConsumed first, as every Button inside a row does: the row's own release handler, further up the
        // same route, would otherwise switch to the row's workspace on top of what the chip does.
        button.Click += (_, _) =>
        {
            MarkPressConsumed();
            var outcome = BookmarkOpener?.Open(workspaceId, bookmark.Id) ?? Result.Failure(NoBookmarkOpener);
            if (ClickTrace.On)
                ClickTrace.Write($"bookmark-click {bookmark.Kind} ok={outcome.IsSuccess}{(outcome.IsFailure ? $" error={outcome.Error}" : "")}");
            Report(outcome);
        };
        // Built on the first right-click, not now (FloatingBar.LazyMenus.cs).
        LazyMenu(button, menu => BookmarkMenu(workspaceId, bookmark, menu));

        // DRAGGED LIKE A WINDOW ICON (the second bookmarks PR, Petre's option 2): the same hardened press-drag
        // (WindowDragSource), with a payload of its own (DraggedBookmark), from a row or from a strip. The row's drop
        // handler decides what it means (BookmarkDrag.Plan). The bookkeeping around it is the window icon's, for the
        // same reasons (IconButton): the info line is cleared, the bar holds full strength, rebuilds wait for the drag
        // to end (#147, which also keeps this chip alive for the slipped-click test at the drop), the stray release
        // after it is refused, and the held rows are let go. Not while arranging, as a window drag is not.
        WindowDragSource.Attach(button,
            () => new DataObject(DraggedBookmark.DragFormat, new DraggedBookmark(workspaceId, bookmark.Id, button)),
            canStart: () => WindowDragAllowed(onStrip),
            onDragStarting: () =>
            {
                ClearInfo();
                draggingWindow = true;
                UpdateFade();
                if (ClickTrace.On) ClickTrace.Write($"drag-start bookmark {bookmark.Kind}");
            },
            onDragFinished: () =>
            {
                draggingWindow = false;
                UpdateFade();
                ReleaseHeldRows();
                dragJustFinished = true;
                if (ClickTrace.On) ClickTrace.Write("drag-end bookmark");
                FlushDeferredRebuild();
            });
        return button;
    }

    // Tag on a coloured chip's band, and on the automatic ordinal band, for the tests.
    internal const string ChipBandTag = "bookmark-band";
    internal const string ChipOrdinalTag = "bookmark-ordinal";

    // The alpha of an open chip's backing in its own colour.
    const byte ChipOpenTint = 0x60;

    // Which chips of one row share their picture with another and so wear the ordinal band, and its number
    // (ChipLayout.Ordinals, pure, with its rule). The picture's key is BookmarkIcons.ArtworkKeyOf: the fingerprint the
    // windows' band groups by (IconCache.Fingerprint) for an icon, the letter and fill for a letter tile. The strips
    // ask it of the same chips the current row shows, so a chip wears the same band on both.
    IReadOnlyDictionary<Guid, int> ChipOrdinals(IReadOnlyList<Bookmark> chips) =>
        chips.Count < 2 ? new Dictionary<Guid, int>() : ChipLayout.Ordinals(chips, chip => BookmarkIcons.ArtworkKeyOf(chip, Rebuild));

    // The largest picture a chip on a strip draws: the strip is 24 DIP high (ScreenStrip.HeightDip), and the chip's cell
    // adds 4 DIP and the band hangs 3 below.
    const double StripChipPicture = 16;

    // WHAT A CHIP DROPPED ON A ROW DOES (the row's DragOver and Drop call this with the same input, so the readout and the
    // drop agree). `aimed` is the screen half under the pointer (AimedMonitor). A drop that lands back on the chip itself
    // is the CLICK it started as (#48: a quick click easily passes the system's drag distance, and the press then became
    // a drag that ended where it began), so it opens the bookmark, and says so.
    (ChipDrop Plan, bool IsClick) ChipDropAt(DraggedBookmark dragged, Guid rowWorkspace, string rowLabel, UIElement container, Point at, int? aimed)
    {
        if (dragged.WorkspaceId == rowWorkspace && BoundsIn(dragged.Chip, container) is { } own && own.Contains(at))
            return (new ChipDrop(null, ScreenChange.Keep, "→ open it", true), true);
        var chip = manager.BookmarkOf(dragged.WorkspaceId, dragged.BookmarkId);
        if (chip.HasNoValue) return (new ChipDrop(null, ScreenChange.Keep, "that bookmark is gone", false), false);
        var targetHasSame = dragged.WorkspaceId != rowWorkspace
                            && manager.State.Workspaces.TryFirst(w => w.Id == rowWorkspace)
                                .Map(w => w.Bookmarks.Any(b => BookmarkRules.SameTarget(b, chip.Value))).GetValueOrDefault(false);
        return (BookmarkDrag.Plan(chip.Value, dragged.WorkspaceId, rowWorkspace, rowLabel, aimed, targetHasSame), false);
    }

    // The drop itself: the click, or the move through the manager (the call `bookmark move` makes). A refusal is said
    // after Drop returns, as the external bookmark drop says its own: a modal box inside OLE's Drop would hold the drag.
    void DropChip(DraggedBookmark dragged, (ChipDrop Plan, bool IsClick) drop)
    {
        if (ClickTrace.On) ClickTrace.Write($"drop bookmark click={drop.IsClick} allowed={drop.Plan.Allowed} readout={drop.Plan.Readout}");
        var outcome = drop.IsClick
            ? BookmarkOpener?.Open(dragged.WorkspaceId, dragged.BookmarkId) ?? Result.Failure(NoBookmarkOpener)
            : drop.Plan.Allowed
                ? manager.MoveBookmark(dragged.WorkspaceId, dragged.BookmarkId, drop.Plan.To, drop.Plan.Screen).Bind(_ => Result.Success())
                : Result.Success();
        Dispatcher.BeginInvoke(() => Report(outcome));
    }

    // The name, then what it opens: a program with its arguments, so two chips on one exe can be told apart.
    static string TooltipOf(Bookmark bookmark) =>
        bookmark.Kind == BookmarkKind.Program && !string.IsNullOrWhiteSpace(bookmark.Arguments)
            ? $"{bookmark.Name}\n{bookmark.Target} {bookmark.Arguments}"
            : $"{bookmark.Name}\n{bookmark.Target}";

    // A chip's right-click: Open, Open all bookmarks, Rename…, Remove (the spec's list, in that order).
    internal ContextMenu BookmarkMenu(Guid workspaceId, Bookmark bookmark, ContextMenu? into = null)
    {
        var menu = into ?? new ContextMenu(); // `into`: the empty menu a lazy element already holds (FloatingBar.LazyMenus.cs)
        HoldFadeWhileOpen(menu);

        void Add(string glyph, string header, Action click)
        {
            var item = new MenuItem { Header = header, Icon = MenuGlyph(glyph) };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
        }

        Add("↗", "Open", () => Report(BookmarkOpener?.Open(workspaceId, bookmark.Id) ?? Result.Failure(NoBookmarkOpener)));
        Add("▶", "Open all bookmarks", () => Report(OpenAllBookmarks(workspaceId)));
        menu.Items.Add(new Separator());
        // The name as it stands when the menu was filled; the manager trims and refuses an empty one.
        Add("✏", "Rename…", () =>
            PromptDialog.Ask("Rename bookmark", "Name:", bookmark.Name, owner: this)
                .Tap(name => Report(manager.RenameBookmark(workspaceId, bookmark.Id, name))));
        // The bookmark's colour (Petre: "i want to be able to change color of the bookmark"): the workspace picker (#97),
        // the palette strip and Custom…, as a submenu here, ending with Default instead of the workspace's Transparent
        // and By position. The colour shown as chosen is read now, from the state, not from the chip the menu was made
        // for, which a lazy menu can outlive.
        var colourMenu = new MenuItem { Header = "Colour", Icon = MenuGlyph("🎨") };
        AddColourPicker(colourMenu,
            manager.BookmarkOf(workspaceId, bookmark.Id).Match(b => b.Color, () => bookmark.Color),
            colour => manager.SetBookmarkColor(workspaceId, bookmark.Id, colour).Bind(_ => Result.Success()),
            close: () => menu.IsOpen = false, forWorkspace: false);
        menu.Items.Add(colourMenu);
        // No confirmation, as "Unpin from taskbar" has none: a bookmark is put back by a drop or the clipboard item.
        Add("✕", "Remove", () => Report(manager.RemoveBookmark(workspaceId, bookmark.Id)));
        return menu;
    }

    Result OpenAllBookmarks(Guid workspaceId) =>
        BookmarkOpener is { } opener ? opener.OpenAll(workspaceId) : Result.Failure(NoBookmarkOpener);

    // The row menu's two items, after Insert after… (WorkspaceMenu). "Open all bookmarks" only when the workspace has
    // any; "Bookmark link from clipboard" always, enabled only while the clipboard holds a web link.
    //
    // The enabled state is read again in the menu's Opened event, not only when the menu is filled: a lazy menu is
    // filled once and then kept for the row's life (FloatingBar.LazyMenus.cs), and the clipboard changes while it
    // lives.
    void AddBookmarkItems(ContextMenu menu, Guid workspaceId, Action<string, string, Action> add)
    {
        if (manager.State.Workspaces.TryFirst(w => w.Id == workspaceId).Map(w => w.Bookmarks.Count > 0).GetValueOrDefault(false))
            add("▶", "Open all bookmarks", () => Report(OpenAllBookmarks(workspaceId)));

        var fromClipboard = new MenuItem
        {
            Header = "Bookmark link from clipboard",
            Icon = MenuGlyph("🔖"),
            IsEnabled = ClipboardLink(ClipboardText).HasValue,
        };
        // Read again at the click: the menu may have stood open while the clipboard changed. A refusal (a duplicate,
        // say) is said through Report like any other.
        fromClipboard.Click += (_, _) => ClipboardLink(ClipboardText).Tap(url =>
            Report(BookmarkRules.Link(url).Bind(bookmark => manager.AddBookmark(workspaceId, bookmark))));
        menu.Opened += (_, _) => fromClipboard.IsEnabled = ClipboardLink(ClipboardText).HasValue;
        menu.Items.Add(fromClipboard);
    }

    // The clipboard's text, trimmed, when it is a web link BookmarkRules would take; nothing otherwise. Any exception
    // from reading the clipboard (another program holding it open, typically) is nothing too: this runs from a menu,
    // and a menu that throws takes the app with it.
    internal static Maybe<string> ClipboardLink(Func<string?> read)
    {
        try
        {
            return read()?.Trim() is { Length: > 0 } text && BookmarkRules.Link(text).IsSuccess ? text : Maybe<string>.None;
        }
        catch
        {
            return Maybe<string>.None;
        }
    }

    // A clipboard another program holds open (rdpclip over remote desktop) is left alone: each read would freeze the menu
    // for a second of WPF's retries and then find nothing (ClipboardWait, Deskbar-reports #21). The item is then greyed.
    static string? ReadClipboard() =>
        ClipboardWait.Holder().HasNoValue && Clipboard.ContainsText() ? Clipboard.GetText() : null;
}

// THE CHIPS' PICTURES, kept for the app's life (one per bar; the composition root makes it once).
//
//   Program  the exe's own icon, from the loader the bar uses for windows (IconCache.For).
//   App      the app's icon from its shell item, as a pin's is (ITaskbarPins.ImageOfApp), kept per app id. Asked on a
//            POOL thread, never in the rebuild: the shell lookup is synchronous COM, and FloatingBar.Pins.cs records the
//            same kind of call adding seconds to a rebuild. The raw pixels come back through `toUi`, are judged (an
//            all-transparent picture is "not an answer yet", as IconCache.AskShell says) and become a bitmap only on
//            the UI thread, then `arrived` redraws. A miss is NOT kept for good (CLAUDE.md, "Never cache a lookup
//            failure that can succeed later"), but it is asked again at most once a minute (AppMissRetry), so an
//            uninstalled app does not cost a shell call per rebuild.
//   Link     the site's favicon: from memory, else from the store on disk, else a letter tile drawn now while ONE
//            fetch per origin per run goes out on a pool thread.
//
// The favicon's path, and the rules ruling R6 put on it:
//
//   * one FaviconFetcher for the app's life (it owns an HttpClient), handed in by the composition root;
//   * an origin already stored is never fetched again;
//   * <origin>/favicon.ico first, and only when that does not decode, the icon the bookmarked page declares on its own
//     origin, following one same-origin redirect of the page (FaviconFetcher.FetchDeclared; four requests at most);
//   * the bytes come back to the UI thread and are decoded THERE, BOUNDED (Decode): the header is read first and an
//     image whose frames are all larger than 256 px is refused before a pixel is decoded, so a 1 MB PNG that
//     declares 60000 x 60000 cannot expand to gigabytes. Then one frame, the one nearest 32 px, is decoded: at most
//     256 x 256 x 4 bytes. All of it inside a catch, so a body WPF cannot read never throws into the dispatcher. Not
//     on the pool thread: any WPF bitmap made there gives that thread a Dispatcher and a hidden window (IconCache.
//     AskShell has the measurement), and with the header checked first the UI thread's share is small and bounded;
//   * an oversized or undecodable image is a failure like a network one: not saved, tried again at the next start;
//   * only a decoded icon is saved, so the store never holds something that would fail again at the next start;
//   * a failure marks the origin tried for THIS run only: it is asked again after a restart, and meanwhile the letter
//     tile stands (the privacy page promises exactly that);
//   * once an icon arrives, `arrived` asks the bar for a rebuild, which redraws the chip with it.
//
// Anything without a picture gets its letter tile (LetterTile: the name's first letter on a colour from the host), so a
// chip is never drawn as nothing, for the reason a window never is (FloatingBar.Placeholder).
sealed class BookmarkIcons
{
    readonly FaviconStore? store;
    readonly FaviconFetcher? fetcher;
    // The pictures App chips learnt from their apps' windows (Learn), kept across restarts. Null: learnt for the run only.
    readonly AppIconStore? appStore;
    readonly Action<Action> toUi;
    readonly Func<string, Maybe<PinImage>> appImage;
    readonly Func<DateTime> now;

    // How long an app id whose icon the shell did not give waits before it is asked again.
    internal static readonly TimeSpan AppMissRetry = TimeSpan.FromMinutes(1);

    // The largest favicon frame, either side, that is decoded at all. A real favicon is 16 to 256 px.
    internal const int MaxFaviconPixels = 256;

    // The most frames an .ico or .cur file may list and still be opened (Decode, step 0). Generous: real favicons list
    // 1 to about 10 sizes, and 64 entries open in a few milliseconds.
    internal const int MaxIconEntries = 64;

    // An icon or cursor file's header is six bytes: a reserved 0, the type (1 icon, 2 cursor) and the entry count, all
    // little-endian 16-bit. Anything that does not start that way is another format and is left to the decoders.
    internal static bool TooManyIconEntries(byte[] bytes) =>
        bytes.Length >= 6 && bytes[0] == 0 && bytes[1] == 0 && (bytes[2] is 1 or 2) && bytes[3] == 0
        && (bytes[4] | (bytes[5] << 8)) > MaxIconEntries;

    // Decoded favicons by origin (FaviconKey), app icons by app id, letter tiles by letter and hue.
    readonly Dictionary<string, ImageSource> favicons = new(StringComparer.Ordinal);
    readonly Dictionary<string, ImageSource> apps = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<(char Letter, double Hue), ImageSource> tiles = [];
    // Origins looked up this run (read from the store, fetched, being fetched, or failed): never asked again until a restart.
    readonly HashSet<string> tried = new(StringComparer.Ordinal);
    // App ids being asked on a pool thread now, and those whose last answer was a miss, with when to ask again.
    readonly HashSet<string> appsAsking = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, DateTime> appMissUntil = new(StringComparer.OrdinalIgnoreCase);
    // App ids whose picture in `apps` is their window's own icon (learnt now or read from appStore): a late shell answer
    // never replaces it. App ids whose stored picture was looked for this run. App ids a window has taught this run,
    // which are not taught again until a restart (see Learn).
    readonly HashSet<string> fromWindow = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> appStoreRead = new(StringComparer.OrdinalIgnoreCase);
    readonly HashSet<string> learnt = new(StringComparer.OrdinalIgnoreCase);

    // `toUi` posts work to the UI thread: the dispatcher of the thread that made this object, unless a test says
    // otherwise. With no store and no fetcher, links keep their letter tiles and nothing touches disk or network.
    // `appImage` is the shell's app icon lookup (IconCache.Shell at 48 px, as for a pin) and `now` the clock for the
    // miss retry; both are seams for the tests.
    internal BookmarkIcons(FaviconStore? store = null, FaviconFetcher? fetcher = null, Action<Action>? toUi = null,
        Func<string, Maybe<PinImage>>? appImage = null, Func<DateTime>? now = null, AppIconStore? appStore = null)
    {
        this.store = store;
        this.fetcher = fetcher;
        this.appStore = appStore;
        var dispatcher = Dispatcher.CurrentDispatcher;
        this.toUi = toUi ?? (work => dispatcher.BeginInvoke(work));
        this.appImage = appImage ?? (id => IconCache.Shell.ImageOfApp(id, 48));
        this.now = now ?? (() => DateTime.UtcNow);
    }

    // The picture for a chip, now. UI thread only. `arrived` is called (on the UI thread) if a better picture turns up
    // later: an app's icon or a link's favicon.
    internal ImageSource For(Bookmark bookmark, Action arrived) =>
        (bookmark.Kind switch
        {
            // IconCache.For keeps a miss for the whole run, so an exe on a drive that mounts later stays a letter tile
            // until Deskbar restarts. Left as it is: the same cache serves every window icon, and one rare case is not
            // worth a second lookup path here.
            BookmarkKind.Program => IconCache.For(bookmark.Target),
            BookmarkKind.App => AppIcon(bookmark.Target, arrived),
            _ => LinkIcon(bookmark, arrived),
        }) ?? Tile(bookmark);

    // Known, or the picture a window of the app taught an earlier run (appStore), or asked once on a pool thread;
    // meanwhile (and after a miss, for AppMissRetry) the letter tile stands. The window's picture comes first because
    // it is what the row shows while the app runs (Learn has the why).
    ImageSource? AppIcon(string appId, Action arrived)
    {
        if (apps.TryGetValue(appId, out var known)) return known;
        if (StoredFromWindow(appId) is { } stored) return stored;
        if (appsAsking.Contains(appId) || (appMissUntil.TryGetValue(appId, out var until) && until > now())) return null;

        appsAsking.Add(appId);
        // A lookup that throws is a miss like any other. The pool thread makes no WPF object: raw pixels only.
        Task.Run(() => appImage(appId))
            .ContinueWith(done =>
            {
                var image = done.IsCompletedSuccessfully ? done.Result : Maybe<PinImage>.None;
                toUi(() => TakeApp(appId, image, arrived));
            }, TaskScheduler.Default);
        return null;
    }

    // Back on the UI thread. A blank picture is a store app still loading, so it is a miss, not an answer.
    void TakeApp(string appId, Maybe<PinImage> image, Action arrived)
    {
        appsAsking.Remove(appId);
        if (image.HasNoValue || IconCache.IsBlank(image.Value))
        {
            appMissUntil[appId] = now() + AppMissRetry;
            return;
        }
        appMissUntil.Remove(appId);
        // A window taught the chip its picture while the shell was being asked: that one stands (Learn).
        if (fromWindow.Contains(appId)) return;
        apps[appId] = IconCache.ToImageSource(image.Value);
        arrived();
    }

    // THE CHIP LOOKS LIKE ITS APP'S WINDOW (task 99f335a6, Petre: "whatsapp icon changes radically for the bookmark").
    // An App chip's picture comes from the shell, which draws the app's package logo, and a packaged app may draw its
    // window with a different icon: WhatsApp's package holds only the green tile, at every size, plated and unplated,
    // while its window sets Assets\logo.ico, the green outline on a clear background (measured 2026-11-29 on
    // WhatsAppDesktop 2.2645.101.0). The chip hides while the app runs and its window takes the place, so the picture
    // flipped from tile to outline and back each time WhatsApp was opened or closed.
    //
    // So the bar hands each App bookmark the icon its app's window drew ITSELF (IconCache.OwnIconOf; never a store
    // app's shell answer, which is already the chip's picture, and never the exe icon a silent window is left with),
    // and from then on the chip draws that, the same pixels as the window. It is kept in appStore, so after a restart
    // the chip shows it before the app has run, instead of the tile again until the app is opened.
    //
    // ONCE PER APP PER RUN, the first own icon seen. An app whose windows draw different icons (one per document, or an
    // unread badge baked into the icon) would otherwise flip the chip, and write the file, on every rebuild. The file is
    // written only when the picture differs from the stored one, so a restart with the app open writes nothing.
    //
    // Answers whether the chip's picture changed, so the caller can redraw a chip that is showing. UI thread only.
    internal bool Learn(string appId, ImageSource windowIcon)
    {
        // A picture that cannot be read or is blank is not an answer, and does not use up the app's one learn this run
        // ("never cache a failure that can succeed later"): the next rebuild offers the window's icon again.
        if (windowIcon is not BitmapSource bitmap || learnt.Contains(appId)) return false;
        var print = IconCache.Fingerprint(bitmap);
        if (print is null || IconCache.IsBlank(bitmap)) return false;
        learnt.Add(appId);
        var before = apps.TryGetValue(appId, out var current) ? current : StoredFromWindow(appId);
        if (fromWindow.Contains(appId) && before is BitmapSource known && IconCache.Fingerprint(known) == print) return false;

        apps[appId] = bitmap;
        fromWindow.Add(appId);
        appMissUntil.Remove(appId);
        // A failed save costs only the tile showing again after the next restart, until the app is opened; traced, not
        // reported, as a favicon's is.
        Encode(bitmap).Bind(png => appStore?.Save(appId, png) ?? Result.Success())
            .TapError(error => { if (ClickTrace.On) ClickTrace.Write($"bookmark app icon {appId}: {error}"); });
        if (ClickTrace.On) ClickTrace.Write($"bookmark app icon {appId}: learnt from its window, print={print}");
        return true;
    }

    // The picture a window taught an earlier run, read from appStore once a run. It came from this machine's own
    // windows, so it is decoded as it is: no DarkArtwork (the window draws its icon without it) and no LightPlate.
    ImageSource? StoredFromWindow(string appId)
    {
        if (appStore is null || !appStoreRead.Add(appId)) return null;
        var decoded = appStore.Cached(appId).Bind(DecodeWindowIcon);
        if (decoded.HasNoValue) return null;
        apps[appId] = decoded.Value;
        fromWindow.Add(appId);
        return decoded.Value;
    }

    // As PNG, from its Bgra32 pixels: the format IconCache.Fingerprint hashes, so the picture read back has the same
    // fingerprint as the window's and Learn sees it as unchanged.
    static Result<byte[]> Encode(BitmapSource bitmap) =>
        Result.Try(() =>
        {
            var bgra = bitmap.Format == PixelFormats.Bgra32 ? bitmap : new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bgra));
            using var stream = new MemoryStream();
            encoder.Save(stream);
            return stream.ToArray();
        }, e => $"Could not encode the icon: {e.Message}");

    // A stored window icon. Bounded as a favicon is (Decode), since the file could have been replaced by hand, and frozen.
    static Maybe<ImageSource> DecodeWindowIcon(byte[] png)
    {
        try
        {
            using var stream = new MemoryStream(png, writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile,
                BitmapCacheOption.None);
            var frame = decoder.Frames.FirstOrDefault(f => f.PixelWidth is > 0 and <= MaxFaviconPixels && f.PixelHeight is > 0 and <= MaxFaviconPixels);
            if (frame is null) return Maybe<ImageSource>.None;
            var bgra = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var stride = frame.PixelWidth * 4;
            var pixels = new byte[stride * frame.PixelHeight];
            bgra.CopyPixels(pixels, stride, 0);
            var image = BitmapSource.Create(frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
            image.Freeze();
            return image;
        }
        catch
        {
            return Maybe<ImageSource>.None;
        }
    }

    ImageSource? LinkIcon(Bookmark bookmark, Action arrived)
    {
        if (!Uri.TryCreate(bookmark.Target, UriKind.Absolute, out var link)) return null;
        var key = FaviconKey.Of(link);
        if (favicons.TryGetValue(key, out var known)) return known;
        // Looked up once a run. A stored icon that would not decode (only possible if the file was damaged, since
        // only decoded icons are saved) keeps its letter tile and is not fetched over: "never fetch an origin
        // already stored".
        if (!tried.Add(key)) return null;

        var stored = store?.Cached(link) ?? Maybe<byte[]>.None;
        if (stored.HasValue)
            return Decode(stored.Value).Tap(image => favicons[key] = image).GetValueOrDefault();

        Fetch(link, key, arrived);
        return null;
    }

    // On a pool thread; the answer, success or not, comes back through `toUi`. A faulted task (the fetcher never
    // throws, but a pool thread could still be refused) is a failure like any other.
    //
    // TWO STAGES, in this order and no further (the privacy page lists exactly these): <origin>/favicon.ico first, and
    // only when that gives nothing the UI thread can DECODE, the page's own declared icon (FaviconFetcher.FetchDeclared).
    // The decode decides, not the fetch, because a 200 image/x-icon that WPF cannot read is no icon either, and the
    // decode has to happen on the UI thread (see Decode), which is why the second stage is started from Take.
    void Fetch(Uri link, string key, Action arrived, bool declared = false)
    {
        if (fetcher is not { } client) return;
        Task.Run(() => declared ? client.FetchDeclared(link, CancellationToken.None) : client.Fetch(link, CancellationToken.None))
            .ContinueWith(done =>
            {
                var fetched = done.IsCompletedSuccessfully ? done.Result : Result.Failure<byte[]>("The fetch did not finish.");
                toUi(() => Take(link, key, fetched, arrived, declared));
            }, TaskScheduler.Default);
    }

    // Back on the UI thread: decode, and only then keep, save and redraw. A first stage that gave nothing usable starts
    // the second; a second stage that gave nothing leaves the letter tile until the next start.
    void Take(Uri link, string key, Result<byte[]> fetched, Action arrived, bool declared)
    {
        var decoded = fetched.Bind(bytes => Decode(bytes).ToResult($"The answer is not an image WPF can read, or is over {MaxFaviconPixels} px.").Map(image => (Bytes: bytes, Image: image)));
        if (ClickTrace.On) ClickTrace.Write($"bookmark favicon {key}{(declared ? " (declared)" : "")}: {(decoded.IsSuccess ? "ok" : decoded.Error)}");
        if (decoded.IsFailure)
        {
            if (!declared) Fetch(link, key, arrived, declared: true);
            return;
        }

        favicons[key] = decoded.Value.Image;
        // A failed save costs only the next start's fetch, so it is traced, not reported.
        store?.Save(link, decoded.Value.Bytes).TapError(error => { if (ClickTrace.On) ClickTrace.Write($"bookmark favicon {key}: {error}"); });
        arrived();
    }

    // An icon file, a PNG or anything else WPF's decoders read, as the frame nearest 32 px (the bar draws a chip at 20
    // DIP on screens up to 200%), frozen so it can be shared. BOUNDED, because the bytes come from any web server:
    //
    //   0. an icon or cursor file (.ico, .cur) listing more than MaxIconEntries frames is refused before WPF sees it.
    //      Opening the decoder walks every entry, and the walk grows faster than the count: with each 16-byte entry
    //      pointing at one tiny PNG, 16,000 entries (256 KB) took 1.2 s and 65,000 (1 MB, the fetch cap since task
    //      fecb1600) took 28.8 s and 170 MB, on the UI thread, at every start once the file was stored. Real favicons
    //      list 1 to about 10 sizes;
    //   1. the decoder is opened with no cache (BitmapCacheOption.None), which reads the header and the frames' sizes
    //      and decodes no pixels;
    //   2. frames larger than MaxFaviconPixels either side are left out, and none left means no icon;
    //   3. only the chosen frame is decoded, converted to Pbgra32 and copied out, so the pixel work is at most 256 x
    //      256 x 4 bytes whatever the file declares, and the copy keeps no hold on the stream.
    //
    // Nothing a decoder throws gets out of here.
    internal static Maybe<ImageSource> Decode(byte[] bytes)
    {
        if (TooManyIconEntries(bytes)) return Maybe<ImageSource>.None;
        try
        {
            using var stream = new MemoryStream(bytes, writable: false);
            var decoder = BitmapDecoder.Create(stream,
                BitmapCreateOptions.PreservePixelFormat | BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            var frame = decoder.Frames
                .Where(f => f.PixelWidth is > 0 and <= MaxFaviconPixels && f.PixelHeight is > 0 and <= MaxFaviconPixels)
                .OrderBy(f => Math.Abs(f.PixelWidth - 32))
                .ThenByDescending(f => f.PixelWidth)
                .FirstOrDefault();
            if (frame is null) return Maybe<ImageSource>.None;

            var converted = new FormatConvertedBitmap(frame, PixelFormats.Pbgra32, null, 0);
            var stride = frame.PixelWidth * 4;
            var pixels = new byte[stride * frame.PixelHeight];
            converted.CopyPixels(pixels, stride, 0);
            // A black favicon (GitHub's octocat) is drawn near-white, or it cannot be seen on the dark row at all
            // (DarkArtwork, task 99d92467). Any other favicon comes back as the same array, untouched. Done here, at
            // the one place a favicon becomes pixels, so the memory cache, the store's reload and the ordinal band's
            // fingerprint all see the same lit picture.
            var drawn = Theme.IsPaper ? pixels : DarkArtwork.Legible(pixels); // Paper's row is light: black shows as it is
            var image = BitmapSource.Create(frame.PixelWidth, frame.PixelHeight, 96, 96, PixelFormats.Pbgra32, null, drawn, stride);
            image.Freeze();
            return image;
        }
        catch
        {
            return Maybe<ImageSource>.None;
        }
    }

    ImageSource Tile(Bookmark bookmark)
    {
        var host = bookmark.Kind == BookmarkKind.Link && Uri.TryCreate(bookmark.Target, UriKind.Absolute, out var link)
            ? link.Host
            : bookmark.Target;
        var (letter, hue) = LetterTile.Of(bookmark.Name, host);
        if (!tiles.TryGetValue((letter, hue), out var tile))
        {
            tiles[(letter, hue)] = tile = DrawTile(letter, hue);
            // Two tiles with the same letter on the same fill ARE the same picture, so they share one key.
            pictureKeys[tile] = $"tile:{letter}:{hue:F1}";
        }
        return tile;
    }

    // The key of the picture a chip draws NOW, for the ordinal band (FloatingBar.ChipOrdinals): the pixel fingerprint the
    // windows' band groups by (IconCache.Fingerprint, see IconCache.ArtworkKeyOf for why pixels and nothing cheaper) for
    // an icon, the letter and fill for a letter tile. Kept per picture, so a rebuild hashes nothing it hashed before. A
    // picture whose pixels cannot be read answers null and is in no family. UI thread only, like For.
    internal string? ArtworkKeyOf(Bookmark bookmark, Action arrived)
    {
        var picture = For(bookmark, arrived);
        if (pictureKeys.TryGetValue(picture, out var known)) return known;
        var key = picture is BitmapSource bitmap ? IconCache.Fingerprint(bitmap) : null;
        pictureKeys[picture] = key;
        return key;
    }

    // Picture -> key, by reference: the caches above hand out one frozen instance per picture.
    readonly Dictionary<ImageSource, string?> pictureKeys = new(ReferenceEqualityComparer.Instance);

    // A 32-unit rounded square in the host's colour with the letter in white, as a vector image so it is sharp at
    // every icon size and screen scale.
    static ImageSource DrawTile(char letter, double hue)
    {
        var text = new FormattedText(letter.ToString(), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal), 20, Brushes.White, 1.0);
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(new SolidColorBrush(FromHsl(hue, 0.45, 0.42)), null,
            new RectangleGeometry(new Rect(0, 0, 32, 32), 6, 6)));
        drawing.Children.Add(new GeometryDrawing(Brushes.White, null,
            text.BuildGeometry(new Point((32 - text.Width) / 2, (32 - text.Height) / 2))));
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }

    // The standard HSL to RGB conversion; hue in degrees, saturation and lightness 0 to 1.
    static Color FromHsl(double hue, double saturation, double lightness)
    {
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var sector = hue / 60;
        var second = chroma * (1 - Math.Abs(sector % 2 - 1));
        var (r, g, b) = sector switch
        {
            < 1 => (chroma, second, 0.0),
            < 2 => (second, chroma, 0.0),
            < 3 => (0.0, chroma, second),
            < 4 => (0.0, second, chroma),
            < 5 => (second, 0.0, chroma),
            _ => (chroma, 0.0, second),
        };
        var lift = lightness - chroma / 2;
        static byte Byte(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
        return Color.FromRgb(Byte(r + lift), Byte(g + lift), Byte(b + lift));
    }
}
