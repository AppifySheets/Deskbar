using System.Windows;
using System.Windows.Controls;
using CSharpFunctionalExtensions;

namespace Deskbar.App;

// CTRL+V AND DROPS OF PICTURES ON A TEXT BOX, shared by every box that takes pictures: the tasks panel's comment boxes,
// its description editor (TasksWindow.Images.cs), the new-task window (AddTaskWindow), and the bar's own add box
// (FloatingBar.TaskPictures.cs).
// Design: docs/superpowers/specs/2026-11-24-task-images-design.md, PR 1.
//
// Take(box, take) wires both halves to one `take`, which answers whether the paste or drop held pictures. One that held
// none (text alone) is left to the box, so Ctrl+V of words pastes them as it always did.
static class PicturePaste
{
    /// <summary>Ctrl+V (or Shift+Insert) and drops of pictures on <paramref name="box"/> go to <paramref name="take"/>.</summary>
    /// <remarks>The keys are read by ClipboardWait's handler for every text box, which waits out a clipboard another
    /// program holds open (Deskbar-reports #21) and then hands a paste of pictures to <paramref name="take"/>.
    /// <paramref name="holds"/> says whether a drag over the box would bring anything <paramref name="take"/> wants,
    /// for the drag's cursor; pictures alone (TaskImageFiles.HoldsPictures) when not given. A comment box also takes other
    /// files (TasksWindow.Files.cs) and hands its own.</remarks>
    public static void Take(TextBox box, Func<IDataObject, bool> take, Func<IDataObject, bool>? holds = null)
    {
        ClipboardWait.TakePictures(box, take);
        AcceptDrops(box, take, holds ?? TaskImageFiles.HoldsPictures);
    }

    /// <summary>
    /// The pictures read from a paste: the ones that could be read go to <paramref name="take"/>; one that could not is
    /// traced, not shown as an error, since the rest of the paste still counts. True whenever the paste held pictures at all.
    /// </summary>
    public static bool Took(IReadOnlyList<Result<TaskImageFiles.Pending>> read, Action<IReadOnlyList<TaskImageFiles.Pending>> take)
    {
        if (read.Count == 0) return false;
        read.Where(r => r.IsFailure).ToList().ForEach(r => ClickTrace.Write($"pictures: a picture was not taken: {r.Error}"));
        var good = read.Where(r => r.IsSuccess).Select(r => r.Value).ToArray();
        if (good.Length > 0) take(good);
        return true;
    }

    // A drop of pictures (or of whatever `holds` admits) on a box takes them; anything else (text) is left to the box.
    // Preview events, because a text box handles drops itself and would refuse files.
    static void AcceptDrops(TextBox box, Func<IDataObject, bool> take, Func<IDataObject, bool> holds)
    {
        box.AllowDrop = true;
        box.PreviewDragOver += (_, e) =>
        {
            if (!holds(e.Data)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        };
        box.PreviewDrop += (_, e) =>
        {
            if (holds(e.Data)) e.Handled = take(e.Data);
        };
    }
}
