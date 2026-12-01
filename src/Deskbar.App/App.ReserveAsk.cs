using System.Windows;
using CSharpFunctionalExtensions;
using Deskbar.Core.Tasks;

namespace Deskbar.App;

// ASK FIRST PAST THE RESERVE (Deskbar task 7b445bda; the rule and its reasons are in Core's ReserveAsk). The one place
// the question is put: ClaudeTaskActions (Start Claude on this, the add boxes' start, a session line's Clear once its
// refusals have passed), the panel's board (a comment, an answer button, Reevaluate, Wake now on a recurring task) and
// the bar's Reevaluate all call
// GoPastReserve before they act, and act only on its yes. Outside the reserve, or for an act that wakes nothing, it
// answers yes without asking. The pipe's verbs never come here: a session or the manager calling them has no one at the
// desktop to ask, and Start anyway is itself the way past.
public partial class App
{

    // Whether Petre's own act on the task goes ahead: inside the reserve, his answer to a Yes/No box whose default is No,
    // so a stray Enter does not spend the reserve. The box is owned by the window in front when it is one of Deskbar's
    // (the panel, a task window), so it stays above it rather than behind a topmost window.
    bool GoPastReserve(TaskItem task, OwnWork work)
    {
        // With Claude tasks off nothing is woken (CommentWaker sends nothing, Offer refuses), so nothing is asked.
        if (claudeSessions is not { } sessions || manager?.State.ClaudeTasksInEffect != true
            || ReserveAsk.Question(sessions.InReserve(), task, work) is not { HasValue: true } question)
            return true;
        var owner = Current.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive);
        var answer = owner is null
            ? MessageBox.Show(question.Value, "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            : MessageBox.Show(owner, question.Value, "Deskbar", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        var yes = answer == MessageBoxResult.Yes;
        ClickTrace.Write($"reserve ask: {work} on task {task.Id} inside the usage reserve, the user said {(yes ? "go" : "no")}");
        return yes;
    }

    // The same for a task known by its id; a task not on the board is not asked about (the act refuses it on its own).
    bool GoPastReserve(Guid id, OwnWork work) =>
        tasks?.Board.Tasks.TryFirst(task => task.Id == id) is not { HasValue: true } found || GoPastReserve(found.Value, work);
}
