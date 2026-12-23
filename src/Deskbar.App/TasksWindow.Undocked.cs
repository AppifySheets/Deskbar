using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Deskbar.Core.Persistence;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// AN ASSISTANT'S PAGE IN A WINDOW OF ITS OWN (Deskbar task 1aae707f: "make it possible to undock the iam.ge and other
// assistants so i can open multiple assistants as well"). The docked panel (ManagerOnly, TasksWindow.ManagerPage.cs) shows
// one project's assistant at a time. An undocked one is the same page in an ordinary window: a title bar, resizable, on the
// taskbar and in Alt+Tab, not topmost and not pinned, one per assistant. TasksBoard.Assistants.cs opens, places and
// remembers them; this file is what makes the window ordinary, and the unsent message that moves along with the page.
//
// It is the ManagerOnly window with Undocked set, so everything the docked page draws and answers is the same. The
// differences: Windows' own × closes it, so the page draws none and has a Dock button in that place; there is no "Make
// room" box and no width grip; and Esc does not close it, as it does not close a task's own window.
public partial class TasksWindow
{
    readonly bool undocked;

    /// <summary>
    /// An undocked assistant's window (set together with ManagerOnly). The panel's frame from the XAML (no title bar,
    /// topmost, off the taskbar) gives way to an ordinary window's before the handle is made.
    /// </summary>
    internal bool Undocked
    {
        get => undocked;
        init
        {
            undocked = value;
            if (!value) return;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanResize;
            ShowInTaskbar = true;
            Topmost = false;
            Grip.Visibility = Visibility.Collapsed;
            // The dock's default width, and a height a chat reads well at; the first undock opens at it.
            Width = ManagerDockLayout.DefaultWidth;
            Height = 820;
            MinWidth = ManagerDockLayout.MinWidth;
            MinHeight = 360;
            StateChanged += (_, _) => PlaceChanged?.Invoke();
        }
    }

    /// <summary>An undocked window was moved, resized, minimized or restored (TasksBoard saves its place).</summary>
    internal Action? PlaceChanged { get; set; }

    /// <summary>An undocked window has closed, by the user or by the board (TasksBoard lets go of it).</summary>
    internal Action? Leaving { get; set; }

    // Where the first show puts it (ShowAt), read as the handle is made.
    TaskWindowState? placeToApply;
    int offsetToApply;
    bool minimizedToApply;

    /// <summary>The undocked window's handle once it is made, 0 before.</summary>
    internal nint UndockedHandle { get; private set; }

    internal nint EnsureHandle() => new WindowInteropHelper(this).EnsureHandle();

    internal (TaskWindowState Place, bool Minimized)? Place() => OrdinaryWindow.PlaceOf(new WindowInteropHelper(this).Handle);

    /// <summary>
    /// The first show of an undocked window, at a saved place moved by <paramref name="offset"/> device pixels, or centred
    /// when there is none. Without <paramref name="activate"/> (a start reopening it) the keyboard stays where it is.
    /// </summary>
    internal void ShowAt(TaskWindowState? place, int offset, bool activate, bool minimized)
    {
        placeToApply = place;
        offsetToApply = offset;
        // Only quietly: WPF then shows it minimized without activating it.
        minimizedToApply = minimized && !activate;
        ShowActivated = activate;
        WindowStartupLocation = place is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.Manual;
        Show();
    }

    // The handle exists and the window is not shown yet, the one moment WPF lets a placement stand (the constructor's
    // SourceInitialized calls this in place of making it a tool window).
    void MadeUndocked(nint hwnd)
    {
        UndockedHandle = hwnd;
        OrdinaryWindow.Made(hwnd);
        HwndSource.FromHwnd(hwnd)?.AddHook(UndockedHook);
        if (placeToApply is { } place)
        {
            OrdinaryWindow.PutAt(hwnd, place, offsetToApply);
            // Not on a quiet show: Windows cannot show a maximized window without activating it (TaskDetailWindow has why).
            if (place.Maximized && offsetToApply == 0 && ShowActivated) WindowState = WindowState.Maximized;
        }
        if (minimizedToApply) WindowState = WindowState.Minimized;
    }

    nint UndockedHook(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message == OrdinaryWindow.WmExitSizeMove) PlaceChanged?.Invoke();
        return 0;
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        // The app-wide store of page runs would otherwise keep every closed window alive.
        pageRunsStarted.Dispose();
        pageRunsWatch.Dispose();
        if (!Undocked) return;
        OrdinaryWindow.Gone(UndockedHandle);
        Leaving?.Invoke();
    }

    // --- the unsent message ----------------------------------------------------------------------------------------------

    /// <summary>What waits unsent in a box: its words, and the pictures and files under it.</summary>
    internal sealed record Draft(string Text, IReadOnlyList<TaskImageFiles.Pending> Images, IReadOnlyList<string> Files)
    {
        internal static readonly Draft Empty = new("", [], []);
        internal bool Any => Text.Length > 0 || Images.Count > 0 || Files.Count > 0;
    }

    /// <summary>
    /// Whether the box has a voice note that is being made or not placed yet. It lives with the box's microphone and cannot
    /// move to another window, so the page stays where it is until the note is sent or thrown away.
    /// </summary>
    internal bool HoldsVoiceNote(Guid id) =>
        CommentVoice(id) is { } voice && (voice.Busy || voice.WordsWaiting || voice.Pending.Count > 0);

    /// <summary>Takes what waits in a box out of this window, leaving the box empty.</summary>
    internal Draft TakeDraft(Guid id)
    {
        var draft = new Draft(CommentDraft(id), [.. PendingImages(id)], [.. PendingFiles(id)]);
        GiveDraft(id, Draft.Empty);
        return draft;
    }

    /// <summary>Makes a box hold this draft and nothing else, the box on screen now included.</summary>
    internal void GiveDraft(Guid id, Draft draft)
    {
        if (draft.Text.Length == 0) drafts.Remove(id);
        else drafts[id] = draft.Text;
        if (draft.Images.Count == 0) pendingImages.Remove(id);
        else pendingImages[id] = [.. draft.Images];
        if (draft.Files.Count == 0) pendingFiles.Remove(id);
        else pendingFiles[id] = [.. draft.Files];
        if (commentBoxes.TryGetValue(id, out var box) && box.Text != draft.Text) box.Text = draft.Text;
        RefreshPending(id);
        RefreshPendingFiles(id);
    }
}
