using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// ADDING A SUBTASK IN PLACE (task 0eb943d8; Petre, 2026-11-25: "when adding a subtask, a new textbox appears at the top of
// the bar; make it right there, at the add subtask button", then "and then make that same space open and show the
// subtask").
//
// "Add subtask" in an open thread, and "Add subtask…" on a line's menu, used to open the panel's add box at its top (gone
// since; the new-task window took its place) with the parent as a chip, far from where Petre clicked. Now the thread's "Add subtask" button opens a box right under
// the row of buttons it sits in at the thread's top (task 1c17b7d6), and leaves that row while the box is open (the menu
// opens the line's thread first, as "Related to…" does for its picker):
//
//   * Enter adds what is typed as a subtask (TasksBoard.AddSubtaskInThread): the first line is the title, the lines after
//     it the description (TaskNote.Split, as in the bar's add box); Shift+Enter starts a new line; pictures pasted or
//     dropped on the box go with it, as in the bar's add box. Under the line's task, or under its parent when the line is a subtask itself
//     (subtasks are one level deep), on the parent's workspace.
//   * Then the thread the box was in closes and the new subtask's own thread opens. A subtask is drawn right under its
//     parent, so it opens in the space the thread took: that is "that same space open and show the subtask". It is
//     picked, glows and is scrolled to, as every task just added is.
//   * Esc closes the box (TasksWindow.Escape, before it folds the thread). A refused add (an empty title) keeps the box
//     open with its text, and the problem line says why.
//
// The box survives a redraw the way the link picker does (TasksWindow.Links.cs): its text and pictures are kept here, and
// a box that had the keyboard gets it back with the caret where it was. A box whose thread is no longer drawn (the thread
// folded, the task gone) is closed, so it does not come back unasked the next time that thread opens.
public partial class TasksWindow
{
    /// <summary>The placeholder of the box in a thread.</summary>
    internal const string SubtaskBoxPlaceholder = "A subtask: Enter adds it, Esc closes";

    // The line whose thread shows the box, or null while no box is open.
    Guid? subtaskUnder;

    // What is typed and pasted into the box, kept across redraws.
    string subtaskTyped = "";
    readonly List<TaskImageFiles.Pending> subtaskImages = [];

    // The box and its row of pictures as last drawn, and whether the box takes the keyboard after the next draw (it was
    // just opened, or it had the keyboard when the draw began) and where its caret goes then.
    TextBox? subtaskBox;
    Panel? subtaskPictures;
    bool focusSubtaskBox;
    int subtaskCaret;

    /// <summary>For the tests: the open box in a thread, if any.</summary>
    internal TextBox? SubtaskBoxShown => subtaskBox;

    /// <summary>For the tests: the pictures waiting in the box in a thread.</summary>
    internal IReadOnlyList<TaskImageFiles.Pending> SubtaskBoxImages => subtaskImages;

    /// <summary>
    /// "Add subtask" in the thread of the line <paramref name="lineId"/>, or "Add subtask…" on its menu: the box opens where
    /// the button is, the thread opening first when it is closed (ShowTask), and takes the keyboard once drawn. Internal
    /// for the tests.
    /// </summary>
    internal void BeginSubtaskAdd(Guid lineId)
    {
        if (Actions?.SubtaskParent?.Invoke(lineId) is null) return;
        // THE THREAD OPENS FIRST, THE BOX AFTER (task d2851c5d; Petre, on "Add subtask…" in an Inbox line's menu: "add
        // subtask opens the session itself, instead of adding a new subtask"). The box used to be asked for before the
        // thread opened, trusting the open to draw it. In the Inbox the open is ShowTask, which draws the LIST once
        // before it opens the task's page (Refresh, then ScrollToSelected → InboxFollowsSelection), and the Inbox list
        // draws no threads, so that first draw found no box and RefocusSubtaskBox closed it as one whose thread was gone.
        // The page then opened without it: the task's page, and no box. So the thread (or the page) opens first, and only
        // then is the box asked for and drawn, into the thread that is now there.
        OpenThreadFor(lineId);
        subtaskUnder = lineId;
        subtaskTyped = "";
        subtaskImages.Clear();
        // The one subtask box's voice note starts fresh with the box, like its pictures: a recording, late words or a
        // waiting recording from another line's box must not land in this line's subtask. (ClearSubtaskBox does not
        // reset it: AddSubtaskFromBox clears the box before the add and puts everything back on a refusal.)
        subtaskVoice?.Reset();
        focusSubtaskBox = true;
        subtaskCaret = 0;
        if (latest is not null) Draw(latest);
        BringSubtaskBoxIntoPage(lineId);
    }

