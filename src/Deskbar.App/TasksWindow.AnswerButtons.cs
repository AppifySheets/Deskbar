using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;

namespace Deskbar.App;

// THE ANSWER BUTTONS UNDER A QUESTION (task asks with options, AnswerOptions in Core). When the question a task waits on
// came with answers (TaskRowView.QuestionOptions, at most four), the page draws them as buttons right under the question,
// wherever the question shows: in the chat, as its question comment (the comment Asks marks as the live one), or in the
// amber-edged bubble when the chat does not show it (TasksWindow.InboxPage.cs, DetailShown). One drawing for the panel's
// page and a task window's, both pages only: a List line's thread keeps the question as text.
//
// A CLICK posts that answer as the user's comment (TasksBoard.AnswerWithOption), passing the very list the button was
// drawn from, so a click on buttons a newer question has replaced is refused instead of answering the wrong question; the
// refusal is one line under the buttons. The page's guard after a redraw applies (ClickIgnored), so a click meant for
// something the redraw moved does not land on an answer. Only the PAGE's moves start it (pageMovedAt, Deskbar task
// 3593544c): the list's lines moving behind the page used to, and a click on an answer took three tries.
//
// THE GUARD IS THE ANSWER'S OWN PLACE (Deskbar task fa180527, Petre: "had to click 3 times before that answer landed, it
// kept blinking under me", on a question asked while its session's turn was still running). The page's half second
// (pageMovedAt) restarts on every redraw of the page whose key changed: the task's status, Claude's turn starting or
// ending, a pull request's checks moving, a comment landing. Right after an ask all of those come in a burst, each redraw
// rebuilds the card (the blinking), and every click inside each half second was dropped, while the buttons themselves sat
// still in the same place throughout. Worse, a second and third click in quick succession are a double click to the
// double-click guard, so a frustrated burst of clicks never landed. What the guard is for is a click meant for something
// else that an answer slid under; that can only happen when the ANSWER came or moved. So each answer button records its
// box on every layout (NoteAnswerPlace, keyed by the question, its options and the answer's index, so the button a redraw
// puts in place of the old one finds the old one's place), and a click is dropped only when that answer is new or its box
// changed in the last half second (AnswerMovedLately), or when the docked parts under the chat slid the whole page
// (pageSlidAt, stamped where pageMovedAt was for that, in ApplyTranscript).
//   * The box is taken inside the page's scrolled content (pageScroller's Content), not in the window: scrolling, his own
//     wheel included, never started the page's half second, and must not start this one either, or a click right after
//     scrolling down to the question is dropped (review of the fix). Inside the content it also works in a task window,
//     whose page is moved out of this window (TakePageHost), where a box "in this window" was never found.
//   * The places are forgotten at the first draw that drew no answer for them (PruneAnswerPlaces, at the top of DrawRows),
//     so leaving the page and coming back, or the same question asked again later, counts as new and takes its half
//     second (review of the fix: an old place matched, and an answer that had just appeared was unguarded).
//
// THE LOOK: a rounded, edged button per answer, its text in full and wrapped inside the button, never cut (an answer is at
// most AnswerOptions' limit, 40 characters, which fits on one line of a narrow panel); the buttons wrap onto more rows
// when the panel is narrow. Ink on the raised fill, well above 4.5 to 1, and the buttons say what they are by their words.
// THE KEYBOARD: Tab reaches each button, Enter or Space presses the focused one.
public partial class TasksWindow
{
    internal const string AnswerButtonsTag = "answer-buttons";

    // What a click met when it was refused, by task, with the question and options on show WHEN it was refused (a click on
    // buttons a newer question replaced is refused, and the line stands under the new question's buttons, which is where
    // the owner looks). It is shown only under that question and those options: when either changes again it goes, and a
    // new question starts clean (tester finding L3).
    readonly Dictionary<Guid, (string Key, string Note)> answerNote = [];

    // The question and its options as the buttons drawn for them know them.
    static string AnswerKey(TaskRowView row) => row.Detail + "\u0002" + string.Join('\u0001', row.QuestionOptions);

    // The refusal that belongs to what the task asks now, or none.
    string AnswerNoteFor(TaskRowView? row) =>
        row is not null && answerNote.TryGetValue(row.Id, out var shown) && shown.Key == AnswerKey(row) ? shown.Note : "";

    // Part of the page's redraw signature: the question, its options and the note that goes with them.
    string AnswersSignature(TasksView view, Guid id) =>
        AllRows(view).FirstOrDefault(r => r.Id == id) is { } row ? "|ans:" + AnswerKey(row) + "|" + AnswerNoteFor(row) : "|ans:";

