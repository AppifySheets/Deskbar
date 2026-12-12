using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// FILES ATTACHED TO A COMMENT, drawn as chips (Deskbar-reports #11; the format and the rules are TaskFiles', in Core).
//
// A chip is the file's name over its type and size ("PDF, 412 KB"), behind a small document picture tinted by kind, in
// a rounded frame. Two flavours:
//
//   Waiting   in the row above a comment box, before the comment is posted, with an x that takes the file out again.
//             Not focusable, so a click on it never takes the keyboard from the box.
//   Posted    in a comment's bubble, after its text and before its pictures. A click opens the file the way
//             TaskFiles.Plan says (the user's own: in its own program, unless the shell would run it; anyone else's:
//             by FileLink's stricter rules). Right-click offers Open, Show in folder and Copy path.
//
// The size and whether the file is still there are read from the disk when the chip is drawn. Attachments are paths on a
// drive of this machine only (TaskFiles.IsOurs refuses shares), so this is a local metadata read, and a file that has
// gone since the comment was posted shows "Not found", dimmed, rather than failing. Nothing is cached: a file put back
// shows again on the next redraw.
static class TaskFileChip
{
    /// <summary>The Tag of a posted chip, for the tests.</summary>
    internal const string ChipTag = "task-file";

    /// <summary>The Tag of a waiting chip's x, for the tests.</summary>
    internal const string RemoveTag = "task-file-remove";

    static readonly Brush Ink = Frozen(Color.FromRgb(0xE6, 0xE6, 0xE6));
    static readonly Brush DimInk = Frozen(Color.FromRgb(0xA4, 0xA9, 0xB3));
    static readonly Brush Edge = Frozen(Color.FromRgb(0x36, 0x3B, 0x45));
    static readonly Brush Fill = Frozen(Color.FromRgb(0x1B, 0x1F, 0x27));

    // The document's outline with its folded corner, and a folder, both in a 16 x 16 box.
    static readonly Geometry DocumentShape = Frozen(Geometry.Parse("M 4,1.75 L 9.25,1.75 L 12.5,5 L 12.5,14.25 L 4,14.25 Z M 9.25,1.75 L 9.25,5 L 12.5,5"));
    static readonly Geometry FolderShape = Frozen(Geometry.Parse("M 1.75,3.5 L 6,3.5 L 7.5,5 L 14.25,5 L 14.25,13 L 1.75,13 Z"));

    /// <summary>
    /// The files of a paste or a drop that attach BY PATH: every file and folder on a drive of this machine that is not a
    /// picture (a picture is copied and shown as one, TaskImageFiles). Empty for text, a bitmap, or files on a share.
    /// </summary>
    public static IReadOnlyList<string> Attachable(IDataObject data) =>
        FilesIn(data).Where(path => !ReportImages.LooksLikeImage(path) && TaskFiles.IsOurs(path)).ToArray();

    /// <summary>Whether a drag over a comment box brings anything it takes: files on a drive of this machine, or pictures.</summary>
    public static bool HoldsAttachments(IDataObject data) =>
        FilesIn(data) is { Count: > 0 } files
            ? files.Any(path => ReportImages.LooksLikeImage(path) || TaskFiles.IsOurs(path))
            : TaskImageFiles.HoldsPictures(data);

    // The file list of a paste or a drop, or none. Read defensively: a data object goes back to OLE and can throw (an RDP
    // clipboard, a source that fails), and a throw on the UI thread would restart the app (TaskImageFiles.FromData).
    static IReadOnlyList<string> FilesIn(IDataObject data) =>
        Result.Try(() => data.GetDataPresent(DataFormats.FileDrop) && data.GetData(DataFormats.FileDrop) is string[] files ? files : [])
            .GetValueOrDefault([]);

    /// <summary>The row of a comment's attached files, or null when it has none. <paramref name="own"/>: the user wrote it.</summary>
    public static FrameworkElement? Row(IReadOnlyList<string> files, bool own)
    {
        if (files.Count == 0) return null;
        var row = new WrapPanel { Margin = new Thickness(0, 2, 0, 4) };
        files.Select(path => (UIElement)Posted(path, own)).ToList().ForEach(chip => row.Children.Add(chip));
        return row;
    }