    // Opens what the box is drawn in, unless it is open already: in the Inbox the task's page (a page draws its thread),
    // in the List or the Matrix the line's thread.
    void OpenThreadFor(Guid lineId)
    {
        var row = RowFor(lineId);
        // In the Inbox a thread shows only on its task's page; an open thread under another page, or none, is not enough.
        // In a task window (pageInWindow) the page is always this task's own, and its ShowTask would open another window.
        var shown = latest?.Inbox is not null ? OnItsPage(lineId) || pageInWindow : row is { Expanded: true };
        if (shown) return;
        // A subtask's line in its parent's thread (task 249a1e8a) opens its thread in place, as its click does: showing it
        // would pick it, and a picked subtask leaves the thread for a line of its own.
        if (row is { Expanded: false } && InParentThread(lineId)) Actions?.ToggleThread(lineId);
        else Actions?.ShowTask?.Invoke(lineId);
    }

    // ON A PAGE THE BOX IS SCROLLED TO (task d2851c5d). A page opens scrolled to its end, where the newest comments and the
    // docked comment box are (SettlePageScroll), while the subtask box sits at the thread's top under its row of buttons,
    // so on a long chat it took the keyboard out of sight. When it is not in view, the page is scrolled so it is, a little
    // of the row above it showing, and that place is held (pageHold) so KeepPlace does not take the page back to its end
    // at the next layout. A box already in view (the page's own Add subtask button, pressed right above it) moves nothing.
    void BringSubtaskBoxIntoPage(Guid lineId)
    {
        if (!OnItsPage(lineId) || pageScroller is not { Content: UIElement content } scroller || subtaskBox is not { } box) return;
        InboxPage.UpdateLayout();
        if (!box.IsDescendantOf(content)) return;
        var top = box.TranslatePoint(new Point(0, 0), content).Y;
        var inView = top >= scroller.VerticalOffset && top + box.ActualHeight <= scroller.VerticalOffset + scroller.ViewportHeight;
        if (inView) return;
        var offset = Math.Clamp(top - SubtaskBoxLead, 0, scroller.ScrollableHeight);
        pageHold = new PagePlace(lineId, AtPageEnd(offset, scroller.ScrollableHeight), offset);
        scroller.ScrollToVerticalOffset(offset);
        InboxPage.UpdateLayout();
    }

    // How much of the page above the box shows once it is scrolled to: about the row of buttons it opened under.
    const double SubtaskBoxLead = 48;

    /// <summary>Closes the box (Esc, or the subtask added) and redraws with the "Add subtask" button back.</summary>
    internal void EndSubtaskAdd()
    {
        // The box's voice note goes with it (TasksWindow.Voice.cs): a recording thrown away, waiting recordings gone.
        subtaskVoice?.Reset();
        ClearSubtaskBox();
        if (latest is not null) Present(latest);
    }

    void ClearSubtaskBox()
    {
        subtaskUnder = null;
        subtaskTyped = "";
        subtaskImages.Clear();
        subtaskBox = null;
        subtaskPictures = null;
        focusSubtaskBox = false;
    }

    // Called by Draw before the rows are rebuilt: whether the old box had the keyboard decides whether the new one takes
    // it, and where its caret was.
    void ForgetSubtaskBox()
    {
        if (subtaskBox?.IsKeyboardFocusWithin == true)
        {
            focusSubtaskBox = true;
            subtaskCaret = subtaskBox.CaretIndex;
        }
        subtaskBox = null;
        subtaskPictures = null;
    }

    // Called by Draw after the rows are rebuilt. A box that was not drawn again has lost its thread: it is closed.
    void RefocusSubtaskBox()
    {
        if (subtaskUnder is not null && subtaskBox is null)
        {
            subtaskVoice?.Reset();
            ClearSubtaskBox();
            return;
        }
        if (subtaskBox is null || !focusSubtaskBox) return;
        focusSubtaskBox = false;
        subtaskBox.Focus();
        subtaskBox.CaretIndex = Math.Min(subtaskCaret, subtaskBox.Text.Length);
    }

