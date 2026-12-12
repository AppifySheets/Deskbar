using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// ATTACHING FILES TO A COMMENT (Deskbar-reports #11, "I want to be able to add documents from my computer"). The user
// picked the mockup's variant A, a paperclip at the left inside the comment box, and asked for both ways in: "support
// drag and dropping and choosing".
//
// Three ways a file gets attached, all ending in AttachFrom:
//   - a drop of files from Explorer on the comment box,
//   - Ctrl+V after copying files in Explorer (ClipboardWait hands the paste to the box's taker),
//   - the paperclip, which opens Windows' file picker (several files at once allowed).
//
// A picture among them (a PNG, a JPEG, anything ReportImages reads) stays a picture, as before this change: copied under
// task-images and shown as a thumbnail (TasksWindow.Images.cs). Every other file, and a folder, is attached BY ITS PATH
// (the user: "those files are only paths, because they're locally stored"), so nothing is copied and nothing is
// limited in size. A path on a share is refused (TaskFiles.IsOurs, which has why). Waiting files are chips in the row
// under the box, before the waiting pictures, each with an x. They are the window's, keyed by task like the text drafts,
// so a redraw mid-draft keeps them; Post joins them after the text (TaskFiles.Join) and the pictures' lines after them.
//
// The waiting row sits UNDER the box rather than above it as the mockup drew it: the page's Claude button keys on the
// box's rounded field being the first part of the comment box's stack (TasksWindow.DockedBox.cs, WithClaudeButton),
// and the waiting pictures are already under it, so files and pictures waiting to go are in one place.
public partial class TasksWindow
{
    /// <summary>The automation name of a comment box's paperclip, for the tests.</summary>
    internal const string AttachName = "Attach files";

    readonly Dictionary<Guid, List<string>> pendingFiles = [];
    readonly Dictionary<Guid, Panel> pendingFileRows = [];

    /// <summary>For the tests: the files waiting in a task's comment box, as full paths.</summary>
    internal IReadOnlyList<string> PendingFiles(Guid id) => pendingFiles.GetValueOrDefault(id) ?? [];

    /// <summary>
    /// A paste or drop on a task's comment box, or the paperclip's pick: pictures join the waiting pictures, other files and
    /// folders the waiting files. True when anything was taken; false for text alone, so the box pastes it as usual.
    /// </summary>
    internal bool AttachFrom(Guid id, IDataObject data)
    {
        // Not a file list (text, or a bitmap such as a screenshot): the picture paste, as before.
        if (TaskFileChip.FromFiles(data) is not { HasValue: true } intake) return PasteImages(id, data);
        var others = intake.Value.ByPath;
        if (others.Count > 0)
        {
            if (!pendingFiles.TryGetValue(id, out var list)) pendingFiles[id] = list = [];
            // The same file twice is one attachment.
            list.AddRange(others.Where(path => !list.Contains(path, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase));
            RefreshPendingFiles(id);
        }
        if (intake.Value.Pictures.Count > 0)
        {
            if (!pendingImages.TryGetValue(id, out var pictures)) pendingImages[id] = pictures = [];
            pictures.AddRange(intake.Value.Pictures);
            RefreshPending(id);
        }
        return intake.Value.Any;
    }

    // The row of waiting files under a comment box, kept so an attach can redraw it without redrawing the window.
    Panel PendingFileRow(Guid id)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        pendingFileRows[id] = row;
        RefreshPendingFiles(id);
        return row;
    }

    void RefreshPendingFiles(Guid id)
    {
        if (!pendingFileRows.TryGetValue(id, out var row)) return;
        var files = PendingFiles(id);
        row.Children.Clear();
        files.Select((path, i) => TaskFileChip.Waiting(path, () =>
        {
            pendingFiles[id].RemoveAt(i);
            RefreshPendingFiles(id);
        })).ToList().ForEach(chip => row.Children.Add(chip));
        row.Visibility = files.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    // The files posted with a comment: gone from the box.
    void PostedFiles(Guid id)
    {
        pendingFiles.Remove(id);
        RefreshPendingFiles(id);
    }

    // THE PAPERCLIP (variant A of the mockup): a round, quiet button at the left end inside the comment box, so attach and
    // send sit at opposite ends and a click meant for one never lands on the other. It opens Windows' own file picker,
    // which takes several files at once; what is picked goes through AttachFrom as a drop would, so a picked picture is a
    // picture too. Not focusable, like send, so the box keeps the keyboard; the picker gives it back when it closes.
    Button Paperclip(Guid id)
    {
        var clip = Flat(TaskFileChip.PaperclipFace(DimInk), AttachName, () => PickFiles(id), new Thickness(0));
        clip.Background = Brushes.Transparent;
        clip.ToolTip = "Attach files (or drop them here)";
        clip.VerticalAlignment = VerticalAlignment.Bottom;
        clip.Margin = new Thickness(0, 0, 4, 0);
        AutomationProperties.SetHelpText(clip, "Opens the file picker. Pictures attach as pictures, other files by their path.");
        return clip;
    }

    void PickFiles(Guid id)
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Title = "Attach files", Multiselect = true, CheckFileExists = true };
        if (picker.ShowDialog(this) != true || picker.FileNames.Length == 0) return;
        AttachFrom(id, new DataObject(DataFormats.FileDrop, picker.FileNames));
        if (commentBoxes.TryGetValue(id, out var box)) box.Focus();
    }
}
