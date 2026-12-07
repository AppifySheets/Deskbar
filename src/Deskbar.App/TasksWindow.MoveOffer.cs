using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using CSharpFunctionalExtensions;

namespace Deskbar.App;

// THE TWO BUTTONS UNDER DESKBAR'S MOVE OFFER (Deskbar task bfa53bb3). When a task's work looks like another workspace's
// (MisfiledTasks in Core), Deskbar writes one line into the task's chat saying where and why, and this draws "Move to …"
// and "Keep it here" under it while it is unsettled. A click answers the offer (TasksBoard.AnswerMoveOffer): Move moves
// the task, either one settles the offer and records the answer as a folded Deskbar line, and the offer never comes back
// (TaskItem.MoveOffered). It is no question: nothing about the task's status, assignee, session or open question changes.
//
// Drawn like the answer buttons under a question (TasksWindow.AnswerButtons.cs), so the two read as one family, and wherever
// the comment is drawn: the offer has nowhere else to be answered.
public partial class TasksWindow
{
    internal const string MoveOfferButtonsTag = "move-offer-buttons";

    FrameworkElement MoveOfferButtons(Guid commentId, string toName)
    {
        var buttons = new WrapPanel { Tag = MoveOfferButtonsTag, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetName(buttons, "Move offer");
        buttons.Children.Add(MoveOfferButton($"Move to {toName}", $"Move this task to the {toName} workspace", () => AnswerMoveOffer(commentId, true)));
        buttons.Children.Add(MoveOfferButton("Keep it here", "Leave the task where it is. Deskbar will not offer this again.", () => AnswerMoveOffer(commentId, false)));
        return buttons;
    }

    Button MoveOfferButton(string label, string tip, Action click)
    {
        var words = Text(label, 12.5, InboxLook.Ink, FontWeights.SemiBold);
        words.TextWrapping = TextWrapping.Wrap;
        words.TextTrimming = TextTrimming.None;
        words.MaxWidth = 320;
        var button = InboxButton(words, label, click, new Thickness(12, 5, 12, 6), InboxLook.Raised, 12, InboxLook.StrongLine, ClickIgnored);
        button.Margin = new Thickness(0, 0, 6, 6);
        button.Focusable = true;
        button.IsTabStop = true;
        button.ToolTip = tip;
        return button;
    }

    /// <summary>For the tests: a click on the move offer's Move (true) or Keep it here (false).</summary>
    internal void AnswerMoveOffer(Guid commentId, bool move)
    {
        Actions?.AnswerMoveOffer?.Invoke(commentId, move);
        if (latest is not null) Draw(latest);
    }
}

internal sealed partial record TasksWindowActions
{
    /// <summary>Move (true) or Keep it here (false) under Deskbar's move offer (TasksBoard.AnswerMoveOffer).</summary>
    public Func<Guid, bool, Result>? AnswerMoveOffer { get; init; }
}
