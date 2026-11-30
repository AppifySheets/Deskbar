using System.Windows;
using System.Windows.Controls;
using CSharpFunctionalExtensions;

namespace Deskbar.App;

// A TASK FROM THE WINDOW ON SCREEN, THE BAR'S HALF (Deskbar task 494d34ee; Petre: "add a task from the window open on the
// screen as a separate button near the urgent/important buttons, to start immediately in the current workspace").
//
// A camera glyph in the add row, right after the important and urgent toggles and before the play glyph. One press:
//   1. the window Petre was working in is the one the add box hands the keyboard back to (BeginTyping notes it at the
//      press: the window in front, or the last outside window on this desktop when the press made the bar the front);
//   2. WindowShot takes its picture and the line naming it;
//   3. the box's note is added exactly as the play button adds it (CommitTaskNote with startClaude), with the picture
//      after any pasted ones and the line under any typed lines. Nothing typed makes it a "Picture" task, which the
//      session renames once it has read it (task a662f8c3);
//   4. Claude starts on it in the background with its task window opened without the keyboard (tasks 7b17a573, 2d3ccb8d), in the workspace the chip
//      says, which is the workspace in front unless Petre picked another for this note.
// No window to take (an empty desktop, only the taskbar, a minimised window) is refused in words, through the bar's own
// refusal (Report), and nothing is added: the box keeps what it held.
//
// Shown only while the play button is (PaintTaskChips): it starts Claude, so it needs what that button needs. Unfocusable
// like every task button, so the press never takes the keyboard from the box.
public partial class FloatingBar
{
    internal const string AddFromWindowText = "Add from this window and start Claude";

    // The camera glyph, Segoe's "Camera" (U+E722), in both icon fonts IconFont names.
    const string AddFromWindowGlyph = "";

    Button? taskAddFromWindow;

    /// <summary>For the tests: the add row's camera button.</summary>
    internal Button? TaskAddFromWindowButton => taskAddFromWindow;

    /// <summary>
    /// How the camera takes a window's picture. WindowShot.Of in the app; a seam so the tests never capture a real window.
    /// </summary>
    internal Func<nint, Result<WindowShot.Shot>> ShootWindow { get; init; } = WindowShot.Of;

    /// <summary>
    /// The last window outside Deskbar that had the foreground, while it still exists and is on the desktop in front; 0
    /// otherwise. The tasks panel's camera asks for it (App wires it), since a click in the panel makes the panel the
    /// window in front and the window Petre was in is only known to the bar's foreground hook (languageTarget).
    /// </summary>
    internal nint WindowBeforeDeskbar =>
        languageTarget != 0 && !IsOwnWindow(languageTarget) && WindowAlive(languageTarget) && OnCurrentDesktop(languageTarget)
            ? languageTarget
            : 0;

    Button AddFromWindowButton()
    {
        var glyph = new TextBlock
        {
            Text = AddFromWindowGlyph,
            FontFamily = IconFont,
            FontSize = Text(8.5),
            Foreground = TaskDimInk,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 1, 2, 1),
        };
        // The second press of a double-click is dropped (DoubleClickIgnored): the first has already added the task and
        // emptied the box, and without the guard the second would take a new picture and start a second session.
        var button = TaskButton(AddFromWindowText, glyph, AddFromWindowInFront,
            "Add from this window: takes a picture of the window you were in, adds it as a task and starts Claude on it",
            ignoredWhen: DoubleClickIgnored);
        button.Visibility = Visibility.Collapsed;
        return button;
    }

    // The press. BeginTyping first when the box is idle, as the play button does, so the window noted is the one in front
    // NOW; the box's draft, if any, goes with the picture.
    void AddFromWindowInFront()
    {
        if (taskService is null || taskAddBox is null) return;
        if (!taskTyping) BeginTyping();
        // The window noted when the box opened, while it still exists and is on the desktop in front: Petre may have
        // switched desktops since he started typing, and a picture of a window left behind (PrintWindow renders a cloaked
        // one) would be filed in the workspace in front (review of task 494d34ee). Failing that, the last outside window.
        var noted = taskReturnTo;
        var window = noted != 0 && WindowAlive(noted) && OnCurrentDesktop(noted) ? noted : WindowBeforeDeskbar;
        var shot = ShootWindow(window);
        ClickTrace.Write(shot.IsSuccess
            ? $"task list: picture of 0x{window:X} for a new task"
            : $"task list: no picture of 0x{window:X}: {shot.Error}");
        if (shot.IsSuccess)
        {
            CommitTaskNote(startClaude: true, shot: shot.Value);
            return;
        }
        // Refused: said first, in a modal box owned by the bar. That box takes the foreground, so the bar's OnDeactivated
        // ends typing (EndTyping with clear false) and forgets the window to hand the keyboard back to. So it is kept
        // here and put back afterwards (review of task 494d34ee): an empty box goes back to idle and hands the keyboard to
        // that window, so the refusal leaves things as they were; a draft (text, pictures or a subtask's parent) keeps the
        // box open with the keyboard, and Enter later still hands it back to where Petre was.
        Report(Result.Failure(shot.Error));
        if (taskAddBox.Text.Length > 0 || taskAddImages.Count > 0 || taskAddParent.HasValue)
        {
            BeginTyping();
            taskReturnTo = noted;
        }
        else
        {
            taskReturnTo = noted;
            EndTyping(clear: true);
        }
    }
}