    /// <summary>A file waiting above a comment box, with an x calling <paramref name="remove"/>.</summary>
    public static FrameworkElement Waiting(string path, Action remove)
    {
        var cross = new Button
        {
            Tag = RemoveTag,
            Content = new TextBlock { Text = "✕", Foreground = DimInk, FontSize = 9 },
            Template = BareTemplate,
            Padding = new Thickness(0),
            Margin = new Thickness(8, 0, 0, 0),
            Width = 18,
            Height = 18,
            Focusable = false,
            Cursor = Cursors.Hand,
            ToolTip = "Take this file out",
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(cross, "Remove file");
        cross.Click += (_, e) =>
        {
            e.Handled = true;
            remove();
        };
        var face = Face(path);
        face.Children.Add(cross);
        return Frame(face, path);
    }

    /// <summary>
    /// What a click on an attached file does, by TaskFiles.Plan. A refusal (no program for the type) is traced, never
    /// thrown: a click in a comment must not take the app down.
    /// </summary>
    public static void Open(string path, bool own)
    {
        var (action, target) = TaskFiles.Plan(path, own, File.Exists, Directory.Exists);
        if (action == FileLinkAction.Nothing) ClickTrace.Write($"tasks window: nothing to open at {path}");
        else Start(action switch
        {
            FileLinkAction.Open => new System.Diagnostics.ProcessStartInfo(target) { UseShellExecute = true },
            FileLinkAction.Reveal => new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{target}\""),
            _ => new System.Diagnostics.ProcessStartInfo("explorer.exe", $"\"{target}\""),
        }, target);
    }