    /// <summary>The buttons for the page's task's question, or null when it offers none or this is not its page.</summary>
    FrameworkElement? AnswerButtons(Guid taskId)
    {
        if (inboxPage != taskId || latest is not { } view || AllRows(view).FirstOrDefault(r => r.Id == taskId) is not { } row) return null;
        var options = row.QuestionOptions;
        if (options.Count == 0) return null;
        var stack = new StackPanel { Tag = AnswerButtonsTag, Margin = new Thickness(0, 8, 0, 0) };
        var buttons = new WrapPanel();
        AutomationProperties.SetName(buttons, "Answers");
        for (var i = 0; i < options.Count; i++)
        {
            var index = i;
            var words = Text(options[i], 12.5, InboxLook.Ink, FontWeights.SemiBold);
            words.TextWrapping = TextWrapping.Wrap;
            words.TextTrimming = TextTrimming.None;
            words.MaxWidth = 320;
            // The guard is this answer's own place, not the page's half second (AnswerMovedLately, Deskbar task fa180527).
            var placeKey = $"{taskId}\u0002{AnswerKey(row)}\u0002{index}";
            answersDrawn.Add(placeKey);
            var button = InboxButton(words, options[i], () => AnswerWith(taskId, index, options), new Thickness(12, 5, 12, 6),
                InboxLook.Raised, 12, InboxLook.StrongLine, () => DoubleClickIgnored() || AnswerMovedLately(placeKey));
            WatchAnswerPlace(button, placeKey);
            button.Margin = new Thickness(0, 0, 6, 6);
            button.Focusable = true;
            button.IsTabStop = true;
            button.ToolTip = "Answer with this. It goes to Claude as your comment.";
            buttons.Children.Add(button);
        }
        stack.Children.Add(buttons);
        if (AnswerNoteFor(row) is { Length: > 0 } note)
        {
            var line = Text(note, 12, InboxLook.Ink2, margin: new Thickness(2, 0, 2, 0));
            line.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(line);
        }
        return stack;
    }

    // Where each answer button drawn on the page sits in the page's content, and since when it has sat there (see the header).
    // Keyed by the task, the question with its options (AnswerKey) and the answer's index, so the button a redraw puts in
    // place of the old one finds the old one's place.
    readonly Dictionary<string, (Rect Place, DateTime Since)> answerPlaces = [];

    // The keys of the answers drawn since the last PruneAnswerPlaces.
    readonly HashSet<string> answersDrawn = [];

    // When the docked parts under the chat last changed the page's viewport, which slides everything on a page held at its
    // end (ApplyTranscript). Answers take it as well as their own place.
    DateTime pageSlidAt = DateTime.MinValue;

    // At the top of every draw: the places of answers the draw before did not draw are forgotten, so an answer that comes
    // back later (the page left and opened again, the same question asked again) counts as new where it lands.
    void PruneAnswerPlaces()
    {
        answerPlaces.Keys.Where(key => !answersDrawn.Contains(key)).ToList().ForEach(key => answerPlaces.Remove(key));
        answersDrawn.Clear();
    }

    // Follows the button's place for as long as it is in the tree: on loading, and on every layout pass after that (a
    // picture arriving or a line growing above it moves it without any redraw). Unhooked on unloading, so a button a
    // redraw threw away stops reporting.
    void WatchAnswerPlace(Button button, string key)
    {
        EventHandler onLayout = (_, _) => NoteAnswerPlace(button, key);
        button.Loaded += (_, _) =>
        {
            button.LayoutUpdated -= onLayout;
            button.LayoutUpdated += onLayout;
            NoteAnswerPlace(button, key);
        };
        button.Unloaded += (_, _) => button.LayoutUpdated -= onLayout;
    }

    // Records the button's box inside the page's scrolled content (see the header), rounded to a whole DIP so layout
    // rounding is not a move, and starts its half second only when the box differs from the one last recorded for that
    // answer (or none was). A button outside the page's content (none on show) is not recorded, and falls back below.
    void NoteAnswerPlace(Button button, string key)
    {
        if (!button.IsLoaded || pageScroller?.Content is not UIElement content || !button.IsDescendantOf(content)) return;
        var corner = button.TranslatePoint(new Point(0, 0), content);
        var place = new Rect(Math.Round(corner.X), Math.Round(corner.Y), Math.Round(button.ActualWidth), Math.Round(button.ActualHeight));
        if (answerPlaces.TryGetValue(key, out var was) && was.Place == place) return;
        answerPlaces[key] = (place, ClickClock());
    }

    // Whether this answer came or moved in the last half second, or the page slid. An answer whose place was never
    // recorded (not laid out yet) falls back to the page's own half second (pageMovedAt), as every answer click read before.
    bool AnswerMovedLately(string key) =>
        ClickClock() - (answerPlaces.TryGetValue(key, out var seen) ? Max(seen.Since, pageSlidAt) : pageMovedAt) < RepaintGrace;

    static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>For the tests: a click on answer <paramref name="index"/> of the buttons the page draws for the task now.</summary>
    internal void ClickAnswer(Guid taskId, int index)
    {
        if (RowFor(taskId) is { } row) AnswerWith(taskId, index, row.QuestionOptions);
    }

    void AnswerWith(Guid taskId, int index, IReadOnlyList<string> drawn)
    {
        if (Actions?.AnswerWithOption is not { } answer) return;
        var result = answer(taskId, index, drawn);
        // The refusal belongs to the question on show now, which is not the drawn one when the click was a stale one.
        if (result.IsFailure) answerNote[taskId] = (RowFor(taskId) is { } now ? AnswerKey(now) : "", result.Error);
        else answerNote.Remove(taskId);
        if (latest is not null) Draw(latest);
    }
}

internal sealed partial record TasksWindowActions
{
    /// <summary>An answer button under the question (TasksBoard.AnswerWithOption), with the list it was drawn from.</summary>
    public Func<Guid, int, IReadOnlyList<string>, Result>? AnswerWithOption { get; init; }
}
