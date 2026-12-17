using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Deskbar.App;

// A PRESS NEVER SCROLLS THE TASK UNDER THE POINTER (Deskbar task 929c1ed3, Petre: "some clicks on the inbox items and
// links inside tasks are missed; sometimes a click in a task scrolls the task instead of opening the link").
//
// WPF scrolls an element into view when it takes the keyboard: FrameworkElement.OnGotFocus calls BringIntoView() with no
// rectangle, which asks every ScrollViewer around it to show the WHOLE element. Two things in a task take the keyboard on
// a plain press:
//   * a message's read-only RichTextBox (it is Focusable, so its text can be selected and copied), on a press on its text;
//   * a ScrollViewer nested in the page or the List (a capped thread, a long code block), on a press on its background:
//     ScrollViewer.OnMouseLeftButtonDown focuses itself.
// When that element is only partly on show (a long message whose top is above the view, a thread cut at the bottom), the
// page jumps by up to a screen on the press. Measured on a hidden desktop (PressKeepsPlaceTests): a focus of a read-only
// box whose first 100 DIP were on show moved a 300 DIP viewer by 200 DIP. A press right on a link does not do this (the
// link takes the press and the keyboard itself, and a focused link is not scrolled); a press on the text beside it, or one
// aimed at a link that had just moved, does, and the page then scrolls under the pointer where a link was expected to
// open. The other half of "the click scrolled the task" is the chat moving during a press (TasksWindow.Transcript.cs,
// ApplyTranscript, and Present's hold): a link whose message is drawn again before the release is gone, and so is its
// Click.
//
// So while the left button is down, a bring-into-view that such an element raises for ITSELF because it took the
// keyboard (no rectangle, the element focused) is marked handled before any ScrollViewer sees it. The pressed point is on
// show already, by definition. Everything else is left alone: a caret moved with the keyboard (it asks with a rectangle),
// code that scrolls a line into view (it is not the focused element, or no button is down), and every window that is not
// a task surface (Settings' lists keep the stock behaviour).
internal static class PressKeepsPlace
{
    /// <summary>Whether the left button is down; a seam, since a test cannot hold the real mouse button.</summary>
    internal static Func<bool> Pressing { get; set; } = () => Mouse.LeftButton == MouseButtonState.Pressed;

    /// <summary>Whether a window is a task surface (the tasks panel, a task's own window); a seam, so a test can host a
    /// bare viewer in a plain window.</summary>
    internal static Func<Window?, bool> TaskSurface { get; set; } = window => window is TasksWindow or TaskDetailWindow;

    static bool registered;

    /// <summary>Registers the class handlers once per process (TasksWindow's constructor calls it).</summary>
    internal static void Register()
    {
        if (registered) return;
        registered = true;
        EventManager.RegisterClassHandler(typeof(RichTextBox), FrameworkElement.RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(Keep));
        EventManager.RegisterClassHandler(typeof(ScrollViewer), FrameworkElement.RequestBringIntoViewEvent, new RequestBringIntoViewEventHandler(Keep));
    }

    static void Keep(object sender, RequestBringIntoViewEventArgs e)
    {
        if (Swallows(sender, e.TargetObject, e.TargetRect))
        {
            e.Handled = true;
            if (ClickTrace.On) ClickTrace.Write($"tasks window: a press kept the page from scrolling a {sender.GetType().Name} into view");
        }
    }

    // The rule, apart from the event so the tests can read it: the element's own request (not one from a link or a line
    // inside it, which bubbles through here too), with no rectangle, from the element holding the keyboard, while the button
    // is down, and only for a read-only box or a viewer, in a task surface.
    internal static bool Swallows(object sender, DependencyObject target, Rect rect) =>
        ReferenceEquals(sender, target)
        && rect.IsEmpty
        && sender is FrameworkElement { IsKeyboardFocused: true } element
        && element is not RichTextBox { IsReadOnly: false }
        && Pressing()
        && TaskSurface(Window.GetWindow(element));
}