    // "Show in folder": the file selected in Explorer, or, when it has gone, the nearest folder above it that is there.
    // The path is quoted for Explorer, and TaskFiles.IsOurs refuses a path holding a quote.
    static void Reveal(string path)
    {
        if (File.Exists(path) || Directory.Exists(path)) Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\""), path);
        else Open(path, own: false);
    }

    static Button Posted(string path, bool own)
    {
        var button = new Button
        {
            Tag = ChipTag,
            Content = Frame(Face(path), path),
            Template = BareTemplate,
            Padding = new Thickness(0),
            Focusable = false,
            Cursor = Cursors.Hand,
        };
        AutomationProperties.SetName(button, $"Open {TaskFiles.NameOf(path)}");
        button.Click += (_, e) =>
        {
            e.Handled = true;
            Open(path, own);
        };
        // The menu is made on the right-click, not with the chip: a thread is drawn again on every refresh, and nearly
        // no chip is ever right-clicked (MarkdownBlocks' "Copy link" menu has the same reasoning).
        button.MouseRightButtonUp += (_, e) =>
        {
            e.Handled = true;
            var menu = OwnMenus.AtPointer();
            menu.Items.Add(Item("Open", TaskMenuIcons.OpenInWindow, () => Open(path, own)));
            menu.Items.Add(Item("Show in folder", TaskMenuIcons.MoveTo, () => Reveal(path)));
            menu.Items.Add(Item("Copy path", TaskMenuIcons.CopyLink, () => Result.Try(() => Clipboard.SetText(path))
                .TapError(error => ClickTrace.Write($"tasks window: the path could not be copied: {error}"))));
            menu.IsOpen = true;
        };
        return button;
    }

    static MenuItem Item(string header, string glyph, Action click)
    {
        var item = new MenuItem { Header = header }.WithIcon(glyph);
        item.Click += (_, _) => click();
        return item;
    }

    // The chip's content: the picture, then the name over "TYPE, size" (or "Not found").
    static StackPanel Face(string path)
    {
        var folder = Result.Try(() => Directory.Exists(path)).GetValueOrDefault(false);
        var size = folder ? Maybe<long>.None : Result.Try(() => new FileInfo(path)).Map(info => info.Exists ? Maybe.From(info.Length) : Maybe<long>.None).GetValueOrDefault(Maybe<long>.None);
        var missing = !folder && size.HasNoValue;
        var kind = TaskFiles.KindOf(path, folder);
        var detail = missing ? "Not found" : size.HasValue ? $"{kind}, {TaskFiles.SizeOf(size.Value)}" : kind;
        var face = new StackPanel { Orientation = Orientation.Horizontal, Opacity = missing ? 0.6 : 1 };
        face.Children.Add(new System.Windows.Shapes.Path
        {
            Data = folder ? FolderShape : DocumentShape,
            Stroke = Frozen(TintOf(path, folder)),
            StrokeThickness = 1.3,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 16,
            Height = 16,
            Margin = new Thickness(0, 0, 7, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        face.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = TaskFiles.NameOf(path), Foreground = Ink, FontSize = 11.5, MaxWidth = 220, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = detail, Foreground = DimInk, FontSize = 10 },
            },
        });
        return face;
    }

    // The rounded frame around a chip, with the full path as its hover text.
    static Border Frame(UIElement face, string path) => new()
    {
        Margin = new Thickness(0, 0, 6, 4),
        Padding = new Thickness(8, 4, 8, 4),
        CornerRadius = new CornerRadius(7),
        BorderBrush = Edge,
        BorderThickness = new Thickness(1),
        Background = Fill,
        Child = face,
        ToolTip = path,
    };

    // The picture's tint says the kind at a glance: red for a PDF, blue for a text document, green for a sheet, orange for
    // slides, sand for an archive or a folder, grey for anything else.
    static Color TintOf(string path, bool folder) =>
        folder ? Color.FromRgb(0xE4, 0xC3, 0x5F)
        : Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".pdf" => Color.FromRgb(0xE4, 0x6B, 0x5F),
            ".doc" or ".docx" or ".rtf" or ".odt" or ".txt" or ".md" => Color.FromRgb(0x5F, 0xA8, 0xE4),
            ".xls" or ".xlsx" or ".xlsm" or ".csv" or ".ods" => Color.FromRgb(0x5F, 0xBF, 0x7F),
            ".ppt" or ".pptx" or ".odp" => Color.FromRgb(0xE4, 0x93, 0x5F),
            ".zip" or ".7z" or ".rar" or ".tar" or ".gz" => Color.FromRgb(0xC9, 0xA7, 0x5F),
            _ => Color.FromRgb(0xA9, 0xAD, 0xB8),
        };

    static void Start(System.Diagnostics.ProcessStartInfo start, string what)
    {
        try
        {
            System.Diagnostics.Process.Start(start)?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ClickTrace.Write($"tasks window: could not open {what}: {e.Message}");
        }
    }

    /// <summary>
    /// The paperclip's face for a comment box's attach button: its strokes in <paramref name="ink"/>, in a 22 DIP circle,
    /// the size of the panel's send disc, so the two ends of the box match.
    /// </summary>
    public static UIElement PaperclipFace(Brush ink) => new Border
    {
        Width = 22,
        Height = 22,
        CornerRadius = new CornerRadius(11),
        Background = Brushes.Transparent,
        Child = new System.Windows.Shapes.Path
        {
            Data = PaperclipShape,
            Stroke = ink,
            StrokeThickness = 1.3,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Width = 16,
            Height = 16,
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    // A paperclip drawn as one stroke of arcs in a 16 x 16 box.
    static readonly Geometry PaperclipShape = Frozen(Geometry.Parse(
        "M 10.5,4.5 L 5.4,9.6 A 1.4,1.4 0 0 0 7.4,11.6 L 12.7,6.3 A 2.8,2.8 0 0 0 8.7,2.3 L 3.3,7.7 A 4.2,4.2 0 0 0 9.3,13.7 L 13.5,9.5"));

    // A button with no chrome of its own: the chip's frame is the whole look.
    static readonly ControlTemplate BareTemplate = MakeBareTemplate();

    static ControlTemplate MakeBareTemplate()
    {
        var template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        template.Seal();
        return template;
    }

    static Brush Frozen(Color colour)
    {
        var brush = new SolidColorBrush(colour);
        brush.Freeze();
        return brush;
    }

    static Geometry Frozen(Geometry geometry)
    {
        geometry.Freeze();
        return geometry;
    }
}
