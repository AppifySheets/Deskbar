using Deskbar.App;

namespace Deskbar.Windows.Tests;

// The kinds' fold in the Inbox look settles (Deskbar task b9c159ef). A user's report: the docked bar's task list kept
// changing between two sizes by itself, "like it could not figure out its size", with no task changing. In the Inbox look
// the first line of the Waiting on you block carries the "NEEDS YOU n" caption, which makes it taller, so its height is
// remembered under a key that says so (FloatingBar.InboxBarHeightKey). The fold decision (KindsToFoldNow) weighed each
// candidate's lines under the keys of the lines the LAST paint drew: with the questions folded, the first question had no
// caption under that key, its height was unknown and counted at the shortest one, the questions "fit" and unfolded, were
// drawn with their caption, did not fit, and folded again: one flip per paint.
public partial class FloatingBarTaskListTests
{
    // Nothing changes between the paints here: the board, the height and the selection stay as they are. So the kinds
    // folded and the lines on show must stay the same from paint to paint, and from fit pass to fit pass, at every height.
    [Fact]
    public void A_docked_bar_in_the_inbox_look_folds_the_same_kinds_on_every_paint() => StaThread.Run(() =>
    {
        using var t = Build(openWindow: () => { });
        ClaudeLines(t, on: false);
        InboxLook(t);
        Enumerable.Range(1, 4).ToList().ForEach(i => t.Tasks.AddNote($"Note {i}", t.Gepha));
        Enumerable.Range(1, 4).ToList().ForEach(i => t.Tasks.Ask(t.Tasks.Create($"Question {i}", t.Gepha, Session($"q{i}")).Value.Id, "Which one?"));
        // The newest question heads the block, so it carries the caption; its title wraps onto a second row. Not selected.
        var first = t.Tasks.Create("A question whose title is long enough to wrap onto the second row of its line on the bar",
            t.Gepha, Session("q0")).Value.Id;
        t.Tasks.Ask(first, "Which one?");
        t.Bar.RequestRebuild();

        Dock(t, 1400);
        Settle(t);
        Assert.True(t.Bar.TaskLinesInInboxLook);
        Assert.True(t.Bar.Selection.Current.HasNoValue);
        Assert.Empty(t.Bar.TaskKindTexts);
        Assert.Equal(first, t.Bar.TaskListLines.First(l => l.GroupKey == "waiting").Id);

        string State() => $"[{string.Join(",", t.Bar.TaskKindTexts)}] {t.Bar.TaskListLines.Count} lines, {t.Bar.TaskListSlotCount} slots";

        var unsettled = new List<string>();
        var folded = new HashSet<string>();
        for (var height = 300.0; height < 700; height += 3)
        {
            t.Bar.Height = height;
            Settle(t);

            // A paint from outside (a rebuild, the session list's poll), then the layout and the fit pass it queues.
            var painted = Enumerable.Range(0, 6).Select(_ =>
            {
                t.Bar.PaintTaskList();
                t.Bar.UpdateLayout();
                t.Bar.FitTaskListToFreeHeight();
                t.Bar.UpdateLayout();
                return State();
            }).ToList();
            if (painted.Distinct().Count() > 1) unsettled.Add($"height {height}, paints: {string.Join(" / ", painted)}");

            // The fit pass alone, as the dispatcher runs it after a layout: a flip here would be a loop with no paint from
            // outside.
            var fitted = Enumerable.Range(0, 6).Select(_ =>
            {
                t.Bar.UpdateLayout();
                t.Bar.FitTaskListToFreeHeight();
                t.Bar.UpdateLayout();
                return State();
            }).ToList();
            if (fitted.Distinct().Count() > 1) unsettled.Add($"height {height}, fit passes: {string.Join(" / ", fitted)}");

            folded.Add(string.Join(",", t.Bar.TaskKindTexts));
        }

        Assert.True(unsettled.Count == 0, $"{unsettled.Count} heights flip:\n" + string.Join("\n", unsettled.Take(10)));
        // Somewhere in the range the questions folded, and somewhere they did not.
        Assert.Contains(folded, k => k.Length > 0);
        Assert.Contains("", folded);
    });
}
