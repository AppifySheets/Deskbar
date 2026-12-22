using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// THE SESSION'S MODEL, A PILL AT THE LEFT END OF THE COMMENT BOX'S FOOT ROW (Deskbar task 86347515; the owner: "let's print
// model at the bottom of the task, maybe changeable"). The permission mode's pill (TasksWindow.SessionMode.cs) is at the other end:
//
//   [ Opus 5.6 ▾ ]                                                    [ (bolt) Auto ▾ ]
//
// THE SAME PILL AS THE MODE'S, in its face, size and colours, with the same rules: the caret and the hand show only where a click
// changes something, and where it does not the tooltip says why. It has no picture: the words are the model's name and tell the
// models apart by themselves. It took the place the "Stop Claude's turn and send now" tick had on this row (CommentFootRow),
// so it costs no height, and on a panel too narrow for both the mode's pill goes to a row of its own as it did under the tick.
//
// ON AN ASLEEP SESSION'S PAGE TOO, unlike the mode. A woken session comes back on its saved model, so the name still holds (or a
// newer version of it, when one came out meanwhile); it just cannot be changed until the session runs.
//
// The name comes from the transcript the page reads anyway (ChatProgress.Model, SessionModels), so a hosted session's page has it
// from the mirror, and a `/model` typed in a terminal shows here as well. One pill per window, moved into each rebuilt page and
// updated in place (ShowModelLine) wherever the mode's is. A click opens the menu of families (SessionModels.Offered); a pick
// goes through ClaudeTaskActions.SwitchModel. The family in force is ticked and still takes a click: that is how a session on
// an older version is moved to the newest.
public partial class TasksWindow
{
    /// <summary>The Tag of the model pill, for the tests.</summary>
    internal const string ModelLineTag = "page-model-line";

    // The pill, its words and its caret. Kept across redraws (see the header).
    Button? modelLine;
    TextBlock? modelText;
    System.Windows.Shapes.Path? modelCaret;

    // The task whose page the pill belongs to now.
    Guid? modelLineTask;

    /// <summary>For the tests: the model pill, null before a page that follows a session has been drawn.</summary>
    internal Button? ModelLineShown => modelLine;

    /// <summary>For the tests: the pill's words.</summary>
    internal TextBlock? ModelTextShown => modelText;

    /// <summary>For the tests: the pill's caret, shown only where a click opens the menu.</summary>
    internal UIElement? ModelCaretShown => modelCaret;

    // The pill for the page of `task`, or null where the page follows no session or the window cannot ask. Collapsed while the
    // model is not known yet, so the poll's first read can show it in place. The caller puts it in the foot row (DockBottom).
    UIElement? ModelLineFor(Guid task)
    {
        if (Actions?.SessionModelOf is null || transcript is not { Task: { } followed } || followed != task) return null;
        if (modelLine is null)
        {
            modelText = new TextBlock { FontSize = ModeTextSize, Foreground = InboxLook.DoneInk, VerticalAlignment = VerticalAlignment.Center };
            modelCaret = new System.Windows.Shapes.Path
            {
                Data = CaretShape,
                Width = 8,
                Height = 6,
                Stroke = InboxLook.Ink2,
                StrokeThickness = 1.3,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 0, 0),
            };
            var face = new StackPanel { Orientation = Orientation.Horizontal, Children = { modelText, modelCaret } };
            modelLine = InboxButton(face, "Model", OpenModelMenu, new Thickness(9, 2, 9, 3), InboxLook.Raised, 11, ignoredWhen: ClickIgnored);
            modelLine.Tag = ModelLineTag;
            // As the mode's pill, so the two stand on one line.
            modelLine.Margin = new Thickness(0, 2, 0, 0);
        }
        if (modelLine.Parent is Panel old) old.Children.Remove(modelLine);
        modelLineTask = task;
        ShowModelLine();
        return modelLine;
    }

    // What the pill shows now: the session the page follows, running or asleep, and its model as the app sees it.
    (string SessionId, SessionModelView View)? ModelNow() =>
        modelLineTask is { } task && Actions?.SessionModelOf is { } of
        && transcript is { Task: { } followed, Source: { Kind: ChatSourceKind.Live or ChatSourceKind.Ended, SessionId: { } session } } poll && followed == task
        && of(task, session, poll.Latest?.Progress.Model ?? Maybe<string>.None) is { } view
            ? (session, view)
            : null;

    // The pill follows the model now: hidden while none is known, the caret and the hand only where a click changes it.
    void ShowModelLine()
    {
        if (modelLine is null || modelText is null || modelCaret is null) return;
        var now = ModelNow();
        modelLine.Visibility = now is null ? Visibility.Collapsed : Visibility.Visible;
        if (now is not { View: var view }) return;
        modelText.Text = SessionModels.Pill(view);
        modelCaret.Visibility = view.Switchable ? Visibility.Visible : Visibility.Collapsed;
        modelLine.Cursor = view.Switchable ? Cursors.Hand : Cursors.Arrow;
        const string About = "The model this session runs on.";
        modelLine.ToolTip = view.Switchable
            ? $"{About} Click to change it for this session only. Claude then reads the whole conversation again on the new model."
            : view.SwitchingTo.HasValue
                ? $"{About} Deskbar is switching it now."
                : $"{About} It cannot be changed from here: {view.Blocked.GetValueOrDefault("")}.";
        AutomationProperties.SetName(modelLine, $"Model: {view.Name}");
    }

    // The pill's click: the menu, where the session's model can be changed from here; nothing otherwise (the tooltip says why).
    void OpenModelMenu()
    {
        if (ModelNow() is { View.Switchable: true } now && modelLineTask is { } task) OpenModelMenu(task, now.SessionId, now.View.Name);
    }

    /// <summary>The menu of models under the pill, the family of <paramref name="current"/> ticked. Internal, and answering the menu, for the tests.</summary>
    internal ContextMenu OpenModelMenu(Guid task, string session, string current)
    {
        // The mode menu's look (TasksWindow.SessionMode.cs): the panel's own sheet and line, one width for every row's words.
        var menu = new ContextMenu
        {
            PlacementTarget = modelLine,
            Placement = PlacementMode.Bottom,
            Background = InboxLook.Sheet,
            BorderBrush = InboxLook.StrongLine,
        };
        Grid.SetIsSharedSizeScope(menu, true);
        SessionModels.Offered.ToList().ForEach(choice =>
        {
            var inForce = SessionModels.IsOf(choice, current);
            var item = new MenuItem { Header = MenuRow(null, choice.Name, choice.What, inForce) };
            AutomationProperties.SetName(item, choice.Name);
            if (inForce) AutomationProperties.SetItemStatus(item, "Current");
            // Run once the menu has closed, so the redraw the switch causes is not held back by it (MustWait).
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => Actions?.SwitchModel?.Invoke(task, session, choice),
                System.Windows.Threading.DispatcherPriority.Input);
            menu.Items.Add(item);
        });
        OpenMenu(menu);
        return menu;
    }
}