    // The box, in the look of the thread's comment box, with its pictures under it.
    UIElement SubtaskBox(Guid lineId)
    {
        var box = new TextBox
        {
            Text = subtaskTyped,
            Template = (ControlTemplate)FindResource("BareTextBox"),
            Background = Brushes.Transparent,
            Foreground = Ink,
            CaretBrush = Brushes.White,
            BorderThickness = new Thickness(0),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            // As in the bar's add box: the box makes Shift+Enter's line break itself, and a pasted title with its description
            // keeps every line (with AcceptsReturn off WPF cuts a paste at its first line break). Plain Enter is taken
            // first by PreviewKeyDown below, so it adds rather than breaks the line.
            AcceptsReturn = true,
            MaxHeight = 120,
            ToolTip = "Enter adds the subtask, Shift+Enter starts a new line (the lines after the first are its description). Paste or drop images.",
        };
        AutomationProperties.SetName(box, "New subtask");
        var placeholder = new TextBlock
        {
            Text = SubtaskBoxPlaceholder,
            FontSize = 12,
            Foreground = HeaderInk,
            IsHitTestVisible = false,
            Margin = new Thickness(2, 0, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        box.TextChanged += (_, _) =>
        {
            subtaskTyped = box.Text;
            placeholder.Visibility = box.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        };
        box.PreviewKeyDown += (_, e) => e.Handled = PressInSubtaskBox(lineId, e.Key, Keyboard.Modifiers) != KeyOutcome.Ignored;
        // Ctrl+V and drops of pictures, as on the bar's add box. After the handler above, which leaves every key but Enter alone.
        PicturePaste.Take(box, PasteIntoSubtaskBox);
        subtaskBox = box;
        var pictures = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        subtaskPictures = pictures;
        RefreshSubtaskPictures();
        var edge = new Border
        {
            CornerRadius = new CornerRadius(4),
            Background = Frozen(0xFF, 0x15, 0x16, 0x1A),
            BorderBrush = ThreadEdge,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6, 3, 6, 3),
        };
        // VOICE NOTES (TasksWindow.Voice.cs): the microphone in a second column at the box's right end; the note outlives
        // this box across redraws, its line goes under the box and its recordings after the pictures.
        var mic = SubtaskMic(box, edge);
        Grid.SetColumn(mic, 1);
        var inside = new Grid { Children = { box, placeholder, mic } };
        inside.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        inside.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        edge.Child = inside;
        return new StackPanel
        {
            Margin = new Thickness(0, 0, 0, 8),
            Children =
            {
                edge,
                subtaskVoice!.Line(PanelVoiceLook),
                pictures,
                subtaskVoice.Chips(PanelVoiceLook),
            },
        };
    }

    /// <summary>A paste or drop on the box in a thread: true when it held pictures, which wait in the box.</summary>
    internal bool PasteIntoSubtaskBox(IDataObject data) => PicturePaste.Took(TaskImageFiles.FromData(data), taken =>
    {
        subtaskImages.AddRange(taken);
        RefreshSubtaskPictures();
    });

    void RefreshSubtaskPictures()
    {
        if (subtaskPictures is null) return;
        Fill(subtaskPictures, subtaskImages.Select(Waiting).ToArray(), i =>
        {
            subtaskImages.RemoveAt(i);
            RefreshSubtaskPictures();
        });
    }

    // A key in the box, as one method the tests drive without a real key event. Esc is the window's (Escape). Shift+Enter
    // is left to the box, which breaks the line itself (AcceptsReturn).
    KeyOutcome PressInSubtaskBox(Guid lineId, Key key, ModifierKeys modifiers) =>
        key is not (Key.Enter or Key.Return) || modifiers.HasFlag(ModifierKeys.Shift) ? KeyOutcome.Ignored
        : AddSubtaskFromBox(lineId) ? KeyOutcome.Posted
        : KeyOutcome.NewLine;

    // Enter: the subtask is added and opened where the thread was (TasksBoard.AddSubtaskInThread). The box is closed FIRST,
    // so the redraws the add causes draw the new subtask's thread rather than the box; a refusal puts the box back with
    // its text and pictures, and the problem line says why.
    bool AddSubtaskFromBox(Guid lineId)
    {
        if (Actions?.AddSubtaskHere is not { } add) return false;
        var text = subtaskTyped;
        var pictures = subtaskImages.ToArray();
        // A kept voice note (TasksWindow.Voice.cs) is saved with the description like a picture, its line after theirs.
        Voice.PendingRecording[] recordings = [.. subtaskVoice?.Pending ?? []];
        var (title, body) = TaskNote.Split(text, pictures.Length);
        Func<Guid, Result<string>>? describe =
            pictures.Length == 0 && recordings.Length == 0 && body.Length == 0 ? null
            : pictures.Length == 0 && recordings.Length == 0 ? _ => Result.Success(body)
            : id => TaskImageFiles.Save(StateDir, id, pictures, Now())
                .Map(saved => TaskImages.Join(body, saved))
                .Bind(described => Voice.VoiceNotes.Attach(StateDir, id, described, recordings, Now()));
        ClearSubtaskBox();
        // On an Inbox page the page and its tab stay (TasksWindow.InboxPage.cs, task 740a2231). Added: the recordings'
        // temp files go (their copies are under the new task); refused: they stay waiting with the text and pictures.
        if (WithInboxPageKept(() => add(lineId, title, describe, InParentThread(lineId))))
        {
            subtaskVoice?.Posted();
            return true;
        }
        subtaskUnder = lineId;
        subtaskTyped = text;
        subtaskImages.AddRange(pictures);
        focusSubtaskBox = true;
        subtaskCaret = text.Length;
        // A refusal that redrew nothing leaves the signature as it was with the box open, so Draw would see no change and
        // keep the old rows, whose box this window no longer holds (subtaskBox was cleared above). Forgetting the last
        // signature makes the draw rebuild them, box included.
        drawn = "";
        if (latest is not null) Draw(latest);
        return false;
    }

    /// <summary>For the tests: types into the box in a thread and presses a key; whether a subtask was added.</summary>
    internal bool TypeSubtask(string text, Key key, ModifierKeys modifiers = ModifierKeys.None)
    {
        if (subtaskBox is null || subtaskUnder is not { } lineId) return false;
        subtaskBox.Text = text;
        return PressInSubtaskBox(lineId, key, modifiers) == KeyOutcome.Posted;
    }
}
