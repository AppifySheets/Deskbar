using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Deskbar.App;

// ATTACHING FILES TO A COMMENT in a task's own window (Deskbar-reports #11), the same as the tasks panel's comment box
// (TasksWindow.Files.cs has the design): a drop of files, Ctrl+V after a copy in Explorer, or the paperclip at the left of
// the box. Pictures stay pictures (copied, thumbnails); every other file and folder waits as a chip under the box and is
// posted as a line with its full path (TaskFiles.Join), nothing copied.
public partial class TaskDetailWindow
{
    readonly List<string> commentFiles = [];

    /// <summary>For the tests: the files waiting in the comment box, as full paths.</summary>
    internal IReadOnlyList<string> CommentFilesWaiting => commentFiles;

    /// <summary>
    /// A paste or drop on the comment box, or the paperclip's pick: pictures wait as pictures, other files and folders as
    /// chips. True when anything was taken; false for text alone, so the box pastes it as usual.
    /// </summary>
    internal bool AttachIntoComment(IDataObject data)
    {
        var others = TaskFileChip.Attachable(data);
        // The same file twice is one attachment.
        commentFiles.AddRange(others.Where(path => !commentFiles.Contains(path, StringComparer.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase));
        if (others.Count > 0) RefreshCommentFiles();
        return PasteIntoComment(data) || others.Count > 0;
    }

    // Called by the constructor: the paperclip in the box's left column, and drops and pastes of files on the box.
    void WireAttachments()
    {
        var clip = Flat(TaskFileChip.PaperclipFace(DimInk), TasksWindow.AttachName, PickCommentFiles, new Thickness(0),
            tip: "Attach files (or drop them here)");
        clip.Background = Brushes.Transparent;
        AttachHost.Content = clip;
        PicturePaste.Take(CommentBox, AttachIntoComment, TaskFileChip.HoldsAttachments);
    }

    void PickCommentFiles()
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Title = "Attach files", Multiselect = true, CheckFileExists = true };
        if (picker.ShowDialog(this) != true || picker.FileNames.Length == 0) return;
        AttachIntoComment(new DataObject(DataFormats.FileDrop, picker.FileNames));
        CommentBox.Focus();
    }

    void RefreshCommentFiles()
    {
        CommentFiles.Children.Clear();
        commentFiles.Select((path, i) => TaskFileChip.Waiting(path, () =>
        {
            commentFiles.RemoveAt(i);
            RefreshCommentFiles();
        })).ToList().ForEach(chip => CommentFiles.Children.Add(chip));
        CommentFiles.Visibility = commentFiles.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void ClearCommentFiles()
    {
        commentFiles.Clear();
        RefreshCommentFiles();
    }
}
